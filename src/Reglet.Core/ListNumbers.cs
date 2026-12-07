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
        _ => number.ToString(CultureInfo.InvariantCulture),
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

    /// <summary>The marker of the next item at <paramref name="level"/> (0-based): its number with a dot, or <paramref name="bullet"/>.</summary>
    public string Next(NumberingDefinition definition, int level, string bullet)
    {
        for (var deeper = level + 1; deeper < NumberingDefinition.MaxLevels; deeper++)
        {
            _counters.Remove((definition.Name, deeper));
        }

        var spec = definition.Levels[level];
        if (spec.Kind == ListKind.Bullet)
        {
            return bullet;
        }

        var number = _counters[(definition.Name, level)] = _counters.TryGetValue((definition.Name, level), out var current) ? current + 1 : spec.Start;
        return ListNumbers.Format(number, spec.Format) + ".";
    }
}
