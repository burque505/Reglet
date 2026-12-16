namespace Reglet;

internal enum CssDisplay
{
    None,
    Block,
    Inline,
    ListItem,
    Table,
    TableRowGroup,
    TableHeaderGroup,
    TableFooterGroup,
    TableRow,
    TableCell,
    TableCaption,
    TableColumn,
    TableColumnGroup,
    InlineBlock,
}

internal enum CssWhiteSpace
{
    Normal,
    Pre,
    NoWrap,
    PreWrap,
    PreLine,
}

internal enum CssBorderStyle
{
    None,

    /// <summary>No border, and in the collapsing model none of the borders it meets either.</summary>
    Hidden,
    Solid,
    Dashed,
    Dotted,
    Double,
}

internal enum CssBreak
{
    Auto,
    Page,
    Avoid,
}

internal enum CssTextAlign
{
    Left,
    Right,
    Center,
    Justify,
}

[Flags]
internal enum CssDecoration
{
    None = 0,
    Underline = 1,
    Overline = 2,
    LineThrough = 4,
}

/// <summary>One side of a border; a side whose style is none has no width.</summary>
internal readonly record struct CssBorder(double Width, CssBorderStyle Style, Color? Color, bool Transparent = false)
{
    public double Used => Style is CssBorderStyle.None or CssBorderStyle.Hidden ? 0 : Width;

    /// <summary>Takes room and is drawn (a transparent border takes room only).</summary>
    public bool Visible => Used > 0 && !Transparent;
}

/// <summary>
/// The computed style of a box (CSS 2.1): lengths in points except percentages and <c>auto</c>, which layout resolves
/// against the containing block. The first group is inherited, the second is not.
/// </summary>
internal sealed class CssStyle
{
    // Inherited.
    public string FontFamily { get; set; } = "serif";

    public double FontSize { get; set; } = 12;

    public int FontWeight { get; set; } = 400;

    public bool Italic { get; set; }

    public Color Color { get; set; } = Color.Black;

    /// <summary>A factor of the font size, or <see cref="double.NaN"/> for <c>normal</c> (the font's own line height).</summary>
    public double LineHeightFactor { get; set; } = double.NaN;

    /// <summary>A line height in points; wins over <see cref="LineHeightFactor"/>.</summary>
    public double? LineHeightPoints { get; set; }

    public CssTextAlign TextAlign { get; set; }

    public CssLength TextIndent { get; set; } = CssLength.Zero;

    public string TextTransform { get; set; } = "none";

    public CssWhiteSpace WhiteSpace { get; set; }

    public string ListStyleType { get; set; } = "disc";

    public bool ListStyleInside { get; set; }

    public double LetterSpacing { get; set; }

    public double WordSpacing { get; set; }

    public bool Hidden { get; set; }

    public int Orphans { get; set; } = 2;

    public int Widows { get; set; } = 2;

    /// <summary>Text decorations of this box and its ancestors (propagated, not inherited, but drawn alike).</summary>
    public CssDecoration Decorations { get; set; }

    public bool BorderCollapse { get; set; }

    /// <summary>The horizontal and vertical <c>border-spacing</c> of a table in points.</summary>
    public double BorderSpacingX { get; set; }

    public double BorderSpacingY { get; set; }

    public bool EmptyCellsHidden { get; set; }

    public bool CaptionBottom { get; set; }

    // Not inherited.
    public CssDisplay Display { get; set; } = CssDisplay.Inline;

    /// <summary>Top, right, bottom, left.</summary>
    public CssLength[] Margin { get; private set; } = [CssLength.Zero, CssLength.Zero, CssLength.Zero, CssLength.Zero];

    /// <summary>Top, right, bottom, left.</summary>
    public CssLength[] Padding { get; private set; } = [CssLength.Zero, CssLength.Zero, CssLength.Zero, CssLength.Zero];

    /// <summary>Top, right, bottom, left; a null colour is the current colour until the cascade ends.</summary>
    public CssBorder[] Border { get; private set; } = [default, default, default, default];

    public double BorderRadius { get; set; }

    public Color? Background { get; set; }

    public CssLength Width { get; set; } = CssLength.Auto;

    public CssLength Height { get; set; } = CssLength.Auto;

    /// <summary>auto (the initial value) is 0, except for a flex item, where it is its content's minimum (phase 14).</summary>
    public CssLength MinWidth { get; set; } = CssLength.Auto;

    public CssLength MaxWidth { get; set; } = CssLength.None;

    /// <summary>auto (the initial value) is 0, except for a flex item in a column, where it is its content's height.</summary>
    public CssLength MinHeight { get; set; } = CssLength.Auto;

    public CssLength MaxHeight { get; set; } = CssLength.None;

    public bool BorderBox { get; set; }

    /// <summary>How far the baseline is raised (sub and super, a length or percentage of <c>vertical-align</c>).</summary>
    public double BaselineShift { get; set; }

    public CssBreak BreakBefore { get; set; }

    public CssBreak BreakAfter { get; set; }

    public bool AvoidBreakInside { get; set; }

    public string Float { get; set; } = "none";

    public string Position { get; set; } = "static";

    /// <summary>The insets of a positioned box: top, right, bottom, left (auto unless given).</summary>
    public CssLength[] Inset { get; private set; } = [CssLength.Auto, CssLength.Auto, CssLength.Auto, CssLength.Auto];

    /// <summary>The <c>z-index</c> of a positioned box; null for auto.</summary>
    public int? ZIndex { get; set; }

    /// <summary>Taken out of the flow (absolute or fixed).</summary>
    public bool OutOfFlow => Position is "absolute" or "fixed";

    /// <summary>Offset after the layout (relative, and sticky as relative).</summary>
    public bool Relative => Position is "relative" or "sticky";

    /// <summary>none, left, right or both.</summary>
    public string Clear { get; set; } = "none";

    /// <summary>The <c>page</c> of a box (CSS Paged Media §7.1): the name of the pages it goes on, lower case; null for auto.</summary>
    public string? Page { get; set; }

    /// <summary>The <c>string-set</c> value of the box as written (CSS GCPM §1.1); null for none. Not inherited.</summary>
    public string? StringSet { get; set; }

    /// <summary>The keyword of <c>overflow</c>: anything but visible makes the box a block formatting context.</summary>
    public string Overflow { get; set; } = "visible";

    /// <summary><c>display: flow-root</c>: a block that is a block formatting context.</summary>
    public bool FlowRoot { get; set; }

    /// <summary><c>display: inline-table</c>: a table standing on the line like an inline-block.</summary>
    public bool InlineTable { get; set; }

    /// <summary>Floats to the left or right (positioned boxes do not float).</summary>
    public bool Floats => Float is "left" or "right" && Position is not ("absolute" or "fixed");

    /// <summary>Lays out its content in a block formatting context of its own, which holds the floats inside it.</summary>
    public bool OwnContext => Overflow != "visible" || FlowRoot || FlexContainer;

    /// <summary>The keyword of <c>vertical-align</c>, for table cells (top, middle, bottom; the others stand at the top).</summary>
    public string VerticalAlign { get; set; } = "baseline";

    public bool FixedTableLayout { get; set; }

    /// <summary><c>display: flex</c> or <c>inline-flex</c> (with <see cref="CssDisplay.InlineBlock"/>): its children are flex items (phase 14).</summary>
    public bool FlexContainer { get; set; }

    /// <summary>row, row-reverse, column or column-reverse.</summary>
    public string FlexDirection { get; set; } = "row";

    /// <summary>nowrap, wrap or wrap-reverse.</summary>
    public string FlexWrap { get; set; } = "nowrap";

    /// <summary>flex-start, flex-end, start, end, left, right, center, space-between, space-around or space-evenly (normal is flex-start).</summary>
    public string JustifyContent { get; set; } = "flex-start";

    /// <summary>stretch, flex-start, flex-end, start, end, center or baseline (normal is stretch).</summary>
    public string AlignItems { get; set; } = "stretch";

    /// <summary>
    /// How the lines of a wrapping flex container share its cross size: stretch (normal), flex-start, flex-end, start,
    /// end, center, space-between, space-around or space-evenly.
    /// </summary>
    public string AlignContent { get; set; } = "stretch";

    /// <summary>auto (the container's <see cref="AlignItems"/>) or one of its values.</summary>
    public string AlignSelf { get; set; } = "auto";

    public double FlexGrow { get; set; }

    public double FlexShrink { get; set; } = 1;

    /// <summary>auto (the item's width or height, else its content), or a length or percentage of the container.</summary>
    public CssLength FlexBasis { get; set; } = CssLength.Auto;

    /// <summary><c>flex-basis: content</c>: the item's content, whatever its width or height.</summary>
    public bool FlexBasisContent { get; set; }

    public int Order { get; set; }

    /// <summary>The gaps between rows and between columns of a flex container (normal is 0).</summary>
    public CssLength RowGap { get; set; } = CssLength.Zero;

    public CssLength ColumnGap { get; set; } = CssLength.Zero;

    /// <summary>The original display when it is one 10a lays out as a block (a table part, inline-block, flex).</summary>
    public string? DisplayAsBlock { get; set; }

    public bool Bold => FontWeight >= 600;

    /// <summary>The style a child starts from: the inherited properties of this one, the others at their initial values.</summary>
    public CssStyle Inherit() => new()
    {
        FontFamily = FontFamily,
        FontSize = FontSize,
        FontWeight = FontWeight,
        Italic = Italic,
        Color = Color,
        LineHeightFactor = LineHeightFactor,
        LineHeightPoints = LineHeightPoints,
        TextAlign = TextAlign,
        TextIndent = TextIndent,
        TextTransform = TextTransform,
        WhiteSpace = WhiteSpace,
        ListStyleType = ListStyleType,
        ListStyleInside = ListStyleInside,
        LetterSpacing = LetterSpacing,
        WordSpacing = WordSpacing,
        Hidden = Hidden,
        Orphans = Orphans,
        Widows = Widows,
        Decorations = Decorations,
        BorderCollapse = BorderCollapse,
        BorderSpacingX = BorderSpacingX,
        BorderSpacingY = BorderSpacingY,
        EmptyCellsHidden = EmptyCellsHidden,
        CaptionBottom = CaptionBottom,
    };

    /// <summary>A copy of every property (a box split over a change of page width, step 11c).</summary>
    public CssStyle Copy()
    {
        var copy = (CssStyle)MemberwiseClone();
        (copy.Margin, copy.Padding, copy.Border, copy.Inset) = ([.. Margin], [.. Padding], [.. Border], [.. Inset]);
        return copy;
    }

    /// <summary>The line height in points for this box's font, given the font's own line height factor for <c>normal</c>.</summary>
    public double LineHeight(double normalFactor)
        => LineHeightPoints ?? FontSize * (double.IsNaN(LineHeightFactor) ? normalFactor : LineHeightFactor);

    public bool PreservesSpaces => WhiteSpace is CssWhiteSpace.Pre or CssWhiteSpace.PreWrap;

    public bool PreservesNewlines => WhiteSpace is CssWhiteSpace.Pre or CssWhiteSpace.PreWrap or CssWhiteSpace.PreLine;

    public bool Wraps => WhiteSpace is not (CssWhiteSpace.Pre or CssWhiteSpace.NoWrap);
}
