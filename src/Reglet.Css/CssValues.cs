using System.Globalization;

namespace Reglet;

/// <summary>A length as CSS gives it before layout: points, a percentage of the containing block, or <c>auto</c>.</summary>
internal readonly record struct CssLength(double Value, CssLengthKind Kind)
{
    public static CssLength Zero { get; } = new(0, CssLengthKind.Points);

    public static CssLength Auto { get; } = new(0, CssLengthKind.Auto);

    public static CssLength None { get; } = new(0, CssLengthKind.None);

    public bool IsAuto => Kind == CssLengthKind.Auto;

    public bool IsNone => Kind == CssLengthKind.None;

    public static CssLength Points(double value) => new(value, CssLengthKind.Points);

    /// <summary>The length in points; a percentage of <paramref name="reference"/>, auto and none as <paramref name="fallback"/>.</summary>
    public double Resolve(double reference, double fallback = 0) => Kind switch
    {
        CssLengthKind.Points => Value,

        // Nested percentages multiply; the result stays within the largest length, so no infinity reaches the PDF.
        CssLengthKind.Percent => Math.Clamp(Value * reference / 100, -CssValues.MaxLength, CssValues.MaxLength),
        _ => fallback,
    };
}

internal enum CssLengthKind
{
    Points,
    Percent,
    Auto,
    None,
}

/// <summary>Parsing of CSS values: lengths, colours and the words of a value.</summary>
internal static class CssValues
{
    /// <summary>CSS pixels per point: 96 pixels per inch.</summary>
    public const double Pixel = 0.75;

    /// <summary>The largest length in points (about a kilometre).</summary>
    public const double MaxLength = 2_800_000;

    // The named colours of CSS Color 4, as name and hex value.
    private const string NamedColors =
        "aliceblue f0f8ff antiquewhite faebd7 aqua 00ffff aquamarine 7fffd4 azure f0ffff beige f5f5dc bisque ffe4c4 black 000000 " +
        "blanchedalmond ffebcd blue 0000ff blueviolet 8a2be2 brown a52a2a burlywood deb887 cadetblue 5f9ea0 chartreuse 7fff00 " +
        "chocolate d2691e coral ff7f50 cornflowerblue 6495ed cornsilk fff8dc crimson dc143c cyan 00ffff darkblue 00008b " +
        "darkcyan 008b8b darkgoldenrod b8860b darkgray a9a9a9 darkgreen 006400 darkgrey a9a9a9 darkkhaki bdb76b darkmagenta 8b008b " +
        "darkolivegreen 556b2f darkorange ff8c00 darkorchid 9932cc darkred 8b0000 darksalmon e9967a darkseagreen 8fbc8f " +
        "darkslateblue 483d8b darkslategray 2f4f4f darkslategrey 2f4f4f darkturquoise 00ced1 darkviolet 9400d3 deeppink ff1493 " +
        "deepskyblue 00bfff dimgray 696969 dimgrey 696969 dodgerblue 1e90ff firebrick b22222 floralwhite fffaf0 forestgreen 228b22 " +
        "fuchsia ff00ff gainsboro dcdcdc ghostwhite f8f8ff gold ffd700 goldenrod daa520 gray 808080 green 008000 greenyellow adff2f " +
        "grey 808080 honeydew f0fff0 hotpink ff69b4 indianred cd5c5c indigo 4b0082 ivory fffff0 khaki f0e68c lavender e6e6fa " +
        "lavenderblush fff0f5 lawngreen 7cfc00 lemonchiffon fffacd lightblue add8e6 lightcoral f08080 lightcyan e0ffff " +
        "lightgoldenrodyellow fafad2 lightgray d3d3d3 lightgreen 90ee90 lightgrey d3d3d3 lightpink ffb6c1 lightsalmon ffa07a " +
        "lightseagreen 20b2aa lightskyblue 87cefa lightslategray 778899 lightslategrey 778899 lightsteelblue b0c4de " +
        "lightyellow ffffe0 lime 00ff00 limegreen 32cd32 linen faf0e6 magenta ff00ff maroon 800000 mediumaquamarine 66cdaa " +
        "mediumblue 0000cd mediumorchid ba55d3 mediumpurple 9370db mediumseagreen 3cb371 mediumslateblue 7b68ee " +
        "mediumspringgreen 00fa9a mediumturquoise 48d1cc mediumvioletred c71585 midnightblue 191970 mintcream f5fffa " +
        "mistyrose ffe4e1 moccasin ffe4b5 navajowhite ffdead navy 000080 oldlace fdf5e6 olive 808000 olivedrab 6b8e23 " +
        "orange ffa500 orangered ff4500 orchid da70d6 palegoldenrod eee8aa palegreen 98fb98 paleturquoise afeeee " +
        "palevioletred db7093 papayawhip ffefd5 peachpuff ffdab9 peru cd853f pink ffc0cb plum dda0dd powderblue b0e0e6 " +
        "purple 800080 rebeccapurple 663399 red ff0000 rosybrown bc8f8f royalblue 4169e1 saddlebrown 8b4513 salmon fa8072 " +
        "sandybrown f4a460 seagreen 2e8b57 seashell fff5ee sienna a0522d silver c0c0c0 skyblue 87ceeb slateblue 6a5acd " +
        "slategray 708090 slategrey 708090 snow fffafa springgreen 00ff7f steelblue 4682b4 tan d2b48c teal 008080 thistle d8bfd8 " +
        "tomato ff6347 turquoise 40e0d0 violet ee82ee wheat f5deb3 white ffffff whitesmoke f5f5f5 yellow ffff00 yellowgreen 9acd32";

    private static readonly Dictionary<string, Color> Named = ReadNamed();

    private static Dictionary<string, Color> ReadNamed()
    {
        var words = NamedColors.Split(' ');
        var result = new Dictionary<string, Color>(words.Length / 2, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i + 1 < words.Length; i += 2)
        {
            var rgb = int.Parse(words[i + 1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            result[words[i]] = new Color((byte)(rgb >> 16), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        }

        return result;
    }

    /// <summary>
    /// A length: px, pt, pc, in, cm, mm, q, em, rem, ex and ch (half an em), a percentage, or 0 without a unit.
    /// Null when the value is no length.
    /// </summary>
    public static CssLength? Length(string value, double fontSize, double rootFontSize)
    {
        var text = value.Trim().ToLowerInvariant();
        if (text == "auto")
        {
            return CssLength.Auto;
        }

        if (text == "none")
        {
            return CssLength.None;
        }

        var end = 0;
        while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] is '.' or '-' or '+' || (text[end] is 'e' && end > 0 && end + 1 < text.Length && (char.IsAsciiDigit(text[end + 1]) || text[end + 1] is '-' or '+'))))
        {
            end++;
        }

        if (end == 0 || !double.TryParse(text.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        {
            return null;
        }

        double? factor = text[end..] switch
        {
            "px" => Pixel,
            "pt" => 1,
            "pc" => 12,
            "in" => 72,
            "cm" => 72 / 2.54,
            "mm" => 72 / 25.4,
            "q" => 72 / 101.6,
            "em" => fontSize,
            "rem" => rootFontSize,
            "ex" or "ch" => fontSize / 2,
            "%" => null,
            "" when number == 0 => 1,
            _ => double.NaN,
        };
        if (factor is null)
        {
            return new CssLength(Math.Clamp(number, -100_000, 100_000), CssLengthKind.Percent);
        }

        // Lengths beyond a kilometre in either direction are cut there, so arithmetic with them stays finite.
        var points = number * factor.Value;
        return double.IsFinite(points) ? CssLength.Points(Math.Clamp(points, -MaxLength, MaxLength)) : null;
    }

    /// <summary>A plain number (a line-height factor, a font weight).</summary>
    public static double? Number(string value)
        => double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;

    /// <summary>
    /// A colour: a name, <c>#rgb</c>, <c>#rgba</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>, <c>rgb()</c>, <c>rgba()</c>, <c>hsl()</c> or
    /// <c>hsla()</c>. <c>transparent</c> and a colour of alpha 0 are valid and give null; the alpha of other colours is left out.
    /// </summary>
    public static bool TryColor(string value, out Color? color)
    {
        color = null;
        var text = value.Trim();
        if (text.Equals("transparent", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Named.TryGetValue(text, out var named))
        {
            color = named;
            return true;
        }

        if (text.StartsWith('#'))
        {
            var hex = text[1..];
            if (hex.Length is 3 or 4)
            {
                hex = string.Concat(hex.Select(c => new string(c, 2)));
            }

            if (hex.Length is not (6 or 8) || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value32))
            {
                return false;
            }

            if (hex.Length == 8)
            {
                if ((value32 & 0xFF) == 0)
                {
                    return true;
                }

                value32 >>= 8;
            }

            color = new Color((byte)(value32 >> 16), (byte)((value32 >> 8) & 0xFF), (byte)(value32 & 0xFF));
            return true;
        }

        var open = text.IndexOf('(', StringComparison.Ordinal);
        if (open < 0 || !text.EndsWith(')'))
        {
            return false;
        }

        var function = text[..open].Trim().ToLowerInvariant();
        var parts = text[(open + 1)..^1].Split([',', ' ', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is not (3 or 4))
        {
            return false;
        }

        if (parts.Length == 4 && Component(parts[3], 1) is { } alpha && alpha <= 0)
        {
            return true;
        }

        if (function is "rgb" or "rgba")
        {
            var channels = parts.Take(3).Select(part => Component(part, 255)).ToArray();
            if (channels.Any(channel => channel is null))
            {
                return false;
            }

            color = new Color(Byte(channels[0]!.Value), Byte(channels[1]!.Value), Byte(channels[2]!.Value));
            return true;
        }

        if (function is "hsl" or "hsla")
        {
            var hue = Number(parts[0].EndsWith("deg", StringComparison.OrdinalIgnoreCase) ? parts[0][..^3] : parts[0]);
            var saturation = Component(parts[1], 1);
            var lightness = Component(parts[2], 1);
            if (hue is null || saturation is null || lightness is null)
            {
                return false;
            }

            var (r, g, b) = Hsl(hue.Value, Math.Clamp(saturation.Value, 0, 1), Math.Clamp(lightness.Value, 0, 1));
            color = new Color(Byte(r * 255), Byte(g * 255), Byte(b * 255));
            return true;
        }

        return false;
    }

    /// <summary>A colour channel: a number of <paramref name="scale"/>, or a percentage of it.</summary>
    private static double? Component(string text, double scale)
        => text.EndsWith('%') ? Number(text[..^1]) * scale / 100 : Number(text);

    private static byte Byte(double value) => (byte)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);

    private static (double R, double G, double B) Hsl(double hue, double saturation, double lightness)
    {
        var h = ((hue % 360) + 360) % 360 / 360;
        var q = lightness < 0.5 ? lightness * (1 + saturation) : lightness + saturation - lightness * saturation;
        var p = 2 * lightness - q;
        return (Channel(p, q, h + 1.0 / 3), Channel(p, q, h), Channel(p, q, h - 1.0 / 3));

        static double Channel(double p, double q, double t)
        {
            t = t < 0 ? t + 1 : t > 1 ? t - 1 : t;
            return t < 1.0 / 6 ? p + (q - p) * 6 * t
                : t < 0.5 ? q
                : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6
                : p;
        }
    }

    /// <summary>The words of a value, a parenthesised function kept as one word (<c>1px solid rgb(0, 0, 0)</c>).</summary>
    public static List<string> Words(string value)
    {
        var words = new List<string>();
        var depth = 0;
        var start = -1;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsWhiteSpace(c) && depth == 0)
            {
                if (start >= 0)
                {
                    words.Add(value[start..i]);
                    start = -1;
                }

                continue;
            }

            if (start < 0)
            {
                start = i;
            }

            depth += c == '(' ? 1 : c == ')' && depth > 0 ? -1 : 0;
        }

        if (start >= 0)
        {
            words.Add(value[start..]);
        }

        return words;
    }
}
