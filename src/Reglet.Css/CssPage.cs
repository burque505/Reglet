using System.Text;

namespace Reglet;

/// <summary>
/// The page box of step 10a (CSS Paged Media): <c>size</c> and <c>margin</c> of the <c>@page</c> rules of the document's
/// style sheets for print. Rules with a page selector (<c>:first</c>, named pages) are left for step 10e.
/// </summary>
internal static class CssPage
{
    /// <summary>The paper and its margins in points: <paramref name="size"/> and <paramref name="margins"/> unless an <c>@page</c> rule sets them.</summary>
    public static (double Width, double Height, double Top, double Right, double Bottom, double Left) Read(
        HtmlNode root, PageSize size, PageMargins margins, Action<string> warn)
    {
        var width = size.Width.Points;
        var height = size.Height.Points;
        var sides = new[] { margins.Top.Points, margins.Right.Points, margins.Bottom.Points, margins.Left.Points };
        foreach (var body in Rules(root, warn))
        {
            foreach (var (property, value) in HtmlStyles.Declarations(body))
            {
                var words = CssValues.Words(value.ToLowerInvariant());
                switch (property)
                {
                    case "size":
                        (width, height) = Size(words, width, height);
                        break;
                    case "margin" when words.Count is >= 1 and <= 4:
                        var lengths = words.Select(word => Length(word, width)).ToList();
                        if (lengths.All(length => length is not null))
                        {
                            var values = lengths.Select(length => length!.Value).ToList();
                            (sides[0], sides[1], sides[2], sides[3]) = values.Count switch
                            {
                                1 => (values[0], values[0], values[0], values[0]),
                                2 => (values[0], values[1], values[0], values[1]),
                                3 => (values[0], values[1], values[2], values[1]),
                                _ => (values[0], values[1], values[2], values[3]),
                            };
                        }

                        break;
                    case "margin-top" or "margin-right" or "margin-bottom" or "margin-left" when words.Count == 1 && Length(words[0], width) is { } margin:
                        sides[property switch { "margin-top" => 0, "margin-right" => 1, "margin-bottom" => 2, _ => 3 }] = margin;
                        break;
                }
            }
        }

        // The page area keeps at least an inch in each direction.
        width = Math.Clamp(width, 72, 14_400);
        height = Math.Clamp(height, 72, 14_400);
        if (sides[1] + sides[3] > width - 72)
        {
            sides[1] = sides[3] = (width - 72) / 2;
        }

        if (sides[0] + sides[2] > height - 72)
        {
            sides[0] = sides[2] = (height - 72) / 2;
        }

        return (width, height, sides[0], sides[1], sides[2], sides[3]);
    }

    private static double? Length(string word, double reference)
        => CssValues.Length(word, 12, 12) is { } length && !length.IsAuto && !length.IsNone && length.Value >= 0 ? length.Resolve(reference) : null;

    private static (double Width, double Height) Size(List<string> words, double width, double height)
    {
        var landscape = words.Remove("landscape");
        var portrait = words.Remove("portrait");
        if (words.Count == 1 && words[0] != "auto")
        {
            var named = words[0] switch
            {
                "a3" => PageSize.A3,
                "a4" => PageSize.A4,
                "a5" => PageSize.A5,
                "letter" => PageSize.Letter,
                "legal" => PageSize.Legal,
                "b4" => new PageSize(Reglet.Length.FromMillimeters(250), Reglet.Length.FromMillimeters(353)),
                "b5" => new PageSize(Reglet.Length.FromMillimeters(176), Reglet.Length.FromMillimeters(250)),
                "ledger" => new PageSize(Reglet.Length.FromInches(11), Reglet.Length.FromInches(17)),
                _ => null,
            };
            if (named is not null)
            {
                (width, height) = (named.Width.Points, named.Height.Points);
            }
            else if (Length(words[0], 0) is { } side && side > 0)
            {
                (width, height) = (side, side);
            }
        }
        else if (words.Count == 2 && Length(words[0], 0) is { } first && Length(words[1], 0) is { } second && first > 0 && second > 0)
        {
            (width, height) = (first, second);
        }

        if (landscape && width < height || portrait && width > height)
        {
            (width, height) = (height, width);
        }

        return (width, height);
    }

    /// <summary>The bodies of the <c>@page</c> rules without a page selector, in document order.</summary>
    private static List<string> Rules(HtmlNode root, Action<string> warn)
    {
        var css = new StringBuilder();
        var stack = new Stack<HtmlNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Name == "style")
            {
                var media = node.Attribute("media")?.ToLowerInvariant();
                if (media is null || media.Contains("print", StringComparison.Ordinal) || media.Contains("all", StringComparison.Ordinal))
                {
                    css.Append(node.TextContent()).Append('\n');
                }

                continue;
            }

            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                if (!node.Children[i].IsText)
                {
                    stack.Push(node.Children[i]);
                }
            }
        }

        var text = ScreenOnlyRemoved(HtmlStylesheet.StripComments(css.ToString()));
        var rules = new List<string>();
        var index = 0;
        while ((index = text.IndexOf("@page", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var open = text.IndexOf('{', index);
            if (open < 0)
            {
                break;
            }

            var selector = text[(index + 5)..open].Trim();
            var close = Close(text, open);
            if (selector.Length == 0)
            {
                // Margin boxes (@top-center and the others) inside the rule are step 10e.
                var body = text[(open + 1)..close];
                var nested = body.IndexOf('@', StringComparison.Ordinal);
                if (nested >= 0)
                {
                    warn("HTML to PDF: margin boxes of @page are not drawn in this step.");
                    body = RemoveBlocks(body);
                }

                rules.Add(body);
            }
            else
            {
                warn($"HTML to PDF: @page {selector} is not applied in this step.");
            }

            index = close;
        }

        return rules;
    }

    /// <summary>The style sheet without its <c>@media</c> blocks for other media than print and all.</summary>
    private static string ScreenOnlyRemoved(string css)
    {
        var result = new StringBuilder();
        var i = 0;
        while (i < css.Length)
        {
            var at = css.IndexOf("@media", i, StringComparison.OrdinalIgnoreCase);
            var open = at < 0 ? -1 : css.IndexOf('{', at);
            if (open < 0)
            {
                result.Append(css, i, css.Length - i);
                break;
            }

            var query = css[(at + 6)..open].ToLowerInvariant();
            var keep = query.Contains("print", StringComparison.Ordinal) || query.Contains("all", StringComparison.Ordinal);
            result.Append(css, i, (keep ? open + 1 : at) - i);
            i = keep ? open + 1 : Close(css, open) + 1;
        }

        return result.ToString();
    }

    private static int Close(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            depth += text[i] == '{' ? 1 : text[i] == '}' ? -1 : 0;
            if (depth == 0)
            {
                return i;
            }
        }

        return text.Length;
    }

    /// <summary>The declarations of a rule body without its nested blocks.</summary>
    private static string RemoveBlocks(string body)
    {
        var result = new StringBuilder();
        var i = 0;
        while (i < body.Length)
        {
            var at = body.IndexOf('@', i);
            if (at < 0)
            {
                result.Append(body, i, body.Length - i);
                break;
            }

            result.Append(body, i, at - i);
            var open = body.IndexOf('{', at);
            if (open < 0)
            {
                break;
            }

            i = Close(body, open) + 1;
        }

        return result.ToString();
    }
}
