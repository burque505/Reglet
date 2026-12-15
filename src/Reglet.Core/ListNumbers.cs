using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>A list item's number as its level's format writes it (the PDF and RTF writers draw the marker as text).</summary>
internal static class ListNumbers
{
    public static string Format(int number, ListNumberFormat format) => format switch
    {
        ListNumberFormat.LowerRoman => ToRoman(number).ToLowerInvariant(),
        ListNumberFormat.UpperRoman => ToRoman(number),
        ListNumberFormat.LowerLetter => ToLetters(number).ToLowerInvariant(),
        ListNumberFormat.UpperLetter => ToLetters(number),
        ListNumberFormat.DecimalZero when number is >= 0 and < 10 => "0" + number.ToString(CultureInfo.InvariantCulture),
        _ => number.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>The default label pattern of a numbered level (0-based): its own number with a dot, <c>"%N."</c>.</summary>
    public static string DefaultPattern(int level) => "%" + (level + 1).ToString(CultureInfo.InvariantCulture) + ".";

    /// <summary>
    /// the marker of a numbered item at <paramref name="level"/> (0-based): the level's <see cref="NumberingLevel.Label"/>
    /// (or <c>"%N."</c>) with each <c>%1</c> to <c>%9</c> replaced by <paramref name="numberAt"/> of that level (0-based),
    /// in that level's format, or in Arabic numerals under legal numbering. A placeholder of a level deeper than the item's
    /// is dropped, as Word does.
    /// </summary>
    public static string Label(NumberingDefinition definition, int level, Func<int, int> numberAt)
    {
        var spec = definition.Levels[level];
        var pattern = spec.Label ?? DefaultPattern(level);
        var builder = new StringBuilder(pattern.Length + 8);
        for (var index = 0; index < pattern.Length; index++)
        {
            var character = pattern[index];
            if (character == '%' && index + 1 < pattern.Length && pattern[index + 1] is >= '1' and <= '9')
            {
                var placeholder = pattern[++index] - '1';
                if (placeholder <= level)
                {
                    var format = spec.LegalNumbering && placeholder < level ? ListNumberFormat.Decimal : definition.Levels[placeholder].Format;
                    builder.Append(Format(numberAt(placeholder), format));
                }

                continue;
            }

            builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The longest label a reader keeps (Word's and RTF's limit for a level's text): a label is copied into every item's
    /// marker, so a longer one from a file is cut.
    /// </summary>
    public const int MaxLabelLength = 255;

    /// <summary>
    /// a numbered label pattern as the model keeps it: null when it is the level's default (<c>"%N."</c>), so a file
    /// with ordinary numbering reads as before; at most <see cref="MaxLabelLength"/> characters.
    /// </summary>
    public static string? PatternOrNull(string? pattern, int level)
        => string.IsNullOrEmpty(pattern) || pattern == DefaultPattern(level) ? null : Capped(pattern);

    /// <summary>A label cut to <see cref="MaxLabelLength"/> characters, not inside a surrogate pair.</summary>
    private static string Capped(string label)
    {
        if (label.Length <= MaxLabelLength)
        {
            return label;
        }

        var length = char.IsHighSurrogate(label[MaxLabelLength - 1]) ? MaxLabelLength - 1 : MaxLabelLength;
        return label[..length];
    }

    /// <summary>
    /// a bullet as Unicode text: the private-use characters of the symbol fonts (Word writes U+F0B7 in Symbol for its
    /// round bullet) become the characters they show; a bullet in a symbol font with no known equivalent, an empty one
    /// and a control character give null (the writer's own bullet).
    /// </summary>
    public static string? BulletText(string? text, string? font)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var character = text[0];
        var symbolFont = font is not null
            && (font.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase) || font.StartsWith("Wingdings", StringComparison.OrdinalIgnoreCase)
                || font.StartsWith("Webdings", StringComparison.OrdinalIgnoreCase) || font.StartsWith("OpenSymbol", StringComparison.OrdinalIgnoreCase));
        if (character is >= '\uF000' and <= '\uF0FF' || symbolFont)
        {
            var code = character >= '\uF000' ? character - 0xF000 : character;
            var wingdings = font?.StartsWith("Wingdings", StringComparison.OrdinalIgnoreCase) == true;
            var mapped = (wingdings, code) switch
            {
                (false, 0xB7) => "\u2022",
                (false, 0xA8) => "\u2666",
                (false, 0xDE) => "\u21D2",
                (true, 0xA7) => "\u25AA",
                (true, 0x6C) => "\u25CF",
                (true, 0x6E) => "\u25A0",
                (true, 0x71) => "\u2751",
                (true, 0x75) => "\u25C6",
                (true, 0x76) => "\u2756",
                (true, 0xD8) => "\u27A2",
                (true, 0xFC) => "\u2713",
                _ => null,
            };
            if (mapped is not null || character >= '\uF000')
            {
                return mapped;
            }

            // (OpenSymbol is a Unicode font: its bullets are the characters they look like.)
            return font!.StartsWith("OpenSymbol", StringComparison.OrdinalIgnoreCase) && !char.IsControl(character) ? text : null;
        }

        return char.IsControl(character) ? null : text;
    }

    /// <summary>A bullet as the model keeps it: null when it is the writers' default bullet of the level (0-based).</summary>
    public static string? BulletOrNull(string? text, string? font, int level)
        => BulletText(text, font) is { } bullet && bullet != DefaultBullet(level) ? Capped(bullet) : null;

    /// <summary>The bullet the writers give a level (0-based) of their own: three characters in rotation.</summary>
    public static string DefaultBullet(int level) => (level % 3) switch
    {
        0 => "\u2022",
        1 => "\u25E6",
        _ => "\u25AA",
    };

    private static string ToRoman(int number)
    {
        if (number is < 1 or > 3999)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        ReadOnlySpan<(int Value, string Text)> numerals =
        [
            (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"),
            (100, "C"), (90, "XC"), (50, "L"), (40, "XL"),
            (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I"),
        ];

        var builder = new StringBuilder();
        foreach (var (value, text) in numerals)
        {
            while (number >= value)
            {
                builder.Append(text);
                number -= value;
            }
        }

        return builder.ToString();
    }

    private static string ToLetters(int number)
    {
        if (number < 1)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        var builder = new StringBuilder();
        while (number > 0)
        {
            number--;
            builder.Insert(0, (char)('A' + number % 26));
            number /= 26;
        }

        return builder.ToString();
    }
}

/// <summary>
/// The running numbers of list items as Word counts them: lists of one numbering definition continue each other, and an
/// item resets the deeper levels below it.
/// </summary>
internal sealed class ListCounters
{
    private readonly Dictionary<(string Name, int Level), int> _counters = [];

    /// <summary>
    /// The marker of the next item at <paramref name="level"/> (0-based): its label (see <see cref="ListNumbers.Label"/>),
    /// or the level's own bullet, else <paramref name="bullet"/>.
    /// </summary>
    public string Next(NumberingDefinition definition, int level, string bullet)
    {
        for (var deeper = level + 1; deeper < NumberingDefinition.MaxLevels; deeper++)
        {
            _counters.Remove((definition.Name, deeper));
        }

        var spec = definition.Levels[level];
        if (spec.Kind == ListKind.Bullet)
        {
            return spec.Label ?? bullet;
        }

        _counters[(definition.Name, level)] = _counters.TryGetValue((definition.Name, level), out var current) ? current + 1 : spec.Start;
        return ListNumbers.Label(definition, level, Current);

        // A level above that has no item yet counts as its start, as Word shows it.
        int Current(int at) => _counters.TryGetValue((definition.Name, at), out var number) ? number : definition.Levels[at].Start;
    }
}
