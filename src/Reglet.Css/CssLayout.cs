namespace Reglet;

/// <summary>A drawing on one page, in PDF coordinates of that page.</summary>
/// <summary>A drawing on one page; <paramref name="Stack"/> and <paramref name="Clip"/> are the stacking context and clip it belongs to (0: the root, none).</summary>
internal readonly record struct CssOperation(int Page, Action<PdfPageRenderer, PdfImageManager> Draw, int Stack = 0, int Clip = 0);

/// <summary>
/// The block layout of step 10a (CSS 2.1 §8, §9.4.1, §10.3.3, §10.6.3, §13.3): boxes stacked in one flow whose y runs
/// through the pages, each page holding the height of its page area (step 11c: per page, from its <c>@page</c> rules). Margins collapse (siblings, parent and first or
/// last child, empty boxes); a margin that reaches over a page break is cut there; forced breaks, <c>break-inside: avoid</c>,
/// orphans and widows move content to the next page. Backgrounds and borders are drawn on every page a box covers,
/// its top border on the first and its bottom border on the last.
/// </summary>
internal sealed partial class CssLayout
{
    private const double Epsilon = 1e-6;

    private readonly CssFonts _fonts;
    private readonly CssInlineLayout _inline;
    private readonly Func<int, string?, CssPageBox> _pageBox;
    // The pages laid out so far: where each starts in the flow and its paper. Only added, or the last one replaced when
    // a named box starts it (the pages after it are then dropped and come again with the new name).
    private readonly List<(double Start, CssPageBox Box)> _pages = [];
    private readonly Action<string> _warn;
    private readonly CancellationToken _cancellationToken;
    // CSS 2.1 Appendix E without positioned boxes: the page background, then the backgrounds and borders of all blocks
    // in tree order (each group filled once its box's height is known), then those of floats and inline-blocks and
    // what is inside them (layer 1), then the content (text, images, markers).
    private readonly List<CssOperation> _canvas = [];
    private readonly List<(int Layer, int Stack, int Clip, List<CssOperation> Operations)> _backgrounds = [];
    private readonly List<CssOperation> _content = [];
    // Named places: the destinations of ids (Value null) and the string-set assignments (CSS GCPM §1.1), in layout order.
    private readonly List<(int Page, string Name, double Y, CssStringSet? Set)> _bookmarks = [];
    private readonly List<Frame> _waiting = [];
    private double _y;
    private double _positive;
    private double _negative;
    private bool _breakPending;
    private readonly List<(CssMarker Marker, double X)> _markers = [];
    private CssMarker? _insideMarker;
    private int _lastPage;
    private readonly CssTableSizing _sizing;

    // Inside a table cell: forced page breaks do not apply (CSS 2.1 §13.3.1 allows breaks between rows only).
    private int _cellDepth;

    // How many of those levels are flex items in the flow: in them forced page breaks do apply.
    private int _flexItemDepth;

    private bool ForcedBreaks => _cellDepth == _flexItemDepth;

    /// <param name="fonts">The fonts.</param>
    /// <param name="pageBox">The paper and margins of the page at an index with a name.</param>
    /// <param name="warn">Collects the warnings.</param>
    /// <param name="cancellationToken">Cancels the layout.</param>
    public CssLayout(CssFonts fonts, Func<int, string?, CssPageBox> pageBox, Action<string> warn, CancellationToken cancellationToken)
    {
        _fonts = fonts;
        _pageBox = pageBox;
        _pages.Add((0, pageBox(0, null)));
        _inline = new CssInlineLayout(fonts, () => PageHeight(Page(_y)));
        _sizing = new CssTableSizing(_inline);
        _warn = warn;
        _cancellationToken = cancellationToken;
    }

    /// <summary>The drawings in painting order, without those clipped away on pages the document does not have.</summary>
    public IEnumerable<CssOperation> Operations => _canvas.Concat(Painted()).Where(operation => operation.Page <= _lastPage);

    public IEnumerable<(int Page, string Name, double Y)> Bookmarks => _bookmarks.Where(place => place.Set is null).Select(place => (Math.Min(place.Page, _lastPage), place.Name, place.Y));

    /// <summary>The string-set assignments with their page and y on the paper.</summary>
    public IEnumerable<(int Page, double Y, CssStringSet Set)> Strings => _bookmarks.Where(place => place.Set is not null).Select(place => (Math.Min(place.Page, _lastPage), place.Y, place.Set!));

    /// <summary>The paper and margins of a laid out page.</summary>
    public CssPageBox PageBox(int page) => PageAt(page).Box;

    public int PageCount => _lastPage + 1;

    /// <summary>Where the flow ended: the height of what was laid out.</summary>
    public double Height => _y;

    /// <summary>The min-content and max-content widths of a box with its margins, borders and padding (a margin box's, step 10e).</summary>
    public (double Min, double Max) Intrinsic(CssBlock box)
    {
        _inline.InlineBlockSize = InlineBlockSize;
        _inline.OuterIntrinsic = OuterIntrinsic;
        return OuterIntrinsic(box);
    }

    /// <summary>A box whose top border edge is placed once the margins above it are resolved.</summary>
    private sealed class Frame
    {
        public double? Top { get; set; }
    }

    /// <summary>What a layout pass changes, to go back to and lay out again (a box or row moved to the next page).</summary>
    private readonly record struct Snapshot(int Backgrounds, int Content, int Bookmarks, int Page, List<(CssMarker Marker, double X)> Markers, CssMarker? Inside,
        int Floats, Container? Container, int Pending, int Fixed, int PageNames, (int Page, string? Name) LastName, string? FlowName,
        int CurrentPage, (double Start, CssPageBox Box) Current, int NameChanges);

    private Snapshot Save() => new(_backgrounds.Count, _content.Count, _bookmarks.Count, _lastPage, [.. _markers], _insideMarker, _floats.Boxes.Count,
        _containers.Count > 0 ? _containers[^1] : null, _containers.Count > 0 ? _containers[^1].Pending.Count : 0, _fixed.Pending.Count, _pageNames.Count, _pageNames.Count > 0 ? _pageNames[^1] : default, _flowName,
        Page(_y), PageAt(Page(_y)), NameChanges.Count);

    private void Restore(Snapshot snapshot)
    {
        _backgrounds.RemoveRange(snapshot.Backgrounds, _backgrounds.Count - snapshot.Backgrounds);
        _content.RemoveRange(snapshot.Content, _content.Count - snapshot.Content);
        _bookmarks.RemoveRange(snapshot.Bookmarks, _bookmarks.Count - snapshot.Bookmarks);
        _lastPage = snapshot.Page;
        _markers.Clear();
        _markers.AddRange(snapshot.Markers);
        _insideMarker = snapshot.Inside;
        _positive = _negative = 0;
        _floats.Truncate(snapshot.Floats);
        snapshot.Container?.Truncate(snapshot.Pending);
        _fixed.Truncate(snapshot.Fixed);
        // Names are only added, or the last one replaced on the same page.
        _pageNames.RemoveRange(snapshot.PageNames, _pageNames.Count - snapshot.PageNames);
        if (snapshot.PageNames > 0)
        {
            _pageNames[^1] = snapshot.LastName;
        }

        _flowName = snapshot.FlowName;
        NameChanges.RemoveRange(snapshot.NameChanges, NameChanges.Count - snapshot.NameChanges);
        // Only the page being filled can have been named since; the pages after it come again with the restored name.
        if (snapshot.CurrentPage < _pages.Count)
        {
            _pages.RemoveRange(snapshot.CurrentPage + 1, _pages.Count - snapshot.CurrentPage - 1);
            _pages[snapshot.CurrentPage] = snapshot.Current;
        }
    }

    /// <summary>Lays out the root box in a page area of width <paramref name="width"/> starting at <paramref name="left"/>.</summary>
    public void Layout(CssBlock root, double left, double width) => Layout([(root, null)], left, width);

    /// <summary>
    /// Lays out the parts of a split box tree one after the other in one flow (step 11c): the first in a page area of width
    /// <paramref name="width"/> starting at <paramref name="left"/>, each other one on a new page of its name in the area of that page.
    /// </summary>
    public void Layout(IReadOnlyList<(CssBlock Root, string? Name)> parts, double left, double width)
    {
        _inline.InlineBlockSize = InlineBlockSize;
        _inline.OuterIntrinsic = OuterIntrinsic;
        _pageLeft = left;
        _pageWidth = width;
        _flows.Add((0, left, width));
        var initial = PushContainer();
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                // The page the part starts on, named as its first box names it.
                ForcedBreak();
                SkipDrawnPages();
                var page = Page(_y);
                var box = _pageBox(page, parts[i].Name);
                (left, width) = (box.Left, box.AreaWidth);
                _flows.Add((page, left, width));
            }

            Block(parts[i].Root, left, width);
            Resolve();
        }

        // The page holds the floats that reach below the content.
        _y = Math.Max(_y, FloatBottom("both"));
        Use(EndPage(_y));

        // Boxes positioned against the first page, then those fixed on every page.
        // shortcut: absolute boxes without a positioned ancestor take the first page's area also in a later part of a split
        // tree, off by the difference of the left margins there; a containing block per part when it matters.
        PopContainer(initial, (_pageLeft, 0, _pageWidth, PageHeight(0)));
        LayoutFixed();
    }

    // The flow's area from a page on: its left edge and width (step 11c, one entry per part of a split tree).
    private readonly List<(int Page, double Left, double Width)> _flows = [];

    /// <summary>The left edge and width of the flow on a page.</summary>
    public (double Left, double Width) Flow(int page)
    {
        var flow = _flows.FindLast(flow => flow.Page <= page);
        return (flow.Left, flow.Width);
    }

    /// <summary>The boxes that started a page of another name, with the name and the area width of that page, in layout order.</summary>
    public List<(CssBlock Box, string? Name, double Width)> NameChanges { get; } = [];

    /// <summary>Moves a page start past the pages already drawn on (a float or absolute box reaching onto them).</summary>
    private void SkipDrawnPages()
    {
        while (_y > Epsilon && Page(_y) <= _lastPage)
        {
            _y = NextPageStart(_y);
        }
    }

    /// <summary>The name of the page each named run of pages starts on (CSS Paged Media §7.1), in page order.</summary>
    private readonly List<(int Page, string? Name)> _pageNames = [];

    // The page name of the box being laid out (its own or its ancestor's), and that of the pages being filled.
    private string? _pageName;
    private string? _flowName;

    /// <summary>The name of each page (lower case), null for an unnamed one.</summary>
    public string?[] PageNames()
    {
        var names = new string?[PageCount];
        var next = 0;
        string? name = null;
        for (var page = 0; page < names.Length; page++)
        {
            while (next < _pageNames.Count && _pageNames[next].Page <= page)
            {
                name = _pageNames[next++].Name;
            }

            names[page] = name;
        }

        return names;
    }

    /// <summary>
    /// The page name a box starts with (css-page-3 §7.1): its own, else that of its first child in the flow (a top caption
    /// of a table), so a wrapper with padding around a named first child does not stay behind on the page before.
    /// </summary>
    internal static string? StartName(CssBlock box)
    {
        for (var current = box; current is not null;)
        {
            if (current.Style.Page is { } name)
            {
                return name;
            }

            current = current.Table is { } table ? table.Captions.FirstOrDefault(caption => !caption.Style.CaptionBottom)
                : current.Inlines is null ? current.Children.FirstOrDefault(child => !child.Style.OutOfFlow && child.Style.Float == "none") : null;
        }

        return null;
    }

    /// <summary>A box in the flow whose page name differs from that of the pages being filled starts a page of that name.</summary>
    /// <param name="box">The box.</param>
    /// <param name="name">The name the box starts with: its first page is named so.</param>
    /// <param name="own">The name of the box itself, which the boxes in it take unless they have their own.</param>
    private void NamePage(CssBlock box, string? name, string? own)
    {
        _pageName = own;
        if (name == _flowName)
        {
            return;
        }

        // A float or absolute box from before may already reach onto the next page: the named page starts after it.
        ForcedBreak();
        SkipDrawnPages();
        _flowName = name;
        var page = Page(_y);
        NameChanges.Add((box, name, _pageBox(page, name).AreaWidth));
        if (_pageNames.Count > 0 && _pageNames[^1].Page >= page)
        {
            _pageNames[^1] = (page, name);
        }
        else
        {
            _pageNames.Add((page, name));
        }

        // The page takes the paper of its name; the pages after it, looked at ahead, come again.
        if (EnsurePage(page) < _pages.Count)
        {
            _pages.RemoveRange(page + 1, _pages.Count - page - 1);
            _pages[page] = (_pages[page].Start, _pageBox(page, name));
        }
    }

    /// <summary>
    /// The named destination of a box with an id and its string-set assignments, where the box starts. An assignment of a
    /// box that starts its page stands at the top of the page area; those of a repeated table header are not taken again.
    /// </summary>
    private void Anchor(CssBlock box, double top, bool? startsPage = null)
    {
        if (box.Id is not { Length: > 0 } && box.Strings is null)
        {
            return;
        }

        var page = Page(top);
        Use(page);
        if (box.Id is { Length: > 0 } id)
        {
            _bookmarks.Add((page, id, PaperY(top, page), null));
        }

        if (_repeating == 0)
        {
            foreach (var set in box.Strings ?? [])
            {
                _bookmarks.Add((page, set.Name, startsPage ?? AtPageStart(top) ? PageBox(page).Top : PaperY(top, page), set));
            }
        }
    }

    /// <summary>
    /// The index of a page, its pages before it laid out (with the name of the pages being filled) when they are not yet.
    /// Beyond the page limit no page is kept: those after it repeat the last one, and placing anything there fails (<see cref="Use"/>).
    /// </summary>
    private int EnsurePage(int page)
    {
        while (_pages.Count <= page && _pages.Count <= ResourceLimits.Default.MaxPages)
        {
            var (start, box) = _pages[^1];
            _pages.Add((start + box.AreaHeight, _pageBox(_pages.Count, _flowName)));
        }

        return page;
    }

    private (double Start, CssPageBox Box) PageAt(int page)
    {
        if (EnsurePage(page) < _pages.Count)
        {
            return _pages[page];
        }

        var (start, box) = _pages[^1];
        return (start + (page - _pages.Count + 1) * box.AreaHeight, box);
    }

    private double PageStart(int page) => PageAt(page).Start;

    private double PageHeight(int page) => PageAt(page).Box.AreaHeight;

    /// <summary>The page a flow position is on: the last one starting at or before it.</summary>
    private int Page(double y)
    {
        if (!(y + Epsilon >= 0))
        {
            return 0;
        }

        while (_pages.Count <= ResourceLimits.Default.MaxPages && _pages[^1].Start + _pages[^1].Box.AreaHeight <= y + Epsilon)
        {
            EnsurePage(_pages.Count);
        }

        var (lastStart, lastBox) = _pages[^1];
        if (lastStart + lastBox.AreaHeight <= y + Epsilon)
        {
            return _pages.Count - 1 + (int)Math.Min(int.MaxValue / 2, Math.Floor((y + Epsilon - lastStart) / lastBox.AreaHeight));
        }

        var (low, high) = (0, _pages.Count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_pages[middle].Start <= y + Epsilon)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    /// <summary>The page an end position belongs to: one that falls on a page break ends the page before it.</summary>
    private int EndPage(double y) => Page(y - 2 * Epsilon);

    private bool AtPageStart(double y) => y - PageStart(Page(y)) < Epsilon;

    private double NextPageStart(double y) => PageStart(Page(y) + 1);

    /// <summary>Whether a height fits on the page after the one a flow position is on (where it moves to).</summary>
    private bool FitsNextPage(double height, double y) => height <= PageHeight(Page(y) + 1);

    /// <summary>The height on the paper (from its top) of a flow position on its page.</summary>
    private double PaperY(double y, int page) => PageBox(page).Top + (y - PageStart(page));

    /// <summary>The PDF y (from the bottom of the paper) of a flow position on its page.</summary>
    private double PdfY(double y, int page) => PageBox(page).Height - PaperY(y, page);

    private void Use(int page)
    {
        if (page > _lastPage)
        {
            if (page >= ResourceLimits.Default.MaxPages)
            {
                throw new DocumentValidationException("The HTML document lays out to too many pages.", "html");
            }

            _lastPage = page;
        }
    }

    private List<CssOperation> Slot()
    {
        var slot = new List<CssOperation>();
        _backgrounds.Add((_layer, _stack, _clip, slot));
        return slot;
    }

    private void Draw(int page, Action<PdfPageRenderer, PdfImageManager> draw)
    {
        if (_repeating > 0)
        {
            // A repeated table header is a pagination artifact: its content is tagged once, where it first stands.
            var repeated = draw;
            draw = (renderer, images) =>
            {
                renderer.BeginArtifact();
                repeated(renderer, images);
                renderer.EndArtifact();
            };
        }

        Use(page);
        _content.Add(new CssOperation(page, draw, _stack, _clip));
    }

    private void Margin(double margin)
    {
        if (margin >= 0)
        {
            _positive = Math.Max(_positive, margin);
        }
        else
        {
            _negative = Math.Min(_negative, margin);
        }
    }

    /// <summary>
    /// Places the collapsed margins: the boxes waiting for their top get it. A margin that reaches over a page break
    /// ends there, so the content after it starts at the top of the next page.
    /// </summary>
    private List<Frame> Resolve()
    {
        var before = _y;
        var after = before + _positive + _negative;
        var pageStart = PageStart(Page(before));
        if (after < pageStart)
        {
            after = pageStart;
        }
        else if (Page(after) > Page(before) && !AtPageStart(after))
        {
            after = NextPageStart(before);
        }

        _y = after;
        _positive = _negative = 0;
        var placed = new List<Frame>(_waiting);
        foreach (var frame in _waiting)
        {
            frame.Top = _y;
        }

        _waiting.Clear();
        return placed;
    }

    /// <summary>Starts a new page, dropping the margins before the break.</summary>
    private void ForcedBreak()
    {
        _breakPending = false;
        if (_y <= Epsilon)
        {
            return;
        }

        if (!AtPageStart(_y))
        {
            _y = NextPageStart(_y);
        }

        _positive = _negative = 0;
    }

    private void FlowBlock(CssBlock box, double containingLeft, double containingWidth)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var style = box.Style;
        if (ForcedBreaks && (_breakPending || Breaks(box).Before))
        {
            ForcedBreak();
        }

        if (style.Clear != "none" && FloatBottom(style.Clear) > _y + Epsilon)
        {
            // Clearance: the box starts below the floats (shortcut: its top margin is taken into the clearance).
            Resolve();
            _y = Math.Max(_y, FloatBottom(style.Clear));
        }

        (double Left, double Width)? room = null;
        if ((box.Table is not null || box.Image is not null || style.OwnContext) && FloatBottom("both") > _y + Math.Max(0, _positive) + Epsilon)
        {
            // A table, picture or box with its own context does not overlap floats: it stands beside them or below.
            Resolve();
            room = (containingLeft, containingWidth);
            (containingLeft, containingWidth) = Beside(Needed(box, containingWidth), containingLeft, containingWidth);
        }

        if (box.Table is not null)
        {
            Table(box, containingLeft, containingWidth, room);
            return;
        }

        // Horizontal: CSS 2.1 §10.3.3, and §10.3.4 for a replaced element.
        var borderLeft = style.Border[3].Used;
        var borderRight = style.Border[1].Used;
        var borderTop = style.Border[0].Used;
        var borderBottom = style.Border[2].Used;
        var paddingLeft = style.Padding[3].Resolve(containingWidth);
        var paddingRight = style.Padding[1].Resolve(containingWidth);
        var paddingTop = style.Padding[0].Resolve(containingWidth);
        var paddingBottom = style.Padding[2].Resolve(containingWidth);
        var frame = Horizontal(box, containingWidth, PageHeight(Page(_y)) - borderTop - borderBottom - paddingTop - paddingBottom, borderLeft + borderRight + paddingLeft + paddingRight, out var marginLeft, out var contentWidth, out var imageHeight);
        var borderBoxLeft = containingLeft + marginLeft;
        var contentLeft = borderBoxLeft + borderLeft + paddingLeft;
        var borderBoxWidth = contentWidth + borderLeft + borderRight + paddingLeft + paddingRight;

        // Vertical start: the top margin collapses with the margins before it unless a border or padding stands between.
        var flowBefore = _y;
        Margin(style.Margin[0].Resolve(containingWidth));
        var hasTopEdge = borderTop > 0 || paddingTop > 0 || box.Image is not null || box.Continued;
        if (box.Image is not null)
        {
            // A replaced box does not break: it moves to the next page whole.
            Resolve();
            var total = borderTop + paddingTop + imageHeight + paddingBottom + borderBottom;
            if (FitsNextPage(total, _y) && Page(_y) != EndPage(_y + total) && !AtPageStart(_y))
            {
                _y = NextPageStart(_y);
            }

            frame.Top = _y;
        }
        else if (style.AvoidBreakInside || hasTopEdge)
        {
            // shortcut: a box that avoids breaks inside resolves its top margin first, so its first child's margin no longer collapses through it.
            Resolve();
            frame.Top = _y;
        }
        else
        {
            _waiting.Add(frame);
        }

        var start = Save();
        var slot = Slot();
        Mark(box.Marker, contentLeft);

        // overflow other than visible clips what is inside to the padding box.
        var clips = style.Overflow != "visible" && box.Image is null;
        var outerClip = _clip;
        var lastPage = _lastPage;
        _clip = clips ? NewClip() : _clip;
        if (clips && style.Relative)
        {
            _containers[^1].Clip = _clip;
        }

        BoxContent(box, contentLeft, contentWidth, imageHeight, hasTopEdge ? borderTop + paddingTop : 0);
        var bottom = Close(box, frame, hasTopEdge, borderTop + paddingTop, borderBottom + paddingBottom, containingWidth);

        if (style.AvoidBreakInside && frame.Top is { } top && Page(top) != EndPage(bottom) && FitsNextPage(bottom - top, top) && !AtPageStart(top))
        {
            // Laid out again from the top of the next page.
            Restore(start);
            _y = NextPageStart(top);
            frame.Top = _y;
            _clip = outerClip;
            slot = Slot();
            Mark(box.Marker, contentLeft);

            _clip = clips ? NewClip() : _clip;
            if (clips && style.Relative)
            {
                _containers[^1].Clip = _clip;
            }

            BoxContent(box, contentLeft, contentWidth, imageHeight, hasTopEdge ? borderTop + paddingTop : 0);
            bottom = Close(box, frame, hasTopEdge, borderTop + paddingTop, borderBottom + paddingBottom, containingWidth);
        }

        if (box.Marker is { } own && (_markers.RemoveAll(item => ReferenceEquals(item.Marker, own)) > 0 || ReferenceEquals(_insideMarker, own)))
        {
            // A list item without a line: its marker stands at its top.
            _insideMarker = ReferenceEquals(_insideMarker, own) ? null : _insideMarker;
            DrawMarker(own, contentLeft, frame.Top!.Value + _inline.Strut(own.Style).Top);
        }

        if (frame.Top is { } anchorTop)
        {
            // Nothing but margins before it on its page: it starts the page (for string(name, start)).
            Anchor(box, anchorTop, AtPageStart(flowBefore) || Page(anchorTop) > Page(flowBefore));
        }

        _paddingBox = (borderBoxLeft + borderLeft, frame.Top!.Value + borderTop, borderBoxWidth - borderLeft - borderRight, bottom - borderBottom);
        if (clips)
        {
            SetClip(_clip, _paddingBox);
            _clip = outerClip;
            DropClippedPages(lastPage, bottom);
        }

        Paint(slot, style, borderBoxLeft, frame.Top!.Value, borderBoxWidth, bottom);
        if (ForcedBreaks && (style.FlexContainer ? Breaks(box).After : style.BreakAfter == CssBreak.Page))
        {
            _breakPending = true;
        }
    }

    /// <summary>
    /// A list item's marker waits for the first line inside the item: an outside marker beside it (the markers of items
    /// that start with another item all stand at that line), an inside marker opening it.
    /// </summary>
    private void Mark(CssMarker? marker, double contentLeft)
    {
        if (marker is { Inside: true })
        {
            _insideMarker = marker;
        }
        else if (marker is not null)
        {
            _markers.Add((marker, contentLeft));
        }
    }

    /// <summary>The used width, horizontal margins and, for a replaced element, height of a box.</summary>
    private static Frame Horizontal(CssBlock box, double containingWidth, double pageHeight, double edges, out double marginLeft, out double contentWidth, out double imageHeight)
    {
        var style = box.Style;
        var left = style.Margin[3];
        var right = style.Margin[1];
        imageHeight = 0;
        double? width = null;
        if (box.Image is { } image)
        {
            (var imageWidth, imageHeight) = CssImageSize.Resolve(image, style, containingWidth, pageHeight);
            width = imageWidth;
        }
        else if (!style.Width.IsAuto)
        {
            width = style.Width.Resolve(containingWidth) - (style.BorderBox ? edges : 0);
        }

        if (width is { } fixedWidth)
        {
            var max = style.MaxWidth.IsNone ? double.PositiveInfinity : style.MaxWidth.Resolve(containingWidth) - (style.BorderBox ? edges : 0);
            var min = style.MinWidth.Resolve(containingWidth) - (style.BorderBox ? edges : 0);
            width = Math.Max(Math.Min(fixedWidth, max), min);
        }

        if (width is null)
        {
            marginLeft = left.Resolve(containingWidth);
            var auto = containingWidth - marginLeft - right.Resolve(containingWidth) - edges;
            var max = style.MaxWidth.IsNone ? double.PositiveInfinity : style.MaxWidth.Resolve(containingWidth) - (style.BorderBox ? edges : 0);
            var min = style.MinWidth.Resolve(containingWidth) - (style.BorderBox ? edges : 0);
            contentWidth = Math.Max(0, Math.Max(Math.Min(auto, max), min));
            if (contentWidth < auto && (left.IsAuto || right.IsAuto))
            {
                width = contentWidth;
            }
            else
            {
                return new Frame();
            }
        }

        contentWidth = Math.Max(0, width.Value);
        var free = containingWidth - contentWidth - edges;
        marginLeft = (left.IsAuto, right.IsAuto) switch
        {
            (true, true) => Math.Max(0, free / 2),
            (true, false) => Math.Max(0, free - right.Resolve(containingWidth)),
            _ => left.Resolve(containingWidth),
        };
        return new Frame();
    }

    private void BoxContent(CssBlock box, double contentLeft, double contentWidth, double imageHeight, double topEdge)
    {
        if (box.Style.OwnContext)
        {
            OwnContext(box, contentLeft, contentWidth, imageHeight, topEdge);
        }
        else
        {
            Content(box, contentLeft, contentWidth, imageHeight, topEdge);
        }
    }

    private void Content(CssBlock box, double contentLeft, double contentWidth, double imageHeight, double topEdge)
    {
        _y += topEdge;
        if (box.Image is { } image)
        {
            var top = _y;
            var page = Page(top);
            var (x, bottom) = (contentLeft, PdfY(top + imageHeight, page));
            DrawImage(page, image, x, bottom, contentWidth, imageHeight, box.Tag);
            _y = top + imageHeight;
        }
        else if (box.Inlines is { } inlines)
        {
            Lines(box, contentLeft, contentWidth);
        }
        else if (box.Style.FlexContainer)
        {
            Flex(box, contentLeft, contentWidth);
        }
        else
        {
            foreach (var child in box.Children)
            {
                Block(child, contentLeft, contentWidth);
            }
        }
    }

    /// <summary>Ends a box: its height, padding and border at the bottom, and the margin that follows it. Returns the bottom of its border box.</summary>
    private double Close(CssBlock box, Frame frame, bool hasTopEdge, double topEdge, double bottomEdge, double containingWidth)
    {
        var style = box.Style;
        // A replaced box is as high as its picture, which already took the CSS height into account.
        var sized = box.Image is null;
        double? height = sized && style.Height is { Kind: CssLengthKind.Points } fixedHeight ? fixedHeight.Value - (style.BorderBox ? topEdge + bottomEdge : 0) : null;
        var minHeight = sized && style.MinHeight.Kind == CssLengthKind.Points ? style.MinHeight.Value - (style.BorderBox ? topEdge + bottomEdge : 0) : 0;
        var maxHeight = sized && style.MaxHeight.Kind == CssLengthKind.Points ? style.MaxHeight.Value - (style.BorderBox ? topEdge + bottomEdge : 0) : double.PositiveInfinity;
        var hasBottomEdge = bottomEdge > 0 || height > 0 || minHeight > 0;
        var empty = false;
        if (frame.Top is null)
        {
            if (hasBottomEdge)
            {
                Resolve();
            }
            else
            {
                // An empty box: its margins collapse through it.
                _waiting.Remove(frame);
                frame.Top = _y + _positive + _negative;
                empty = true;
            }
        }
        else if (hasBottomEdge)
        {
            Resolve();
        }

        var contentTop = frame.Top!.Value + (hasTopEdge ? topEdge : 0);
        var contentHeight = Math.Max(0, _y - contentTop);
        if (height is { } fixedContent)
        {
            contentHeight = Math.Max(0, fixedContent);
        }

        contentHeight = Math.Max(Math.Min(contentHeight, maxHeight), minHeight);
        if (!empty && (hasBottomEdge || height is not null || contentHeight < _y - contentTop))
        {
            _y = contentTop + contentHeight + bottomEdge;
        }

        Use(EndPage(_y));
        Margin(style.Margin[2].Resolve(containingWidth));
        return _y;
    }

    private void Lines(CssBlock box, double contentLeft, double contentWidth)
    {
        if (CssInlineLayout.HasFloats(box) || FloatBottom("both") > _y + Math.Max(0, _positive) + Epsilon)
        {
            FloatLines(box, contentLeft, contentWidth);
            return;
        }

        var inside = _insideMarker;
        var lines = _inline.Lines(box, contentWidth, inside, _cancellationToken);
        if (lines.Count > 0)
        {
            _insideMarker = null;
        }

        if (lines.Count == 0)
        {
            return;
        }

        var placedFrames = Resolve();
        var start = _y;
        var positions = Positions(lines, box.Style);
        if (positions[0] > start + Epsilon)
        {
            // The first line moved to the next page; the boxes that start with it move along.
            foreach (var frame in placedFrames)
            {
                frame.Top = positions[0];
            }
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var top = positions[i];
            var page = Page(top);
            var baseline = top + line.Top;
            foreach (var (outside, markerX) in _markers)
            {
                DrawMarker(outside, markerX, baseline);
            }

            _markers.Clear();

            DrawLine(line, page, contentLeft, baseline);
        }

        _y = positions[^1] + lines[^1].Height;
    }

    /// <summary>The tops of the lines in the flow: a line that would cross a page break starts the next page, keeping orphans and widows.</summary>
    private double[] Positions(List<CssLine> lines, CssStyle style)
    {
        var positions = new double[lines.Count];
        var y = _y;
        var firstOnPage = 0;
        var startedAtTop = AtPageStart(y);
        var i = 0;
        while (i < lines.Count)
        {
            var height = lines[i].Height;
            var moves = FitsNextPage(height, y) && Page(y) != EndPage(y + height) && !AtPageStart(y);

            // A line that starts a page exactly where the one before ended is a break as well.
            var falls = !moves && i > firstOnPage && AtPageStart(y) && Page(y) > Page(positions[i - 1]);
            if (moves || falls)
            {
                var breakAt = i;
                if (firstOnPage == 0 && !startedAtTop && i < style.Orphans)
                {
                    breakAt = 0;
                }
                else if (lines.Count - i < style.Widows)
                {
                    var earlier = lines.Count - style.Widows;
                    if (earlier > firstOnPage && (firstOnPage > 0 || startedAtTop || earlier >= style.Orphans))
                    {
                        breakAt = earlier;
                    }
                }

                firstOnPage = breakAt;
                startedAtTop = true;
                if (breakAt < i || moves)
                {
                    y = NextPageStart(breakAt < i ? positions[breakAt] : y);
                    i = breakAt;
                    continue;
                }
            }

            positions[i] = y;
            y += height;
            i++;
        }

        return positions;
    }

    private void DrawLine(CssLine line, int page, double contentLeft, double baseline)
    {
        var x = contentLeft + line.Left;
        foreach (var atom in line.Atoms)
        {
            atom.X = x;
            x += atom.Width + atom.Extra;
        }

        var pdfBaseline = PdfY(baseline, page);
        var hidden = line.Atoms.Count > 0 && line.Atoms.All(atom => atom.Style.Hidden);

        // Backgrounds of inline elements behind the text, the outer element first.
        var spans = new List<(CssSpan Span, double Left, double Right, PdfTag? Link)>();
        var indexes = new Dictionary<CssSpan, int>(ReferenceEqualityComparer.Instance);
        foreach (var atom in line.Atoms)
        {
            for (var span = atom.Span; span is not null; span = span.Parent)
            {
                var right = atom.X + atom.Width + (atom.Kind == CssAtomKind.Space ? atom.Extra : 0);
                if (!indexes.TryGetValue(span, out var index))
                {
                    // The link element of this line's part of a link: that of its first atom here (a link split by a block has one in each).
                    var link = atom.Tag;
                    while (link is not null && link.Role != "Link")
                    {
                        link = link.Parent;
                    }

                    indexes[span] = spans.Count;
                    spans.Add((span, atom.X, right, link));
                }
                else
                {
                    spans[index] = (span, Math.Min(spans[index].Left, atom.X), Math.Max(spans[index].Right, right), spans[index].Link);
                }
            }
        }

        // A trailing space does not stretch a background or link.
        var lastContent = line.Atoms.FindLastIndex(atom => atom.Kind is not (CssAtomKind.Space or CssAtomKind.Anchor));
        var contentRight = lastContent >= 0 ? line.Atoms[lastContent].X + line.Atoms[lastContent].Width : x;
        foreach (var (span, left, right, linkTag) in spans.OrderBy(item => item.Span.Depth))
        {
            var spanRight = Math.Min(right, contentRight);
            if (spanRight <= left)
            {
                continue;
            }

            if (span.Style.Background is { } background && !span.Style.Hidden)
            {
                var font = _fonts.Handle(span.Style);
                var ascent = font.Metrics.AscentEm * span.Style.FontSize;
                var descent = font.Metrics.DescentEm * span.Style.FontSize;
                var bottom = pdfBaseline + span.Style.BaselineShift - descent;
                Draw(page, (renderer, _) =>
                {
                    renderer.BeginArtifact();
                    renderer.FillRectangle(left, bottom, spanRight - left, ascent + descent, background);
                    renderer.EndArtifact();
                });
            }

            if (span.Link is { } link && (span.Parent is null || span.Parent.Link != link))
            {
                var size = span.Style.FontSize;
                Draw(page, (renderer, _) => renderer.AddLinkAnnotation(link, left, spanRight, pdfBaseline, size, linkTag));
            }
        }

        foreach (var atom in line.Atoms)
        {
            if (atom.Kind == CssAtomKind.Anchor && (atom.Set is null || _repeating == 0))
            {
                _bookmarks.Add((page, atom.Text, PageBox(page).Height - pdfBaseline - line.Top, atom.Set));
            }
            else if (atom.Kind == CssAtomKind.Image && !atom.Style.Hidden)
            {
                DrawImage(page, atom.Image!, atom.X, pdfBaseline + atom.Style.BaselineShift, atom.Width, atom.ImageHeight, atom.Tag);
            }
            else if (atom.Kind == CssAtomKind.Bullet && !atom.Style.Hidden)
            {
                DrawBullet(page, atom.Text, atom.Style, atom.X, pdfBaseline);
            }
            else if (atom.Kind == CssAtomKind.InlineBlock && _measuring == 0)
            {
                LayoutInlineBlock(atom, baseline);
            }
        }

        if (!hidden)
        {
            DrawText(line, page, pdfBaseline);
        }

        _firstBaseline ??= baseline;
        _lastBaseline = baseline;
    }

    /// <summary>The words and spaces of a line as runs of one style, with their decorations.</summary>
    private void DrawText(CssLine line, int page, double pdfBaseline)
    {
        var end = line.Atoms.FindLastIndex(atom => atom.Kind != CssAtomKind.Space && atom.Kind != CssAtomKind.Anchor);
        var i = 0;
        while (i <= end)
        {
            var atom = line.Atoms[i];
            if (atom.Kind is not (CssAtomKind.Word or CssAtomKind.Space) || atom.Style.Hidden)
            {
                i++;
                continue;
            }

            // A run: atoms of the same style up to a justified space or one widened by word-spacing, which ends it (drawn, so
            // extracted text keeps the space; the PDF's word spacing does not reach the two-byte codes of embedded fonts).
            var text = new System.Text.StringBuilder(atom.Text);
            var j = i + 1;
            while (j <= end && line.Atoms[j].Kind is CssAtomKind.Word or CssAtomKind.Space && ReferenceEquals(line.Atoms[j].Style, atom.Style)
                && ReferenceEquals(line.Atoms[j].Tag, atom.Tag) && line.Atoms[j - 1].Extra == 0 && !(line.Atoms[j - 1].Kind == CssAtomKind.Space && atom.Style.WordSpacing != 0))
            {
                text.Append(line.Atoms[j].Text);
                j++;
            }

            var last = line.Atoms[j - 1];
            var (x, right) = (atom.X, last.X + last.Width);
            var style = atom.Style;
            var font = atom.Font!;
            var content = text.ToString();
            var baseline = pdfBaseline + style.BaselineShift;
            var color = style.Color;
            var spacing = style.LetterSpacing;
            if (content.Trim().Length > 0)
            {
                // The measuring handle has no resource on the page: the page's own catalog draws.
                var canvasFont = _fonts.CanvasFont(style);
                var (tag, key) = (atom.Tag, atom.Key);
                Draw(page, (renderer, _) =>
                {
                    Begin(renderer, tag, key);
                    renderer.WriteLine(renderer.Fonts.GetFont(canvasFont.Family, canvasFont.Bold, canvasFont.Italic), content, style.FontSize, color, x, baseline, spacing);
                    End(renderer, tag);
                });
            }

            Decorate(page, style, font, x, right + (last.Kind == CssAtomKind.Space ? last.Extra : 0), baseline);
            i = j;
        }
    }

    private void Decorate(int page, CssStyle style, PdfFontHandle font, double left, double right, double baseline)
    {
        if (style.Decorations == CssDecoration.None || right <= left)
        {
            return;
        }

        var size = style.FontSize;
        var thickness = Math.Max(size * 0.05, 0.5);
        var color = style.Color;
        if (style.Decorations.HasFlag(CssDecoration.Underline))
        {
            Draw(page, (renderer, _) => Artifact(renderer, () => renderer.DrawRule(color, left, right, baseline - size * 0.1, thickness, TextUnderlineStyle.Single)));
        }

        if (style.Decorations.HasFlag(CssDecoration.LineThrough))
        {
            Draw(page, (renderer, _) => Artifact(renderer, () => renderer.DrawRule(color, left, right, baseline + size * 0.3, thickness, TextUnderlineStyle.Single)));
        }

        if (style.Decorations.HasFlag(CssDecoration.Overline))
        {
            var ascent = font.Metrics.AscentEm * size;
            Draw(page, (renderer, _) => Artifact(renderer, () => renderer.DrawRule(color, left, right, baseline + ascent, thickness, TextUnderlineStyle.Single)));
        }
    }

    /// <summary>A picture: the content of its figure element, or an artifact without one (an empty <c>alt</c>).</summary>
    private void DrawImage(int page, CssImage image, double x, double bottom, double width, double height, PdfTag? tag)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var warn = _warn;
        Draw(page, (renderer, images) =>
        {
            Begin(renderer, tag, tag?.Key ?? 0);
            if (image.Type == ImageMediaType.Svg)
            {
                PdfCanvasPage.DrawSvg(renderer, image.Data, x, bottom, width, height, message => warn("HTML to PDF: " + message));
            }
            else
            {
                var handle = images.GetImage(new ImageBlock(image.Data, image.Type));
                renderer.DrawImage(handle.ResourceName, width, height, x, bottom);
            }

            End(renderer, tag);
        });
    }

    /// <summary>A drawing that is no content (a decoration).</summary>
    private static void Artifact(PdfPageRenderer renderer, Action draw)
    {
        renderer.BeginArtifact();
        draw();
        renderer.EndArtifact();
    }

    /// <summary>Starts the drawing of content: marked as its element's, or as an artifact without one.</summary>
    private static void Begin(PdfPageRenderer renderer, PdfTag? tag, long key)
    {
        if (tag is null)
        {
            renderer.BeginArtifact();
        }
        else
        {
            renderer.BeginTagged(tag, key);
        }
    }

    private static void End(PdfPageRenderer renderer, PdfTag? tag)
    {
        if (tag is null)
        {
            renderer.EndArtifact();
        }
        else
        {
            renderer.EndTagged();
        }
    }

    /// <summary>An outside marker: a bullet left of the first line, or the marker text ending at the content edge.</summary>
    private void DrawMarker(CssMarker marker, double contentLeft, double baseline)
    {
        if (marker.Style.Hidden)
        {
            return;
        }

        var page = EndPage(baseline);
        var pdfBaseline = PdfY(baseline, page);
        var style = marker.Style;
        var font = _fonts.Handle(style);
        var space = font.Measure(" ", style.FontSize);
        if (CssMarkers.IsBullet(marker.Type))
        {
            DrawBullet(page, marker.Type, style, contentLeft - space - style.FontSize * 0.55, pdfBaseline);
            return;
        }

        // The marker ends one space before the content; the space is drawn so extracted text keeps it.
        var text = CssMarkers.Text(marker.Type, marker.Ordinal);
        var x = contentLeft - space - font.Measure(text, style.FontSize);
        var color = style.Color;
        var canvasFont = _fonts.CanvasFont(style);
        var tag = marker.Tag;
        Draw(page, (renderer, _) =>
        {
            Begin(renderer, tag, tag?.Key ?? 0);
            renderer.WriteLine(renderer.Fonts.GetFont(canvasFont.Family, canvasFont.Bold, canvasFont.Italic), text + " ", style.FontSize, color, x, pdfBaseline);
            End(renderer, tag);
        });
    }

    private void DrawBullet(int page, string type, CssStyle style, double left, double pdfBaseline)
    {
        var size = style.FontSize * 0.35;
        var bottom = pdfBaseline + style.FontSize * 0.3 - size / 2;
        var color = style.Color;
        Draw(page, (renderer, _) =>
        {
            renderer.BeginArtifact();
            switch (type)
            {
                case "square":
                    renderer.FillRectangle(left, bottom, size, size, color);
                    break;
                case "circle":
                    renderer.StrokeRoundedRectangle(left + size * 0.08, bottom + size * 0.08, size * 0.84, size * 0.84, size, size * 0.16, color);
                    break;
                default:
                    renderer.FillRoundedRectangle(left, bottom, size, size, size / 2, color);
                    break;
            }

            renderer.EndArtifact();
        });
    }

    /// <summary>The background and borders of a box, slice by slice over the pages it covers.</summary>
    private void Paint(List<CssOperation> slot, CssStyle style, double left, double top, double width, double bottom)
    {
        var hasBorder = style.Border.Any(side => side.Visible);
        if (style.Hidden || (style.Background is null && !hasBorder) || width <= 0 || bottom - top <= Epsilon && !hasBorder)
        {
            return;
        }

        var first = Page(top);
        var last = Math.Max(first, EndPage(bottom));
        for (var page = first; page <= last; page++)
        {
            Use(page);
            var sliceTop = Math.Max(top, PageStart(page));
            var sliceBottom = Math.Min(bottom, PageStart(page + 1));
            var (pdfTop, pdfBottom) = (PdfY(sliceTop, page), PdfY(sliceBottom, page));
            var whole = first == last;
            var radius = whole ? style.BorderRadius : 0;
            var drawTop = page == first;
            var drawBottom = page == last;
            var x = left;
            if (style.Background is { } background)
            {
                slot.Add(new CssOperation(page, (renderer, _) =>
                {
                    renderer.BeginArtifact();
                    renderer.FillRoundedRectangle(x, pdfBottom, width, pdfTop - pdfBottom, radius, background);
                    renderer.EndArtifact();
                }));
            }

            if (hasBorder)
            {
                var borders = style.Border.ToArray();
                slot.Add(new CssOperation(page, (renderer, _) => Borders(renderer, borders, x, pdfBottom, width, pdfTop - pdfBottom, radius, drawTop, drawBottom)));
            }
        }
    }

    private static void Borders(PdfPageRenderer renderer, CssBorder[] borders, double x, double y, double width, double height, double radius, bool top, bool bottom)
    {
        renderer.BeginArtifact();
        var uniform = borders.All(side => side == borders[0]) && top && bottom;
        if (uniform && radius > 0 && borders[0].Style == CssBorderStyle.Solid)
        {
            var w = borders[0].Used;
            renderer.StrokeRoundedRectangle(x + w / 2, y + w / 2, width - w, height - w, Math.Max(0, radius - w / 2), w, borders[0].Color ?? Color.Black);
            renderer.EndArtifact();
            return;
        }

        // Top, right, bottom, left as bands inside the border box.
        Side(renderer, borders[0], top, x, y + height - borders[0].Used, width, borders[0].Used, horizontal: true);
        Side(renderer, borders[1], true, x + width - borders[1].Used, y, borders[1].Used, height, horizontal: false);
        Side(renderer, borders[2], bottom, x, y, width, borders[2].Used, horizontal: true);
        Side(renderer, borders[3], true, x, y, borders[3].Used, height, horizontal: false);
        renderer.EndArtifact();
    }

    private static void Side(PdfPageRenderer renderer, CssBorder border, bool draw, double x, double y, double width, double height, bool horizontal)
    {
        if (!draw || !border.Visible || width <= 0 || height <= 0)
        {
            return;
        }

        var color = border.Color ?? Color.Black;
        switch (border.Style)
        {
            case CssBorderStyle.Dashed or CssBorderStyle.Dotted:
                var style = border.Style == CssBorderStyle.Dashed ? TextUnderlineStyle.Dashed : TextUnderlineStyle.Dotted;
                if (horizontal)
                {
                    renderer.DrawLine(x, y + height / 2, x + width, y + height / 2, color, height, style);
                }
                else
                {
                    renderer.DrawLine(x + width / 2, y, x + width / 2, y + height, color, width, style);
                }

                break;
            case CssBorderStyle.Double when border.Used >= 3 * CssValues.Pixel:
                if (horizontal)
                {
                    renderer.FillRectangle(x, y, width, height / 3, color);
                    renderer.FillRectangle(x, y + height * 2 / 3, width, height / 3, color);
                }
                else
                {
                    renderer.FillRectangle(x, y, width / 3, height, color);
                    renderer.FillRectangle(x + width * 2 / 3, y, width / 3, height, color);
                }

                break;
            default:
                renderer.FillRectangle(x, y, width, height, color);
                break;
        }
    }

    /// <summary>The background of the root or body element covers every page (CSS 2.1 §14.2, as a PDF converter prints backgrounds).</summary>
    public void PaintCanvas(Color background)
    {
        var slot = new List<CssOperation>();
        for (var page = 0; page <= _lastPage; page++)
        {
            // The whole paper, against the move of the page's drawings to its left margin.
            var paper = PageBox(page);
            var x = Flow(page).Left - paper.Left;
            slot.Add(new CssOperation(page, (renderer, _) =>
            {
                renderer.BeginArtifact();
                renderer.FillRectangle(x, 0, paper.Width, paper.Height, background);
                renderer.EndArtifact();
            }));
        }

        _canvas.AddRange(slot);
    }
}
