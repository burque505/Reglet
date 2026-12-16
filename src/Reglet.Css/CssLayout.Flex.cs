namespace Reglet;

/// <summary>
/// Flex containers (ADR-0053 phase 14, steps 14a to 14c): lines of items along a row or a column, sized by
/// css-flexbox-1 §9. The items are laid out as inline-blocks are (their own context, painted above the flow); their sizes
/// come from the measurement of floats and inline-blocks, once per box and width. Pages (14c): a line moves whole when it
/// fits on the next page, else breaks inside its items, as it does at a forced break; a column item breaks as a block.
/// Shortcut: several columns side by side move together, they do not break.
/// </summary>
internal sealed partial class CssLayout
{
    // Each round of resolving the flexible lengths freezes at least one item; past this many the rest keep their sizes.
    private const int MaxFlexRounds = 1000;

    private sealed class FlexItem(CssBlock box, BoxEdges edges, int index)
    {
        public CssBlock Box { get; } = box;

        /// <summary>Its place among the items in the document, the order they are laid out in.</summary>
        public int Index { get; } = index;

        /// <summary>For an item aligned by its baseline: how far that lies below its margin box top.</summary>
        public double? Ascent { get; set; }

        /// <summary>Held to its max-height, so laid out at that height.</summary>
        public bool Clamped { get; set; }

        /// <summary>In a row: the height of its margin box before it is stretched.</summary>
        public double Natural { get; set; }

        /// <summary>How far its content grows across page breaks: no free space to share out when it is a container itself.</summary>
        public double Growth { get; set; }

        /// <summary>Its forced breaks fell at the top of a page: they stay without effect where the item is aligned.</summary>
        public bool Unbroken { get; set; }

        public CssStyle Style => Box.Style;

        public BoxEdges Edges { get; } = edges;

        /// <summary>Borders, padding and margins along the main axis.</summary>
        public double Extra { get; set; }

        public double Base { get; set; }

        public double Min { get; set; }

        public double Max { get; set; } = double.PositiveInfinity;

        /// <summary>The content size along the main axis: hypothetical, then resolved.</summary>
        public double Target { get; set; }

        public bool Frozen { get; set; }

        /// <summary>The content size along the cross axis.</summary>
        public double Cross { get; set; }

        public string Align { get; set; } = "stretch";
    }

    /// <summary>The content of a flex container: its items on one line; out-of-flow children stand where the container starts.</summary>
    private void Flex(CssBlock box, double contentLeft, double contentWidth)
    {
        // Taken before anything else is laid out, so that only this container gets it.
        var (stretchedTo, growth) = (_flexDefinite, _flexGrowth);
        (_flexDefinite, _flexGrowth) = (null, 0);
        Resolve();
        var style = box.Style;
        var top = _y;
        var items = new List<FlexItem>();
        foreach (var child in box.Children)
        {
            if (child.OutsideFlex)
            {
                Block(child, contentLeft, contentWidth);
                _y = top;
                continue;
            }

            var item = new FlexItem(child, EdgesOf(child.Style, contentWidth), items.Count);
            item.Align = child.Style.AlignSelf == "auto" ? style.AlignItems : child.Style.AlignSelf;
            items.Add(item);
        }

        // order moves the boxes (a stable sort keeps the document order among equals), not the reading order.
        items = [.. items.OrderBy(item => item.Style.Order)];

        // shortcut: vertical padding in percent is taken of the content width, not of the containing block's.
        var vertical = style.Border[0].Used + style.Border[2].Used + style.Padding[0].Resolve(contentWidth) + style.Padding[2].Resolve(contentWidth);
        double? Height(CssLength length) => length.Kind == CssLengthKind.Points ? Math.Max(0, length.Value - (style.BorderBox ? vertical : 0)) : null;
        var definite = stretchedTo ?? Height(style.Height);
        var (min, max) = (Height(style.MinHeight) ?? 0, Height(style.MaxHeight) ?? double.PositiveInfinity);
        var reverse = style.FlexDirection.EndsWith("-reverse", StringComparison.Ordinal);
        var outerFirst = _firstBaseline;

        // A flex container inside an item records its own baseline and gives the outer one back.
        var outerFlex = _flexBaseline;
        _flexBaseline = null;
        var range = definite is { } given ? new FlexHeight(given, given, given) : new FlexHeight(null, min, max);
        var height = style.FlexDirection is "row" or "row-reverse"
            ? FlexRow(items, style, contentLeft, contentWidth, top, range, reverse, growth)
            : FlexColumn(items, style, contentLeft, contentWidth, top, range, reverse, growth);
        _y = top + height;

        // The container's baseline is its first item's (css-flexbox-1 §8.5), for an inline-flex box on its line.
        var own = _flexBaseline;
        _flexBaseline = outerFlex;
        if (own is { } baseline)
        {
            (_firstBaseline, _lastBaseline) = (outerFirst ?? baseline, baseline);
        }
    }

    // The baseline of the first item of the container being laid out, from its first line.
    private double? _flexBaseline;

    // The height LayoutOwnBox gives the flex container it lays out next (a stretched or flexed item); null without one.
    private double? _flexDefinite;

    // The part of that height its content takes by moving down at page breaks.
    private double _flexGrowth;

    // Items laid out once to see how far they grow across page breaks, nested. With the cache below a chain of nested
    // containers tries each item once at any depth; where the place of an item differs between the trial and the final
    // layout, each level can double the trials of the one below. So only this many repeated trials are made deeper than the
    // first three levels; after that an item keeps its measured height.
    private const int MaxFlexProbeDepth = 3;
    private const int MaxDeepFlexProbes = 1000;
    private int _flexProbes;
    private int _deepFlexProbes;
    private readonly HashSet<CssBlock> _tried = [];

    // Heights found by trial layouts, by box and place: in a chain of nested containers the outer trial and the final
    // layout put an inner item at the same place. The place decides the pages, so the height is the same each time.
    private readonly Dictionary<(CssBlock Box, double Y, double Width, BoxEdges Edges, double? Fixed), double> _probed = [];

    /// <summary>Lays an item out at its place to see how high it grows across page breaks, and undoes the layout; null past the limit of trials.</summary>
    private double? Probe(CssBlock box, double x, double y, double contentWidth, double containingWidth, BoxEdges edges, double? fixedHeight)
    {
        var key = (box, Math.Round(y, 3), Math.Round(contentWidth, 3), edges, fixedHeight);
        if (_probed.TryGetValue(key, out var known))
        {
            return known;
        }

        if (!_tried.Add(box) && _flexProbes >= MaxFlexProbeDepth && ++_deepFlexProbes > MaxDeepFlexProbes)
        {
            return null;
        }

        _flexProbes++;
        var start = Save();
        var height = LayoutOwnBox(box, x, y, contentWidth, containingWidth, edges, fixedHeight: fixedHeight, breaks: true);
        Restore(start);
        _flexProbes--;
        return _probed[key] = height;
    }

    /// <summary>The justify-content keyword along the flex direction: start, end, left and right are physical (css-align-3 §6.1).</summary>
    private static string Justification(string keyword, bool row, bool reverse) => keyword switch
    {
        "start" or "left" => reverse ? "flex-end" : "flex-start",
        "end" => reverse ? "flex-start" : "flex-end",
        "right" => !row ? (reverse ? "flex-end" : "flex-start") : reverse ? "flex-start" : "flex-end",
        _ => keyword,
    };

    /// <summary>
    /// Records the first item's baseline: its first line's, or for an item without a line (a picture, an empty box) its
    /// bottom border edge (css-flexbox-1 §8.5, css-align-3 §9.1).
    /// </summary>
    private void FlexBaseline(FlexItem item, double marginBoxTop, double marginTop, double contentWidth, double contentHeight)
    {
        if (_flexBaseline is null)
        {
            var first = item.Box.Image is null ? MeasureContent(item.Box, contentWidth).First : null;
            _flexBaseline = marginBoxTop + marginTop + item.Edges.Top + (first ?? contentHeight + item.Edges.Bottom);
        }
    }

    /// <summary>
    /// Items side by side, on one line or wrapped onto several (css-flexbox-1 §9.3); returns the height the lines take
    /// (with the moves to later pages). The places are found in the order the items show; the items are laid out in the
    /// order of the document, so that the text of the page keeps it.
    /// </summary>
    private double FlexRow(List<FlexItem> items, CssStyle style, double left, double width, double top, FlexHeight height, bool reverse, double growth)
    {
        var gap = style.ColumnGap.Resolve(width);
        var wrap = style.FlexWrap != "nowrap";
        foreach (var item in items)
        {
            var (itemStyle, edges) = (item.Style, item.Edges);
            var adjust = itemStyle.BorderBox ? edges.Horizontal : 0;
            item.Extra = edges.Horizontal + edges.Margins;
            var image = item.Box.Image is { } picture ? CssImageSize.Resolve(picture, itemStyle, width, PageHeight(Page(top))).Width : (double?)null;
            var (contentMin, contentMax) = image is { } size ? (size, size) : _sizing.Intrinsic(item.Box);
            double basis;
            if (!itemStyle.FlexBasis.IsAuto && !itemStyle.FlexBasisContent)
            {
                basis = itemStyle.FlexBasis.Resolve(width) - adjust;
            }
            else if (!itemStyle.FlexBasisContent && !itemStyle.Width.IsAuto)
            {
                basis = itemStyle.Width.Resolve(width) - adjust;
            }
            else
            {
                basis = contentMax;
            }

            item.Base = Math.Max(0, basis);
            item.Max = itemStyle.MaxWidth.IsNone ? double.PositiveInfinity : Math.Max(0, itemStyle.MaxWidth.Resolve(width) - adjust);
            item.Min = !itemStyle.MinWidth.IsAuto ? Math.Max(0, itemStyle.MinWidth.Resolve(width) - adjust)
                : itemStyle.Overflow != "visible" ? 0
                : Math.Min(itemStyle.Width.IsAuto ? contentMin : Math.Min(contentMin, Math.Max(0, itemStyle.Width.Resolve(width) - adjust)), item.Max);
        }

        // Each line: its items grown or shrunk into the width, measured at their widths; as high as its highest item,
        // or as its baseline-aligned items above and below their shared baseline.
        var lines = wrap ? FlexLines(items, width, gap) : [items];
        var sizes = new double[lines.Count];
        var ascents = new double[lines.Count];
        var descents = new double[lines.Count];
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            ResolveFlexible(line, width - gap * Math.Max(0, line.Count - 1));
            var (highest, ascent, descent) = (0.0, 0.0, 0.0);
            foreach (var item in line)
            {
                var edges = item.Edges;
                item.Cross = ContentHeight(item.Box, item.Target, width, edges);
                item.Clamped = false;
                if (item.Style.MaxHeight.Kind == CssLengthKind.Points && item.Style.MaxHeight.Value - (item.Style.BorderBox ? edges.Vertical : 0) is var most && item.Cross > most)
                {
                    // max-height holds the item, and with it the line (the content overflows or is clipped).
                    item.Cross = Math.Max(0, most);
                    item.Clamped = true;
                }

                var outer = item.Cross + edges.Vertical + edges.MarginTop + edges.MarginBottom;
                (item.Ascent, item.Natural) = (null, outer);
                if (item.Align == "baseline" && !item.Style.Margin[0].IsAuto && !item.Style.Margin[2].IsAuto)
                {
                    // Its first line's baseline, or its bottom border edge without a line (css-align-3 §9.1).
                    var first = item.Box.Image is null ? MeasureContent(item.Box, item.Target).First : null;
                    item.Ascent = edges.MarginTop + edges.Top + (first ?? item.Cross + edges.Bottom);
                    ascent = Math.Max(ascent, item.Ascent.Value);
                    descent = Math.Max(descent, outer - item.Ascent.Value);
                }
                else
                {
                    highest = Math.Max(highest, outer);
                }
            }

            (sizes[index], ascents[index], descents[index]) = (Math.Max(highest, ascent + descent), ascent, descent);
        }

        // The lines in the container's height: a single line fills it, several share it by align-content.
        var lineGap = wrap ? RowGap(style, height, width) : 0;
        var natural = sizes.Sum() + lineGap * Math.Max(0, lines.Count - 1);
        var total = height.Definite ?? Math.Clamp(natural, height.Min, Math.Max(height.Min, height.Max));
        var wrapReverse = style.FlexWrap == "wrap-reverse";
        double[] positions = [0];
        if (wrap)
        {
            positions = PlaceLines(sizes, total - Math.Min(growth, Math.Max(0, total - natural)), lineGap, style.AlignContent, wrapReverse);
        }
        else
        {
            sizes[0] = total;
        }

        // Top down: a line that crosses a page break moves to the next page whole when it fits there, else it breaks
        // inside its items as a table row breaks inside its cells (14c); either pushes the lines below it.
        var placements = new List<FlexPlacement>(items.Count);
        var shift = 0.0;
        var firstLine = true;
        var grown = 0.0;
        List<FlexItem>? previous = null;
        foreach (var index in Enumerable.Range(0, lines.Count).OrderBy(index => positions[index]))
        {
            var (line, size) = (lines[index], sizes[index]);
            var lineTop = top + positions[index] + shift;

            // break-before and break-after of the items are the line's (css-flexbox-1 §10).
            if (ForcedBreaks && previous is not null && !AtPageStart(lineTop)
                && (line.Any(item => Breaks(item.Box).Before) || previous.Any(item => Breaks(item.Box).After)))
            {
                shift += NextPageStart(lineTop) - lineTop;
                lineTop = NextPageStart(lineTop);
            }

            // A line with a forced break inside an item breaks there: it does not move as a whole, unless an item that
            // does not break would cross the page end.
            var forced = ForcedBreaks && line.Any(item => Breaks(item.Box).Inside);
            var whole = !forced || line.Any(item => (item.Box.Image is not null || (item.Style.AvoidBreakInside && !Breaks(item.Box).Inside)) && Page(lineTop) != EndPage(lineTop + item.Natural));
            if (whole && Page(lineTop) != EndPage(lineTop + size) && FitsNextPage(size, lineTop) && !AtPageStart(lineTop))
            {
                shift += NextPageStart(lineTop) - lineTop;
                lineTop = NextPageStart(lineTop);
            }

            var (lead, between, share) = Justify(Justification(style.JustifyContent, row: true, reverse), line, width - line.Sum(item => item.Target + item.Extra) - gap * Math.Max(0, line.Count - 1),
                item => (item.Style.Margin[3].IsAuto ? 1 : 0) + (item.Style.Margin[1].IsAuto ? 1 : 0));

            // A line still crossing a page break is laid out once to see how far its items grow on the pages (lines
            // moved down inside them); it grows to the tallest, its items stand at its top or stretch to it.
            // A definite height or a max-height holds the growth (Max is the definite height when there is one).
            var crosses = Page(lineTop) != EndPage(lineTop + size);
            var breaking = forced || crosses;
            var baselineBefore = _flexBaseline;
            var linePlacements = PlaceLine(size);
            if (breaking && _measuring == 0)
            {
                var tallest = size;
                foreach (var place in linePlacements)
                {
                    var (item, edges) = (place.Item, place.Edges);
                    if (Probe(item.Box, place.X, place.Y, place.ContentWidth, width, edges, item.Clamped ? place.FixedHeight : null) is { } tried)
                    {
                        tallest = Math.Max(tallest, tried);
                        item.Growth = Math.Max(0, tried - item.Natural - (edges.MarginTop - item.Edges.MarginTop) - (edges.MarginBottom - item.Edges.MarginBottom));
                    }
                }

                tallest = Math.Min(tallest, size + Math.Max(0, height.Max - total - grown));
                if (tallest > size + Epsilon)
                {
                    (shift, grown) = (shift + tallest - size, grown + tallest - size);
                    size = tallest;
                    _flexBaseline = baselineBefore;
                    linePlacements = PlaceLine(size);
                }
                else if (!crosses && line.All(item => item.Growth <= Epsilon))
                {
                    // Its breaks fell at a page start: an ordinary line, aligned as one.
                    breaking = false;
                    line.ForEach(item => item.Unbroken = true);
                    _flexBaseline = baselineBefore;
                    linePlacements = PlaceLine(size);
                }
            }

            placements.AddRange(linePlacements);
            firstLine = false;
            previous = line;

            List<FlexPlacement> PlaceLine(double size)
            {
                var placed = new List<FlexPlacement>(line.Count);
                if (firstLine && line.Any(item => item.Ascent is not null))
                {
                    // The container's baseline is the one its first line's items share (css-flexbox-1 §8.5).
                    _flexBaseline ??= lineTop + ascents[index] + (wrapReverse ? size - ascents[index] - descents[index] : 0);
                }

                // The baseline-aligned items stand flush with the line's cross start: its bottom with wrap-reverse.
                var baseline = ascents[index] + (wrapReverse ? size - ascents[index] - descents[index] : 0);
                var offset = lead;
                foreach (var item in line)
                {
                    var (itemStyle, edges) = (item.Style, item.Edges);
                    var stretched = Stretched(item, itemStyle.Height.IsAuto && !itemStyle.Margin[0].IsAuto && !itemStyle.Margin[2].IsAuto, size - edges.Vertical - edges.MarginTop - edges.MarginBottom,
                        itemStyle.MinHeight, itemStyle.MaxHeight, edges.Vertical);
                    var (marginTop, marginBottom) = item.Ascent is { } itemAscent
                        ? (edges.MarginTop + baseline - itemAscent, size - item.Cross - edges.Vertical - edges.MarginTop - baseline + itemAscent)
                        : breaking ? (edges.MarginTop, edges.MarginBottom)
                        : CrossMargins(CrossAlign(item.Align, wrapReverse), itemStyle.Margin[0].IsAuto, itemStyle.Margin[2].IsAuto, edges.MarginTop, edges.MarginBottom,
                            size - item.Cross - edges.Vertical - edges.MarginTop - edges.MarginBottom);
                    var marginLeft = edges.MarginLeft + (itemStyle.Margin[3].IsAuto ? share : 0);
                    var marginRight = edges.MarginRight + (itemStyle.Margin[1].IsAuto ? share : 0);
                    var outer = item.Target + edges.Horizontal + marginLeft + marginRight;
                    var x = reverse ? left + width - offset - outer : left + offset;
                    if (firstLine)
                    {
                        FlexBaseline(item, lineTop, marginTop, item.Target, item.Cross);
                    }

                    placed.Add(new FlexPlacement(item, x, lineTop, item.Target,
                        edges with { MarginLeft = marginLeft, MarginRight = marginRight, MarginTop = marginTop, MarginBottom = marginBottom }, stretched || item.Clamped ? item.Cross : null));
                    offset += outer + gap + between;
                }

                return placed;
            }
        }

        Use(EndPage(top + total + shift));
        LayOut(placements, width);
        return total + shift;
    }

    /// <summary>
    /// Items one below the other, in one column or wrapped into several where the height ends (css-flexbox-1 §9.3);
    /// returns the height the column takes (with the moves to later pages).
    /// </summary>
    private double FlexColumn(List<FlexItem> items, CssStyle style, double left, double width, double top, FlexHeight height, bool reverse, double growth)
    {
        if (items.Count == 0)
        {
            return height.Definite ?? height.Min;
        }

        var gap = RowGap(style, height, width);
        var wrap = style.FlexWrap != "nowrap";
        foreach (var item in items)
        {
            var (itemStyle, edges) = (item.Style, item.Edges);
            var adjust = itemStyle.BorderBox ? edges.Vertical : 0;
            item.Extra = edges.Vertical + edges.MarginTop + edges.MarginBottom;

            // The cross size first: a single column's width when stretched, else shrink-to-fit (several columns are as
            // wide as their widest item, and stretch them after).
            if (item.Box.Image is { } picture)
            {
                item.Cross = CssImageSize.Resolve(picture, itemStyle, width, PageHeight(Page(top))).Width;
            }
            else if (!wrap && CanStretchAcross(item))
            {
                item.Cross = StretchWidth(item, width, width);
            }
            else
            {
                item.Cross = ShrinkWidth(item.Box, width, edges);
            }

            var content = item.Box.Image is { } image ? CssImageSize.Resolve(image, itemStyle, width, PageHeight(Page(top))).Height : MeasureContent(item.Box, item.Cross).Height;
            double? Points(CssLength length) => length.Kind switch
            {
                CssLengthKind.Points => length.Value - adjust,
                CssLengthKind.Percent when height.Definite is { } container => length.Resolve(container) - adjust,
                _ => null,
            };
            item.Base = Math.Max(0, (itemStyle.FlexBasisContent ? null : Points(itemStyle.FlexBasis) ?? Points(itemStyle.Height)) ?? content);
            item.Max = Points(itemStyle.MaxHeight) is { } most ? Math.Max(0, most) : double.PositiveInfinity;
            item.Min = Points(itemStyle.MinHeight) is { } least ? Math.Max(0, least)
                : !itemStyle.MinHeight.IsAuto || itemStyle.Overflow != "visible" ? 0
                : Math.Min(Points(itemStyle.Height) is { } given ? Math.Min(content, Math.Max(0, given)) : content, item.Max);
        }

        // Columns wrap where the height, or else the max-height, ends; an indefinite height is the longest column's,
        // within the container's min-height and max-height (css-flexbox-1 §9.2).
        var lines = wrap ? FlexLines(items, height.Definite ?? Math.Max(height.Min, height.Max), gap) : [items];
        double Gaps(List<FlexItem> line) => gap * Math.Max(0, line.Count - 1);
        var main = height.Definite ?? Math.Clamp(lines.Max(line => line.Sum(item => Math.Max(item.Min, Math.Min(item.Base, item.Max)) + item.Extra) + Gaps(line)),
            height.Min, Math.Max(height.Min, height.Max));

        // The columns across the width: a single one fills it, several share it by align-content.
        var sizes = new double[lines.Count];
        // What the content takes at page breaks is not free space: the items share out the rest, and are pushed into it below.
        growth = wrap ? 0 : Math.Min(growth, Math.Max(0, main - items.Sum(item => Math.Max(item.Min, Math.Min(item.Base, item.Max)) + item.Extra) - Gaps(items)));
        for (var index = 0; index < lines.Count; index++)
        {
            ResolveFlexible(lines[index], main - growth - Gaps(lines[index]));
            sizes[index] = lines[index].Max(item => item.Cross + item.Edges.Horizontal + item.Edges.Margins);
        }

        var wrapReverse = style.FlexWrap == "wrap-reverse";
        double[] positions = [0];
        if (wrap)
        {
            positions = PlaceLines(sizes, width, style.ColumnGap.Resolve(width), style.AlignContent, wrapReverse);
        }
        else
        {
            sizes[0] = width;
        }

        var placements = new List<FlexPlacement>(items.Count);
        for (var index = 0; index < lines.Count; index++)
        {
            var (line, lineLeft, lineWidth) = (lines[index], left + positions[index], sizes[index]);
            var (lead, between, share) = Justify(Justification(style.JustifyContent, row: false, reverse), line, main - growth - line.Sum(item => item.Target + item.Extra) - Gaps(line),
                item => (item.Style.Margin[0].IsAuto ? 1 : 0) + (item.Style.Margin[2].IsAuto ? 1 : 0));
            var offset = lead;
            foreach (var item in line)
            {
                var (itemStyle, edges) = (item.Style, item.Edges);
                if (wrap && item.Box.Image is null && CanStretchAcross(item))
                {
                    item.Cross = StretchWidth(item, lineWidth, width);
                }

                var marginTop = edges.MarginTop + (itemStyle.Margin[0].IsAuto ? share : 0);
                var marginBottom = edges.MarginBottom + (itemStyle.Margin[2].IsAuto ? share : 0);
                var outer = item.Target + edges.Vertical + marginTop + marginBottom;
                var (marginLeft, marginRight) = CrossMargins(CrossAlign(item.Align, wrapReverse), itemStyle.Margin[3].IsAuto, itemStyle.Margin[1].IsAuto, edges.MarginLeft, edges.MarginRight,
                    lineWidth - item.Cross - edges.Horizontal - edges.Margins);
                placements.Add(new FlexPlacement(item, lineLeft, reverse ? top + main - growth - offset - outer : top + offset, item.Cross,
                    edges with { MarginLeft = marginLeft, MarginRight = marginRight, MarginTop = marginTop, MarginBottom = marginBottom }, item.Target));
                offset += outer + gap + between;
            }
        }

        // Pages: a single column breaks between its items and inside them as blocks do (14c): top down, an item crossing
        // a page break that is a picture or avoids breaks inside moves to the next page when it fits there; any other
        // grows by what its content moves down on the pages, and pushes what is below it. The free space after an item
        // (justify-content, auto margins, the end of a definite height) takes up the push first, so a footer held at the
        // bottom of a stretched card stays there. Several columns side by side move to the next page together when they
        // fit there (shortcut: breaking them is left).
        var (shift, end) = (0.0, top);
        if (wrap)
        {
            if (Page(top) != EndPage(top + main) && FitsNextPage(main, top) && !AtPageStart(top))
            {
                shift = NextPageStart(top) - top;
            }

            placements = [.. placements.Select(place => place with { Y = place.Y + shift })];
        }
        else
        {
            placements = [.. placements.OrderBy(place => place.Y)];
            for (var index = 0; index < placements.Count; index++)
            {
                var place = placements[index];
                var (item, edges) = (place.Item, place.Edges);
                var autoTop = edges.MarginTop - item.Edges.MarginTop;
                if (index > 0)
                {
                    shift -= Math.Clamp(shift - growth, 0, Math.Max(0, place.Y + autoTop - end - gap));
                }

                end = place.Y + autoTop + item.Edges.MarginTop + item.Target + edges.Vertical + item.Edges.MarginBottom;
                var y = place.Y + shift;
                if (ForcedBreaks && index > 0 && !AtPageStart(y) && (Breaks(item.Box).Before || Breaks(placements[index - 1].Item.Box).After))
                {
                    shift += NextPageStart(y) - y;
                    y = NextPageStart(y);
                }

                var outer = item.Target + edges.Vertical + edges.MarginTop + edges.MarginBottom;
                var forced = ForcedBreaks && Breaks(item.Box).Inside;
                if (forced || Page(y) != EndPage(y + outer))
                {
                    if (!forced && (item.Box.Image is not null || item.Style.AvoidBreakInside) && FitsNextPage(outer, y) && !AtPageStart(y))
                    {
                        shift += NextPageStart(y) - y;
                        y = NextPageStart(y);
                    }
                    else if (item.Box.Image is null && _measuring == 0
                        && ContentHeight(item.Box, place.ContentWidth, width, item.Edges) is var content && item.Target >= content - Epsilon)
                    {
                        // An item held below its content (max-height, shrunk) keeps its height; any other grows by what
                        // its content takes beyond its height across the breaks.
                        if (Probe(item.Box, place.X, y, place.ContentWidth, width, edges, null) - outer is { } more)
                        {
                            item.Growth = Math.Max(0, more + item.Target - content);
                            shift += more > Epsilon ? more : 0;
                            place = place with { FixedHeight = place.FixedHeight + (more > Epsilon ? more : 0) };
                        }
                    }
                }

                placements[index] = place with { Y = y };
            }
        }

        var firstItem = placements.First(place => ReferenceEquals(place.Item, items[0]));
        FlexBaseline(items[0], firstItem.Y, firstItem.Edges.MarginTop, items[0].Cross, items[0].Target);
        if (!wrap)
        {
            // What is still pushed past the column's end makes it longer.
            shift = Math.Max(0, shift - (top + main - end));
        }

        Use(EndPage(top + main + shift));
        LayOut(placements, width, breaks: !wrap);
        return main + shift;
    }

    /// <summary>Where an item goes: its margin box's left and top, its content width, its margins and borders, and a height it is held to.</summary>
    private readonly record struct FlexPlacement(FlexItem Item, double X, double Y, double ContentWidth, BoxEdges Edges, double? FixedHeight);

    /// <summary>Lays the placed items out in the order of the document (tagged PDF and text order follow it, not <c>order</c>).</summary>
    private void LayOut(List<FlexPlacement> placements, double containingWidth, bool breaks = true)
    {
        if (_measuring > 0)
        {
            return;
        }

        foreach (var place in placements.OrderBy(place => place.Item.Index))
        {
            LayoutOwnBox(place.Item.Box, place.X, place.Y, place.ContentWidth, containingWidth, place.Edges, fixedHeight: place.FixedHeight, breaks: breaks && !place.Item.Unbroken, growth: place.Item.Growth);
        }
    }

    private readonly Dictionary<CssBlock, (bool Before, bool Inside, bool After)> _breaks = [];

    /// <summary>
    /// The forced page breaks of a box: before it, between its parts, and after it. A flex container takes over the breaks
    /// before its first line and after its last (css-flexbox-1 §10), a block those after its last child.
    /// </summary>
    private (bool Before, bool Inside, bool After) Breaks(CssBlock box)
    {
        if (_breaks.TryGetValue(box, out var known))
        {
            return known;
        }

        var style = box.Style;
        var (before, inside, after) = (style.BreakBefore == CssBreak.Page, false, style.BreakAfter == CssBreak.Page);
        if (box.Table is { } table)
        {
            var rows = table.Groups.SelectMany(group => group.Rows).ToList();
            inside = rows.Skip(1).Any(row => row.Style.BreakBefore == CssBreak.Page) || rows.SkipLast(1).Any(row => row.Style.BreakAfter == CssBreak.Page);
        }
        else if (box.Inlines is null)
        {
            var children = box.Children.Where(child => !child.OutsideFlex).ToList();
            if (style.FlexContainer)
            {
                children = [.. children.OrderBy(child => child.Style.Order)];
                if (style.FlexDirection == "column-reverse" || (style.FlexWrap == "wrap-reverse" && style.FlexDirection is "row" or "row-reverse"))
                {
                    children.Reverse();
                }
            }

            // The items of one line break together. Shortcut: which items share the first and last line of a wrapping row
            // is not known before its layout, so only its first and last item count for the container.
            var oneLine = style.FlexContainer && style.FlexWrap == "nowrap" && style.FlexDirection is "row" or "row-reverse";
            for (var index = 0; index < children.Count; index++)
            {
                var (childBefore, childInside, childAfter) = Breaks(children[index]);
                var (first, last) = (oneLine || index == 0, oneLine || index == children.Count - 1);
                before |= style.FlexContainer && first && childBefore;
                after |= last && childAfter;
                inside |= childInside || (childBefore && !(style.FlexContainer && first)) || (childAfter && !last);
            }
        }

        return _breaks[box] = (before, inside, after);
    }

    /// <summary>Breaks the items into lines (css-flexbox-1 §9.3 step 5): as many as fit by their hypothetical outer sizes, at least one.</summary>
    private static List<List<FlexItem>> FlexLines(List<FlexItem> items, double available, double gap)
    {
        var lines = new List<List<FlexItem>>();
        List<FlexItem>? line = null;
        var used = 0.0;
        foreach (var item in items)
        {
            var outer = Math.Max(item.Min, Math.Min(item.Base, item.Max)) + item.Extra;
            if (line is null || used + gap + outer > available + Epsilon)
            {
                line = [];
                lines.Add(line);
                used = outer;
            }
            else
            {
                used += gap + outer;
            }

            line.Add(item);
        }

        return lines.Count == 0 ? [[]] : lines;
    }

    /// <summary>
    /// Where the lines of a wrapping container start along its cross axis (css-flexbox-1 §9.4 step 15, <c>align-content</c>);
    /// stretch grows <paramref name="sizes"/>. With <c>wrap-reverse</c> the first line is at the cross end.
    /// </summary>
    private static double[] PlaceLines(double[] sizes, double total, double gap, string alignContent, bool wrapReverse)
    {
        var count = sizes.Length;
        var free = total - sizes.Sum() - gap * Math.Max(0, count - 1);

        // start and end are the container's own sides; flex-start and flex-end turn with wrap-reverse, by the mirror below.
        var align = (alignContent, wrapReverse) switch
        {
            ("start", true) => "flex-end",
            ("end", false) => "flex-end",
            ("start", false) or ("end", true) => "flex-start",
            _ => alignContent,
        };
        var (lead, between) = align switch
        {
            "flex-end" => (free, 0.0),
            "center" => (free / 2, 0.0),
            "space-between" when count > 1 && free > 0 => (0, free / (count - 1)),
            "space-around" => free > 0 ? (free / count / 2, free / count) : (free / 2, 0),
            "space-evenly" => free > 0 ? (free / (count + 1), free / (count + 1)) : (free / 2, 0),
            _ => (0.0, 0.0),
        };
        if (align == "stretch" && free > 0)
        {
            for (var index = 0; index < count; index++)
            {
                sizes[index] += free / count;
            }
        }

        var positions = new double[count];
        var offset = lead;
        for (var index = 0; index < count; index++)
        {
            positions[index] = wrapReverse ? total - offset - sizes[index] : offset;
            offset += sizes[index] + gap + between;
        }

        return positions;
    }

    /// <summary>
    /// The cross alignment of an item: with wrap-reverse the cross start is the far side, so flex-start and flex-end
    /// swap; start and end are the container's own sides and do not.
    /// </summary>
    private static string CrossAlign(string align, bool wrapReverse) => align switch
    {
        "start" => "flex-start",
        "end" => "flex-end",
        _ when !wrapReverse => align,
        "flex-end" => "flex-start",
        "center" => "center",
        _ => "flex-end",
    };

    /// <summary>A percentage gap between rows is of the container's height, 0 while that is indefinite (css-align-3 §8.1).</summary>
    private static double RowGap(CssStyle style, FlexHeight height, double width) =>
        style.RowGap.Kind == CssLengthKind.Percent ? (height.Definite is { } known ? style.RowGap.Resolve(known) : 0) : style.RowGap.Resolve(width);

    /// <summary>An item a column stretches to its width: auto width, no auto margins across, aligned stretch.</summary>
    private static bool CanStretchAcross(FlexItem item) =>
        item.Align == "stretch" && item.Style.Width.IsAuto && !item.Style.Margin[1].IsAuto && !item.Style.Margin[3].IsAuto;

    /// <summary>The content width of an item stretched across a line of the given width, within its min-width and max-width.</summary>
    private static double StretchWidth(FlexItem item, double lineWidth, double containingWidth)
    {
        var (style, edges) = (item.Style, item.Edges);
        var horizontal = style.BorderBox ? edges.Horizontal : 0;
        var maxWidth = style.MaxWidth.IsNone ? double.PositiveInfinity : style.MaxWidth.Resolve(containingWidth) - horizontal;
        return Math.Max(0, Math.Max(Math.Min(lineWidth - edges.Horizontal - edges.Margins, maxWidth), style.MinWidth.Resolve(containingWidth) - horizontal));
    }

    /// <summary>Resolves the flexible lengths of a line (css-flexbox-1 §9.7): grows or shrinks the items into <paramref name="available"/>.</summary>
    private static void ResolveFlexible(List<FlexItem> items, double available)
    {
        static double Clamp(FlexItem item, double size) => Math.Max(item.Min, Math.Min(size, item.Max));
        var hypothetical = 0.0;
        foreach (var item in items)
        {
            item.Target = Clamp(item, item.Base);
            hypothetical += item.Target + item.Extra;
        }

        var grow = hypothetical < available;
        foreach (var item in items)
        {
            var factor = grow ? item.Style.FlexGrow : item.Style.FlexShrink;
            item.Frozen = factor == 0 || (grow ? item.Base > item.Target : item.Base < item.Target);
        }

        double Free() => available - items.Sum(item => (item.Frozen ? item.Target : item.Base) + item.Extra);
        var initial = Free();
        for (var round = 0; round < MaxFlexRounds; round++)
        {
            var open = items.Where(item => !item.Frozen).ToList();
            if (open.Count == 0)
            {
                return;
            }

            var free = Free();
            var factors = open.Sum(item => grow ? item.Style.FlexGrow : item.Style.FlexShrink);
            if (factors < 1 && Math.Abs(initial * factors) < Math.Abs(free))
            {
                free = initial * factors;
            }

            var scaled = grow ? factors : open.Sum(item => item.Style.FlexShrink * item.Base);
            var violation = 0.0;
            var violations = new double[open.Count];
            for (var index = 0; index < open.Count; index++)
            {
                var item = open[index];
                var share = grow ? item.Style.FlexGrow : item.Style.FlexShrink * item.Base;
                var target = item.Base + (scaled > 0 ? free * share / scaled : 0);
                var clamped = Clamp(item, target);
                violations[index] = clamped - target;
                violation += violations[index];
                item.Target = clamped;
            }

            for (var index = 0; index < open.Count; index++)
            {
                open[index].Frozen = Math.Abs(violation) < Epsilon || (violation > 0 ? violations[index] > 0 : violations[index] < 0);
            }
        }

        foreach (var item in items)
        {
            item.Frozen = true;
        }
    }

    /// <summary>
    /// The space before the first item, between items and in each auto margin along the main axis: auto margins take
    /// the free space first, then <c>justify-content</c> (css-flexbox-1 §8.1, §8.2); without room the items start at the start.
    /// </summary>
    private static (double Lead, double Between, double Share) Justify(string justify, List<FlexItem> items, double free, Func<FlexItem, int> autoMargins)
    {
        var count = items.Count;
        var margins = items.Sum(autoMargins);
        if (margins > 0 && free > 0)
        {
            return (0, 0, free / margins);
        }

        return justify switch
        {
            "flex-end" => (free, 0, 0),
            "center" => (free / 2, 0, 0),
            "space-between" when count > 1 && free > 0 => (0, free / (count - 1), 0),
            "space-around" when count > 0 => free > 0 ? (free / count / 2, free / count, 0) : (free / 2, 0, 0),
            "space-evenly" when count > 0 => free > 0 ? (free / (count + 1), free / (count + 1), 0) : (free / 2, 0, 0),
            _ => (0, 0, 0),
        };
    }

    /// <summary>The margins on the cross axis: auto margins take the free space, else the item is aligned in the line (css-flexbox-1 §8.3).</summary>
    private static (double Start, double End) CrossMargins(string align, bool startAuto, bool endAuto, double start, double end, double free)
    {
        if ((startAuto || endAuto) && free > 0)
        {
            return (startAuto, endAuto) switch
            {
                (true, true) => (start + free / 2, end + free / 2),
                (true, false) => (start + free, end),
                _ => (start, end + free),
            };
        }

        return align switch
        {
            "flex-end" => (start + free, end),
            "center" => (start + free / 2, end + free / 2),
            _ => (start, end + free),
        };
    }

    /// <summary>Stretches an item of auto height to the line (css-flexbox-1 §9.4 step 11); returns whether it was.</summary>
    private static bool Stretched(FlexItem item, bool canStretch, double room, CssLength minHeight, CssLength maxHeight, double vertical)
    {
        if (item.Align != "stretch" || !canStretch)
        {
            return false;
        }

        var adjust = item.Style.BorderBox ? vertical : 0;
        var max = maxHeight.Kind == CssLengthKind.Points ? maxHeight.Value - adjust : double.PositiveInfinity;
        var min = minHeight.Kind == CssLengthKind.Points ? minHeight.Value - adjust : 0;
        item.Cross = Math.Max(0, Math.Max(min, Math.Min(room, max)));
        return true;
    }

    /// <summary>A container's height: definite, or a range its content's height is held in.</summary>
    private readonly record struct FlexHeight(double? Definite, double Min, double Max);
}
