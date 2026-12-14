using System.Text;

namespace Reglet;

/// <summary>An <c>@page</c> rule (CSS Paged Media §3): its selector, its page-context declarations and its margin boxes.</summary>
/// <param name="Name">The page name it selects (lower case); null for any page.</param>
/// <param name="First">Selects the first page only.</param>
/// <param name="Side">Selects left pages (1) or right pages (2) only; 0 for both.</param>
/// <param name="Blank">Selects blank pages only, which this layout does not make.</param>
/// <param name="Context">The declarations of the page context other than size and margins, inherited by its margin boxes.</param>
/// <param name="Boxes">The declarations of its margin boxes by name (<c>top-center</c> and the others).</param>
/// <param name="PageBox">Its <c>size</c> and <c>margin</c> declarations in order.</param>
internal sealed record CssPageRule(string? Name, bool First, int Side, bool Blank, string Context, IReadOnlyDictionary<string, string> Boxes,
    IReadOnlyList<(string Property, string Value)> PageBox)
{
    /// <summary>The specificity of §3.4: a page name over pseudo-classes, :first and :blank over :left and :right.</summary>
    public int Specificity => (Name is null ? 0 : 100) + (First ? 10 : 0) + (Blank ? 10 : 0) + (Side != 0 ? 1 : 0);

    /// <summary>Whether the rule applies to the page at <paramref name="index"/> (0 is the first, a right page) named <paramref name="name"/>.</summary>
    public bool Matches(int index, string? name)
        => !Blank && (Name is null || Name == name) && (!First || index == 0) && (Side == 0 || Side == (index % 2 == 0 ? 2 : 1));
}

/// <summary>The paper of a page and its margins in points.</summary>
internal readonly record struct CssPageBox(double Width, double Height, double Top, double Right, double Bottom, double Left)
{
    public double AreaWidth => Width - Left - Right;

    public double AreaHeight => Height - Top - Bottom;
}

/// <summary>The paper and margins of the options, and the <c>@page</c> rules in document order.</summary>
internal sealed class CssPageSetup(CssPageBox initial, IReadOnlyList<CssPageRule> rules)
{
    private readonly Dictionary<(bool First, bool Right, string? Name), CssPageBox> _boxes = [];

    public IReadOnlyList<CssPageRule> Rules => rules;

    /// <summary>
    /// The paper and margins of the page at <paramref name="index"/> named <paramref name="name"/>: <c>size</c> and
    /// <c>margin</c> of the rules that apply, by specificity and then in document order (§3.4); the page area keeps at
    /// least an inch in each direction.
    /// </summary>
    public CssPageBox Box(int index, string? name)
    {
        var key = (index == 0, index % 2 == 0, name);
        if (_boxes.TryGetValue(key, out var known))
        {
            return known;
        }

        var (width, height) = (initial.Width, initial.Height);
        var sides = new[] { initial.Top, initial.Right, initial.Bottom, initial.Left };
        // Margins are kept as written and resolved against the width the page ends with.
        var words = new string?[4];
        var applying = rules.Select((rule, order) => (Rule: rule, Order: order)).Where(item => item.Rule.PageBox.Count > 0 && item.Rule.Matches(index, name))
            .OrderBy(item => item.Rule.Specificity).ThenBy(item => item.Order);
        foreach (var (rule, _) in applying)
        {
            foreach (var (property, value) in rule.PageBox)
            {
                var parts = CssValues.Words(value.ToLowerInvariant());
                switch (property)
                {
                    case "size":
                        (width, height) = CssPage.Size(parts, width, height);
                        break;
                    case "margin" when parts.Count is >= 1 and <= 4 && parts.All(part => CssPage.Length(part, 0) is not null):
                        (words[0], words[1], words[2], words[3]) = parts.Count switch
                        {
                            1 => (parts[0], parts[0], parts[0], parts[0]),
                            2 => (parts[0], parts[1], parts[0], parts[1]),
                            3 => (parts[0], parts[1], parts[2], parts[1]),
                            _ => (parts[0], parts[1], parts[2], parts[3]),
                        };
                        break;
                    case "margin-top" or "margin-right" or "margin-bottom" or "margin-left" when parts.Count == 1 && CssPage.Length(parts[0], 0) is not null:
                        words[property switch { "margin-top" => 0, "margin-right" => 1, "margin-bottom" => 2, _ => 3 }] = parts[0];
                        break;
                }
            }
        }

        width = Math.Clamp(width, 72, 14_400);
        height = Math.Clamp(height, 72, 14_400);
        for (var i = 0; i < 4; i++)
        {
            if (words[i] is { } word)
            {
                sides[i] = CssPage.Length(word, width)!.Value;
            }
        }

        if (sides[1] + sides[3] > width - 72)
        {
            sides[1] = sides[3] = (width - 72) / 2;
        }

        if (sides[0] + sides[2] > height - 72)
        {
            sides[0] = sides[2] = (height - 72) / 2;
        }

        var box = new CssPageBox(width, height, sides[0], sides[1], sides[2], sides[3]);
        _boxes[key] = box;
        return box;
    }
}

/// <summary>
/// The page box (CSS Paged Media): the <c>@page</c> rules of the document's style sheets for print with their selectors,
/// <c>size</c> and <c>margin</c> (steps 10a and 11c) and margin boxes (step 10e).
/// </summary>
internal static class CssPage
{
    /// <summary>The names of the sixteen margin boxes (§5.2).</summary>
    public static readonly string[] MarginBoxes =
    [
        "top-left-corner", "top-left", "top-center", "top-right", "top-right-corner",
        "bottom-left-corner", "bottom-left", "bottom-center", "bottom-right", "bottom-right-corner",
        "left-top", "left-middle", "left-bottom", "right-top", "right-middle", "right-bottom",
    ];

    /// <summary>Whether a word is a CSS identifier that can name a page.</summary>
    public static bool IsName(string word)
        => word.Length is > 0 and <= 256 && (char.IsAsciiLetter(word[0]) || word[0] is '_' or '-') && word.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            && word is not ("auto" or "inherit" or "initial" or "unset");

    /// <summary>The <c>@page</c> rules, the paper and margins of the pages coming from them and from <paramref name="size"/> and <paramref name="margins"/>.</summary>
    public static CssPageSetup Read(HtmlNode root, PageSize size, PageMargins margins, Action<string> warn)
    {
        var rules = new List<CssPageRule>();
        foreach (var (selectors, body, boxes) in Rules(root, warn))
        {
            var declarations = HtmlStyles.Declarations(body);

            // Margin boxes inherit from the page context; its other properties (border, padding, width) belong to the page box.
            var context = string.Join(';', body.Split(';').Where(part => part.IndexOf(':', StringComparison.Ordinal) is > 0 and var colon
                && CssCascade.IsInherited(part[..colon].Trim().ToLowerInvariant())));
            if (declarations.Keys.Any(property => property.StartsWith("background", StringComparison.Ordinal)))
            {
                warn("HTML to PDF: the background of @page is not drawn.");
            }

            var pageBox = declarations.Where(declaration => declaration.Key is "size" || declaration.Key.StartsWith("margin", StringComparison.Ordinal))
                .Select(declaration => (declaration.Key, declaration.Value)).ToList();
            foreach (var selector in selectors)
            {
                rules.Add(selector with { Context = context, Boxes = boxes, PageBox = pageBox });
            }
        }

        var initial = new CssPageBox(size.Width.Points, size.Height.Points, margins.Top.Points, margins.Right.Points, margins.Bottom.Points, margins.Left.Points);
        return new CssPageSetup(initial, rules);
    }

    internal static double? Length(string word, double reference)
        => CssValues.Length(word, 12, 12) is { } length && !length.IsAuto && !length.IsNone && length.Value >= 0 ? length.Resolve(reference) : null;

    internal static (double Width, double Height) Size(List<string> words, double width, double height)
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

    /// <summary>The <c>@page</c> rules in document order: their selectors, their declarations and the declarations of their margin boxes.</summary>
    private static List<(List<CssPageRule> Selectors, string Body, Dictionary<string, string> Boxes)> Rules(HtmlNode root, Action<string> warn)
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
        var rules = new List<(List<CssPageRule>, string, Dictionary<string, string>)>();
        var index = 0;
        while ((index = text.IndexOf("@page", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var open = text.IndexOf('{', index);
            if (open < 0)
            {
                break;
            }

            var selectorText = text[(index + 5)..open].Trim().ToLowerInvariant();
            var close = Close(text, open);
            var selectors = new List<CssPageRule>();
            foreach (var part in selectorText.Length == 0 ? [""] : selectorText.Split(','))
            {
                if (Selector(part.Trim()) is { } selector)
                {
                    selectors.Add(selector);
                }
                else
                {
                    warn($"HTML to PDF: @page {part.Trim()} is not a page selector and is left out.");
                }
            }

            var body = text[(open + 1)..Math.Min(close, text.Length)];
            var boxes = new Dictionary<string, string>(StringComparer.Ordinal);
            var declarations = new StringBuilder();
            var i = 0;
            while (i < body.Length)
            {
                var at = body.IndexOf('@', i);
                var boxOpen = at < 0 ? -1 : body.IndexOf('{', at);
                if (boxOpen < 0)
                {
                    declarations.Append(body, i, body.Length - i);
                    break;
                }

                declarations.Append(body, i, at - i);
                var semicolon = body.IndexOf(';', at);
                if (semicolon >= 0 && semicolon < boxOpen)
                {
                    // An at-rule without a block ends at its semicolon (CSS error recovery).
                    warn($"HTML to PDF: {body[at..semicolon].Trim()} inside @page is not a margin box and is left out.");
                    i = semicolon + 1;
                    continue;
                }

                var name = body[(at + 1)..boxOpen].Trim().ToLowerInvariant();
                var boxClose = Close(body, boxOpen);
                if (MarginBoxes.Contains(name))
                {
                    boxes[name] = boxes.GetValueOrDefault(name, "") + body[(boxOpen + 1)..Math.Min(boxClose, body.Length)] + ";";
                }
                else
                {
                    warn($"HTML to PDF: @{name} inside @page is not a margin box and is left out.");
                }

                i = boxClose + 1;
            }

            if (selectors.Count > 0)
            {
                rules.Add((selectors, declarations.ToString(), boxes));
            }

            index = close;
        }

        return rules;
    }

    /// <summary>A page selector (§3.2): an optional name, then <c>:first</c>, <c>:left</c>, <c>:right</c> or <c>:blank</c>; null if it is none.</summary>
    private static CssPageRule? Selector(string text)
    {
        var parts = text.Split(':');
        var name = parts[0].Trim();
        if (name.Length > 0 && !IsName(name))
        {
            return null;
        }

        var (first, side, blank) = (false, 0, false);
        foreach (var pseudo in parts.Skip(1))
        {
            switch (pseudo.Trim())
            {
                case "first": first = true; break;
                case "left": side = side == 2 ? -1 : 1; break;
                case "right": side = side == 1 ? -1 : 2; break;
                case "blank": blank = true; break;
                default: return null;
            }
        }

        // :left:right selects no page.
        return new CssPageRule(name.Length > 0 ? name : null, first, side, blank || side < 0, "", new Dictionary<string, string>(), []);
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
}
