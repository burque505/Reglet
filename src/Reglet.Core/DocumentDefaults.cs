namespace Reglet;

/// <summary>Document-wide defaults (the default style).</summary>
public sealed record DocumentDefaults
{
    private string _fontFamily = "Calibri";
    private string? _eastAsianFontFamily;
    private Length _fontSize = Length.FromPoints(11);
    private ParagraphStyle _paragraphStyle = ParagraphStyle.Default;

    /// <summary>Documented initial values.</summary>
    public static DocumentDefaults Default { get; } = new();

    /// <summary>Default font family.</summary>
    public string FontFamily
    {
        get => _fontFamily;
        init => _fontFamily = !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException("Font family must not be empty.", nameof(FontFamily));
    }

    /// <summary>
    /// The default font for East Asian characters (<see cref="TextRun.EastAsianFontFamily"/>); null means
    /// <see cref="FontFamily"/>. DOCX writes it to <c>w:docDefaults</c>, ODT to the default style.
    /// </summary>
    public string? EastAsianFontFamily
    {
        get => _eastAsianFontFamily;
        init => _eastAsianFontFamily = value is null || !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException("Font family must not be empty.", nameof(EastAsianFontFamily));
    }

    /// <summary>Default font size.</summary>
    public Length FontSize
    {
        get => _fontSize;
        init => _fontSize = value.Points > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(FontSize), "Font size must be positive.");
    }

    /// <summary>
    /// Whether the space after a paragraph and the space before the next add up, as Word lays out a document whose
    /// settings say so (<c>w:doNotUseHTMLParagraphAutoSpacing</c>, which documents Word makes carry). False, the
    /// default, means the larger of the two is the gap: Word's layout of a document without that setting, and the PDF
    /// layout's. The DOCX reader and writer keep the setting; the RTF writer writes <c>\htmautsp</c> when this is
    /// false and the RTF reader reads it. The PDF layout always uses the larger of the two.
    /// </summary>
    public bool AddParagraphSpacing { get; init; }

    /// <summary>Default text color.</summary>
    public Color TextColor { get; init; } = Color.Black;

    /// <summary>
    /// Default paragraph style. Readers fill it from <c>w:docDefaults/w:pPrDefault</c> or the ODT
    /// default style; DOCX and ODT write it and the PDF layout applies it to a document built from
    /// the model.
    /// </summary>
    public ParagraphStyle ParagraphStyle
    {
        get => _paragraphStyle;
        init => _paragraphStyle = value ?? throw new ArgumentNullException(nameof(ParagraphStyle));
    }
}
