namespace Reglet;

/// <summary>
/// The table layout of step 10b (CSS 2.1 §17): the table box with its captions, the rows one after another in the flow,
/// each cell a block formatting context of its own. A row that fits on a page moves to the next one whole, and the
/// header rows repeat on every page the table continues on.
/// </summary>
internal sealed partial class CssLayout
{
    /// <summary>
    /// A cell as a row pass placed it: the top and width of its box, its height (at least its CSS height), the height of
    /// its content with padding and borders, its background slot, where its drawings stand, and the list markers as they
    /// stood before it.
    /// </summary>
    private readonly record struct PlacedCell(double Top, double Left, double Width, double Height, double Natural, List<CssOperation> Slot, Range Drawn,
        List<(CssMarker Marker, double X)> Markers, CssMarker? Inside);

    /// <summary>Where a cell's drawings stand in the lists: one run each, since a cell is laid out in one go.</summary>
    private readonly record struct Range(int Backgrounds, int BackgroundsEnd, int Content, int ContentEnd, int Bookmarks, int BookmarksEnd);

    // Cells holding tables are aligned in the outer two table levels only, so nested tables are laid out a bounded number of times.
    private const int AlignedTableDepth = 2;

    /// <summary>A cell box whose collapsed borders are drawn once the table is laid out.</summary>
    private readonly record struct CellEdges(CssGridCell Cell, double Left, double Width, double Top, double Bottom);

    /// <summary>The geometry a table's rows are laid out with.</summary>
    private sealed record TableFrame(CssTableGrid Grid, double[] X, bool Collapse, double SpacingX, double SpacingY)
    {
        /// <summary>The cells spanning rows that have started and not ended yet.</summary>
        public List<CssGridCell> Pending { get; } = [];
    }

    /// <param name="box">The table's box.</param>
    /// <param name="containingLeft">The left edge of the room it stands in.</param>
    /// <param name="containingWidth">The width of that room.</param>
    /// <param name="room">The containing block before floats narrowed it, to measure the room again on a new page.</param>
    /// <param name="restarted">Laid out again at the top of a page: the margin above was dropped at the break.</param>
    private void Table(CssBlock box, double containingLeft, double containingWidth, (double Left, double Width)? room = null, bool restarted = false)
    {
        var style = box.Style;
        var grid = _sizing.Grid(box, out var outer);
        var edges = CssTableSizing.Edges(box, grid, outer, containingWidth);
        var left = style.Margin[3];
        var right = style.Margin[1];
        var available = containingWidth - (left.IsAuto ? 0 : left.Resolve(containingWidth)) - (right.IsAuto ? 0 : right.Resolve(containingWidth));
        var (width, columns) = _sizing.Layout(box, grid, edges, containingWidth, available);
        var free = containingWidth - width;
        var marginLeft = (left.IsAuto, right.IsAuto) switch
        {
            (true, true) => Math.Max(0, free / 2),
            (true, false) => Math.Max(0, free - right.Resolve(containingWidth)),
            _ => left.Resolve(containingWidth),
        };
        var tableLeft = containingLeft + marginLeft;

        // A table's margins collapse with its siblings', never with its content.
        if (!restarted)
        {
            Margin(style.Margin[0].Resolve(containingWidth));
            Resolve();
        }

        var outerTop = _y;
        var state = Save();

        // A table whose first row moves to the next page, or that avoids breaks inside and fits on a page, starts there
        // again whole: its captions, top border and background go along.
        var placed = TableBody(box, outer, tableLeft, width, columns, containingWidth, outerTop, mayRestart: !AtPageStart(outerTop));
        if (!placed || (style.AvoidBreakInside && Page(outerTop) != EndPage(_y) && _y - outerTop <= _pageHeight && !AtPageStart(outerTop)))
        {
            Restore(state);
            outerTop = _y = NextPageStart(outerTop);
            if (room is { } before)
            {
                // Beside floats the table was narrower: on the new page it takes the room there.
                var (roomLeft, roomWidth) = Beside(Needed(box, before.Width), before.Left, before.Width);
                if (Math.Abs(roomLeft - containingLeft) > Epsilon || Math.Abs(roomWidth - containingWidth) > Epsilon)
                {
                    Table(box, roomLeft, roomWidth, before, restarted: true);
                    return;
                }
            }

            TableBody(box, outer, tableLeft, width, columns, containingWidth, outerTop, mayRestart: false);
        }

        Use(EndPage(_y));
        _paddingBox = (tableLeft, outerTop, width, _y);
        if (box.Id is { Length: > 0 } id)
        {
            Use(Page(outerTop));
            _bookmarks.Add((Page(outerTop), id, PaperY(outerTop, Page(outerTop))));
        }

        Margin(style.Margin[2].Resolve(containingWidth));
        if (style.BreakAfter == CssBreak.Page && _cellDepth == 0)
        {
            _breakPending = true;
        }
    }

    /// <summary>The captions, the table box and its rows from <paramref name="outerTop"/>. False when the table should start on the next page.</summary>
    private bool TableBody(CssBlock box, (double Top, double Right, double Bottom, double Left) outer, double tableLeft, double width, double[] columns,
        double containingWidth, double outerTop, bool mayRestart)
    {
        var style = box.Style;
        var grid = _sizing.Grid(box, out _);
        var collapse = style.BorderCollapse;
        _y = outerTop;
        foreach (var caption in box.Table!.Captions.Where(caption => !caption.Style.CaptionBottom))
        {
            Block(caption, tableLeft, width);
        }

        Resolve();
        var tableTop = _y;
        var tableSlot = Slot();

        double borderTop, borderBottom, borderLeft, paddingTop, paddingBottom, paddingLeft, spacingX, spacingY;
        if (collapse)
        {
            (borderTop, borderBottom, borderLeft) = (outer.Top / 2, outer.Bottom / 2, outer.Left / 2);
            (paddingTop, paddingBottom, paddingLeft, spacingX, spacingY) = (0, 0, 0, 0, 0);
        }
        else
        {
            (borderTop, borderBottom, borderLeft) = (style.Border[0].Used, style.Border[2].Used, style.Border[3].Used);
            paddingTop = style.Padding[0].Resolve(containingWidth);
            paddingBottom = style.Padding[2].Resolve(containingWidth);
            paddingLeft = style.Padding[3].Resolve(containingWidth);
            (spacingX, spacingY) = (style.BorderSpacingX, style.BorderSpacingY);
        }

        // The left edge of each column's cell boxes; a cell spans to the left edge of the column after it, less the spacing.
        var x = new double[grid.Columns + 1];
        x[0] = tableLeft + borderLeft + paddingLeft + spacingX;
        for (var c = 0; c < grid.Columns; c++)
        {
            x[c + 1] = x[c] + columns[c] + spacingX;
        }

        _y = tableTop + borderTop + paddingTop + (grid.Rows.Count > 0 ? spacingY : 0);
        var cellEdges = new List<CellEdges>();
        if (!Rows(new TableFrame(grid, x, collapse, spacingX, spacingY), cellEdges, mayRestart, outerTop))
        {
            return false;
        }

        _y += paddingBottom + borderBottom;

        // shortcut: a table taller by its height than its rows leaves the room at its bottom (a browser gives it to the rows).
        if (style.Height.Kind == CssLengthKind.Points)
        {
            _y = Math.Max(_y, tableTop + style.Height.Value);
        }

        var tableBottom = _y;
        if (collapse)
        {
            Fill(tableSlot, style.Hidden ? null : style.Background, tableLeft, tableTop, width, tableBottom);
            DrawCollapsedBorders(Slot(), cellEdges);
        }
        else
        {
            Paint(tableSlot, style, tableLeft, tableTop, width, tableBottom);
        }

        foreach (var caption in box.Table.Captions.Where(caption => caption.Style.CaptionBottom))
        {
            Block(caption, tableLeft, width);
        }

        Resolve();
        return true;
    }

    /// <summary>
    /// The rows in display order, block by block (rows joined by cells spanning rows make one block): a block that fits
    /// on a page moves to the next one whole, with the header repeated before it. Returns false when the first block
    /// should move and the table may start on the next page instead.
    /// </summary>
    private bool Rows(TableFrame frame, List<CellEdges> cellEdges, bool mayRestart, double outerTop)
    {
        var grid = frame.Grid;
        var placed = new PlacedCell[grid.Cells.Count];
        var bodyStarted = false;
        var breakAfter = false;
        var lastPage = -1;

        // The header repeats when it takes at most a quarter of the page (as Firefox; a taller one would crowd out the rows).
        var headerHeight = double.PositiveInfinity;

        // Where a header repeated at the top of a page ends: a row there gains nothing by moving.
        var headerEnd = double.NaN;
        var r = 0;
        while (r < grid.Rows.Count)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var end = grid.BlockEnd[r];
            var header = r < grid.HeaderRows;
            if (!header && _cellDepth == 0 && (breakAfter || grid.Rows[r].Row.Style.BreakBefore == CssBreak.Page) && !AtPageStart(_y) && lastPage >= 0)
            {
                _y = NextPageStart(_y);
            }

            breakAfter = false;

            // A body row that starts a page the table continues on: the header comes first.
            if (!header && Repeats() && lastPage >= 0 && Page(_y) > lastPage)
            {
                RepeatHeader();
            }

            var start = Save();
            var edges = cellEdges.Count;
            var top = _y;
            var bottom = Block(r, end, top);
            if (Page(top) != EndPage(bottom) && bottom - top <= _pageHeight && !AtPageStart(top) && top != headerEnd)
            {
                if (mayRestart && !bodyStarted && bottom - outerTop <= _pageHeight)
                {
                    return false;
                }

                Restore(start);
                cellEdges.RemoveRange(edges, cellEdges.Count - edges);
                frame.Pending.Clear();
                _y = NextPageStart(top);
                if (!header && Repeats())
                {
                    RepeatHeader();
                }

                top = _y;
                bottom = Block(r, end, top);
            }

            if (header && end == grid.HeaderRows - 1 && double.IsPositiveInfinity(headerHeight))
            {
                headerHeight = bottom - outerTop;
            }

            bodyStarted |= !header;
            lastPage = EndPage(bottom);
            breakAfter = grid.Rows[end].Row.Style.BreakAfter == CssBreak.Page;
            _y = bottom + frame.SpacingY;
            r = end + 1;
        }

        return true;

        bool Repeats() => grid.HeaderRows > 0 && headerHeight <= _pageHeight / 4;

        void RepeatHeader()
        {
            var top = _y;

            // The absolute boxes of the header stand where it was first laid out.
            _repeating++;
            for (var h = 0; h < grid.HeaderRows; h++)
            {
                _y = Row(frame, h, _y, placed, cellEdges) + frame.SpacingY;
            }

            _repeating--;

            if (AtPageStart(top))
            {
                headerEnd = _y;
            }
        }

        double Block(int first, int last, double top)
        {
            var bottom = top;
            for (var row = first; row <= last; row++)
            {
                bottom = Row(frame, row, top, placed, cellEdges);
                top = bottom + frame.SpacingY;
            }

            return bottom;
        }
    }

    /// <summary>Lays out a row from <paramref name="top"/>, aligns its cells vertically and paints the cells that end in it. Returns its bottom.</summary>
    private double Row(TableFrame frame, int r, double top, PlacedCell[] placed, List<CellEdges> cellEdges)
    {
        var grid = frame.Grid;
        foreach (var cell in grid.Starting[r])
        {
            if (cell.RowSpan > 1)
            {
                frame.Pending.Add(cell);
            }
        }

        var bottom = RowPass(frame, r, top, placed);

        // Cells shorter than their rows stand in the middle or at the bottom: laid out again lower, when the cell's box stays
        // on one page. A cell spanning rows is aligned in its last row. Only those cells are laid out again; their drawings
        // are taken out first, the last one first, and the cells spanning on past this row keep track of where theirs stand.
        var shifts = new List<(CssGridCell Cell, double Top, double Shift)>();
        foreach (var cell in grid.Starting[r].Where(cell => cell.RowSpan == 1).Concat(grid.Ending[r].Where(cell => cell.RowSpan > 1)))
        {
            var factor = cell.Style.VerticalAlign switch
            {
                "middle" => 0.5,
                "bottom" => 1.0,
                _ => 0.0,
            };
            var cellTop = placed[cell.Index].Top;
            var room = bottom - cellTop - placed[cell.Index].Natural;
            if (factor > 0 && room > Epsilon && Page(cellTop) == EndPage(bottom) && (_cellDepth < AlignedTableDepth || !_sizing.ContainsTable(cell.Cell.Block)))
            {
                shifts.Add((cell, cellTop, room * factor));
            }
        }

        foreach (var (cell, _, _) in shifts.OrderByDescending(item => placed[item.Cell.Index].Drawn.Backgrounds))
        {
            var drawn = placed[cell.Index].Drawn;
            _bookmarks.RemoveRange(drawn.Bookmarks, drawn.BookmarksEnd - drawn.Bookmarks);
            _content.RemoveRange(drawn.Content, drawn.ContentEnd - drawn.Content);
            _backgrounds.RemoveRange(drawn.Backgrounds, drawn.BackgroundsEnd - drawn.Backgrounds);
            foreach (var pending in frame.Pending)
            {
                var later = placed[pending.Index].Drawn;
                if (pending.LastRow > r && later.Backgrounds > drawn.Backgrounds)
                {
                    var (backgrounds, content, bookmarks) = (drawn.BackgroundsEnd - drawn.Backgrounds, drawn.ContentEnd - drawn.Content, drawn.BookmarksEnd - drawn.Bookmarks);
                    placed[pending.Index] = placed[pending.Index] with
                    {
                        Drawn = new Range(later.Backgrounds - backgrounds, later.BackgroundsEnd - backgrounds, later.Content - content, later.ContentEnd - content,
                            later.Bookmarks - bookmarks, later.BookmarksEnd - bookmarks),
                    };
                }
            }
        }

        // Each cell again from the list markers as they stood before it (a marker its first line drew goes along).
        if (shifts.Count > 0)
        {
            var (markers, inside) = (_markers.ToList(), _insideMarker);
            foreach (var (cell, cellTop, shift) in shifts)
            {
                _markers.Clear();
                _markers.AddRange(placed[cell.Index].Markers);
                _insideMarker = placed[cell.Index].Inside;
                placed[cell.Index] = PlaceCell(frame, cell, cellTop, shift);
            }

            _markers.Clear();
            _markers.AddRange(markers);
            _insideMarker = inside;
        }

        frame.Pending.RemoveAll(cell => cell.LastRow <= r);

        foreach (var cell in grid.Ending[r])
        {
            PaintCell(grid, cell, placed[cell.Index], bottom, frame.Collapse, cellEdges);
        }

        return bottom;
    }

    private double RowPass(TableFrame frame, int r, double top, PlacedCell[] placed)
    {
        var grid = frame.Grid;
        var rowStyle = grid.Rows[r].Row.Style;
        var bottom = top + (rowStyle.Height.Kind == CssLengthKind.Points ? rowStyle.Height.Value : 0);
        foreach (var cell in grid.Starting[r])
        {
            placed[cell.Index] = PlaceCell(frame, cell, top, 0);
            if (cell.RowSpan == 1)
            {
                bottom = Math.Max(bottom, top + placed[cell.Index].Height);
            }
        }

        foreach (var cell in grid.Ending[r])
        {
            if (cell.RowSpan > 1)
            {
                bottom = Math.Max(bottom, placed[cell.Index].Top + placed[cell.Index].Height);
            }
        }

        return bottom;
    }

    /// <summary>Lays out a cell whose box starts at <paramref name="top"/>, its content lowered by <paramref name="shift"/>.</summary>
    private PlacedCell PlaceCell(TableFrame frame, CssGridCell cell, double top, double shift)
    {
        var (x, collapse) = (frame.X, frame.Collapse);
        var left = x[cell.Column];
        var width = Math.Max(0, x[cell.Column + cell.ColumnSpan] - left - frame.SpacingX);
        var (insetLeft, insetRight) = CssTableSizing.Insets(cell, collapse, width);
        var insetTop = cell.Style.Padding[0].Resolve(width) + (collapse ? cell.Edges[0].Used / 2 : cell.Edges[0].Used);
        var insetBottom = cell.Style.Padding[2].Resolve(width) + (collapse ? cell.Edges[2].Used / 2 : cell.Edges[2].Used);
        var (backgrounds, content, bookmarks) = (_backgrounds.Count, _content.Count, _bookmarks.Count);
        var (markers, inside) = (_markers.ToList(), _insideMarker);
        var slot = Slot();
        var height = LayoutCell(cell.Cell.Block, left + insetLeft, Math.Max(0, width - insetLeft - insetRight), top + insetTop + shift);
        var natural = insetTop + height + insetBottom;
        var boxHeight = natural;
        if (cell.Style.Height.Kind == CssLengthKind.Points)
        {
            boxHeight = Math.Max(boxHeight, cell.Style.Height.Value + (cell.Style.BorderBox ? 0 : insetTop + insetBottom));
        }

        var drawn = new Range(backgrounds, _backgrounds.Count, content, _content.Count, bookmarks, _bookmarks.Count);
        return new PlacedCell(top, left, width, Math.Max(boxHeight, shift + natural), natural, slot, drawn, markers, inside);
    }

    /// <summary>The content of a cell, a block formatting context: margins inside it stay inside. Returns its height.</summary>
    private double LayoutCell(CssBlock block, double left, double width, double top)
    {
        var height = Contained(block, left, width, top);
        _y = top + height;
        if (block.Id is { Length: > 0 } id)
        {
            Use(Page(top));
            _bookmarks.Add((Page(top), id, PaperY(top, Page(top))));
        }

        return height;
    }

    /// <summary>The layers under a cell's content (CSS 2.1 §17.5.1): column group, column, row group, row, then the cell itself.</summary>
    private void PaintCell(CssTableGrid grid, CssGridCell cell, PlacedCell placed, double bottom, bool collapse, List<CellEdges> cellEdges)
    {
        var (row, group) = grid.Rows[cell.Row];
        var (column, columnGroup) = cell.Column < grid.ColumnStyles.Length ? grid.ColumnStyles[cell.Column] : (null, null);
        foreach (var layer in new[] { columnGroup, column, group.Style, row.Style })
        {
            if (layer is not null && !layer.Hidden)
            {
                Fill(placed.Slot, layer.Background, placed.Left, placed.Top, placed.Width, bottom);
            }
        }

        if (collapse)
        {
            Fill(placed.Slot, cell.Style.Hidden ? null : cell.Style.Background, placed.Left, placed.Top, placed.Width, bottom);
            if (!cell.Style.Hidden)
            {
                cellEdges.Add(new CellEdges(cell, placed.Left, placed.Width, placed.Top, bottom));
            }
        }
        else if (!(cell.Style.EmptyCellsHidden && cell.IsEmpty))
        {
            Paint(placed.Slot, cell.Style, placed.Left, placed.Top, placed.Width, bottom);
        }
    }

    /// <summary>A background colour over a rectangle of the flow, slice by slice over its pages.</summary>
    private void Fill(List<CssOperation> slot, Color? color, double left, double top, double width, double bottom)
    {
        if (color is not { } fill || width <= 0 || bottom - top <= Epsilon)
        {
            return;
        }

        var first = Page(top);
        var last = Math.Max(first, EndPage(bottom));
        for (var page = first; page <= last; page++)
        {
            Use(page);
            var pdfTop = PdfY(Math.Max(top, page * _pageHeight), page);
            var pdfBottom = PdfY(Math.Min(bottom, (page + 1) * _pageHeight), page);
            slot.Add(new CssOperation(page, (renderer, _) =>
            {
                renderer.BeginArtifact();
                renderer.FillRectangle(left, pdfBottom, width, pdfTop - pdfBottom, fill);
                renderer.EndArtifact();
            }));
        }
    }

    /// <summary>
    /// The collapsed borders: each cell's edges centred on the grid lines, the horizontal ones reaching over the half of
    /// the vertical ones they meet. Neighbours draw a shared edge alike, so drawing it twice changes nothing.
    /// </summary>
    private void DrawCollapsedBorders(List<CssOperation> slot, List<CellEdges> cells)
    {
        foreach (var (cell, left, width, top, bottom) in cells)
        {
            var edges = cell.Edges;
            var x0 = left - edges[3].Used / 2;
            var x1 = left + width + edges[1].Used / 2;
            Horizontal(edges[0], top, Page(top));
            Horizontal(edges[2], bottom, EndPage(bottom));
            Vertical(edges[3], left);
            Vertical(edges[1], left + width);

            void Horizontal(CssBorder border, double y, int page)
            {
                if (!border.Visible)
                {
                    return;
                }

                Use(page);
                var w = border.Used;
                var pdfY = PdfY(y, page);
                slot.Add(new CssOperation(page, (renderer, _) =>
                {
                    renderer.BeginArtifact();
                    Side(renderer, border, true, x0, pdfY - w / 2, x1 - x0, w, horizontal: true);
                    renderer.EndArtifact();
                }));
            }

            void Vertical(CssBorder border, double x)
            {
                if (!border.Visible || bottom - top <= Epsilon)
                {
                    return;
                }

                var w = border.Used;
                var first = Page(top);
                var last = Math.Max(first, EndPage(bottom));
                for (var page = first; page <= last; page++)
                {
                    Use(page);
                    var pdfTop = PdfY(Math.Max(top, page * _pageHeight), page);
                    var pdfBottom = PdfY(Math.Min(bottom, (page + 1) * _pageHeight), page);
                    slot.Add(new CssOperation(page, (renderer, _) =>
                    {
                        renderer.BeginArtifact();
                        Side(renderer, border, true, x - w / 2, pdfBottom, w, pdfTop - pdfBottom, horizontal: false);
                        renderer.EndArtifact();
                    }));
                }
            }
        }
    }
}
