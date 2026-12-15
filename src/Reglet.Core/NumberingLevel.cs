namespace Reglet;

/// <summary>
/// one level of a <see cref="NumberingDefinition"/>: the kind, the number format, the start
/// value and the formatting of the number or bullet.
/// </summary>
public sealed record NumberingLevel
{
    private ListKind _kind = ListKind.Number;
    private ListNumberFormat _format = ListNumberFormat.Decimal;
    private int _start = 1;

    /// <summary>Bullet or numbered level (default: <see cref="ListKind.Number"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The kind is unknown.</exception>
    public ListKind Kind
    {
        get => _kind;
        init
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown list kind.");
            }

            _kind = value;
        }
    }

    /// <summary>
    /// Number format of a numbered level (default: <see cref="ListNumberFormat.Decimal"/>).
    /// Ignored for bullet levels.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The format is unknown.</exception>
    public ListNumberFormat Format
    {
        get => _format;
        init
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown list number format.");
            }

            _format = value;
        }
    }

    /// <summary>First number of a numbered level (default 1). Ignored for bullet levels.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The start value is less than 1.</exception>
    public int Start
    {
        get => _start;
        init
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Start value must be at least 1.");
            }

            _start = value;
        }
    }

    /// <summary>
    /// the color of the number or of the bullet (phase AJ, AJ04); null means the color of the
    /// text. The formats that have no list styles per list (ODT) report the value.
    /// </summary>
    public Color? NumberColor { get; init; }

    /// <summary>
    /// the number or the bullet is written in bold (phase AJ, AJ04); false means normal.
    /// </summary>
    public bool NumberBold { get; init; }

    /// <summary>
    /// what follows the marker before the text: a tab (default), a space or nothing. DOCX
    /// (<c>w:suff</c>), RTF (<c>\levelfollow</c>) and ODT (<c>text:label-followed-by</c>) keep it; the PDF
    /// starts the text after a tab at the item indent, else right after the marker.
    /// </summary>
    public ListSuffix Suffix { get; init; }

    /// <summary>
    /// the marker's text. For a numbered level a pattern in which <c>%1</c> to <c>%9</c> stand for the current numbers
    /// of levels 1 to 9, each in its own level's format: <c>"%1.%2"</c>, <c>"(%3)"</c>, <c>"Section %1.%2"</c>,
    /// <c>"ARTICLE %1."</c>. For a bullet level the bullet character. Null (default) means the level's number with a
    /// dot (<c>"%N."</c>), or the writer's own bullet. DOCX (<c>w:lvlText</c>) and RTF (<c>\leveltext</c>) keep any
    /// pattern; ODT keeps the text before and after the numbers and how many levels are shown.
    /// </summary>
    public string? Label { get; init; }

    /// <summary>
    /// the numbers of the levels above this one in <see cref="Label"/> are written as Arabic numerals, whatever their own
    /// format; this level's own number keeps its format, as Word shows it (Word's legal numbering, <c>w:isLgl</c>:
    /// "Section 1.01" under "ARTICLE I", the 01 being this level's zero-padded number). False (default) uses each level's
    /// format.
    /// </summary>
    public bool LegalNumbering { get; init; }

    /// <summary>
    /// where the text of an item at this level starts, from the left edge of the text area (Word's <c>w:ind</c> of the
    /// level, RTF's <c>\li</c> of <c>\listlevel</c>, ODT's <c>fo:margin-left</c> of the level). Null (default) means
    /// 0.5 inch per level (36 pt for the first level, 72 pt for the second …). The paragraph of an item adds its own
    /// <see cref="ParagraphStyle.LeftIndent"/> to it.
    /// </summary>
    public Length? LeftIndent { get; init; }

    /// <summary>
    /// where the first line of an item starts, the marker with it, relative to <see cref="LeftIndent"/>: negative
    /// hangs the marker to the left of the text (Word's hanging indent). Null (default) means −18 pt. The paragraph of
    /// an item can set its own <see cref="ParagraphStyle.FirstLineIndent"/>, which wins over this.
    /// </summary>
    public Length? FirstLineIndent { get; init; }
}
