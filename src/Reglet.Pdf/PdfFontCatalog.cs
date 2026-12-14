namespace Reglet;

/// <summary>
/// resolves fonts: caller-provided TrueType fonts are embedded (matching
/// style from the <see cref="FontCollection"/>, missing attributes synthetic), otherwise
/// the default fonts with WinAnsi are used.
/// </summary>
internal sealed class PdfFontCatalog
{
    private readonly PdfStandardFontManager _standardFonts;
    private readonly PdfTrueTypeFontManager? _embeddedFonts;
    private readonly FontCollection? _embeddedSources;
    private readonly bool _requireEmbeddedFonts;

    // PDF/A and PDF/UA forbid drawing the replacement glyph of an embedded font.
    private readonly bool _requireGlyphs;
    private readonly string? _defaultFamily;
    private readonly Dictionary<string, PdfFontHandle> _handles = new(StringComparer.Ordinal);
    private readonly FontCollection? _restrictedFonts;
    private readonly UnsupportedFeatureHandler? _handler;
    // Each font once, by the face itself (several restricted fonts may share an empty PostScript name).
    private readonly HashSet<FontFace> _reportedRestricted = new(ReferenceEqualityComparer.Instance);

    // Each family and style is looked up once; GetFont is called for every run of text.
    private readonly HashSet<(string Family, bool Bold, bool Italic)> _checkedRestricted = [];

    public PdfFontCatalog(
        PdfStandardFontManager standardFonts,
        PdfTrueTypeFontManager? embeddedFonts,
        FontCollection? embeddedSources,
        bool requireEmbeddedFonts = false,
        string? defaultFamily = null,
        FontCollection? restrictedFonts = null,
        UnsupportedFeatureHandler? handler = null,
        bool requireGlyphs = false)
    {
        _requireGlyphs = requireGlyphs || requireEmbeddedFonts;
        _restrictedFonts = restrictedFonts;
        _handler = handler;
        _defaultFamily = defaultFamily;
        ArgumentNullException.ThrowIfNull(standardFonts);
        _standardFonts = standardFonts;
        _embeddedFonts = embeddedFonts;
        _embeddedSources = embeddedSources;
        _requireEmbeddedFonts = requireEmbeddedFonts;
    }

    /// <summary>The fallback families of the embedded fonts (<see cref="FontCollection.FallbackFamilies"/>).</summary>
    public IReadOnlyList<string> FallbackFamilies => _embeddedFonts is not null ? _embeddedSources?.FallbackFamilies ?? [] : [];

    public PdfFontHandle GetFont(string? family, bool bold, bool italic)
    {
        ReportRestricted(family, bold, italic);
        if (_embeddedFonts is not null && _embeddedSources is not null)
        {
            // Without its own family, the default font is searched under the key ""
            // (e.g. for headers/footers in PDF/A).
            var lookup = string.IsNullOrEmpty(family) ? string.Empty : family;

            // Text without its own family uses the document's default family
            // (DocumentDefaults.FontFamily) if no font was registered under the empty key.
            if (lookup.Length == 0 && !_embeddedSources.Contains(lookup) && !string.IsNullOrEmpty(_defaultFamily))
            {
                lookup = _defaultFamily;
            }

            if (_embeddedSources.Match(lookup, bold, italic) is { } match)
            {
                // N11: the matching style (variant file) is embedded; only attributes for which
                // for which no file is present are reproduced synthetically.
                var embeddedKey = "embedded:" + lookup.ToUpperInvariant() + ":" + (bold ? "b" : "-") + (italic ? "i" : "-");
                if (!_handles.TryGetValue(embeddedKey, out var embeddedHandle))
                {
                    var embedded = _embeddedFonts.GetFont(lookup, match.Face);
                    embeddedHandle = new PdfFontHandle(
                        () => embedded.ResourceName,
                        new PdfEmbeddedFontMetrics(embedded.Font),
                        isEmbedded: true,
                        text => EncodeGlyphs(embedded, text),
                        text => CanEncodeGlyphs(embedded.Font, text),
                        syntheticBold: match.SyntheticBold,
                        syntheticItalic: match.SyntheticItalic,
                        shaper: embedded.Shaper,
                        recordShaped: embedded.RecordShaped,
                        requireGlyphs: _requireGlyphs);
                    _handles[embeddedKey] = embeddedHandle;
                }

                return embeddedHandle;
            }
        }

        if (_requireEmbeddedFonts)
        {
            throw new UnsupportedFeatureException(
                "PDF/A: text without an embedded font is not supported; provide the font family in PdfWriteOptions.Fonts or PdfWriteOptions.FontCollection (empty key for the default font).");
        }

        var baseFont = PdfStandardFonts.Resolve(string.IsNullOrEmpty(family) ? _defaultFamily : family, bold, italic);
        var standardKey = "standard:" + baseFont;
        if (!_handles.TryGetValue(standardKey, out var standardHandle))
        {
            standardHandle = new PdfFontHandle(
                () => _standardFonts.GetFont(baseFont),
                new PdfStandardFontMetrics(baseFont),
                isEmbedded: false,
                PdfWinAnsi.Encode,
                PdfWinAnsi.CanEncode);
            _handles[standardKey] = standardHandle;
        }

        return standardHandle;
    }

    /// <summary>
    /// Reports a font whose license forbids embedding once, when text asks for its family and gets another font
    /// because of it; a restricted font the document never asks for is not reported.
    /// </summary>
    private void ReportRestricted(string? family, bool bold, bool italic)
    {
        if (_restrictedFonts is null || _handler is null)
        {
            return;
        }

        var lookup = string.IsNullOrEmpty(family) ? string.Empty : family;
        if (lookup.Length == 0 && !_restrictedFonts.Contains(lookup) && !string.IsNullOrEmpty(_defaultFamily))
        {
            lookup = _defaultFamily;
        }

        if (!_checkedRestricted.Add((lookup.ToUpperInvariant(), bold, italic)))
        {
            return;
        }

        // Reported when the family has no embeddable font at all (its text falls back), or when the requested style
        // exists only as a restricted font (an embeddable style of the family is drawn instead).
        if (_restrictedFonts.Match(lookup, bold, italic) is { } restricted
            && (_embeddedSources?.Match(lookup, bold, italic) is not { } embeddable
                || (restricted is { SyntheticBold: false, SyntheticItalic: false } && embeddable is not { SyntheticBold: false, SyntheticItalic: false }))
            && _reportedRestricted.Add(restricted.Face))
        {
            var name = restricted.Face.PostScriptName is { Length: > 0 } postScript ? postScript : $"{restricted.Face.FamilyName} {restricted.Face.StyleName}";
            _handler.Report($"PDF: the font '{name}' does not permit embedding according to its license (OS/2 fsType) and is not used.");
        }
    }

    private static byte[] EncodeGlyphs(PdfEmbeddedFont embedded, string text)
    {
        var bytes = new List<byte>(text.Length * 2);
        foreach (var rune in text.EnumerateRunes())
        {
            var glyph = embedded.Font.GetGlyphId(rune.Value);
            embedded.Record(glyph, rune.ToString());
            bytes.Add((byte)(glyph >> 8));
            bytes.Add((byte)(glyph & 0xFF));
        }

        return bytes.ToArray();
    }

    private static bool CanEncodeGlyphs(TrueTypeFont font, string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (font.GetGlyphId(rune.Value) == 0)
            {
                return false;
            }
        }

        return true;
    }
}
