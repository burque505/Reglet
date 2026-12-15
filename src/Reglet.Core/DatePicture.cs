using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>Shows a date with a Word date picture (<see cref="DateField.Format"/>).</summary>
internal static class DatePicture
{
    /// <summary>The longest picture kept; a longer one is no date picture.</summary>
    public const int MaxLength = 64;

    /// <summary>The DATE field code, with the picture of the date when it has one.</summary>
    public static string Instruction(DateField date)
        => date.Format is { Length: > 0 and <= MaxLength } picture && !picture.Contains('"')
            ? $"DATE \\@ \"{picture}\""
            : "DATE";

    /// <summary>The date as the picture shows it (English names); without a picture <c>yyyy-MM-dd</c>.</summary>
    public static string Format(DateTimeOffset value, string? picture)
    {
        if (string.IsNullOrEmpty(picture) || picture.Length > MaxLength)
        {
            return value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        try
        {
            return value.ToString(NetFormat(picture, value), CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            return value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The .NET custom format of a Word picture: the letters of the date and time parts are the same
    /// (Word also takes y and d in capitals), AM/PM becomes tt (am/pm the lower case text of the
    /// value), every other character is literal.
    /// </summary>
    private static string NetFormat(string picture, DateTimeOffset value)
    {
        var result = new StringBuilder(picture.Length * 2);
        for (var index = 0; index < picture.Length; index++)
        {
            var character = picture[index];
            if (character == '\'')
            {
                // Quoted text: literal up to the closing quote.
                var end = picture.IndexOf('\'', index + 1);
                var literal = end < 0 ? picture[(index + 1)..] : picture[(index + 1)..end];
                foreach (var quoted in literal)
                {
                    result.Append('\\').Append(quoted);
                }

                index = end < 0 ? picture.Length : end;
            }
            else if (string.Compare(picture, index, "AM/PM", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
            {
                if (character == 'a')
                {
                    result.Append(value.Hour < 12 ? "\\a\\m" : "\\p\\m");
                }
                else
                {
                    result.Append("tt");
                }

                index += 4;
            }
            else if (character is 'd' or 'D')
            {
                result.Append('d');
            }
            else if (character is 'y' or 'Y')
            {
                result.Append('y');
            }
            else if (character is 'M' or 'H' or 'h' or 'm' or 's')
            {
                result.Append(character);
            }
            else
            {
                result.Append('\\').Append(character);
            }
        }

        // One letter alone is a .NET standard format ("d" is the short date): % makes it the custom one (the day).
        return result.Length == 1 ? "%" + result : result.ToString();
    }
}
