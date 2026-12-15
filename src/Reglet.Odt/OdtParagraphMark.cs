namespace Reglet;

/// <summary>
/// The paragraph mark's font size as Word shows it in an .odt: Word takes the mark's (and the last line's) height
/// from the paragraph style's text properties, which ODF has no separate place for. When the mark's size differs from
/// the text's, the paragraph style states the mark's size, and every run without a size of its own states the text's,
/// so the text keeps it.
/// </summary>
internal static class OdtParagraphMark
{
    /// <summary>The size the paragraph's text has when a run states none: its style's, its named style's, the document's.</summary>
    public static double TextSize(ParagraphStyle style, IReadOnlyList<ParagraphStyle>? namedStyles, double defaultFontSize)
        => style.FontSize?.Points
            ?? (style.StyleName is { } name ? namedStyles?.FirstOrDefault(named => named.StyleName == name)?.FontSize?.Points : null)
            ?? defaultFontSize;

    /// <summary>The mark size the paragraph style states, or null when the mark's size is the text's (or unset).</summary>
    public static Length? Size(ParagraphStyle? style, IReadOnlyList<ParagraphStyle>? namedStyles, double defaultFontSize)
        => style?.MarkFontSize is { } mark && Math.Abs(mark.Points - TextSize(style, namedStyles, defaultFontSize)) > 0.01
            ? mark
            : null;

    /// <summary>The run formatting the paragraph's ODT style states: its own, with the mark's size.</summary>
    public static RunFormat Base(ParagraphStyle style, IReadOnlyList<ParagraphStyle>? namedStyles, double defaultFontSize)
    {
        var format = RunFormat.HasFormatting(style) ? RunFormat.Of(style) : RunFormat.Empty;
        return Size(style, namedStyles, defaultFontSize) is { } mark ? format with { FontSize = mark } : format;
    }

    /// <summary>A resolved run's formatting with the text's size stated when the style states the mark's.</summary>
    public static RunFormat WithTextSize(RunFormat resolved, ParagraphStyle? style, IReadOnlyList<ParagraphStyle>? namedStyles, double defaultFontSize)
        => style is not null && resolved.FontSize is null && Size(style, namedStyles, defaultFontSize) is not null
            ? resolved with { FontSize = Length.FromPoints(TextSize(style, namedStyles, defaultFontSize)) }
            : resolved;
}
