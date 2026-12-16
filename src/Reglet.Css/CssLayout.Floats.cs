namespace Reglet;

/// <summary>
/// Floats and inline-blocks of step 10c (CSS 2.1 §9.5, §10.3.5, §10.3.9): each block formatting context keeps the floats
/// placed in it; lines beside them are broken one by one to the width left free, boxes that make their own context
/// stand beside them, and <c>clear</c> moves below them. Floats and inline-blocks are measured before they are placed
/// (kept per box and width, so nested ones are measured once) and laid out once where they stand.
/// </summary>
internal sealed partial class CssLayout
{
    /// <summary>A float placed in the current block formatting context: its margin box in flow coordinates.</summary>
    private readonly record struct FloatBox(bool Left, double X0, double X1, double Top, double Bottom);

    /// <summary>Margins (auto as 0) and the borders with padding of each side of a box, in points.</summary>
    private readonly record struct BoxEdges(double MarginTop, double MarginRight, double MarginBottom, double MarginLeft, double Top, double Right, double Bottom, double Left)
    {
        public double Horizontal => Left + Right;

        public double Vertical => Top + Bottom;

        public double Margins => MarginLeft + MarginRight;
    }

    /// <summary>The floats of a block formatting context, with the lowest bottom on each side kept, so a block beside no float costs nothing.</summary>
    private sealed class FloatList
    {
        public List<FloatBox> Boxes { get; } = [];

        public double LeftBottom { get; private set; }

        public double RightBottom { get; private set; }

        public double Bottom => Math.Max(LeftBottom, RightBottom);

        public void Add(FloatBox box)
        {
            Boxes.Add(box);
            if (box.Left)
            {
                LeftBottom = Math.Max(LeftBottom, box.Bottom);
            }
            else
            {
                RightBottom = Math.Max(RightBottom, box.Bottom);
            }
        }

        public void Truncate(int count)
        {
            if (count >= Boxes.Count)
            {
                return;
            }

            Boxes.RemoveRange(count, Boxes.Count - count);
            (LeftBottom, RightBottom) = (0, 0);
            foreach (var box in Boxes)
            {
                LeftBottom = box.Left ? Math.Max(LeftBottom, box.Bottom) : LeftBottom;
                RightBottom = box.Left ? RightBottom : Math.Max(RightBottom, box.Bottom);
            }
        }
    }

    private FloatList _floats = new();

    // 0 for blocks in the flow, 1 while a float or inline-block is laid out (their backgrounds paint above the flow's).
    private int _layer;

    // Inside a measurement: floats are placed by their measured size and inline-blocks are not drawn.
    private int _measuring;

    private readonly Dictionary<(CssBlock Box, double Width), (double Height, double? First, double? Last)> _measured = [];

    // The baselines of the first and last line drawn, for the baseline of an inline-block (CSS 2.1 §10.8.1).
    private double? _firstBaseline;
    private double? _lastBaseline;

    private static BoxEdges EdgesOf(CssStyle style, double containingWidth)
    {
        double Margin(CssLength length) => length.IsAuto ? 0 : length.Resolve(containingWidth);
        return new BoxEdges(
            Margin(style.Margin[0]), Margin(style.Margin[1]), Margin(style.Margin[2]), Margin(style.Margin[3]),
            style.Border[0].Used + style.Padding[0].Resolve(containingWidth), style.Border[1].Used + style.Padding[1].Resolve(containingWidth),
            style.Border[2].Used + style.Padding[2].Resolve(containingWidth), style.Border[3].Used + style.Padding[3].Resolve(containingWidth));
    }

    /// <summary>The lowest bottom of the floats on a side (left, right or both), or 0 without any.</summary>
    private double FloatBottom(string side) => side switch
    {
        "left" => _floats.LeftBottom,
        "right" => _floats.RightBottom,
        _ => _floats.Bottom,
    };

    /// <summary>The stretch from <paramref name="left"/> over <paramref name="width"/> left free by the floats between <paramref name="y"/> and <paramref name="y"/> + <paramref name="height"/>.</summary>
    private (double Left, double Right) Space(double y, double height, double left, double width)
    {
        var (from, to) = (left, left + width);
        if (_floats.Bottom <= y + Epsilon)
        {
            return (from, to);
        }

        foreach (var box in _floats.Boxes)
        {
            if (box.Top < y + Math.Max(height, Epsilon) - Epsilon && box.Bottom > y + Epsilon)
            {
                if (box.Left)
                {
                    from = Math.Max(from, box.X1);
                }
                else
                {
                    to = Math.Min(to, box.X0);
                }
            }
        }

        return (from, Math.Max(from, to));
    }

    /// <summary>The nearest bottom of the floats beside that stretch: where to look next for more room. Null without any.</summary>
    private double? NextFloatBottom(double y, double height)
    {
        double? next = null;
        if (_floats.Bottom <= y + Epsilon)
        {
            return null;
        }

        foreach (var box in _floats.Boxes)
        {
            if (box.Top < y + Math.Max(height, Epsilon) - Epsilon && box.Bottom > y + Epsilon)
            {
                next = next is { } known ? Math.Min(known, box.Bottom) : box.Bottom;
            }
        }

        return next;
    }

    /// <summary>
    /// Where a box that may not overlap floats (a table, a picture, a box with its own context) fits: moves the flow
    /// position down until <paramref name="needed"/> is free beside them, and returns that stretch.
    /// </summary>
    private (double Left, double Width) Beside(double needed, double left, double width)
    {
        while (true)
        {
            var (from, to) = Space(_y, 1, left, width);
            if (to - from >= needed - Epsilon || NextFloatBottom(_y, 1) is not { } below)
            {
                return (from, to - from);
            }

            _y = below;
        }
    }

    /// <summary>The narrowest margin box a box that stands beside floats needs: its width if given, else its narrowest content.</summary>
    private double Needed(CssBlock box, double containingWidth)
    {
        var style = box.Style;
        var edges = EdgesOf(style, containingWidth);
        if (box.Image is { } image)
        {
            return CssImageSize.Resolve(image, style, containingWidth, PageHeight(Page(_y))).Width + edges.Horizontal + edges.Margins;
        }

        if (!style.Width.IsAuto && !style.Width.IsNone)
        {
            return style.Width.Resolve(containingWidth) + (style.BorderBox ? 0 : edges.Horizontal) + edges.Margins;
        }

        return _sizing.Intrinsic(box).Min + edges.Horizontal + edges.Margins;
    }

    /// <summary>The narrowest and widest margin box of a float or inline-block, for the widths of what holds it.</summary>
    private (double Min, double Max) OuterIntrinsic(CssBlock box)
    {
        var style = box.Style;
        static double Fixed(CssLength length) => length.Kind == CssLengthKind.Points ? length.Value : 0;
        var edges = style.Border[1].Used + style.Border[3].Used + Fixed(style.Padding[1]) + Fixed(style.Padding[3]);
        var margins = Math.Max(0, Fixed(style.Margin[1])) + Math.Max(0, Fixed(style.Margin[3]));
        if (box.Image is { } image)
        {
            var (width, _) = CssImageSize.Resolve(image, style, 0, double.PositiveInfinity);
            return (width + edges + margins, width + edges + margins);
        }

        if (style.Width.Kind == CssLengthKind.Points)
        {
            var width = style.Width.Value + (style.BorderBox ? 0 : edges) + margins;
            return (width, width);
        }

        var (min, max) = _sizing.Intrinsic(box);
        return (min + edges + margins, max + edges + margins);
    }

    /// <summary>The content width of a float or inline-block: its width if given, else shrink-to-fit (CSS 2.1 §10.3.5).</summary>
    private double ShrinkWidth(CssBlock box, double containingWidth, BoxEdges edges)
    {
        var style = box.Style;
        double width;
        if (!style.Width.IsAuto && !style.Width.IsNone)
        {
            width = style.Width.Resolve(containingWidth) - (style.BorderBox ? edges.Horizontal : 0);
        }
        else
        {
            var (min, max) = _sizing.Intrinsic(box);
            width = Math.Min(Math.Max(min, containingWidth - edges.Horizontal - edges.Margins), max);
        }

        if (!style.MaxWidth.IsNone)
        {
            width = Math.Min(width, style.MaxWidth.Resolve(containingWidth) - (style.BorderBox ? edges.Horizontal : 0));
        }

        return Math.Max(0, Math.Max(width, style.MinWidth.Resolve(containingWidth) - (style.BorderBox ? edges.Horizontal : 0)));
    }

    /// <summary>The height of a box's content laid out at a width, with the baselines of its first and last line from its top; measured once per box and width.</summary>
    private (double Height, double? First, double? Last) MeasureContent(CssBlock box, double contentWidth)
    {
        var key = (box, Math.Round(contentWidth, 3));
        if (_measured.TryGetValue(key, out var known))
        {
            return known;
        }

        var state = Save();
        var (y, first, last) = (_y, _firstBaseline, _lastBaseline);
        (_firstBaseline, _lastBaseline) = (null, null);

        // List markers waiting for a line stay outside (Restore puts them back).
        _markers.Clear();
        _insideMarker = null;
        _measuring++;
        var measured = (Contained(box, 0, contentWidth, 0), _firstBaseline, _lastBaseline);
        _measuring--;
        Restore(state);
        (_y, _firstBaseline, _lastBaseline) = (y, first, last);
        _measured[key] = measured;
        return measured;
    }

    /// <summary>The content height of a float or inline-block at a content width: a picture's, its CSS height, or its measured content.</summary>
    private double ContentHeight(CssBlock box, double contentWidth, double containingWidth, BoxEdges edges)
    {
        var style = box.Style;
        if (box.Image is { } image)
        {
            return CssImageSize.Resolve(image, style, containingWidth, PageHeight(Page(_y))).Height;
        }

        var height = style.Height.Kind == CssLengthKind.Points
            ? style.Height.Value - (style.BorderBox ? edges.Vertical : 0)
            : MeasureContent(box, contentWidth).Height;
        if (style.MinHeight.Kind == CssLengthKind.Points)
        {
            height = Math.Max(height, style.MinHeight.Value - (style.BorderBox ? edges.Vertical : 0));
        }

        return Math.Max(0, height);
    }

    /// <summary>
    /// The outer width and height of an inline-block on a line of the given width, and how far its baseline lies below
    /// its top margin edge: its last line's (an inline table's first row's), or its bottom margin edge without a line or
    /// with <c>overflow</c> other than visible (CSS 2.1 §10.8.1).
    /// </summary>
    private (double Width, double Height, double Ascent) InlineBlockSize(CssBlock box, double lineWidth)
    {
        var edges = EdgesOf(box.Style, lineWidth);
        var width = ShrinkWidth(box, lineWidth, edges);
        var height = ContentHeight(box, width, lineWidth, edges) + edges.Vertical + edges.MarginTop + edges.MarginBottom;
        var ascent = height;
        if ((!box.Style.OwnContext || box.Style.FlexContainer) && box.Image is null)
        {
            var (_, first, last) = MeasureContent(box, width);
            var table = box.Children is [{ Table: not null }];
            if ((table ? first : last) is { } baseline)
            {
                ascent = Math.Min(height, edges.MarginTop + edges.Top + baseline);
            }
        }

        return (width + edges.Horizontal + edges.Margins, height, ascent);
    }

    /// <summary>
    /// Lays out a float or inline-block whose margin box stands at (<paramref name="left"/>, <paramref name="top"/>):
    /// its background and borders above the flow's, its content a context of its own. Returns the height of its margin box.
    /// </summary>
    private double LayoutOwnBox(CssBlock box, double left, double top, double contentWidth, double containingWidth, BoxEdges edges, int layer = 1, double? fixedHeight = null, bool breaks = false, double growth = 0)
    {
        var style = box.Style;
        (layer, _layer) = (_layer, layer);

        // List markers waiting for a line wait for the flow's next line, not for one inside this box.
        var (markers, inside) = (_markers.ToList(), _insideMarker);
        _markers.Clear();
        _insideMarker = null;
        var slot = Slot();
        var contentTop = top + edges.MarginTop + edges.Top;
        var contentLeft = left + edges.MarginLeft + edges.Left;

        // A list item as a flex item keeps its marker (floats and inline-blocks have none).
        Mark(box.Marker, contentLeft);
        double height;
        if (box.Image is { } image)
        {
            height = CssImageSize.Resolve(image, style, containingWidth, PageHeight(Page(_y))).Height;
            var page = Page(contentTop);
            if (!style.Hidden)
            {
                DrawImage(page, image, contentLeft, PdfY(contentTop + height, page), contentWidth, height, box.Tag);
            }
        }
        else
        {
            // An absolute box holds the absolute boxes inside it; overflow other than visible clips its content.
            var container = style.OutOfFlow ? PushContainer() : null;
            var outerClip = _clip;
            var lastPage = _lastPage;
            var clips = style.Overflow != "visible";
            _clip = clips ? NewClip() : _clip;
            if (container is not null)
            {
                container.Clip = _clip;
            }

            // A flex container stretched or flexed to a height lays its items out in it (css-flexbox-1 §9.8).
            (_flexDefinite, _flexGrowth) = box.Style.FlexContainer ? (fixedHeight, growth) : (null, 0);
            height = Contained(box, contentLeft, contentWidth, contentTop, breaks);
            (_flexDefinite, _flexGrowth) = (null, 0);
            if (fixedHeight is { } given)
            {
                height = given;
            }
            else if (style.Height.Kind == CssLengthKind.Points)
            {
                height = Math.Max(0, style.Height.Value - (style.BorderBox ? edges.Vertical : 0));
            }
            else if (style.MinHeight.Kind == CssLengthKind.Points)
            {
                height = Math.Max(height, style.MinHeight.Value - (style.BorderBox ? edges.Vertical : 0));
            }

            var padding = (contentLeft - edges.Left + style.Border[3].Used, contentTop - edges.Top + style.Border[0].Used, contentWidth + edges.Horizontal - style.Border[1].Used - style.Border[3].Used,
                contentTop + height + edges.Bottom - style.Border[2].Used);
            if (clips)
            {
                SetClip(_clip, padding);
            }

            _clip = outerClip;
            if (container is not null)
            {
                PopContainer(container, padding);
            }

            if (clips)
            {
                DropClippedPages(lastPage, padding.Item4);
            }
        }

        if (box.Marker is { } own && (_markers.Exists(item => ReferenceEquals(item.Marker, own)) || ReferenceEquals(_insideMarker, own)))
        {
            DrawMarker(own, contentLeft, contentTop + _inline.Strut(own.Style).Top);
        }

        Paint(slot, style, left + edges.MarginLeft, top + edges.MarginTop, contentWidth + edges.Horizontal, contentTop + height + edges.Bottom);
        _layer = layer;
        _markers.Clear();
        _markers.AddRange(markers);
        _insideMarker = inside;
        Anchor(box, top);

        return height + edges.Vertical + edges.MarginTop + edges.MarginBottom;
    }

    /// <summary>
    /// Places a float met at <paramref name="top"/> (CSS 2.1 §9.5.1): as high as it fits, not above earlier floats, at the
    /// left or right of what the floats before it leave free; a float that fits on a page and would cross a page break
    /// moves to the next page.
    /// </summary>
    private void PlaceFloat(CssBlock box, double top, double left, double width)
    {
        var style = box.Style;
        var edges = EdgesOf(style, width);
        var contentWidth = box.Image is { } image ? CssImageSize.Resolve(image, style, width, PageHeight(Page(_y))).Width : ShrinkWidth(box, width, edges);
        var outerWidth = contentWidth + edges.Horizontal + edges.Margins;
        var outerHeight = ContentHeight(box, contentWidth, width, edges) + edges.Vertical + edges.MarginTop + edges.MarginBottom;
        var onLeft = style.Float == "left";
        // Not above an earlier float: their tops only grow, so the last one's is the highest.
        var y = _floats.Boxes.Count > 0 ? Math.Max(top, _floats.Boxes[^1].Top) : top;

        if (style.Clear != "none")
        {
            y = Math.Max(y, FloatBottom(style.Clear));
        }

        double x;
        while (true)
        {
            if (FitsNextPage(outerHeight, y) && Page(y) != EndPage(y + outerHeight) && !AtPageStart(y))
            {
                y = NextPageStart(y);
                continue;
            }

            var (from, to) = Space(y, outerHeight, left, width);
            if (to - from >= outerWidth - Epsilon || NextFloatBottom(y, outerHeight) is not { } below)
            {
                x = onLeft ? from : Math.Max(from, to - outerWidth);
                break;
            }

            y = below;
        }

        if (_measuring == 0)
        {
            outerHeight = LayoutOwnBox(box, x, y, contentWidth, width, edges);
        }

        _floats.Add(new FloatBox(onLeft, x, x + outerWidth, y, y + outerHeight));
        Use(EndPage(y + outerHeight));
    }

    /// <summary>An inline-block on its line: its margin box rises from the baseline by the atom's height.</summary>
    private void LayoutInlineBlock(CssAtom atom, double baseline)
    {
        var box = atom.Box!;
        var edges = EdgesOf(box.Style, atom.Containing);
        var contentWidth = Math.Max(0, atom.Width - edges.Horizontal - edges.Margins);
        LayoutOwnBox(box, atom.X, baseline - atom.Top, contentWidth, atom.Containing, edges);
    }

    /// <summary>
    /// Content laid out in a block formatting context of its own (a table cell, a float, an inline-block): margins stay
    /// inside, forced page breaks do not apply (but with <paramref name="breaks"/>, in a flex item in the flow), and its
    /// floats are held in it. Returns its height; the flow position is kept.
    /// </summary>
    private double Contained(CssBlock block, double left, double width, double top, bool breaks = false)
    {
        var (y, positive, negative, breakPending, floats) = (_y, _positive, _negative, _breakPending, _floats);
        var waiting = _waiting.ToList();
        _waiting.Clear();
        _positive = _negative = 0;
        _breakPending = false;
        _floats = new();
        var flexItemDepth = _flexItemDepth;
        _flexItemDepth += breaks && ForcedBreaks ? 1 : 0;
        _cellDepth++;
        _y = top;
        Content(block, left, width, 0, 0);
        Resolve();
        _y = Math.Max(_y, FloatBottom("both"));
        _cellDepth--;
        _flexItemDepth = flexItemDepth;
        var height = Math.Max(0, _y - top);
        _waiting.Clear();
        _waiting.AddRange(waiting);
        (_y, _positive, _negative, _breakPending, _floats) = (y, positive, negative, breakPending, floats);
        return height;
    }

    /// <summary>The content of a box with <c>overflow</c> other than visible or <c>display: flow-root</c>: a context of its own that holds its floats.</summary>
    private void OwnContext(CssBlock box, double contentLeft, double contentWidth, double imageHeight, double topEdge)
    {
        var floats = _floats;
        _floats = new();
        Content(box, contentLeft, contentWidth, imageHeight, topEdge);
        Resolve();
        _y = Math.Max(_y, FloatBottom("both"));
        _floats = floats;
    }

    /// <summary>
    /// The lines of a block beside floats, broken one by one to the width the floats leave at each line: floats met in
    /// the text are placed at the top of their line (before its content) or of the next one; a line too wide for the
    /// room beside the floats moves below them; a forced break with <c>clear</c> moves below the floats. Shortcut:
    /// orphans and widows do not apply here.
    /// </summary>
    private void FloatLines(CssBlock box, double contentLeft, double contentWidth)
    {
        // Floats before any line stand where the next content would: below the margins waiting above, which stay waiting
        // until a line comes (a block of floats alone takes no room, so they collapse with what follows).
        List<Frame>? placedFrames = null;
        var style = box.Style;
        var atoms = _inline.Prepare(box, contentWidth, _insideMarker);
        _insideMarker = null;
        var indent = style.TextIndent.Resolve(contentWidth);
        var strut = _inline.Strut(style);
        var y = _y + _positive + _negative;
        var first = true;
        var index = 0;
        var later = new List<CssAtom>();
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            foreach (var floating in later)
            {
                OutOfFlow(floating, y, contentLeft, contentWidth);
            }

            later.Clear();

            // Floats before the line's first content stand at its top; leading collapsible spaces go anyway.
            while (index < atoms.Count && atoms[index] is { } leading && (leading.Kind is CssAtomKind.Float or CssAtomKind.OutOfFlow || (leading.Kind == CssAtomKind.Space && leading.Collapsible)))
            {
                if (leading.Kind is CssAtomKind.Float or CssAtomKind.OutOfFlow)
                {
                    OutOfFlow(leading, y, contentLeft, contentWidth);
                }

                index++;
            }

            if (index >= atoms.Count)
            {
                break;
            }

            if (placedFrames is null)
            {
                placedFrames = Resolve();
                y = _y;
            }

            var guess = strut.Top + strut.Bottom;
            var (from, to) = Space(y, guess, contentLeft, contentWidth);
            var limit = to - from - (first ? indent : 0);
            var save = index;
            if (_inline.Next(atoms, ref index, limit) is not { } line)
            {
                break;
            }

            var used = 0.0;
            foreach (var atom in line.Atoms)
            {
                used += atom.Kind == CssAtomKind.Space ? 0 : atom.Width;
            }

            if (line.HasContent && used > limit + Epsilon && NextFloatBottom(y, guess) is { } below)
            {
                // Not even its first piece fits beside the floats: the line goes below them.
                index = save;
                y = below;
                continue;
            }

            var last = line.Forced || atoms.Skip(index).All(atom => atom is { Kind: CssAtomKind.Float or CssAtomKind.OutOfFlow or CssAtomKind.Anchor } || atom is { Kind: CssAtomKind.Space, Collapsible: true });
            _inline.Place(line, style, to - from, first && line.HasContent, last);
            if (!line.Forced && !line.HasContent)
            {
                // Anchors alone take no room: they stand where the next line would.
                line.Top = line.Bottom = 0;
            }

            if (FitsNextPage(line.Height, y) && Page(y) != EndPage(y + line.Height) && !AtPageStart(y))
            {
                index = save;
                y = NextPageStart(y);
                if (first)
                {
                    // The first line moved to the next page; the boxes that start with it move along.
                    foreach (var frame in placedFrames!)
                    {
                        frame.Top = y;
                    }
                }

                continue;
            }

            var baseline = y + line.Top;
            foreach (var (outside, markerX) in _markers)
            {
                DrawMarker(outside, markerX, baseline);
            }

            _markers.Clear();
            DrawLine(line, Page(y), from, baseline);
            y += line.Height;
            if (line.Forced && line.Clear != "none")
            {
                y = Math.Max(y, FloatBottom(line.Clear));
            }

            later.AddRange(line.Floats);
            first &= !line.HasContent;
        }

        foreach (var floating in later)
        {
            OutOfFlow(floating, y, contentLeft, contentWidth);
        }

        if (placedFrames is not null)
        {
            _y = y;
        }
    }
}
