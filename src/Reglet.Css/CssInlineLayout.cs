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
}

/// <summary>The smallest piece of a line: a word, a space, an image, an anchor or an inside list bullet.</summary>
internal sealed class CssAtom
{
    public required CssAtomKind Kind { get; init; }

    public required CssStyle Style { get; init; }

    public CssSpan? Span { get; init; }

    public string Text { get; init; } = string.Empty;

    public PdfFontHandle? Font { get; init; }

    public double Width { get; set; }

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

    /// <summary>Set when the line is placed: the left edge, and the extra width of a justified space.</summary>
    public double X { get; set; }

    public double Extra { get; set; }
}

/// <summary>A line box: its atoms, its height above and below the baseline, and where it starts.</summary>
internal sealed class CssLine
{
    public List<CssAtom> Atoms { get; } = [];

    public double Top { get; set; }

    public double Bottom { get; set; }

    public double Height => Top + Bottom;

    /// <summary>Offset of the first atom from the content edge (indent and alignment).</summary>
    public double Left { get; set; }

    public bool Forced { get; set; }
}

/// <summary>Breaks the inline content of a block into lines (CSS 2.1 §9.4.2, §10.8, §16).</summary>
internal sealed class CssInlineLayout(CssFonts fonts, double pageHeight)
{
    private const double BulletSize = 0.35;

    /// <summary>The lines of a block of width <paramref name="width"/>; an inside marker opens the first line.</summary>
    public List<CssLine> Lines(CssBlock block, double width, CssMarker? insideMarker, CancellationToken cancellationToken)
    {
        var atoms = Atoms(block.Inlines!, width, insideMarker);
        var indent = block.Style.TextIndent.Resolve(width);
        var lines = new List<CssLine>();
        var line = new CssLine();
        var lastBreak = -1;

        // The width of the line's atoms, and whether it holds more than anchors.
        var lineWidth = 0.0;
        var hasContent = false;

        void Finish(bool forced)
        {
            line.Forced = forced;
            lines.Add(line);
            line = new CssLine();
            lastBreak = -1;
            lineWidth = 0;
            hasContent = false;
            if ((lines.Count & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        void Add(CssAtom atom)
        {
            line.Atoms.Add(atom);
            lineWidth += atom.Width;
            hasContent |= atom.Kind != CssAtomKind.Anchor;
        }

        foreach (var atom in atoms)
        {
            if (atom is null)
            {
                Finish(forced: true);
                continue;
            }

            if (atom.Kind == CssAtomKind.Space && atom.Collapsible && !hasContent)
            {
                continue;
            }

            // The first line is narrower by the indent.
            var limit = lines.Count == 0 ? width - indent : width;
            if (atom.Kind is CssAtomKind.Word or CssAtomKind.Image && lastBreak >= 0 && lineWidth + atom.Width > limit + 1e-6)
            {
                var rest = line.Atoms.GetRange(lastBreak + 1, line.Atoms.Count - lastBreak - 1);
                line.Atoms.RemoveRange(lastBreak + 1, rest.Count);
                Finish(forced: false);
                foreach (var item in rest.SkipWhile(item => item.Kind == CssAtomKind.Space && item.Collapsible))
                {
                    Add(item);
                }

                lastBreak = line.Atoms.FindLastIndex(item => item.BreakAfter);
            }

            if (atom.Kind == CssAtomKind.Image && atom.Style.Wraps && line.Atoms.Count > 0 && line.Atoms[^1].Kind != CssAtomKind.Space)
            {
                lastBreak = line.Atoms.Count - 1;
            }

            Add(atom);
            if (atom.BreakAfter)
            {
                lastBreak = line.Atoms.Count - 1;
            }
        }

        if (hasContent || line.Atoms.Count > 0 && lines.Count == 0)
        {
            Finish(forced: false);
        }
        else if (line.Atoms.Count > 0)
        {
            lines[^1].Atoms.AddRange(line.Atoms);
        }

        // A block whose content collapsed to nothing has no line box (only anchors keep one to stand at).
        if (lines.Count == 1 && lines[0].Atoms.All(item => item.Kind == CssAtomKind.Anchor) && !lines[0].Forced)
        {
            lines[0].Top = lines[0].Bottom = 0;
            return lines[0].Atoms.Count == 0 ? [] : lines;
        }

        var strut = Strut(block.Style);
        for (var i = 0; i < lines.Count; i++)
        {
            var current = lines[i];
            current.Top = strut.Top;
            current.Bottom = strut.Bottom;
            foreach (var atom in current.Atoms)
            {
                if (atom.Kind != CssAtomKind.Anchor)
                {
                    current.Top = Math.Max(current.Top, atom.Top);
                    current.Bottom = Math.Max(current.Bottom, atom.Bottom);
                }
            }

            Align(current, block.Style, width, first: i == 0, last: i == lines.Count - 1);
        }

        return lines;
    }

    /// <summary>
    /// The narrowest width the content fits without overflowing (its widest unbreakable piece) and the width it takes
    /// without breaking a line (CSS 2.1 §17.5.2.2, min-content and max-content).
    /// </summary>
    public (double Min, double Max) Intrinsic(CssBlock block)
    {
        var atoms = Atoms(block.Inlines!, 0, null);
        var indent = block.Style.TextIndent.Kind == CssLengthKind.Points ? block.Style.TextIndent.Value : 0;
        double min = 0, max = 0, piece = 0, line = indent, hanging = 0;
        foreach (var atom in atoms)
        {
            if (atom is null)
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

            if (atom.Kind == CssAtomKind.Image && atom.Style.Wraps && piece > 0)
            {
                min = Math.Max(min, piece);
                piece = 0;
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
    private List<CssAtom?> Atoms(List<CssInline> inlines, double width, CssMarker? insideMarker)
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
                case CssLineBreak:
                    atoms.Add(null);
                    afterSpace = true;
                    break;
                case CssAnchor anchor:
                    atoms.Add(new CssAtom { Kind = CssAtomKind.Anchor, Style = anchor.Style, Span = anchor.Span, Text = anchor.Name });
                    break;
                case CssImageInline image:
                    var (imageWidth, imageHeight) = CssImageSize.Resolve(image.Image, image.Style, width, pageHeight);
                    atoms.Add(new CssAtom
                    {
                        Kind = CssAtomKind.Image,
                        Style = image.Style,
                        Span = image.Span,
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

        void AddWord()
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
                Text = content,
                Font = font,
                Width = font.Measure(content, style.FontSize) + style.LetterSpacing * new StringInfo(content).LengthInTextElements,
                Top = top,
                Bottom = bottom,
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
        yield return new CssAtom { Kind = CssAtomKind.Word, Style = style, Text = text, Font = font, Width = font.Measure(text, style.FontSize), Top = top, Bottom = bottom };
        yield return new CssAtom { Kind = CssAtomKind.Space, Style = style, Text = " ", Font = font, Width = space, Top = top, Bottom = bottom };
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
