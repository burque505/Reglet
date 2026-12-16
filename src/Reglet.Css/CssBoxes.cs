using System.Globalization;

namespace Reglet;

/// <summary>A block box: either block children or inline content (an anonymous block holds the inline runs between blocks).</summary>
internal sealed class CssBlock(CssStyle style)
{
    public CssStyle Style { get; } = style;

    public List<CssBlock> Children { get; } = [];

    /// <summary>The inline content when the box holds no block children.</summary>
    public List<CssInline>? Inlines { get; set; }

    /// <summary>The <c>id</c> of the element, a named destination for links to it.</summary>
    public string? Id { get; init; }

    public CssMarker? Marker { get; set; }

    /// <summary>A replaced element shown as a block (<c>img</c> with <c>display: block</c>).</summary>
    public CssImage? Image { get; init; }

    /// <summary>The element of the box, or null for an anonymous box.</summary>
    public string? Element { get; init; }

    /// <summary>The table when the box is a table wrapper (<c>display: table</c>).</summary>
    public CssTable? Table { get; init; }

    /// <summary>Its structure element in the tagged PDF; null for a box that has none of its own (<c>html</c>, <c>body</c>).</summary>
    public PdfTag? Tag { get; set; }

    /// <summary>Its <c>string-set</c> assignments, recorded where the box starts; null without any.</summary>
    public List<CssStringSet>? Strings { get; set; }

    /// <summary>
    /// In a flex container, a box that is no flex item: an anonymous box holding only out-of-flow boxes, anchors and
    /// collapsible white space (css-flexbox-1 §4: absolutely positioned children are not items).
    /// </summary>
    public bool OutsideFlex => Element is null && Inlines is { } inlines
        && inlines.All(inline => inline is CssOutOfFlowInline or CssAnchor || (inline is CssText text && DocumentWhiteSpace(text.Text)));

    /// <summary>White space as CSS means it (space, tab, line feed, carriage return, form feed): a no-break space is text.</summary>
    public static bool DocumentWhiteSpace(string text) => text.All(c => c is ' ' or '\t' or '\n' or '\r' or '\f');

    /// <summary>The second part of a box split over a change of page width (step 11c): without a top edge, it still keeps its children's margins inside.</summary>
    public bool Continued { get; init; }
}

/// <summary>A table: its captions, columns and row groups, in the order of the source (CSS 2.1 §17.2).</summary>
internal sealed class CssTable
{
    public List<CssBlock> Captions { get; } = [];

    public List<CssColumn> Columns { get; } = [];

    public List<CssRowGroup> Groups { get; } = [];
}

/// <summary>A column element (or its column group when it has none) standing for <see cref="Span"/> columns.</summary>
internal sealed record CssColumn(CssStyle Style, CssStyle? Group, int Span);

internal sealed class CssRowGroup(CssStyle style, CssDisplay kind)
{
    public CssStyle Style { get; } = style;

    /// <summary>Header, footer or body group.</summary>
    public CssDisplay Kind { get; } = kind;

    public List<CssRow> Rows { get; } = [];
}

internal sealed class CssRow(CssStyle style)
{
    public CssStyle Style { get; } = style;

    public List<CssCell> Cells { get; } = [];
}

/// <summary>A cell: its content as a block box, and how many columns and rows it spans (0 rows: to the end of its group).</summary>
internal sealed record CssCell(CssBlock Block, int ColumnSpan, int RowSpan);

/// <summary>The marker of a list item.</summary>
internal sealed record CssMarker(string Type, int Ordinal, bool Inside, CssStyle Style)
{
    /// <summary>Its label element (<c>Lbl</c>) in the tagged PDF.</summary>
    public PdfTag? Tag { get; set; }
}

/// <summary>An inline element's part in the boxes of its text: its link and its background.</summary>
internal sealed class CssSpan(CssStyle style, string? link, CssSpan? parent)
{
    public CssStyle Style { get; } = style;

    public string? Link { get; } = link ?? parent?.Link;

    public CssSpan? Parent { get; } = parent;

    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

    /// <summary>The link element in the tagged PDF of the outermost span of a link.</summary>
    public PdfTag? LinkTag { get; set; }
}

internal abstract record CssInline(CssStyle Style, CssSpan? Span)
{
    /// <summary>The structure element its content is tagged with (its block's, a link's or a figure's); null for an artifact.</summary>
    public PdfTag? Tag { get; set; }

    /// <summary>Its place in the document, which orders it among the kids of its element.</summary>
    public long Key { get; set; }
}

internal sealed record CssText(string Text, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

internal sealed record CssLineBreak(CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

/// <summary>A named destination inside the text (an inline element with an <c>id</c>), or a <c>string-set</c> assignment when <see cref="Set"/> is set.</summary>
internal sealed record CssAnchor(string Name, CssStyle Style, CssSpan? Span) : CssInline(Style, Span)
{
    public CssStringSet? Set { get; init; }
}

/// <summary>A <c>string-set</c> assignment (CSS GCPM §1.1): the string's name, its value and its place in document order.</summary>
internal sealed record CssStringSet(string Name, string Value, int Order);

internal sealed record CssImageInline(CssImage Image, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

/// <summary>A float, standing in the inline content where it appears (CSS 2.1 §9.5.1 places it from that line).</summary>
internal sealed record CssFloatInline(CssBlock Box, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

/// <summary>A box with <c>position: absolute</c> or <c>fixed</c>, standing in the content where it appears (its static position).</summary>
internal sealed record CssOutOfFlowInline(CssBlock Box, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

/// <summary>An inline-block: a block box laid out on its own and placed on the line like a picture.</summary>
internal sealed record CssInlineBlock(CssBlock Box, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

/// <summary>A picture with its size in points before CSS sizes it.</summary>
internal sealed record CssImage(byte[] Data, ImageMediaType Type, double Width, double Height)
{
    /// <summary>The <c>alt</c> of the element: the alternate text of its figure; empty for a decoration.</summary>
    public string? Alt { get; init; }
}

/// <summary>Builds the box tree of step 10a from the parsed and styled HTML.</summary>
internal sealed class CssBoxBuilder(Action<string> warn, CancellationToken cancellationToken)
{
    private readonly ReaderGuard.MediaBudget _media = new();
    private int _boxes;

    // Floats are placed against the others of their context: more than this many stand in the flow (reported).
    private const int MaxFloats = 1000;
    private int _floatCount;
    private int _cells;
    private double _rootFontSize = 12;

    /// <summary>The style of the <c>html</c> element, for the page background.</summary>
    public CssStyle? RootStyle { get; private set; }

    /// <summary>The style of the <c>body</c> element, for the page background.</summary>
    public CssStyle? BodyStyle { get; private set; }

    public CssBlock Build(HtmlNode root)
    {
        var top = CssCascade.Root();
        var block = new CssBlock(top);
        var inlines = new List<CssInline>();
        foreach (var child in root.Children)
        {
            Walk(child, top, null, block, inlines, 0);
        }

        Flush(block, inlines, last: true);
        // The root box stands for the document itself.
        var tagger = new CssTagger();
        foreach (var child in block.Children)
        {
            tagger.Tag(child, null);
        }

        return block;
    }

    private void Count()
    {
        if (++_boxes > ResourceLimits.Default.MaxBlocks)
        {
            throw new DocumentValidationException("The HTML document has too many boxes.", "html");
        }

        if ((_boxes & 1023) == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private int _assignments;

    /// <summary>The <c>string-set</c> assignments of an element in document order, null without any.</summary>
    private List<CssStringSet>? Strings(HtmlNode element, CssStyle style)
        => style.StringSet is { } value ? CssMarginBoxes.StringSets(value, element, warn).Select(set => new CssStringSet(set.Name, set.Value, _assignments++)).ToList() : null;

    private CssBlock BuildBlock(HtmlNode element, CssStyle style, int depth, CssMarker? marker)
    {
        Count();
        var block = new CssBlock(style) { Id = element.Attribute("id"), Element = element.Name, Marker = marker, Strings = Strings(element, style) };
        var inlines = new List<CssInline>();

        // A link laid out as a block (a flex item, display: block) keeps its link on its text.
        var span = element.Name == "a" && Link(element.Attribute("href")) is { } link ? new CssSpan(style.Inherit(), link, null) : null;
        var ordinal = element.Name == "ol" && int.TryParse(element.Attribute("start"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var start) ? start - 1 : 0;
        foreach (var child in element.Children)
        {
            if (!child.IsText && child.Name == "li" && int.TryParse(child.Attribute("value"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            {
                ordinal = value - 1;
            }

            ordinal = Walk(child, style, span, block, inlines, depth + 1, ordinal, blockify: style.FlexContainer);
        }

        // Text directly in a flex container is an anonymous item of its own (css-flexbox-1 §4).
        Flush(block, inlines, last: !style.FlexContainer);
        return block;
    }

    /// <summary>Adds a node to the block: text and inline elements to the current inline run, blocks as children. Returns the list counter.</summary>
    private int Walk(HtmlNode node, CssStyle parentStyle, CssSpan? span, CssBlock block, List<CssInline> inlines, int depth, int ordinal = 0, bool blockify = false)
    {
        if (node.IsText)
        {
            if (node.Text.Length > 0)
            {
                inlines.Add(new CssText(node.Text, parentStyle, span));
            }

            return ordinal;
        }

        var style = CssCascade.Compute(node, parentStyle, _rootFontSize, warn);
        if (node.Name == "html")
        {
            _rootFontSize = style.FontSize;
            RootStyle = style;
        }
        else if (node.Name == "body")
        {
            BodyStyle = style;
        }

        if (style.Display == CssDisplay.None)
        {
            return ordinal;
        }

        if (blockify && !style.OutOfFlow && node.Name != "br")
        {
            // A flex item is a block whatever its display, and does not float (css-flexbox-1 §4). A line break is no item:
            // it belongs to the text around it, as in browsers.
            style.Display = style.Display is CssDisplay.Inline or CssDisplay.InlineBlock ? CssDisplay.Block : style.Display;
            style.InlineTable = false;
            style.Float = "none";
        }

        Report(style);
        if (node.Name is "input" or "select" or "textarea" or "button" or "svg" or "math" or "iframe" or "object" or "embed"
            or "video" or "audio" or "canvas")
        {
            warn($"HTML to PDF: <{node.Name}> is not drawn in this step.");
            return ordinal;
        }

        if (style.OutOfFlow && node.Name is not ("html" or "body"))
        {
            if (OwnBox(node, style, depth) is { } positioned)
            {
                inlines.Add(new CssOutOfFlowInline(positioned, style, span));
            }

            return ordinal;
        }

        if (style.Floats && node.Name is not ("html" or "body") && ++_floatCount > MaxFloats)
        {
            warn("HTML to PDF: more than 1,000 floats; the others are laid out in the flow.");
            style.Float = "none";
        }

        if (style.Floats && node.Name is not ("html" or "body"))
        {
            if (OwnBox(node, style, depth) is { } box)
            {
                inlines.Add(new CssFloatInline(box, style, span));
            }
            else if (node.Name == "img" && node.Attribute("alt") is { Length: > 0 } floatAlt)
            {
                inlines.Add(new CssText(floatAlt, style, span));
            }

            return ordinal;
        }

        if (style.Display == CssDisplay.InlineBlock && node.Name != "img")
        {
            inlines.Add(new CssInlineBlock(BuildBlock(node, style, depth, null), style, span));
            return ordinal;
        }

        if (style.Display == CssDisplay.Table && style.InlineTable)
        {
            inlines.Add(new CssInlineBlock(TableBox(node, style, depth), style.Inherit(), span));
            return ordinal;
        }

        if (node.Name == "img")
        {
            var image = Image(node);
            if (image is null)
            {
                if (node.Attribute("alt") is { Length: > 0 } alt)
                {
                    inlines.Add(new CssText(alt, style, span));
                }
            }
            else if (style.Display is CssDisplay.Inline or CssDisplay.InlineBlock)
            {
                inlines.Add(new CssImageInline(image, style, span));
            }
            else
            {
                Flush(block, inlines, last: false);
                Count();
                block.Children.Add(new CssBlock(style) { Image = image, Id = node.Attribute("id"), Element = "img", Strings = Strings(node, style) });
            }

            return ordinal;
        }

        if (style.Display == CssDisplay.Table)
        {
            Flush(block, inlines, last: false);
            if (blockify)
            {
                // A table as a flex item: laid out as a box holding it, which takes the item's flex properties.
                var item = TableBox(node, style, depth);
                (item.Style.FlexGrow, item.Style.FlexShrink, item.Style.FlexBasis, item.Style.FlexBasisContent, item.Style.AlignSelf, item.Style.Order)
                    = (style.FlexGrow, style.FlexShrink, style.FlexBasis, style.FlexBasisContent, style.AlignSelf, style.Order);
                block.Children.Add(item);
            }
            else
            {
                block.Children.Add(BuildTable(node, style, depth));
            }

            return ordinal;
        }

        if (style.Display is CssDisplay.TableColumn or CssDisplay.TableColumnGroup)
        {
            return ordinal;
        }

        if (style.Display is CssDisplay.TableRowGroup or CssDisplay.TableHeaderGroup or CssDisplay.TableFooterGroup or CssDisplay.TableRow
            or CssDisplay.TableCell or CssDisplay.TableCaption)
        {
            // shortcut: a table part outside a table is laid out as a block (CSS wraps it in an anonymous table).
            warn("HTML to PDF: a table part outside a table is laid out as a block.");
            style.Display = CssDisplay.Block;
        }

        if (style.Display is CssDisplay.Block or CssDisplay.ListItem)
        {
            Flush(block, inlines, last: false);
            CssMarker? marker = null;
            if (style.Display == CssDisplay.ListItem)
            {
                ordinal++;
                marker = style.ListStyleType == "none" ? null : new CssMarker(style.ListStyleType, ordinal, style.ListStyleInside, style);
            }

            block.Children.Add(BuildBlock(node, style, depth, marker));
            return ordinal;
        }

        if (node.Name == "br")
        {
            inlines.Add(new CssLineBreak(style, span));
            return ordinal;
        }

        if (style.Relative)
        {
            // shortcut: only block-level boxes are offset.
            warn("HTML to PDF: a relatively positioned inline element is not offset in this step.");
        }

        Count();
        var link = node.Name == "a" ? Link(node.Attribute("href")) : null;
        var inner = new CssSpan(style, link, span);
        if (node.Attribute("id") is { Length: > 0 } id)
        {
            inlines.Add(new CssAnchor(id, style, inner));
        }
        else if (node.Name == "a" && node.Attribute("name") is { Length: > 0 } name)
        {
            inlines.Add(new CssAnchor(name, style, inner));
        }

        foreach (var set in Strings(node, style) ?? [])
        {
            inlines.Add(new CssAnchor(set.Name, style, inner) { Set = set });
        }

        foreach (var child in node.Children)
        {
            ordinal = Walk(child, style, inner, block, inlines, depth + 1, ordinal);
        }

        return ordinal;
    }

    /// <summary>The box of a float or positioned box: a block, a picture, or a block holding a table; null for a picture that cannot be read.</summary>
    private CssBlock? OwnBox(HtmlNode node, CssStyle style, int depth)
    {
        if (node.Name == "img")
        {
            Count();
            return Image(node) is { } image ? new CssBlock(style) { Image = image, Id = node.Attribute("id"), Element = "img", Strings = Strings(node, style) } : null;
        }

        if (style.Display == CssDisplay.Table)
        {
            var box = TableBox(node, style, depth);
            (box.Style.Float, box.Style.Position, box.Style.ZIndex) = (style.Float, style.Position, style.ZIndex);
            Array.Copy(style.Inset, box.Style.Inset, 4);
            return box;
        }

        // A float or positioned box is a block box whatever its display (CSS 2.1 §9.7); a list item keeps no marker (shortcut).
        style.Display = CssDisplay.Block;
        return BuildBlock(node, style, depth, null);
    }

    /// <summary>A block holding a table, for a float or inline table: the table keeps its own margins and width inside a box that shrinks to it.</summary>
    private CssBlock TableBox(HtmlNode node, CssStyle style, int depth)
    {
        var wrapper = style.Inherit();
        wrapper.Display = CssDisplay.Block;
        var box = new CssBlock(wrapper);
        box.Children.Add(BuildTable(node, style, depth));
        return box;
    }

    /// <summary>A table and its parts; rows, cells and other content outside their parent get anonymous ones (CSS 2.1 §17.2.1).</summary>
    private CssBlock BuildTable(HtmlNode element, CssStyle style, int depth)
    {
        Count();
        var table = new CssTable();
        var box = new CssBlock(style) { Table = table, Id = element.Attribute("id"), Element = element.Name, Strings = Strings(element, style) };
        CssRowGroup? implicitGroup = null;
        CssRow? openRow = null;
        var cells = new CellRun(this, depth);
        foreach (var child in Parts(element))
        {
            if (child.IsText)
            {
                if (!string.IsNullOrWhiteSpace(child.Text))
                {
                    implicitGroup ??= Group(table, style);
                    cells.Add(child, Row(implicitGroup, style, ref openRow), style);
                }

                continue;
            }

            var childStyle = CssCascade.Compute(child, style, _rootFontSize, warn);
            if (childStyle.Display == CssDisplay.None)
            {
                continue;
            }

            Report(childStyle);
            if (childStyle.Display is not (CssDisplay.TableCell or CssDisplay.Inline or CssDisplay.Block or CssDisplay.ListItem or CssDisplay.Table))
            {
                openRow = null;
            }

            switch (childStyle.Display)
            {
                case CssDisplay.TableCaption:
                    cells.Close();
                    table.Captions.Add(BuildBlock(child, childStyle, depth + 1, null));
                    break;
                case CssDisplay.TableColumnGroup:
                    cells.Close();
                    Columns(table, child, childStyle, _rootFontSize);
                    break;
                case CssDisplay.TableColumn:
                    cells.Close();
                    table.Columns.Add(new CssColumn(childStyle, null, Span(child.Attribute("span"))));
                    break;
                case CssDisplay.TableRowGroup or CssDisplay.TableHeaderGroup or CssDisplay.TableFooterGroup:
                    cells.Close();
                    implicitGroup = null;
                    table.Groups.Add(BuildGroup(child, childStyle, depth + 1));
                    break;
                case CssDisplay.TableRow:
                    cells.Close();
                    implicitGroup ??= Group(table, style);
                    implicitGroup.Rows.Add(BuildRow(child, childStyle, depth + 1));
                    break;
                case CssDisplay.TableCell:
                    cells.Close();
                    implicitGroup ??= Group(table, style);
                    Row(implicitGroup, style, ref openRow).Cells.Add(BuildCell(child, childStyle, depth + 1));
                    break;
                default:
                    implicitGroup ??= Group(table, style);
                    cells.Add(child, Row(implicitGroup, style, ref openRow), style);
                    break;
            }
        }

        cells.Close();
        return box;

        static CssRowGroup Group(CssTable table, CssStyle parent)
        {
            var group = new CssRowGroup(Anonymous(parent, CssDisplay.TableRowGroup), CssDisplay.TableRowGroup);
            table.Groups.Add(group);
            return group;
        }
    }

    /// <summary>The anonymous row that takes cells and content directly in a group or table, while no row or group came between.</summary>
    private static CssRow Row(CssRowGroup group, CssStyle parent, ref CssRow? open)
    {
        if (open is not null && group.Rows.Count > 0 && ReferenceEquals(group.Rows[^1], open))
        {
            return open;
        }

        open = new CssRow(Anonymous(parent, CssDisplay.TableRow));
        group.Rows.Add(open);
        return open;
    }

    private static CssStyle Anonymous(CssStyle parent, CssDisplay display)
    {
        var style = parent.Inherit();
        style.Display = display;
        return style;
    }

    private static int Span(string? value)
        => int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var span) && span >= 1 ? Math.Min(span, 1000) : 1;

    /// <summary>
    /// The children of a table, group or row, with those of a <c>form</c> in their place: old pages put forms between
    /// rows, and the HTML parser of a browser moves them out of the table.
    /// </summary>
    private static IEnumerable<HtmlNode> Parts(HtmlNode element)
    {
        foreach (var child in element.Children)
        {
            if (!child.IsText && child.Name == "form")
            {
                foreach (var part in Parts(child))
                {
                    yield return part;
                }
            }
            else
            {
                yield return child;
            }
        }
    }

    private static void Columns(CssTable table, HtmlNode group, CssStyle groupStyle, double rootFontSize)
    {
        var any = false;
        foreach (var child in group.Children)
        {
            if (!child.IsText && child.Name == "col")
            {
                any = true;
                table.Columns.Add(new CssColumn(CssCascade.Compute(child, groupStyle, rootFontSize, _ => { }), groupStyle, Span(child.Attribute("span"))));
            }
        }

        if (!any)
        {
            table.Columns.Add(new CssColumn(groupStyle, groupStyle, Span(group.Attribute("span"))));
        }
    }

    private CssRowGroup BuildGroup(HtmlNode element, CssStyle style, int depth)
    {
        Count();
        var group = new CssRowGroup(style, style.Display);
        if (style.StringSet is not null)
        {
            // shortcut: a row group's assignments are not taken; put them on its first row.
            warn("HTML to PDF: string-set on a row group is not applied.");
        }

        CssRow? openRow = null;
        var cells = new CellRun(this, depth);
        foreach (var child in Parts(element))
        {
            if (child.IsText)
            {
                if (!string.IsNullOrWhiteSpace(child.Text))
                {
                    cells.Add(child, Row(group, style, ref openRow), style);
                }

                continue;
            }

            var childStyle = CssCascade.Compute(child, style, _rootFontSize, warn);
            if (childStyle.Display == CssDisplay.None)
            {
                continue;
            }

            Report(childStyle);
            if (childStyle.Display == CssDisplay.TableRow)
            {
                cells.Close();
                openRow = null;
                group.Rows.Add(BuildRow(child, childStyle, depth + 1));
            }
            else if (childStyle.Display == CssDisplay.TableCell)
            {
                cells.Close();
                Row(group, style, ref openRow).Cells.Add(BuildCell(child, childStyle, depth + 1));
            }
            else
            {
                cells.Add(child, Row(group, style, ref openRow), style);
            }
        }

        cells.Close();
        return group;
    }

    private CssRow BuildRow(HtmlNode element, CssStyle style, int depth)
    {
        Count();
        var row = new CssRow(style);
        var rowStrings = Strings(element, style);
        var cells = new CellRun(this, depth);
        foreach (var child in Parts(element))
        {
            if (child.IsText)
            {
                if (!string.IsNullOrWhiteSpace(child.Text))
                {
                    cells.Add(child, row, style);
                }

                continue;
            }

            var childStyle = CssCascade.Compute(child, style, _rootFontSize, warn);
            if (childStyle.Display == CssDisplay.None)
            {
                continue;
            }

            if (childStyle.Display == CssDisplay.TableCell)
            {
                cells.Close();
                Report(childStyle);
                row.Cells.Add(BuildCell(child, childStyle, depth + 1));
            }
            else
            {
                cells.Add(child, row, style);
            }
        }

        cells.Close();

        // A row's assignments go with its first cell, where the row starts.
        if (rowStrings is not null && row.Cells.Count > 0)
        {
            var first = row.Cells[0].Block;
            first.Strings = [.. rowStrings, .. first.Strings ?? []];
        }

        return row;
    }

    private CssCell BuildCell(HtmlNode element, CssStyle style, int depth)
    {
        if (++_cells > ResourceLimits.Default.MaxTableCells)
        {
            throw new DocumentValidationException("The HTML document has too many table cells.", "html");
        }

        var isCell = element.Name is "td" or "th";
        var rowSpan = isCell && int.TryParse(element.Attribute("rowspan")?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var rows) ? Math.Min(rows, 65_534) : 1;
        return new CssCell(BuildBlock(element, style, depth, null), isCell ? Span(element.Attribute("colspan")) : 1, rowSpan);
    }

    /// <summary>
    /// Content of a table, group or row that is no cell: consecutive pieces share one anonymous cell, which a proper cell,
    /// row or group closes.
    /// </summary>
    private sealed class CellRun(CssBoxBuilder builder, int depth)
    {
        private CssBlock? _cell;
        private readonly List<CssInline> _inlines = [];

        public void Add(HtmlNode node, CssRow row, CssStyle parent)
        {
            if (_cell is null)
            {
                if (++builder._cells > ResourceLimits.Default.MaxTableCells)
                {
                    throw new DocumentValidationException("The HTML document has too many table cells.", "html");
                }

                builder.Count();
                _cell = new CssBlock(Anonymous(parent, CssDisplay.TableCell));
                row.Cells.Add(new CssCell(_cell, 1, 1));
            }

            builder.Walk(node, _cell.Style, null, _cell, _inlines, depth + 1);
        }

        public void Close()
        {
            if (_cell is not null)
            {
                builder.Flush(_cell, _inlines, last: true);
                _cell = null;
            }
        }
    }

    /// <summary>The inline run so far: the block's own content, or an anonymous block once the block has block children.</summary>
    private void Flush(CssBlock block, List<CssInline> inlines, bool last)
    {
        if (inlines.Count == 0)
        {
            return;
        }

        // In a flex container white space alone is no item, also where it is preserved (css-flexbox-1 §4).
        var collapsible = inlines.All(inline => inline is CssText text && (block.Style.FlexContainer
            ? CssBlock.DocumentWhiteSpace(text.Text)
            : !text.Style.PreservesSpaces && string.IsNullOrWhiteSpace(text.Text)));
        if (last && block.Children.Count == 0)
        {
            if (!collapsible)
            {
                block.Inlines = [.. inlines];
            }
        }
        else if (!collapsible)
        {
            Count();
            var anonymous = block.Style.Inherit();
            anonymous.Display = CssDisplay.Block;
            block.Children.Add(new CssBlock(anonymous) { Inlines = [.. inlines] });
        }

        inlines.Clear();
    }

    private CssImage? Image(HtmlNode element)
    {
        var source = element.Attribute("src");
        if (source is null || !source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            warn("HTML to PDF: an image that is not a data: URI is not loaded.");
            return null;
        }

        if (HtmlConverter.DecodeDataUri(source, message => warn(message.Replace("HTML: ", "HTML to PDF: ", StringComparison.Ordinal)), _media) is not { } picture)
        {
            return null;
        }

        try
        {
            if (picture.Type == ImageMediaType.Svg)
            {
                var (width, height) = SvgMetadata.Read(picture.Data) ?? (300 * CssValues.Pixel, 150 * CssValues.Pixel);
                return new CssImage(picture.Data, picture.Type, width, height) { Alt = element.Attribute("alt") };
            }

            var info = ImageInfo.Read(picture.Data);
            if ((long)info.PixelWidth * info.PixelHeight > ResourceLimits.Default.MaxImagePixels)
            {
                warn("HTML to PDF: an image exceeds the pixel limit and is not drawn.");
                return null;
            }

            return new CssImage(picture.Data, picture.Type, info.PixelWidth * CssValues.Pixel, info.PixelHeight * CssValues.Pixel) { Alt = element.Attribute("alt") };
        }
        catch (ImageException exception)
        {
            warn($"HTML to PDF: an image cannot be read ({exception.Message}).");
            return null;
        }
    }

    /// <summary>A link target that is safe to write: an internal <c>#name</c> or an absolute URI of a known scheme.</summary>
    private static string? Link(string? href)
    {
        var target = href?.Trim();
        if (string.IsNullOrEmpty(target))
        {
            return null;
        }

        if (target.StartsWith('#'))
        {
            return target.Length > 1 ? target : null;
        }

        return Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "ftp" or "tel" ? target : null;
    }

    /// <summary>What step 10a lays out otherwise than CSS says, reported once per kind.</summary>
    private void Report(CssStyle style)
    {
        if (style.DisplayAsBlock is { } display)
        {
            warn($"HTML to PDF: display '{display}' is laid out as a block in this step.");
        }
    }
}
