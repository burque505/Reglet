using System.Text;
using System.Xml.Linq;

namespace Reglet;

/// <summary>
/// The date styles of a package (<c>number:date-style</c>) as Word date pictures, so a date
/// field keeps how the document shows it (<see cref="DateField.Format"/>).
/// </summary>
internal static class OdtDates
{
    private static readonly XNamespace Number = OdtNamespaces.Number;
    private static readonly XNamespace Style = OdtNamespaces.Style;

    /// <summary>The pictures of the date styles of the parts, by style name; content.xml wins over styles.xml.</summary>
    public static IReadOnlyDictionary<string, string> Read(XElement? content, XElement? styles)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var root in new[] { styles, content })
        {
            foreach (var dateStyle in root?.Descendants(Number + "date-style") ?? [])
            {
                if (dateStyle.Attribute(Style + "name")?.Value is { } name && PictureOf(dateStyle) is { } picture)
                {
                    result[name] = picture;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The Word picture of a date style, or null when it uses a part Word has no picture for
    /// (era, quarter, week) or is too long.
    /// </summary>
    public static string? PictureOf(XElement dateStyle)
    {
        var twelveHours = dateStyle.Element(Number + "am-pm") is not null;
        var picture = new StringBuilder();
        foreach (var part in dateStyle.Elements())
        {
            if (part.Name.Namespace != Number)
            {
                continue;
            }

            var isLong = part.Attribute(Number + "style")?.Value == "long";
            switch (part.Name.LocalName)
            {
                case "day":
                    picture.Append(isLong ? "dd" : "d");
                    break;
                case "month":
                    picture.Append(part.Attribute(Number + "textual")?.Value == "true"
                        ? isLong ? "MMMM" : "MMM"
                        : isLong ? "MM" : "M");
                    break;
                case "year":
                    picture.Append(isLong ? "yyyy" : "yy");
                    break;
                case "day-of-week":
                    picture.Append(isLong ? "dddd" : "ddd");
                    break;
                case "hours":
                    picture.Append(twelveHours ? isLong ? "hh" : "h" : isLong ? "HH" : "H");
                    break;
                case "minutes":
                    picture.Append(isLong ? "mm" : "m");
                    break;
                case "seconds":
                    picture.Append(isLong ? "ss" : "s");
                    break;
                case "am-pm":
                    picture.Append("AM/PM");
                    break;
                case "text":
                    if (!AppendText(picture, part.Value))
                    {
                        return null;
                    }

                    break;
                default:
                    return null;
            }
        }

        return picture.Length is > 0 and <= DatePicture.MaxLength ? picture.ToString() : null;
    }

    /// <summary>Literal text: letters in single quotes (a letter is a date part in a picture); false for a quote.</summary>
    private static bool AppendText(StringBuilder picture, string text)
    {
        if (text.Contains('\'') || text.Contains('"'))
        {
            return false;
        }

        var quoted = text.Any(char.IsLetter);
        picture.Append(quoted ? "'" + text + "'" : text);
        return true;
    }
}
