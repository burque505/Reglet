namespace Reglet;

/// <summary>
/// Flex containers (ADR-0053 phase 14, step 14a): one line of items along a row or a column, sized by css-flexbox-1 §9.
/// The items are laid out as inline-blocks are (their own context, painted above the flow); their sizes come from the
/// measurement of floats and inline-blocks, once per box and width. Shortcut: one line only (<c>flex-wrap</c>,
/// <c>order</c> and baselines follow in 14b), and a line or item that crosses a page break moves to the next page whole
/// when it fits there (breaking inside follows in 14c).
/// </summary>
internal sealed partial class CssLayout
{
    // Each round of resolving the flexible lengths freezes at least one item; past this many the rest keep their sizes.
    private const int MaxFlexRounds = 1000;

    private sealed class FlexItem(CssBlock box, BoxEdges edges)
    {
        public CssBlock Box { get; } = box;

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
        var stretchedTo = _flexDefinite;
        _flexDefinite = null;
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

            var item = new FlexItem(child, EdgesOf(child.Style, contentWidth));
            item.Align = child.Style.AlignSelf == "auto" ? style.AlignItems : child.Style.AlignSelf;
            items.Add(item);
        }

        if (style.FlexWrap != "nowrap")
        {
            _warn("HTML to PDF: flex-wrap is laid out on one line in this step.");
        }

        if (items.Any(item => item.Style.Order != 0))
        {
            _warn("HTML to PDF: order is not applied in this step; flex items stand in the order of the source.");
        }

        if (items.Any(item => item.Align == "baseline"))
        {
            _warn("HTML to PDF: baseline alignment of flex items is laid out as flex-start in this step.");
        }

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
            ? FlexRow(items, style, contentLeft, contentWidth, top, range, reverse)
            : FlexColumn(items, style, contentLeft, contentWidth, top, range, reverse);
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

    /// <summary>Items side by side; returns the height the line takes (with a move to the next page).</summary>
    private double FlexRow(List<FlexItem> items, CssStyle style, double left, double width, double top, FlexHeight height, bool reverse)
    {
        var gap = style.ColumnGap.Resolve(width);
        var start = top;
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

        ResolveFlexible(items, width - gap * Math.Max(0, items.Count - 1));

        // Cross sizes: each item laid out at its width; the line is as high as the highest, or as the container.
        var highest = 0.0;
        var clamped = new bool[items.Count];
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            item.Cross = ContentHeight(item.Box, item.Target, width, item.Edges);
            if (item.Style.MaxHeight.Kind == CssLengthKind.Points && item.Style.MaxHeight.Value - (item.Style.BorderBox ? item.Edges.Vertical : 0) is var most && item.Cross > most)
            {
                // max-height holds the item, and with it the line (the content overflows or is clipped).
                item.Cross = Math.Max(0, most);
                clamped[index] = true;
            }

            highest = Math.Max(highest, item.Cross + item.Edges.Vertical + item.Edges.MarginTop + item.Edges.MarginBottom);
        }

        var line = height.Definite ?? Math.Clamp(highest, height.Min, Math.Max(height.Min, height.Max));
        if (Page(top) != EndPage(top + line) && FitsNextPage(line, top) && !AtPageStart(top))
        {
            top = NextPageStart(top);
        }

        var (lead, between, share) = Justify(Justification(style.JustifyContent, row: true, reverse), items, width - items.Sum(item => item.Target + item.Extra) - gap * Math.Max(0, items.Count - 1),
            item => (item.Style.Margin[3].IsAuto ? 1 : 0) + (item.Style.Margin[1].IsAuto ? 1 : 0));
        var offset = lead;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var (itemStyle, edges) = (item.Style, item.Edges);
            var stretched = Stretched(item, itemStyle.Height.IsAuto && !itemStyle.Margin[0].IsAuto && !itemStyle.Margin[2].IsAuto, line - edges.Vertical - edges.MarginTop - edges.MarginBottom,
                itemStyle.MinHeight, itemStyle.MaxHeight, edges.Vertical);
            var (marginTop, marginBottom) = CrossMargins(item.Align, itemStyle.Margin[0].IsAuto, itemStyle.Margin[2].IsAuto, edges.MarginTop, edges.MarginBottom,
                line - item.Cross - edges.Vertical - edges.MarginTop - edges.MarginBottom);
            var marginLeft = edges.MarginLeft + (itemStyle.Margin[3].IsAuto ? share : 0);
            var marginRight = edges.MarginRight + (itemStyle.Margin[1].IsAuto ? share : 0);
            var outer = item.Target + edges.Horizontal + marginLeft + marginRight;
            var x = reverse ? left + width - offset - outer : left + offset;
            FlexBaseline(item, top, marginTop, item.Target, item.Cross);
            if (_measuring == 0)
            {
                LayoutOwnBox(item.Box, x, top, item.Target, width, edges with { MarginLeft = marginLeft, MarginRight = marginRight, MarginTop = marginTop, MarginBottom = marginBottom },
                    fixedHeight: stretched || clamped[index] ? item.Cross : null);
            }

            offset += outer + gap + between;
        }

        Use(EndPage(top + line));
        return top - start + line;
    }

    /// <summary>Items one below the other; returns the height the column takes (with the moves to later pages).</summary>
    private double FlexColumn(List<FlexItem> items, CssStyle style, double left, double width, double top, FlexHeight height, bool reverse)
    {
        // A percentage gap between rows is of the container's height, 0 while that is indefinite (css-align-3 §8.1).
        var gap = style.RowGap.Kind == CssLengthKind.Percent ? (height.Definite is { } known ? style.RowGap.Resolve(known) : 0) : style.RowGap.Resolve(width);
        foreach (var item in items)
        {
            var (itemStyle, edges) = (item.Style, item.Edges);
            var adjust = itemStyle.BorderBox ? edges.Vertical : 0;
            var horizontal = itemStyle.BorderBox ? edges.Horizontal : 0;
            item.Extra = edges.Vertical + edges.MarginTop + edges.MarginBottom;

            // The cross size first: the container's width when stretched, else shrink-to-fit.
            if (item.Box.Image is { } picture)
            {
                item.Cross = CssImageSize.Resolve(picture, itemStyle, width, PageHeight(Page(top))).Width;
            }
            else if (item.Align == "stretch" && itemStyle.Width.IsAuto && !itemStyle.Margin[1].IsAuto && !itemStyle.Margin[3].IsAuto)
            {
                var maxWidth = itemStyle.MaxWidth.IsNone ? double.PositiveInfinity : itemStyle.MaxWidth.Resolve(width) - horizontal;
                item.Cross = Math.Max(0, Math.Max(Math.Min(width - edges.Horizontal - edges.Margins, maxWidth), itemStyle.MinWidth.Resolve(width) - horizontal));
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

        // An indefinite height is the items' own, within the container's min-height and max-height (css-flexbox-1 §9.2).
        var gaps = gap * Math.Max(0, items.Count - 1);
        var main = height.Definite ?? Math.Clamp(items.Sum(item => Math.Max(item.Min, Math.Min(item.Base, item.Max)) + item.Extra) + gaps,
            height.Min, Math.Max(height.Min, height.Max));
        ResolveFlexible(items, main - gaps);

        var (lead, between, share) = Justify(Justification(style.JustifyContent, row: false, reverse), items, main - items.Sum(item => item.Target + item.Extra) - gaps,
            item => (item.Style.Margin[0].IsAuto ? 1 : 0) + (item.Style.Margin[2].IsAuto ? 1 : 0));

        // Places first, then the pages in visual order (top down, also for column-reverse): a move to the next page pushes what is below.
        var placed = new List<(FlexItem Item, double Y, double MarginTop, double MarginBottom, double Outer)>(items.Count);
        var offset = lead;
        foreach (var item in items)
        {
            var (itemStyle, edges) = (item.Style, item.Edges);
            var marginTop = edges.MarginTop + (itemStyle.Margin[0].IsAuto ? share : 0);
            var marginBottom = edges.MarginBottom + (itemStyle.Margin[2].IsAuto ? share : 0);
            var outer = item.Target + edges.Vertical + marginTop + marginBottom;
            placed.Add((item, reverse ? top + main - offset - outer : top + offset, marginTop, marginBottom, outer));
            offset += outer + gap + between;
        }

        var shift = 0.0;
        foreach (var (item, placedY, marginTop, marginBottom, outer) in placed.OrderBy(place => place.Y))
        {
            var (itemStyle, edges) = (item.Style, item.Edges);
            var y = placedY + shift;
            if (Page(y) != EndPage(y + outer) && FitsNextPage(outer, y) && !AtPageStart(y))
            {
                shift += NextPageStart(y) - y;
                y = NextPageStart(y);
            }

            var (marginLeft, marginRight) = CrossMargins(item.Align, itemStyle.Margin[3].IsAuto, itemStyle.Margin[1].IsAuto, edges.MarginLeft, edges.MarginRight,
                width - item.Cross - edges.Horizontal - edges.Margins);
            if (ReferenceEquals(item, items[0]))
            {
                FlexBaseline(item, y, marginTop, item.Cross, item.Target);
            }

            if (_measuring == 0)
            {
                LayoutOwnBox(item.Box, left, y, item.Cross, width, edges with { MarginLeft = marginLeft, MarginRight = marginRight, MarginTop = marginTop, MarginBottom = marginBottom },
                    fixedHeight: item.Target);
            }
        }

        Use(EndPage(top + main + shift));
        return main + shift;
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
