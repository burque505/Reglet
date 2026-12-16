namespace Reglet;

/// <summary>
/// Positioning of step 10d (CSS 2.1 §9.3, §9.6, §9.9, §10.3.7, §10.6.4, §11.1.1, Appendix E): a relatively positioned box
/// is laid out in the flow and its drawings moved on their page; absolute boxes are taken out of the flow and laid out
/// once their containing block (the nearest positioned ancestor, else the first page) is closed; fixed boxes are laid out
/// against the page area and drawn on every page. Every positioned box is a stacking context (shortcut: also with
/// <c>z-index: auto</c>), painted by <c>z-index</c> and tree order; <c>overflow</c> other than visible clips its content.
/// Offsets and clips are kept per stacking context and clip and applied to each drawing once, when the page is painted.
/// </summary>
internal sealed partial class CssLayout
{
    /// <summary>A stacking context: the one it stands in, its <c>z-index</c>, the order of its box in the tree, and its offset.</summary>
    private sealed class StackContext(int parent, int z, int order)
    {
        public int Parent { get; } = parent;

        public int Z { get; } = z;

        public int Order { get; } = order;

        public double Dx { get; set; }

        public double Dy { get; set; }
    }

    /// <summary>A clip: the one it stands in, the stacking context of its box (whose offset it follows) and its padding box in flow coordinates.</summary>
    private sealed class ClipArea(int parent, int stack)
    {
        public int Parent { get; } = parent;

        public int Stack { get; } = stack;

        public (double Left, double Top, double Width, double Bottom) Box { get; set; }
    }

    /// <summary>A containing block for absolute boxes: the boxes waiting for it, with their static positions and reserved stacking contexts.</summary>
    private sealed class Container
    {
        /// <summary>The clip inside the box (its own, with <c>overflow</c> other than visible): its absolute boxes are clipped by it.</summary>
        public int Clip { get; set; }

        private readonly Dictionary<CssBlock, int> _index = new(ReferenceEqualityComparer.Instance);

        public List<(CssBlock Box, double X, double Y, int Stack)> Pending { get; } = [];

        /// <summary>Adds a box, or moves it when it is met again (a cell laid out anew).</summary>
        public void Add(CssBlock box, double x, double y, Func<int> stack)
        {
            if (_index.TryGetValue(box, out var at))
            {
                Pending[at] = (box, x, y, Pending[at].Stack);
                return;
            }

            _index[box] = Pending.Count;
            Pending.Add((box, x, y, stack()));
        }

        public void Truncate(int count)
        {
            for (var i = Pending.Count - 1; i >= count; i--)
            {
                _index.Remove(Pending[i].Box);
                Pending.RemoveAt(i);
            }
        }
    }

    // Drawings of fixed boxes copied to the other pages, at most (a document of many pages and fixed boxes is bounded).
    private const int MaxFixedCopies = 200_000;

    private readonly List<StackContext> _stacks = [new StackContext(-1, 0, 0)];
    private readonly List<ClipArea> _clips = [new ClipArea(-1, 0)];
    private readonly List<Container> _containers = [];
    private readonly Container _fixed = new();
    private int _stack;
    private int _clip;

    // Inside a repeated table header: its absolute boxes are not noted again.
    private int _repeating;
    private double _pageLeft;
    private double _pageWidth;

    // The padding box of the block or table laid out last, for the absolute boxes it holds.
    private (double Left, double Top, double Width, double Bottom) _paddingBox;

    /// <summary>A new stacking context inside the current one.</summary>
    private int NewStack(int? z)
    {
        _stacks.Add(new StackContext(_stack, z ?? 0, _stacks.Count));
        return _stacks.Count - 1;
    }

    /// <summary>A new clip inside the current one, its box set once known.</summary>
    private int NewClip()
    {
        _clips.Add(new ClipArea(_clip, _stack));
        return _clips.Count - 1;
    }

    private void SetClip(int clip, (double Left, double Top, double Width, double Bottom) box) => _clips[clip].Box = box;

    /// <summary>Content clipped away below a box's bottom takes no pages: the last page is the box's, or the one used before it.</summary>
    private void DropClippedPages(int lastPage, double bottom) => _lastPage = Math.Max(lastPage, Math.Min(_lastPage, EndPage(bottom)));

    private Container PushContainer()
    {
        var container = new Container { Clip = _clip };
        _containers.Add(container);
        return container;
    }

    /// <summary>Ends a containing block: the absolute boxes waiting for it are laid out against its padding box.</summary>
    private void PopContainer(Container container, (double Left, double Top, double Width, double Bottom) box)
    {
        _containers.RemoveAt(_containers.Count - 1);
        if (_measuring > 0)
        {
            return;
        }

        foreach (var (positioned, x, y, stack) in container.Pending)
        {
            LayoutAbsolute(positioned, (box.Left, box.Top, box.Width, box.Bottom - box.Top), x, y, stack, container.Clip);
        }
    }

    /// <summary>
    /// A box in the flow: a relatively positioned one is laid out in a stacking context of its own and is the containing
    /// block of the absolute boxes inside it; its drawings are moved by its offsets afterwards.
    /// </summary>
    private void Block(CssBlock box, double containingLeft, double containingWidth)
    {
        var outerName = _pageName;
        if (_cellDepth == 0 && _measuring == 0)
        {
            NamePage(box, StartName(box) ?? _pageName, box.Style.Page ?? _pageName);
        }

        try
        {
            PositionedBlock(box, containingLeft, containingWidth);
        }
        finally
        {
            _pageName = outerName;
        }
    }

    private void PositionedBlock(CssBlock box, double containingLeft, double containingWidth)
    {
        var style = box.Style;
        if (!style.Relative)
        {
            FlowBlock(box, containingLeft, containingWidth);
            return;
        }

        var outer = _stack;
        _stack = NewStack(style.ZIndex);
        var stack = _stack;
        var container = PushContainer();
        var bookmarks = _bookmarks.Count;
        FlowBlock(box, containingLeft, containingWidth);
        var (lastPage, paddingBox) = (_lastPage, _paddingBox);
        PopContainer(container, paddingBox);
        if (style.Overflow != "visible" && box.Table is null)
        {
            DropClippedPages(lastPage, paddingBox.Bottom);
        }

        _stack = outer;

        // Percentages of top and bottom resolve against a height the containing block does not know yet: 0 (shortcut).
        // A sticky box keeps its place: a printed page does not scroll.
        if (style.Position == "sticky")
        {
            return;
        }

        static double Offset(CssLength length, double reference) => length.IsAuto || length.Kind == CssLengthKind.Percent && reference < 0 ? 0 : length.Resolve(reference);
        var dx = !style.Inset[3].IsAuto ? Offset(style.Inset[3], containingWidth) : -Offset(style.Inset[1], containingWidth);
        var dy = !style.Inset[0].IsAuto ? Offset(style.Inset[0], -1) : -Offset(style.Inset[2], -1);
        _stacks[stack].Dx = dx;
        _stacks[stack].Dy = dy;
        for (var i = bookmarks; i < _bookmarks.Count; i++)
        {
            _bookmarks[i] = _bookmarks[i] with { Y = _bookmarks[i].Y + dy };
        }
    }

    /// <summary>Notes an absolute or fixed box at its static position, to be laid out when its containing block closes.</summary>
    private void Register(CssBlock box, double x, double y)
    {
        if (_measuring > 0 || _repeating > 0)
        {
            return;
        }

        var parent = box.Style.Position == "fixed" ? 0 : _stack;
        var container = box.Style.Position == "fixed" ? _fixed : _containers[^1];
        container.Add(box, x, y, () =>
        {
            _stacks.Add(new StackContext(parent, box.Style.ZIndex ?? 0, _stacks.Count));
            return _stacks.Count - 1;
        });
    }

    /// <summary>A float or an absolute or fixed box met in the text at <paramref name="top"/>.</summary>
    private void OutOfFlow(CssAtom atom, double top, double left, double width)
    {
        if (atom.Kind == CssAtomKind.OutOfFlow)
        {
            Register(atom.Box!, left, top);
        }
        else
        {
            PlaceFloat(atom.Box!, top, left, width);
        }
    }

    /// <summary>
    /// Lays out an absolute box against its containing block (CSS 2.1 §10.3.7, §10.6.4): left and right, else the
    /// static position; a width if given, else what left and right leave, else shrink-to-fit; top and bottom likewise.
    /// It is a block formatting context and the containing block of the absolute boxes inside it.
    /// </summary>
    private void LayoutAbsolute(CssBlock box, (double Left, double Top, double Width, double Height) block, double staticX, double staticY, int stack, int clip)
    {
        var style = box.Style;
        var edges = EdgesOf(style, block.Width);
        var (top, right, bottom, left) = (style.Inset[0], style.Inset[1], style.Inset[2], style.Inset[3]);
        double contentWidth;
        if (box.Image is { } image)
        {
            contentWidth = CssImageSize.Resolve(image, style, block.Width, PageHeight(Page(_y))).Width;
        }
        else if (style.Width.IsAuto && !left.IsAuto && !right.IsAuto)
        {
            contentWidth = Math.Max(0, block.Width - left.Resolve(block.Width) - right.Resolve(block.Width) - edges.Horizontal - edges.Margins);
        }
        else
        {
            var room = block.Width - (left.IsAuto ? 0 : left.Resolve(block.Width)) - (right.IsAuto ? 0 : right.Resolve(block.Width));
            contentWidth = ShrinkWidth(box, room, edges);
        }

        double? height = null;
        if (box.Image is null && style.Height.Kind == CssLengthKind.Percent)
        {
            height = Math.Max(0, style.Height.Resolve(block.Height) - (style.BorderBox ? edges.Vertical : 0));
        }
        else if (box.Image is null && style.Height.Kind != CssLengthKind.Points && !top.IsAuto && !bottom.IsAuto)
        {
            height = Math.Max(0, block.Height - top.Resolve(block.Height) - bottom.Resolve(block.Height) - edges.Vertical - edges.MarginTop - edges.MarginBottom);
        }

        var outerWidth = contentWidth + edges.Horizontal + edges.Margins;
        var x = !left.IsAuto ? block.Left + left.Resolve(block.Width)
            : !right.IsAuto ? block.Left + block.Width - right.Resolve(block.Width) - outerWidth
            : staticX;

        // left, width and right all given: auto margins share what is left (§10.3.7; auto margins counted 0 above).
        if (!left.IsAuto && !right.IsAuto && (box.Image is not null || !style.Width.IsAuto))
        {
            x += AutoMargin(style.Margin[3], style.Margin[1], block.Width - left.Resolve(block.Width) - right.Resolve(block.Width) - outerWidth);
        }
        double y;
        if (!top.IsAuto)
        {
            y = block.Top + top.Resolve(block.Height);

            // top, height and bottom all given: auto margins share what is left (§10.6.4).
            if (!bottom.IsAuto && (box.Image is not null || style.Height.Kind is CssLengthKind.Points or CssLengthKind.Percent))
            {
                var outerHeight = (height ?? ContentHeight(box, contentWidth, block.Width, edges)) + edges.Vertical + edges.MarginTop + edges.MarginBottom;
                y += AutoMargin(style.Margin[0], style.Margin[2], block.Height - top.Resolve(block.Height) - bottom.Resolve(block.Height) - outerHeight);
            }
        }
        else if (!bottom.IsAuto)
        {
            var outerHeight = (height ?? ContentHeight(box, contentWidth, block.Width, edges)) + edges.Vertical + edges.MarginTop + edges.MarginBottom;
            y = block.Top + block.Height - bottom.Resolve(block.Height) - outerHeight;
        }
        else
        {
            y = staticY;
        }

        var (outerStack, outerClip) = (_stack, _clip);
        (_stack, _clip) = (stack, clip);
        LayoutOwnBox(box, x, Math.Max(0, y), contentWidth, block.Width, edges, layer: 0, fixedHeight: height);
        (_stack, _clip) = (outerStack, outerClip);
    }

    /// <summary>How far auto margins move a box in the room left beside it: half each when both are auto, all of it for the first alone.</summary>
    private static double AutoMargin(CssLength first, CssLength second, double free) => (first.IsAuto, second.IsAuto) switch
    {
        (true, true) => Math.Max(0, free / 2),
        (true, false) => free,
        _ => 0,
    };

    /// <summary>
    /// The fixed boxes, laid out against the page area of the first page and drawn on every page, as browsers print
    /// them; what reaches past the first page is left out.
    /// </summary>
    private void LayoutFixed()
    {
        if (_fixed.Pending.Count == 0)
        {
            return;
        }

        var lastPage = _lastPage;
        var (backgrounds, content) = (_backgrounds.Count, _content.Count);
        // A fixed box inside a fixed box is noted while they are laid out: it comes after them.
        for (var i = 0; i < _fixed.Pending.Count; i++)
        {
            var (box, x, y, stack) = _fixed.Pending[i];
            LayoutAbsolute(box, (_pageLeft, 0, _pageWidth, PageHeight(0)), x, y - PageStart(Page(y)), stack, 0);
        }

        _lastPage = lastPage;
        var copies = 0;
        List<CssOperation> Copy(List<CssOperation> operations)
        {
            var result = new List<CssOperation>();
            foreach (var operation in operations.Where(operation => operation.Page == 0))
            {
                result.Add(operation);

                // The copies are pagination artifacts: the box's content is tagged once, on the first page. On a page with
                // other paper they keep their place to the top of the page area.
                var draw = operation.Draw;
                var areaTop = PageBox(0).Height - PageBox(0).Top;
                for (var page = 1; page <= lastPage && copies < MaxFixedCopies; page++, copies++)
                {
                    var shift = PageBox(page).Height - PageBox(page).Top - areaTop;
                    // Laid out against the first page's area; the page moves its drawings from its own flow's left edge.
                    var shiftX = Flow(page).Left - _pageLeft;
                    result.Add(operation with
                    {
                        Page = page,
                        Draw = (renderer, images) =>
                        {
                            renderer.BeginArtifact();
                            if (shift != 0 || shiftX != 0)
                            {
                                renderer.BeginTranslation(shiftX, shift);
                            }

                            draw(renderer, images);
                            if (shift != 0 || shiftX != 0)
                            {
                                renderer.EndTranslation();
                            }

                            renderer.EndArtifact();
                        },
                    });
                }
            }

            return result;
        }

        for (var i = backgrounds; i < _backgrounds.Count; i++)
        {
            var copied = Copy(_backgrounds[i].Operations);
            _backgrounds[i].Operations.Clear();
            _backgrounds[i].Operations.AddRange(copied);
        }

        var drawn = Copy(_content.GetRange(content, _content.Count - content));
        _content.RemoveRange(content, _content.Count - content);
        _content.AddRange(drawn);
        if (copies >= MaxFixedCopies)
        {
            _warn("HTML to PDF: fixed boxes are drawn on the first pages only (too many drawings to repeat).");
        }
    }

    /// <summary>
    /// The drawings in painting order (CSS 2.1 Appendix E): in each stacking context, those with a negative z-index,
    /// then the backgrounds of the blocks, of floats and inline-blocks, the content, then the positioned boxes by
    /// z-index and tree order; each drawing moved by the offsets of its contexts and clipped by its clips.
    /// </summary>
    private IEnumerable<CssOperation> Painted()
    {
        var count = _stacks.Count;
        var lower = new List<CssOperation>[count];
        var upper = new List<CssOperation>[count];
        var text = new List<CssOperation>[count];
        var children = new List<int>[count];
        for (var i = 0; i < count; i++)
        {
            (lower[i], upper[i], text[i], children[i]) = ([], [], [], []);
        }

        for (var i = 1; i < count; i++)
        {
            children[_stacks[i].Parent].Add(i);
        }

        foreach (var (layer, stack, clip, operations) in _backgrounds)
        {
            var target = layer == 0 ? lower[stack] : upper[stack];
            foreach (var operation in operations)
            {
                target.Add(operation with { Stack = stack, Clip = clip });
            }
        }

        foreach (var operation in _content)
        {
            text[operation.Stack].Add(operation);
        }

        // Offsets add up through the contexts (a parent's is known before its children, which come later in the list).
        var dx = new double[count];
        var dy = new double[count];
        for (var i = 1; i < count; i++)
        {
            dx[i] = dx[_stacks[i].Parent] + _stacks[i].Dx;
            dy[i] = dy[_stacks[i].Parent] + _stacks[i].Dy;
        }

        var result = new List<CssOperation>();
        var pending = new Stack<(int Stack, int Phase)>();
        pending.Push((0, 0));
        while (pending.Count > 0)
        {
            var (stack, phase) = pending.Pop();
            var ordered = children[stack].OrderBy(child => _stacks[child].Z).ThenBy(child => _stacks[child].Order).ToList();
            if (phase == 0)
            {
                // Children with a negative z-index first, then this context's own drawings, then the others.
                pending.Push((stack, 1));
                foreach (var child in ordered.Where(child => _stacks[child].Z < 0).Reverse())
                {
                    pending.Push((child, 0));
                }

                continue;
            }

            result.AddRange(lower[stack].Concat(upper[stack]).Concat(text[stack]).Select(operation => Placed(operation, dx, dy)));
            foreach (var child in ordered.Where(child => _stacks[child].Z >= 0).Reverse())
            {
                pending.Push((child, 0));
            }
        }

        return result;
    }

    /// <summary>A drawing with the offset of its stacking context and the clip of its clips on its page.</summary>
    private CssOperation Placed(CssOperation operation, double[] dx, double[] dy)
    {
        var (shiftX, shiftY) = (dx[operation.Stack], -dy[operation.Stack]);
        (double Left, double Bottom, double Right, double Top)? clip = null;
        for (var c = operation.Clip; c > 0; c = _clips[c].Parent)
        {
            // The clip's padding box on this page, moved with its own box.
            var area = _clips[c];
            var page = operation.Page;
            var top = Math.Max(area.Box.Top, PageStart(page));
            var bottom = Math.Min(area.Box.Bottom, PageStart(page + 1));
            var rect = (Left: area.Box.Left + dx[area.Stack], Bottom: PdfY(Math.Max(top, bottom), page) - dy[area.Stack],
                Right: area.Box.Left + area.Box.Width + dx[area.Stack], Top: PdfY(top, page) - dy[area.Stack]);
            clip = clip is { } known
                ? (Math.Max(known.Left, rect.Left), Math.Max(known.Bottom, rect.Bottom), Math.Min(known.Right, rect.Right), Math.Min(known.Top, rect.Top))
                : rect;
        }

        if (clip is null && shiftX == 0 && shiftY == 0)
        {
            return operation;
        }

        var draw = operation.Draw;
        return operation with
        {
            Draw = (renderer, images) =>
            {
                if (clip is { } area)
                {
                    renderer.BeginClip(area.Left, area.Bottom, Math.Max(0, area.Right - area.Left), Math.Max(0, area.Top - area.Bottom));
                }

                if (shiftX != 0 || shiftY != 0)
                {
                    renderer.BeginTranslation(shiftX, shiftY);
                }

                draw(renderer, images);
                if (shiftX != 0 || shiftY != 0)
                {
                    renderer.EndTranslation();
                }

                if (clip is not null)
                {
                    renderer.EndClip();
                }
            },
        };
    }
}
