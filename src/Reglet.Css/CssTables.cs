namespace Reglet;

/// <summary>A cell placed in the grid of its table.</summary>
internal sealed class CssGridCell(CssCell cell, int index, int row, int column, int rowSpan, int columnSpan)
{
    /// <summary>The cell's place in <see cref="CssTableGrid.Cells"/>.</summary>
    public int Index { get; } = index;

    public CssCell Cell { get; } = cell;

    public CssStyle Style => Cell.Block.Style;

    public int Row { get; } = row;

    public int Column { get; } = column;

    public int RowSpan { get; } = rowSpan;

    public int ColumnSpan { get; } = columnSpan;

    public int LastRow => Row + RowSpan - 1;

    /// <summary>Top, right, bottom, left: the cell's own borders, or in the collapsing model the borders that won its edges.</summary>
    public CssBorder[] Edges { get; } = new CssBorder[4];

    public bool IsEmpty => Cell.Block.Inlines is null && Cell.Block.Children.Count == 0;
}

/// <summary>
/// The grid of a table (CSS 2.1 §17.5, the cell placement of HTML): its rows in display order (the first header group
/// first, the first footer group last), the cells at their slots, and the styles of the columns.
/// </summary>
internal sealed class CssTableGrid
{
    private int[][]? _slots;

    public List<(CssRow Row, CssRowGroup Group)> Rows { get; } = [];

    /// <summary>The rows of the header group, which come first and repeat on every page the table continues on.</summary>
    public int HeaderRows { get; private set; }

    public List<CssGridCell> Cells { get; } = [];

    /// <summary>The cells that start in each row.</summary>
    public List<CssGridCell>[] Starting { get; private set; } = [];

    /// <summary>The cells that end in each row.</summary>
    public List<CssGridCell>[] Ending { get; private set; } = [];

    /// <summary>
    /// For the first row of a block of rows that cells spanning rows join together, the last row of the block; -1 for
    /// the other rows. Such a block moves to the next page as a whole.
    /// </summary>
    public int[] BlockEnd { get; private set; } = [];

    /// <summary>The number of slots the grid takes when its borders collapse.</summary>
    public long Slots => (long)Rows.Count * Columns;

    public int Columns { get; private set; }

    /// <summary>The column element of each column, and its column group.</summary>
    public (CssStyle? Column, CssStyle? Group)[] ColumnStyles { get; private set; } = [];

    public static CssTableGrid Build(CssTable table)
    {
        var grid = new CssTableGrid();
        var header = table.Groups.FirstOrDefault(group => group.Kind == CssDisplay.TableHeaderGroup);
        var footer = table.Groups.FirstOrDefault(group => group.Kind == CssDisplay.TableFooterGroup);
        var ordered = new List<CssRowGroup>();
        if (header is not null)
        {
            ordered.Add(header);
        }

        ordered.AddRange(table.Groups.Where(group => !ReferenceEquals(group, header) && !ReferenceEquals(group, footer)));
        if (footer is not null)
        {
            ordered.Add(footer);
        }

        // Each row's cells take the first free slots from the left; a slot stays taken while a cell above spans it.
        var taken = new List<int>();
        foreach (var group in ordered)
        {
            var groupStart = grid.Rows.Count;
            var groupEnd = groupStart + group.Rows.Count - 1;
            taken.Clear();
            foreach (var row in group.Rows)
            {
                var r = grid.Rows.Count;
                grid.Rows.Add((row, group));
                var column = 0;
                foreach (var cell in row.Cells)
                {
                    while (column < taken.Count && taken[column] > r)
                    {
                        column++;
                    }

                    if (column >= 1000)
                    {
                        break;
                    }

                    var span = Math.Min(cell.ColumnSpan, 1000 - column);
                    var last = cell.RowSpan == 0 ? groupEnd : Math.Min(groupEnd, r + Math.Max(1, cell.RowSpan) - 1);
                    grid.Cells.Add(new CssGridCell(cell, grid.Cells.Count, r, column, last - r + 1, span));
                    for (var c = column; c < column + span; c++)
                    {
                        while (taken.Count <= c)
                        {
                            taken.Add(0);
                        }

                        taken[c] = last + 1;
                    }

                    column += span;
                    grid.Columns = Math.Max(grid.Columns, column);
                }
            }

            if (ReferenceEquals(group, header))
            {
                grid.HeaderRows = grid.Rows.Count;
            }
        }

        var columnCount = 0;
        foreach (var column in table.Columns)
        {
            columnCount += column.Span;
        }

        grid.Columns = Math.Max(grid.Columns, Math.Min(columnCount, 1000));

        grid.ColumnStyles = new (CssStyle?, CssStyle?)[grid.Columns];
        var index = 0;
        foreach (var column in table.Columns)
        {
            for (var i = 0; i < column.Span && index < grid.Columns; i++, index++)
            {
                grid.ColumnStyles[index] = (ReferenceEquals(column.Style, column.Group) ? null : column.Style, column.Group);
            }
        }

        var rows = grid.Rows.Count;
        grid.Starting = new List<CssGridCell>[rows];
        grid.Ending = new List<CssGridCell>[rows];
        for (var r = 0; r < rows; r++)
        {
            grid.Starting[r] = [];
            grid.Ending[r] = [];
        }

        foreach (var cell in grid.Cells)
        {
            grid.Starting[cell.Row].Add(cell);
            grid.Ending[cell.LastRow].Add(cell);
        }

        grid.BlockEnd = new int[rows];
        Array.Fill(grid.BlockEnd, -1);
        for (int r = 0, start = 0, end = -1; r < rows; r++)
        {
            if (r > end)
            {
                start = r;
            }

            end = Math.Max(end, r);
            foreach (var cell in grid.Starting[r])
            {
                end = Math.Max(end, cell.LastRow);
            }

            grid.BlockEnd[start] = end;
        }

        return grid;
    }

    private CssGridCell? At(int row, int column)
    {
        if (_slots is null)
        {
            // The slots of the grid, taken only for collapsing borders (they are what finds a cell's neighbours).
            _slots = new int[Rows.Count][];
            for (var r = 0; r < Rows.Count; r++)
            {
                _slots[r] = new int[Columns];
                Array.Fill(_slots[r], -1);
            }

            foreach (var cell in Cells)
            {
                for (var r = cell.Row; r <= cell.LastRow; r++)
                {
                    Array.Fill(_slots[r], cell.Index, cell.Column, cell.ColumnSpan);
                }
            }
        }

        return row >= 0 && row < Rows.Count && column >= 0 && column < Columns && _slots[row][column] is var index and >= 0 ? Cells[index] : null;
    }

    /// <summary>The cells' own borders as their edges (the separated model).</summary>
    public void SeparateBorders()
    {
        foreach (var cell in Cells)
        {
            Array.Copy(cell.Style.Border, cell.Edges, 4);
        }
    }

    /// <summary>
    /// The collapsing model (CSS 2.1 §17.6.2.1): each edge of a cell takes the border that wins among those meeting
    /// there, in the order cell, row, row group, column, column group, table; the cell above or to the left wins a tie.
    /// Returns the widest border on each outer edge of the table.
    /// </summary>
    public (double Top, double Right, double Bottom, double Left) CollapseBorders(CssStyle table)
    {
        double outerTop = 0, outerRight = 0, outerBottom = 0, outerLeft = 0;
        var candidates = new List<CssBorder>();
        foreach (var cell in Cells)
        {
            var (row, group) = Rows[cell.Row];
            var (lastRow, lastGroup) = Rows[cell.LastRow];

            // Top.
            candidates.Clear();
            if (At(cell.Row - 1, cell.Column) is { } above)
            {
                candidates.Add(above.Style.Border[2]);
            }

            candidates.Add(cell.Style.Border[0]);
            if (cell.Row > 0)
            {
                candidates.Add(Rows[cell.Row - 1].Row.Style.Border[2]);
            }

            candidates.Add(row.Style.Border[0]);
            if (cell.Row == 0 || !ReferenceEquals(Rows[cell.Row - 1].Group, group))
            {
                if (cell.Row > 0)
                {
                    candidates.Add(Rows[cell.Row - 1].Group.Style.Border[2]);
                }

                candidates.Add(group.Style.Border[0]);
            }

            if (cell.Row == 0)
            {
                Column(cell.Column, 0);
                candidates.Add(table.Border[0]);
            }

            cell.Edges[0] = Winner(candidates);

            // Bottom.
            candidates.Clear();
            if (At(cell.LastRow + 1, cell.Column) is { } below)
            {
                candidates.Add(cell.Style.Border[2]);
                candidates.Add(below.Style.Border[0]);
            }
            else
            {
                candidates.Add(cell.Style.Border[2]);
            }

            candidates.Add(lastRow.Style.Border[2]);
            var lastInTable = cell.LastRow == Rows.Count - 1;
            if (!lastInTable)
            {
                candidates.Add(Rows[cell.LastRow + 1].Row.Style.Border[0]);
            }

            if (lastInTable || !ReferenceEquals(Rows[cell.LastRow + 1].Group, lastGroup))
            {
                candidates.Add(lastGroup.Style.Border[2]);
                if (!lastInTable)
                {
                    candidates.Add(Rows[cell.LastRow + 1].Group.Style.Border[0]);
                }
            }

            if (lastInTable)
            {
                Column(cell.Column, 2);
                candidates.Add(table.Border[2]);
            }

            cell.Edges[2] = Winner(candidates);

            // Left.
            candidates.Clear();
            if (At(cell.Row, cell.Column - 1) is { } left)
            {
                candidates.Add(left.Style.Border[1]);
            }

            candidates.Add(cell.Style.Border[3]);
            if (cell.Column == 0)
            {
                candidates.Add(row.Style.Border[3]);
                candidates.Add(group.Style.Border[3]);
            }

            if (cell.Column > 0)
            {
                Column(cell.Column - 1, 1);
            }

            Column(cell.Column, 3);
            if (cell.Column == 0)
            {
                candidates.Add(table.Border[3]);
            }

            cell.Edges[3] = Winner(candidates);

            // Right.
            var lastColumn = cell.Column + cell.ColumnSpan - 1;
            candidates.Clear();
            candidates.Add(cell.Style.Border[1]);
            if (At(cell.Row, lastColumn + 1) is { } right)
            {
                candidates.Add(right.Style.Border[3]);
            }

            if (lastColumn == Columns - 1)
            {
                candidates.Add(row.Style.Border[1]);
                candidates.Add(group.Style.Border[1]);
            }

            Column(lastColumn, 1);
            if (lastColumn + 1 < Columns)
            {
                Column(lastColumn + 1, 3);
            }

            if (lastColumn == Columns - 1)
            {
                candidates.Add(table.Border[1]);
            }

            cell.Edges[1] = Winner(candidates);

            outerTop = cell.Row == 0 ? Math.Max(outerTop, cell.Edges[0].Used) : outerTop;
            outerBottom = lastInTable ? Math.Max(outerBottom, cell.Edges[2].Used) : outerBottom;
            outerLeft = cell.Column == 0 ? Math.Max(outerLeft, cell.Edges[3].Used) : outerLeft;
            outerRight = lastColumn == Columns - 1 ? Math.Max(outerRight, cell.Edges[1].Used) : outerRight;
        }

        return (outerTop, outerRight, outerBottom, outerLeft);

        void Column(int column, int side)
        {
            if (column >= 0 && column < Columns)
            {
                var (own, group) = ColumnStyles[column];
                if (own is not null)
                {
                    candidates.Add(own.Border[side]);
                }

                if (group is not null)
                {
                    candidates.Add(group.Border[side]);
                }
            }
        }
    }

    private static CssBorder Winner(List<CssBorder> candidates)
    {
        if (candidates.Any(border => border.Style == CssBorderStyle.Hidden))
        {
            return default;
        }

        CssBorder best = default;
        foreach (var border in candidates)
        {
            if (border.Used > best.Used || (border.Used == best.Used && border.Used > 0 && Rank(border.Style) > Rank(best.Style)))
            {
                best = border;
            }
        }

        return best;

        static int Rank(CssBorderStyle style) => style switch
        {
            CssBorderStyle.Double => 4,
            CssBorderStyle.Solid => 3,
            CssBorderStyle.Dashed => 2,
            CssBorderStyle.Dotted => 1,
            _ => 0,
        };
    }
}

/// <summary>
/// The widths of tables (CSS 2.1 §17.5.2): the min-content and max-content widths of boxes, and the columns of the
/// automatic and the fixed table layout. Results are kept per box, so nested tables are measured once.
/// </summary>
internal sealed class CssTableSizing(CssInlineLayout inline)
{
    // The slots of all tables whose borders collapse, together: one table of many rows and columns, or many of them.
    private const long MaxSlots = 4_000_000;
    private long _slots;
    private readonly Dictionary<CssBlock, (double Min, double Max)> _intrinsic = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CssTable, CssTableGrid> _grids = new(ReferenceEqualityComparer.Instance);

    /// <summary>The grid of a table with the edges of its cells, built once.</summary>
    public CssTableGrid Grid(CssBlock box, out (double Top, double Right, double Bottom, double Left) outer)
    {
        if (!_grids.TryGetValue(box.Table!, out var grid))
        {
            grid = CssTableGrid.Build(box.Table!);
            _grids[box.Table!] = grid;
            if (box.Style.BorderCollapse && (_slots += grid.Slots) > MaxSlots)
            {
                throw new DocumentValidationException("The HTML tables have too many rows and columns.", "html");
            }
        }

        if (box.Style.BorderCollapse)
        {
            outer = grid.CollapseBorders(box.Style);
        }
        else
        {
            grid.SeparateBorders();
            outer = default;
        }

        return grid;
    }

    private readonly Dictionary<CssBlock, bool> _containsTable = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether a table stands anywhere inside the box.</summary>
    public bool ContainsTable(CssBlock box)
    {
        if (!_containsTable.TryGetValue(box, out var contains))
        {
            contains = box.Table is not null || box.Children.Any(ContainsTable);
            _containsTable[box] = contains;
        }

        return contains;
    }

    /// <summary>The min-content and max-content widths of a box's content.</summary>
    public (double Min, double Max) Intrinsic(CssBlock box)
    {
        if (_intrinsic.TryGetValue(box, out var known))
        {
            return known;
        }

        (double Min, double Max) result;
        if (box.Table is not null)
        {
            var (min, max, _) = TableWidths(box);
            result = (min, max);
        }
        else if (box.Image is { } image)
        {
            var (width, _) = CssImageSize.Resolve(image, box.Style, 0, double.PositiveInfinity);
            result = box.Style.Width.Kind == CssLengthKind.Percent ? (0, image.Width) : (width, width);
        }
        else if (box.Inlines is not null)
        {
            result = inline.Intrinsic(box);
        }
        else if (box.Style.FlexContainer && box.Style.FlexDirection is "row" or "row-reverse")
        {
            // A row: its items side by side, with the gaps between them (css-flexbox-1 §9.9.1); one that wraps is at
            // least as wide as its widest item.
            var wraps = box.Style.FlexWrap != "nowrap";
            result = (0, 0);
            var items = 0;
            foreach (var child in box.Children.Where(child => !child.OutsideFlex))
            {
                var (min, max) = Outer(child);
                result = (wraps ? Math.Max(result.Min, min) : result.Min + min, result.Max + max);
                items++;
            }

            var gaps = Math.Max(0, items - 1) * Fixed(box.Style.ColumnGap);
            result = (result.Min + (wraps ? 0 : gaps), result.Max + gaps);
        }
        else
        {
            result = (0, 0);
            foreach (var child in box.Children)
            {
                var (min, max) = Outer(child);
                result = (Math.Max(result.Min, min), Math.Max(result.Max, max));
            }
        }

        _intrinsic[box] = result;
        return result;
    }

    /// <summary>The widths a child takes in its parent: its content's, or its own width, with its margins, borders and padding.</summary>
    private (double Min, double Max) Outer(CssBlock box)
    {
        var style = box.Style;
        var edges = Fixed(style.Padding[1]) + Fixed(style.Padding[3]) + style.Border[1].Used + style.Border[3].Used;
        var margins = Math.Max(0, Fixed(style.Margin[1])) + Math.Max(0, Fixed(style.Margin[3]));
        var (min, max) = Intrinsic(box);
        if (box.Table is null && box.Image is null && style.Width.Kind == CssLengthKind.Points)
        {
            var width = Math.Max(0, style.Width.Value - (style.BorderBox ? edges : 0));
            (min, max) = (width, width);
        }

        if (box.Table is null && style.MaxWidth.Kind == CssLengthKind.Points)
        {
            var limit = Math.Max(0, style.MaxWidth.Value - (style.BorderBox ? edges : 0));
            (min, max) = (Math.Min(min, limit), Math.Min(max, limit));
        }

        if (box.Table is not null)
        {
            // A table's widths already hold its borders and padding.
            edges = 0;
        }

        return (min + edges + margins, max + edges + margins);
    }

    private static double Fixed(CssLength length) => length.Kind == CssLengthKind.Points ? length.Value : 0;

    /// <summary>The horizontal room a table takes beside its columns: borders, padding and spacing.</summary>
    public static double Edges(CssBlock box, CssTableGrid grid, (double Top, double Right, double Bottom, double Left) outer, double containingWidth)
    {
        var style = box.Style;
        if (style.BorderCollapse)
        {
            return (outer.Left + outer.Right) / 2;
        }

        return style.Border[1].Used + style.Border[3].Used + style.Padding[1].Resolve(containingWidth) + style.Padding[3].Resolve(containingWidth)
            + (grid.Columns > 0 ? style.BorderSpacingX * (grid.Columns + 1) : 0);
    }

    /// <summary>The cell's horizontal room beside its content: its borders (half of them when they collapse) and padding.</summary>
    public static (double Left, double Right) Insets(CssGridCell cell, bool collapse, double width)
    {
        var style = cell.Style;
        var left = style.Padding[3].Resolve(width) + (collapse ? cell.Edges[3].Used / 2 : cell.Edges[3].Used);
        var right = style.Padding[1].Resolve(width) + (collapse ? cell.Edges[1].Used / 2 : cell.Edges[1].Used);
        return (left, right);
    }

    /// <summary>The min-content and max-content widths of a table with its edges, and the widths of its columns before the table's width is known.</summary>
    private (double Min, double Max, Columns Columns) TableWidths(CssBlock box)
    {
        var grid = Grid(box, out var outer);
        var columns = Measure(box, grid);
        var edges = Edges(box, grid, outer, 0);
        var min = columns.Min.Sum() + edges;
        var max = columns.Max.Sum() + edges;
        if (box.Style.Width.Kind == CssLengthKind.Points)
        {
            min = max = Math.Max(min, box.Style.Width.Value);
        }

        return (min, Math.Max(min, max), columns);
    }

    /// <summary>The constraints of the columns.</summary>
    internal sealed record Columns(double[] Min, double[] Max, double[] Percent, double[] Fixed);

    /// <summary>The min, max, percentage and fixed widths of each column, from the column elements and the cells.</summary>
    private Columns Measure(CssBlock box, CssTableGrid grid)
    {
        var n = grid.Columns;
        var min = new double[n];
        var max = new double[n];
        var percent = new double[n];
        var fixedWidth = new double[n];
        Array.Fill(percent, double.NaN);
        Array.Fill(fixedWidth, double.NaN);
        var collapse = box.Style.BorderCollapse;
        var spacing = collapse ? 0 : box.Style.BorderSpacingX;
        for (var c = 0; c < n; c++)
        {
            var width = grid.ColumnStyles[c].Column?.Width ?? grid.ColumnStyles[c].Group?.Width ?? CssLength.Auto;
            if (width.Kind == CssLengthKind.Points)
            {
                fixedWidth[c] = width.Value;
            }
            else if (width.Kind == CssLengthKind.Percent)
            {
                percent[c] = width.Value;
            }
        }

        // Single cells first, then the spanning ones from the narrowest span, each spreading what its columns lack.
        foreach (var cell in grid.Cells.OrderBy(cell => cell.ColumnSpan))
        {
            var (insetLeft, insetRight) = Insets(cell, collapse, 0);
            var (contentMin, contentMax) = Intrinsic(cell.Cell.Block);
            var cellMin = contentMin + insetLeft + insetRight;
            var cellMax = contentMax + insetLeft + insetRight;
            var width = cell.Style.Width;
            if (width.Kind == CssLengthKind.Points)
            {
                var outerWidth = width.Value + (cell.Style.BorderBox ? 0 : insetLeft + insetRight);
                cellMax = Math.Max(cellMin, outerWidth);
                if (cell.ColumnSpan == 1)
                {
                    fixedWidth[cell.Column] = Math.Max(double.IsNaN(fixedWidth[cell.Column]) ? 0 : fixedWidth[cell.Column], outerWidth);
                }
            }
            else if (width.Kind == CssLengthKind.Percent && cell.ColumnSpan == 1)
            {
                percent[cell.Column] = Math.Max(double.IsNaN(percent[cell.Column]) ? 0 : percent[cell.Column], width.Value);
            }

            if (cell.ColumnSpan == 1)
            {
                min[cell.Column] = Math.Max(min[cell.Column], cellMin);
                max[cell.Column] = Math.Max(max[cell.Column], cellMax);
                continue;
            }

            var gaps = spacing * (cell.ColumnSpan - 1);
            Spread(min, cell.Column, cell.ColumnSpan, cellMin - gaps, max);
            Spread(max, cell.Column, cell.ColumnSpan, cellMax - gaps, max);
        }

        for (var c = 0; c < n; c++)
        {
            if (!double.IsNaN(fixedWidth[c]))
            {
                max[c] = Math.Max(min[c], fixedWidth[c]);
            }

            max[c] = Math.Max(max[c], min[c]);
        }

        return new Columns(min, max, percent, fixedWidth);
    }

    /// <summary>Widens columns <paramref name="first"/> onwards until together they reach <paramref name="needed"/>, in proportion to their max widths.</summary>
    private static void Spread(double[] widths, int first, int span, double needed, double[] weights)
    {
        var have = 0.0;
        var weight = 0.0;
        for (var c = first; c < first + span; c++)
        {
            have += widths[c];
            weight += weights[c];
        }

        if (needed <= have)
        {
            return;
        }

        for (var c = first; c < first + span; c++)
        {
            widths[c] += (needed - have) * (weight > 0 ? weights[c] / weight : 1.0 / span);
        }
    }

    /// <summary>The used width of a table (its border box) and of its columns.</summary>
    public (double Width, double[] Columns) Layout(CssBlock box, CssTableGrid grid, double edges, double containingWidth, double available)
    {
        var style = box.Style;
        double? specified = style.Width.IsAuto ? null : Math.Max(0, style.Width.Resolve(containingWidth));
        if (style.FixedTableLayout && specified is not null)
        {
            return FixedLayout(box, grid, edges, specified.Value);
        }

        var (min, max, columns) = TableWidths(box);
        var width = specified is { } given ? Math.Max(given, min) : Math.Max(min, Math.Min(available, max));
        if (style.MaxWidth.Kind == CssLengthKind.Points)
        {
            width = Math.Max(min, Math.Min(width, style.MaxWidth.Value));
        }

        if (style.MinWidth.Kind == CssLengthKind.Points)
        {
            width = Math.Max(width, style.MinWidth.Value);
        }

        return (width, Distribute(Math.Max(0, width - edges), columns));
    }

    /// <summary>The automatic layout's columns: percentages and fixed widths first, the others between their min and max widths.</summary>
    private static double[] Distribute(double width, Columns columns)
    {
        var n = columns.Min.Length;
        var target = new double[n];
        var kind = new int[n]; // 0 auto, 1 fixed, 2 percent
        for (var c = 0; c < n; c++)
        {
            if (!double.IsNaN(columns.Percent[c]))
            {
                target[c] = Math.Max(columns.Min[c], columns.Percent[c] * width / 100);
                kind[c] = 2;
            }
            else if (!double.IsNaN(columns.Fixed[c]))
            {
                target[c] = Math.Max(columns.Min[c], columns.Fixed[c]);
                kind[c] = 1;
            }
            else
            {
                target[c] = columns.Max[c];
            }
        }

        var sum = target.Sum();
        if (sum < width - 1e-9)
        {
            // The room left goes to the auto columns by their max widths; without any, to the others by their widths.
            var extra = width - sum;
            var group = Enumerable.Range(0, n).Where(c => kind[c] == 0).ToList();
            if (group.Count == 0)
            {
                group = Enumerable.Range(0, n).Where(c => kind[c] == 1).ToList();
            }

            if (group.Count == 0)
            {
                group = Enumerable.Range(0, n).ToList();
            }

            var weight = group.Sum(c => target[c]);
            foreach (var c in group)
            {
                target[c] += extra * (weight > 0 ? target[c] / weight : 1.0 / group.Count);
            }
        }
        else if (sum > width + 1e-9)
        {
            // Too wide: the auto columns give way down to their min widths first, then the fixed ones, then the percentages.
            var need = sum - width;
            foreach (var k in new[] { 0, 1, 2 })
            {
                var room = 0.0;
                for (var c = 0; c < n; c++)
                {
                    room += kind[c] == k ? target[c] - columns.Min[c] : 0;
                }

                if (room <= 0)
                {
                    continue;
                }

                var take = Math.Min(need, room);
                for (var c = 0; c < n; c++)
                {
                    if (kind[c] == k)
                    {
                        target[c] -= (target[c] - columns.Min[c]) * take / room;
                    }
                }

                need -= take;
                if (need <= 1e-9)
                {
                    break;
                }
            }
        }

        return target;
    }

    /// <summary>The fixed layout (CSS 2.1 §17.5.2.1): the column elements and the first row decide, the rest share the room.</summary>
    private static (double Width, double[] Columns) FixedLayout(CssBlock box, CssTableGrid grid, double edges, double width)
    {
        var n = grid.Columns;
        var room = Math.Max(0, width - edges);
        var columns = new double[n];
        Array.Fill(columns, double.NaN);
        for (var c = 0; c < n; c++)
        {
            var length = grid.ColumnStyles[c].Column?.Width ?? grid.ColumnStyles[c].Group?.Width ?? CssLength.Auto;
            if (!length.IsAuto && !length.IsNone)
            {
                columns[c] = Math.Max(0, length.Resolve(room));
            }
        }

        if (grid.Rows.Count > 0)
        {
            var spacing = box.Style.BorderCollapse ? 0 : box.Style.BorderSpacingX;
            foreach (var cell in grid.Starting[0])
            {
                if (cell.Style.Width.IsAuto || cell.Style.Width.IsNone)
                {
                    continue;
                }

                var (left, right) = Insets(cell, box.Style.BorderCollapse, room);
                var cellWidth = Math.Max(0, cell.Style.Width.Resolve(room) + (cell.Style.BorderBox ? 0 : left + right) - spacing * (cell.ColumnSpan - 1));
                for (var c = cell.Column; c < cell.Column + cell.ColumnSpan; c++)
                {
                    if (double.IsNaN(columns[c]))
                    {
                        columns[c] = cellWidth / cell.ColumnSpan;
                    }
                }
            }
        }

        var given = columns.Where(value => !double.IsNaN(value)).Sum();
        var open = columns.Count(double.IsNaN);
        var share = open > 0 ? Math.Max(0, room - given) / open : 0;
        for (var c = 0; c < n; c++)
        {
            columns[c] = double.IsNaN(columns[c]) ? share : columns[c];
        }

        var used = columns.Sum();
        if (open == 0 && used < room && used > 0)
        {
            // Every column has a width and they fall short: they grow in proportion.
            for (var c = 0; c < n; c++)
            {
                columns[c] *= room / used;
            }

            used = room;
        }

        return (Math.Max(width, used + edges), columns);
    }
}
