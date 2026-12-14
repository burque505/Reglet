using System.Globalization;
using System.Text;

namespace Reglet;

internal enum CssAtomKind
{
    Word,
    Space,
    Image,
    Anchor,
    Bullet,

    /// <summary>A forced line break (<c>br</c>), which may clear floats.</summary>
    Break,

    /// <summary>A float met in the text: it takes no room on the line and is placed by the block layout.</summary>
    Float,

    /// <summary>An inline-block, placed on the line like a picture.</summary>
    InlineBlock,

    /// <summary>A box with <c>position: absolute</c> or <c>fixed</c>: no room on the line; the line gives its static position.</summary>
    OutOfFlow,
}

/// <summary>The smallest piece of a line: a word, a space, an image, an anchor, an inside list bullet, a break, a float or an inline-block.</summary>
internal sealed class CssAtom
{
    public required CssAtomKind Kind { get; init; }

    public required CssStyle Style { get; init; }

    public CssSpan? Span { get; init; }

    /// <summary>The structure element its text or picture is tagged with; null for an artifact.</summary>
    public PdfTag? Tag { get; init; }

    /// <summary>Its place among the kids of its element.</summary>
    public long Key { get; init; }

    public string Text { get; init; } = string.Empty;

    /// <summary>The <c>string-set</c> assignment of an anchor atom (its text is then the string's name).</summary>
    public CssStringSet? Set { get; init; }

    public PdfFontHandle? Font { get; init; }

    public double Width { get; set; }

    /// <summary>For measuring only: the narrowest width of a float or inline-block.</summary>
    public double MinWidth { get; init; }

    /// <summary>Height above the baseline the atom takes in the line (with half the leading and its shift).</summary>
    public double Top { get; init; }

    /// <summary>Depth below the baseline the atom takes in the line.</summary>
    public double Bottom { get; init; }

    /// <summary>A space that collapses with others and hangs at the end of a line.</summary>
    public bool Collapsible { get; init; }

    /// <summary>A line may break after this atom.</summary>
    public bool BreakAfter { get; set; }

    public CssImage? Image { get; init; }

    public double ImageHeight { get; init; }

    /// <summary>The width of the line an inline-block was sized on (its percentages resolve against it).</summary>
    public double Containing { get; init; }

    /// <summary>The box of a float or an inline-block.</summary>
    public CssBlock? Box { get; init; }

    /// <summary>Set when the line is placed: the left edge, and the extra width of a justified space.</summary>
    public double X { get; set; }

    public double Extra { get; set; }
}

/// <summary>A line box: its atoms, its height above and below the baseline, and where it starts.</summary>
internal sealed class CssLine
{
    public List<CssAtom> Atoms { get; } = [];

    /// <summary>Floats and positioned boxes met after the line's first content: placed below the line.</summary>
    public List<CssAtom> Floats { get; } = [];

    public double Top { get; set; }

    public double Bottom { get; set; }

    public double Height => Top + Bottom;

    /// <summary>Offset of the first atom from the content edge (indent and alignment).</summary>
    public double Left { get; set; }

    public bool Forced { get; set; }

    /// <summary>The <c>clear</c> of the forced break that ends the line.</summary>
    public string Clear { get; set; } = "none";

    /// <summary>Holds more than anchors.</summary>
    public bool HasContent { get; set; }
}

/// <summary>Breaks the inline content of a block into lines (CSS 2.1 §9.4.2, §10.8, §16).</summary>
internal sealed class CssInlineLayout(CssFonts fonts, Func<double> pageHeight)
{
    private const double BulletSize = 0.35;

    /// <summary>The outer width and height of an inline-block on a line of the given width (set by the block layout).</summary>
    public Func<CssBlock, double, (double Width, double Height, double Ascent)>? InlineBlockSize { get; set; }

    /// <summary>The narrowest and widest outer width of a float or inline-block (set by the block layout).</summary>
    public Func<CssBlock, (double Min, double Max)>? OuterIntrinsic { get; set; }

    /// <summary>Whether the content holds a float, which needs the lines broken one by one beside it.</summary>
    public static bool HasFloats(CssBlock block) => block.Inlines!.Any(inline => inline is CssFloatInline or CssOutOfFlowInline);

    /// <summary>The atoms of a block's inline content, for <see cref="Next"/>; an inside marker opens them.</summary>
    public List<CssAtom?> Prepare(CssBlock block, double width, CssMarker? insideMarker) => Atoms(block.Inlines!, width, insideMarker, intrinsic: false);

    /// <summary>The lines of a block of width <paramref name="width"/>; an inside marker opens the first line.</summary>
    public List<CssLine> Lines(CssBlock block, double width, CssMarker? insideMarker, CancellationToken cancellationToken)
    {
        var atoms = Prepare(block, width, insideMarker);
        var indent = block.Style.TextIndent.Resolve(width);
        var lines = new List<CssLine>();
        var index = 0;

        // The first line is narrower by the indent.
        while (Next(atoms, ref index, lines.Count == 0 ? width - indent : width) is { } line)
        {
            if (!line.Forced && !line.HasContent && lines.Count > 0)
            {
                // Anchors after the last content stand on the last line.
                lines[^1].Atoms.AddRange(line.Atoms);
                continue;
            }

            lines.Add(line);
            if ((lines.Count & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        // A block whose content collapsed to nothing has no line box (only anchors keep one to stand at).
        if (lines.Count == 1 && lines[0].Atoms.All(item => item.Kind == CssAtomKind.Anchor) && !lines[0].Forced)
        {
            lines[0].Top = lines[0].Bottom = 0;
            return lines[0].Atoms.Count == 0 ? [] : lines;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            Place(lines[i], block.Style, width, first: i == 0, last: i == lines.Count - 1);
        }

        return lines;
    }

    /// <summary>
    /// The next line from <paramref name="index"/> on, at most <paramref name="limit"/> wide: up to the last break
    /// opportunity before an atom that does not fit, or a forced break. Null when nothing is left. Floats met on the way
    /// go to the line's <see cref="CssLine.Floats"/>; the caller places those that come before any content first.
    /// </summary>
    public CssLine? Next(List<CssAtom?> atoms, ref int index, double limit)
    {
        var line = new CssLine();
        var sources = new List<int>();
        var floatSources = new List<int>();
        var lastBreak = -1;
        var lineWidth = 0.0;
        while (index < atoms.Count)
        {
            var atom = atoms[index];
            if (atom is null || atom.Kind == CssAtomKind.Break)
            {
                line.Forced = true;
                line.Clear = atom?.Style.Clear ?? "none";
                index++;
                return line;
            }

            if (atom.Kind is CssAtomKind.Float or CssAtomKind.OutOfFlow)
            {
                line.Floats.Add(atom);
                floatSources.Add(index++);
                continue;
            }

            if (atom.Kind == CssAtomKind.Space && atom.Collapsible && !line.HasContent)
            {
                index++;
                continue;
            }

            if (atom.Kind is CssAtomKind.Word or CssAtomKind.Image or CssAtomKind.InlineBlock && lastBreak >= 0 && lineWidth + atom.Width > limit + 1e-6)
            {
                // The atoms after the last break opportunity go to the next line, with the floats met among them.
                var from = lastBreak + 1 < line.Atoms.Count ? sources[lastBreak + 1] : index;
                line.Atoms.RemoveRange(lastBreak + 1, line.Atoms.Count - lastBreak - 1);
                for (var i = floatSources.Count - 1; i >= 0 && floatSources[i] >= from; i--)
                {
                    line.Floats.RemoveAt(i);
                }

                index = from;
                return line;
            }

            if (atom.Kind is CssAtomKind.Image or CssAtomKind.InlineBlock && atom.Style.Wraps && line.Atoms.Count > 0 && line.Atoms[^1].Kind != CssAtomKind.Space)
            {
                lastBreak = line.Atoms.Count - 1;
            }

            line.Atoms.Add(atom);
            sources.Add(index);
            lineWidth += atom.Width;
            line.HasContent |= atom.Kind != CssAtomKind.Anchor;
            if (atom.BreakAfter)
            {
                lastBreak = line.Atoms.Count - 1;
            }

            index++;
        }

        return line.Atoms.Count > 0 || line.Floats.Count > 0 ? line : null;
    }

    /// <summary>A line's height from its atoms and the block's strut, and its alignment in a width.</summary>
    public void Place(CssLine line, CssStyle style, double width, bool first, bool last)
    {
        var strut = Strut(style);
        line.Top = strut.Top;
        line.Bottom = strut.Bottom;
        foreach (var atom in line.Atoms)
        {
            if (atom.Kind != CssAtomKind.Anchor)
            {
                line.Top = Math.Max(line.Top, atom.Top);
                line.Bottom = Math.Max(line.Bottom, atom.Bottom);
            }
        }

        Align(line, style, width, first, last);
    }

    /// <summary>
    /// The narrowest width the content fits without overflowing (its widest unbreakable piece) and the width it takes
    /// without breaking a line (CSS 2.1 §17.5.2.2, min-content and max-content).
    /// </summary>
    public (double Min, double Max) Intrinsic(CssBlock block)
    {
        var atoms = Atoms(block.Inlines!, 0, null, intrinsic: true);
        var indent = block.Style.TextIndent.Kind == CssLengthKind.Points ? block.Style.TextIndent.Value : 0;
        double min = 0, max = 0, piece = 0, line = indent, hanging = 0;
        foreach (var atom in atoms)
        {
            if (atom?.Kind == CssAtomKind.Float)
            {
                // A float takes its width beside the line, and needs at least its narrowest width.
                min = Math.Max(min, atom.MinWidth);
                line += atom.Width;
                continue;
            }

            if (atom?.Kind == CssAtomKind.OutOfFlow)
            {
                continue;
            }

            if (atom is null || atom.Kind == CssAtomKind.Break)
            {
                min = Math.Max(min, piece);
                max = Math.Max(max, line - hanging);
                (piece, line, hanging) = (0, 0, 0);
                continue;
            }

            if (atom.Kind == CssAtomKind.Anchor)
            {
                continue;
            }

            if (atom.Kind is CssAtomKind.Image or CssAtomKind.InlineBlock && atom.Style.Wraps && piece > 0)
            {
                min = Math.Max(min, piece);
                piece = 0;
            }

            if (atom.Kind == CssAtomKind.InlineBlock)
            {
                // Its narrowest width is the piece; it fills the line with its widest.
                line += atom.Width;
                hanging = 0;
                piece += atom.MinWidth;
                continue;
            }

            line += atom.Width;
            if (atom.Kind == CssAtomKind.Space && (atom.Collapsible || atom.Style.Wraps))
            {
                hanging += atom.Width;
            }
            else
            {
                hanging = 0;
            }

            if (atom.BreakAfter)
            {
                min = Math.Max(min, piece);
                piece = 0;
            }
            else
            {
                piece += atom.Width;
            }
        }

        return (Math.Max(min, piece), Math.Max(max, line - hanging));
    }

    /// <summary>The width of a line without its hanging spaces at the end.</summary>
    private static double ContentWidth(List<CssAtom> atoms)
    {
        var end = atoms.Count;
        while (end > 0 && atoms[end - 1].Kind == CssAtomKind.Space && (atoms[end - 1].Collapsible || atoms[end - 1].Style.Wraps))
        {
            end--;
        }

        var width = 0.0;
        for (var i = 0; i < end; i++)
        {
            width += atoms[i].Width;
        }

        return width;
    }

    private static void Align(CssLine line, CssStyle style, double width, bool first, bool last)
    {
        var indent = first ? style.TextIndent.Resolve(width) : 0;
        var used = ContentWidth(line.Atoms);
        var free = width - indent - used;
        line.Left = indent + style.TextAlign switch
        {
            CssTextAlign.Right => free,
            CssTextAlign.Center => free / 2,
            _ => 0,
        };
        if (style.TextAlign != CssTextAlign.Justify || last || line.Forced || free <= 0)
        {
            return;
        }

        var end = line.Atoms.FindLastIndex(atom => atom.Kind != CssAtomKind.Space);
        var spaces = line.Atoms.Take(end + 1).Where(atom => atom.Kind == CssAtomKind.Space).ToList();
        foreach (var space in spaces)
        {
            space.Extra = free / spaces.Count;
        }
    }

    /// <summary>The strut of a block: every line is at least as high as the block's own font and line height make it.</summary>
    public (double Top, double Bottom) Strut(CssStyle style) => Extent(fonts.Handle(style), style, 0);

    /// <summary>The part of a text's inline box above and below the baseline: its content area with half the leading on each side.</summary>
    private static (double Top, double Bottom) Extent(PdfFontHandle font, CssStyle style, double shift)
    {
        var ascent = font.Metrics.AscentEm * style.FontSize;
        var descent = font.Metrics.DescentEm * style.FontSize;
        var halfLeading = (style.LineHeight(NormalLineHeight(font)) - ascent - descent) / 2;
        return (ascent + halfLeading + shift, descent + halfLeading - shift);
    }

    /// <summary>
    /// The factor of <c>line-height: normal</c>: the font file's own for an embedded font; 1.15 for a standard font, as
    /// browsers give Arial, Helvetica, Times and Courier (the document model's 1.2 is Word's).
    /// </summary>
    private static double NormalLineHeight(PdfFontHandle font) => font.IsEmbedded ? font.Metrics.LineHeightEm : 1.15;

    /// <summary>The atoms of the inline content; null stands for a forced line break.</summary>
    private List<CssAtom?> Atoms(List<CssInline> inlines, double width, CssMarker? insideMarker, bool intrinsic)
    {
        var atoms = new List<CssAtom?>();
        if (insideMarker is not null)
        {
            atoms.AddRange(Marker(insideMarker));
        }

        // A collapsible space after a collapsible space (also across inline elements) or at the start of the block is dropped.
        var afterSpace = true;
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case CssLineBreak lineBreak:
                    atoms.Add(new CssAtom { Kind = CssAtomKind.Break, Style = lineBreak.Style, Span = lineBreak.Span });
                    afterSpace = true;
                    break;
                case CssFloatInline floating:
                    var (floatMin, floatMax) = intrinsic && OuterIntrinsic is { } floatWidths ? floatWidths(floating.Box) : (0, 0);
                    atoms.Add(new CssAtom { Kind = CssAtomKind.Float, Style = floating.Style, Span = floating.Span, Box = floating.Box, Width = floatMax, MinWidth = floatMin });
                    break;
                case CssOutOfFlowInline positioned:
                    atoms.Add(new CssAtom { Kind = CssAtomKind.OutOfFlow, Style = positioned.Style, Span = positioned.Span, Box = positioned.Box });
                    break;
                case CssInlineBlock block:
                    if (intrinsic)
                    {
                        var (blockMin, blockMax) = OuterIntrinsic?.Invoke(block.Box) ?? (0, 0);
                        atoms.Add(new CssAtom { Kind = CssAtomKind.InlineBlock, Style = block.Style, Span = block.Span, Box = block.Box, Width = blockMax, MinWidth = blockMin });
                    }
                    else
                    {
                        var (blockWidth, blockHeight, blockAscent) = InlineBlockSize?.Invoke(block.Box, width) ?? (0, 0, 0);
                        atoms.Add(new CssAtom
                        {
                            Kind = CssAtomKind.InlineBlock,
                            Style = block.Style,
                            Span = block.Span,
                            Box = block.Box,
                            Containing = width,
                            Width = blockWidth,
                            Top = blockAscent + block.Style.BaselineShift,
                            Bottom = blockHeight - blockAscent - block.Style.BaselineShift,
                        });
                    }

                    afterSpace = false;
                    break;
                case CssAnchor anchor:
                    atoms.Add(new CssAtom { Kind = CssAtomKind.Anchor, Style = anchor.Style, Span = anchor.Span, Text = anchor.Name, Set = anchor.Set });
                    break;
                case CssImageInline image:
                    var (imageWidth, imageHeight) = CssImageSize.Resolve(image.Image, image.Style, width, pageHeight());
                    atoms.Add(new CssAtom
                    {
                        Kind = CssAtomKind.Image,
                        Style = image.Style,
                        Span = image.Span,
                        Tag = image.Tag,
                        Key = image.Key,
                        Image = image.Image,
                        Width = imageWidth,
                        ImageHeight = imageHeight,
                        Top = imageHeight + image.Style.BaselineShift,
                        Bottom = -image.Style.BaselineShift,
                    });
                    afterSpace = false;
                    break;
                case CssText text:
                    afterSpace = Text(text, atoms, afterSpace);
                    break;
            }
        }

        return atoms;
    }

    private bool Text(CssText text, List<CssAtom?> atoms, bool afterSpace)
    {
        var style = text.Style;
        var font = fonts.Handle(style);
        var (top, bottom) = Extent(font, style, style.BaselineShift);
        var value = Transform(text.Text.Replace("­", string.Empty, StringComparison.Ordinal), style.TextTransform);
        var word = new StringBuilder();
        var spaces = new StringBuilder();

        void AddWord(bool breakAfter = false)
        {
            if (word.Length == 0)
            {
                return;
            }

            var content = word.ToString();
            atoms.Add(new CssAtom
            {
                Kind = CssAtomKind.Word,
                Style = style,
                Span = text.Span,
                Tag = text.Tag,
                Key = text.Key,
                Text = content,
                Font = font,
                Width = font.Measure(content, style.FontSize) + style.LetterSpacing * new StringInfo(content).LengthInTextElements,
                Top = top,
                Bottom = bottom,
                BreakAfter = breakAfter,
            });
            word.Clear();
        }

        void AddSpace(string content, bool collapsible)
        {
            atoms.Add(new CssAtom
            {
                Kind = CssAtomKind.Space,
                Style = style,
                Span = text.Span,
                Tag = text.Tag,
                Key = text.Key,
                Text = content,
                Font = font,
                Width = font.Measure(content, style.FontSize) + (style.LetterSpacing + style.WordSpacing) * content.Length,
                Top = top,
                Bottom = bottom,
                Collapsible = collapsible,
                BreakAfter = style.Wraps,
            });
        }

        foreach (var c in value)
        {
            var newline = c is '\n' or '\r' or '\f';
            if (newline && style.PreservesNewlines)
            {
                AddWord();
                if (spaces.Length > 0)
                {
                    AddSpace(spaces.ToString(), false);
                    spaces.Clear();
                }

                if (c != '\r')
                {
                    atoms.Add(null);
                }

                afterSpace = true;
                continue;
            }

            if (c is ' ' or '\t' || newline)
            {
                AddWord();
                if (style.PreservesSpaces)
                {
                    spaces.Append(c == '\t' ? "        " : " ");
                }
                else if (!afterSpace)
                {
                    AddSpace(" ", true);
                    afterSpace = true;
                }

                continue;
            }

            if (spaces.Length > 0)
            {
                AddSpace(spaces.ToString(), false);
                spaces.Clear();
            }

            word.Append(c);
            afterSpace = false;

            // A line may break after a hyphen that follows a letter (UAX #14 class HY and U+2010).
            if (c is '-' or '\u2010' && style.Wraps && word.Length > 1 && char.IsLetter(word[^2]))
            {
                AddWord(breakAfter: true);
            }
        }

        AddWord();
        if (spaces.Length > 0)
        {
            AddSpace(spaces.ToString(), false);
        }

        return afterSpace;
    }

    private static string Transform(string text, string transform) => transform switch
    {
        "uppercase" => text.ToUpperInvariant(),
        "lowercase" => text.ToLowerInvariant(),
        "capitalize" => Capitalize(text),
        _ => text,
    };

    private static string Capitalize(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsLetter(chars[i]) && (i == 0 || char.IsWhiteSpace(chars[i - 1])))
            {
                chars[i] = char.ToUpperInvariant(chars[i]);
            }
        }

        return new string(chars);
    }

    /// <summary>An inside marker: a bullet shape, or the marker text, followed by a space.</summary>
    private IEnumerable<CssAtom> Marker(CssMarker marker)
    {
        var style = marker.Style;
        var font = fonts.Handle(style);
        var (top, bottom) = Extent(font, style, 0);
        var space = font.Measure(" ", style.FontSize);
        if (CssMarkers.IsBullet(marker.Type))
        {
            yield return new CssAtom { Kind = CssAtomKind.Bullet, Style = style, Text = marker.Type, Width = style.FontSize * BulletSize + space, Top = top, Bottom = bottom };
            yield break;
        }

        var text = CssMarkers.Text(marker.Type, marker.Ordinal);
        var (tag, key) = (marker.Tag, marker.Tag?.Key ?? 0);
        yield return new CssAtom { Kind = CssAtomKind.Word, Style = style, Text = text, Font = font, Width = font.Measure(text, style.FontSize), Top = top, Bottom = bottom, Tag = tag, Key = key };
        yield return new CssAtom { Kind = CssAtomKind.Space, Style = style, Text = " ", Font = font, Width = space, Top = top, Bottom = bottom, Tag = tag, Key = key };
    }
}

/// <summary>The size of a replaced element: its CSS width and height, the intrinsic size and ratio, and the min and max sizes.</summary>
internal static class CssImageSize
{
    public static (double Width, double Height) Resolve(CssImage image, CssStyle style, double containingWidth, double maxHeight)
    {
        double? width = style.Width.IsAuto ? null : style.Width.Resolve(containingWidth);
        double? height = style.Height is { Kind: CssLengthKind.Points } fixedHeight ? fixedHeight.Value : null;
        var ratio = image.Height > 0 ? image.Width / image.Height : 1;
        var (w, h) = (width, height) switch
        {
            ({ } a, { } b) => (a, b),
            ({ } a, null) => (a, ratio > 0 ? a / ratio : image.Height),
            (null, { } b) => (b * ratio, b),
            _ => (image.Width, image.Height),
        };

        var max = style.MaxWidth.IsNone ? double.PositiveInfinity : style.MaxWidth.Resolve(containingWidth);
        var min = style.MinWidth.Resolve(containingWidth);
        if (w > max)
        {
            h = height is null ? h * max / w : h;
            w = max;
        }

        if (w < min)
        {
            h = height is null && w > 0 ? h * min / w : h;
            w = min;
        }

        // shortcut: a picture taller than the page area is scaled down to it (a browser splits it over pages).
        if (h > maxHeight && maxHeight > 0)
        {
            w *= maxHeight / h;
            h = maxHeight;
        }

        return (Math.Max(0, w), Math.Max(0, h));
    }
}

/// <summary>The text of list markers.</summary>
internal static class CssMarkers
{
    public static bool IsBullet(string type) => type is "disc" or "circle" or "square";

    public static string Text(string type, int ordinal) => type switch
    {
        "decimal-leading-zero" => ordinal.ToString("00", CultureInfo.InvariantCulture) + ".",
        "lower-alpha" or "lower-latin" when ordinal > 0 => ListNumbers.Format(ordinal, ListNumberFormat.LowerLetter) + ".",
        "upper-alpha" or "upper-latin" when ordinal > 0 => ListNumbers.Format(ordinal, ListNumberFormat.UpperLetter) + ".",
        "lower-roman" => ListNumbers.Format(ordinal, ListNumberFormat.LowerRoman) + ".",
        "upper-roman" => ListNumbers.Format(ordinal, ListNumberFormat.UpperRoman) + ".",
        "lower-greek" when ordinal > 0 => Greek(ordinal) + ".",
        _ => ordinal.ToString(CultureInfo.InvariantCulture) + ".",
    };

    private static string Greek(int number)
    {
        const string letters = "αβγδεζηθικλμνξοπρστυφχψω";
        var builder = new StringBuilder();
        while (number > 0)
        {
            number--;
            builder.Insert(0, letters[number % letters.Length]);
            number /= letters.Length;
        }

        return builder.ToString();
    }

}
