using System.Text;

namespace Reglet;

/// <summary>
/// The rules of the document's <c>&lt;style&gt;</c> elements (ADR-0049): each element gets the declarations of the
/// rules that match it, in the order of the cascade, ahead of its own <c>style</c> attribute, so the rest of the
/// reader sees one <c>style</c> as before. Selectors: type, <c>*</c>, <c>.class</c>, <c>#id</c>, compounds of them and
/// the descendant and child combinators; rules for print and all media, not screen-only ones.
/// </summary>
internal static class HtmlStylesheet
{
    private sealed record Compound(string? Tag, string[] Classes, string? Id);

    /// <summary>A selector from right to left: the element's compound first; <c>Child</c> tells how it joins the next one.</summary>
    private sealed record Selector(Compound[] Parts, bool[] Child, int Specificity);

    private sealed record Rule(Selector Selector, int Order, List<KeyValuePair<string, string>> Declarations);

    /// <summary>The most rule parts times elements the reader matches; a larger stylesheet on a larger document is left out.</summary>
    private const long MaxWork = 20_000_000;

    /// <summary>
    /// The most declarations copied into the elements' styles (each match counts at least one); a rule with many
    /// declarations matching many elements would otherwise fill the memory.
    /// </summary>
    private const long MaxCopies = 2_000_000;

    /// <summary>The most compounds in one selector; @media blocks nested deeper than <see cref="MaxNesting"/> are left out.</summary>
    private const int MaxParts = 32;

    private const int MaxNesting = 8;

    internal static void Apply(HtmlNode root, Action<string> warn, CancellationToken cancellationToken = default)
    {
        var css = new StringBuilder();
        Collect(root, css);
        if (css.Length == 0)
        {
            return;
        }

        var rules = new List<Rule>();
        Parse(StripComments(css.ToString()), rules, warn, 0);
        if (rules.Count == 0)
        {
            return;
        }

        var elements = new List<HtmlNode>();
        var stack = new Stack<HtmlNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            foreach (var child in node.Children)
            {
                stack.Push(child);
            }

            if (!node.IsText && node.Parent is not null)
            {
                node.Index = elements.Count;
                elements.Add(node);
            }
        }

        // A compound costs one test and one more for each of its classes.
        if (rules.Sum(rule => rule.Selector.Parts.Sum(part => 1L + part.Classes.Length)) * elements.Count > MaxWork)
        {
            warn("HTML: the stylesheet is too large for a document of this size; it is left out.");
            return;
        }

        // The class words of each element once: split per rule, a long class attribute cost rules × its length.
        var classes = elements.Select(element => element.Attribute("class") is { } value
            ? new HashSet<string>(value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal)
            : NoClasses).ToArray();

        // Rule by rule (so in their order), each with its own memo of the ancestor searches.
        var matched = new List<Rule>?[elements.Count];
        long copies = 0;
        foreach (var rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matcher = new Matcher(rule.Selector, elements.Count, classes);
            foreach (var element in elements)
            {
                if (matcher.Matches(0, element))
                {
                    // Stop as soon as the copies pass the limit, before the lists of matches grow any further.
                    copies += Math.Max(1, rule.Declarations.Count);
                    if (copies > MaxCopies)
                    {
                        warn("HTML: the stylesheet is too large for a document of this size; it is left out.");
                        return;
                    }

                    (matched[element.Index] ??= []).Add(rule);
                }
            }
        }

        foreach (var element in elements)
        {
            if (matched[element.Index] is not { } list)
            {
                continue;
            }

            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, value) in list.OrderBy(rule => rule.Selector.Specificity).SelectMany(rule => rule.Declarations)
                .Concat(HtmlStyles.Declarations(element.Attribute("style"))))
            {
                merged.Remove(name);
                merged[name] = value;
            }

            element.Attributes["style"] = string.Join(";", merged.Select(pair => pair.Key + ":" + pair.Value));
        }
    }

    private static void Collect(HtmlNode node, StringBuilder css)
    {
        foreach (var child in node.Children)
        {
            if (child.Name == "style")
            {
                if (ForPrint(child.Attribute("media")))
                {
                    css.Append(child.TextContent()).Append('\n');
                }
            }
            else if (!child.IsText)
            {
                Collect(child, css);
            }
        }
    }

    /// <summary>A media list that applies to print: none, or one naming print or all (a bare feature query counts as all).</summary>
    private static bool ForPrint(string? media)
        => string.IsNullOrWhiteSpace(media) || media.Split(',').Any(query =>
        {
            var words = query.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return words is [] || words[0] is "print" or "all" || words[0].StartsWith('(') || words is ["only", "print" or "all", ..];
        });

    internal static string StripComments(string css)
    {
        var builder = new StringBuilder(css.Length);
        for (var i = 0; i < css.Length; i++)
        {
            if (css[i] == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                var end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? css.Length : end + 1;
                builder.Append(' ');
                continue;
            }

            builder.Append(css[i]);
        }

        return builder.ToString();
    }

    private static void Parse(string css, List<Rule> rules, Action<string> warn, int nesting)
    {
        var i = 0;
        var open = -1;
        while (i < css.Length)
        {
            // The brace found for an at-rule without a block is kept: searched and cut out again for each of them,
            // a long run of "@a;" was quadratic.
            if (open < i)
            {
                open = css.IndexOf('{', i);
            }

            if (open < 0)
            {
                return;
            }

            // A stray ";" between rules is skipped, as browsers do.
            while (i < open && (css[i] == ';' || char.IsWhiteSpace(css[i])))
            {
                i++;
            }

            // Only up to the brace: searching to the end for every rule made a long sheet without ";" quadratic.
            if (css[i] == '@' && css.IndexOf(';', i, open - i) is >= 0 and var semicolon)
            {
                i = semicolon + 1; // @import, @charset: nothing to read
                continue;
            }

            var prelude = css[i..open].Trim();
            var close = BlockEnd(css, open);
            var body = css[(open + 1)..close];
            i = close + 1;
            if (prelude.StartsWith("@media", StringComparison.OrdinalIgnoreCase))
            {
                if (ForPrint(prelude[6..]) && nesting < MaxNesting)
                {
                    Parse(body, rules, warn, nesting + 1);
                }
            }
            else if (prelude.StartsWith('@'))
            {
                // @page, @font-face, @keyframes: not rules for elements.
            }
            else
            {
                var declarations = HtmlStyles.Declarations(body)
                    .Select(pair => new KeyValuePair<string, string>(pair.Key, ImportantLess(pair.Value)))
                    .Where(pair => pair.Value.Length > 0)
                    .ToList();
                foreach (var text in prelude.Split(','))
                {
                    if (ParseSelector(text) is { } selector)
                    {
                        rules.Add(new Rule(selector, rules.Count, declarations));
                    }
                    else if (text.Trim().Length > 0)
                    {
                        warn("HTML: CSS selectors with attributes, pseudo-classes, sibling combinators or more than 32 parts are not supported; their rules are left out.");
                    }
                }
            }
        }
    }

    /// <summary>The index of the brace that closes the block opened at <paramref name="open"/>, or the end of the text.</summary>
    private static int BlockEnd(string css, int open)
    {
        var depth = 0;
        for (var i = open; i < css.Length; i++)
        {
            if (css[i] == '{')
            {
                depth++;
            }
            else if (css[i] == '}' && --depth == 0)
            {
                return i;
            }
        }

        return css.Length;
    }

    // shortcut: !important is read as a normal declaration, so an inline style still wins; real !important ordering when a
    // document relies on it.
    private static string ImportantLess(string value)
    {
        var bang = value.IndexOf('!', StringComparison.Ordinal);
        return (bang >= 0 && value[(bang + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase) ? value[..bang] : value).Trim();
    }

    private static Selector? ParseSelector(string text)
    {
        var tokens = text.Replace(">", " > ", StringComparison.Ordinal).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return null;
        }

        var parts = new List<Compound>();
        var child = new List<bool>();
        var specificity = 0;
        var nextIsChild = false;
        foreach (var token in tokens)
        {
            if (token == ">")
            {
                if (parts.Count == 0 || nextIsChild)
                {
                    return null;
                }

                nextIsChild = true;
                continue;
            }

            if (ParseCompound(token) is not { } compound)
            {
                return null;
            }

            if (parts.Count > 0)
            {
                child.Add(nextIsChild);
            }

            nextIsChild = false;
            parts.Add(compound);
            specificity += (compound.Id is null ? 0 : 100) + compound.Classes.Length * 10 + (compound.Tag is null ? 0 : 1);
        }

        if (nextIsChild || parts.Count > MaxParts)
        {
            return null;
        }

        parts.Reverse();
        child.Reverse();
        return new Selector([.. parts], [.. child], specificity);
    }

    private static Compound? ParseCompound(string token)
    {
        string? tag = null, id = null;
        var classes = new List<string>();
        var i = 0;
        static int NameEnd(string text, int from)
        {
            while (from < text.Length && (char.IsLetterOrDigit(text[from]) || text[from] is '-' or '_'))
            {
                from++;
            }

            return from;
        }

        if (token[0] == '*')
        {
            i = 1;
        }
        else if (char.IsLetter(token[0]))
        {
            i = NameEnd(token, 0);
            tag = token[..i].ToLowerInvariant();
        }

        while (i < token.Length)
        {
            var kind = token[i];
            var end = NameEnd(token, i + 1);
            if (kind is not ('.' or '#') || end == i + 1)
            {
                return null;
            }

            if (kind == '.')
            {
                classes.Add(token[(i + 1)..end]);
            }
            else
            {
                id = token[(i + 1)..end];
            }

            i = end;
        }

        return new Compound(tag, [.. classes], id);
    }

    /// <summary>
    /// Matches one selector against elements. Whether some ancestor of an element matches the selector from a part on is
    /// remembered per part and element, so a selector such as <c>z * * * *</c> on a deep tree costs parts × elements, not
    /// every combination of ancestors.
    /// </summary>
    private sealed class Matcher(Selector selector, int count, HashSet<string>[] classes)
    {
        private readonly System.Collections.BitArray _known = new(checked(selector.Parts.Length * count));
        private readonly System.Collections.BitArray _found = new(checked(selector.Parts.Length * count));

        internal bool Matches(int index, HtmlNode element)
        {
            if (!HtmlStylesheet.Matches(selector.Parts[index], element, classes[element.Index]))
            {
                return false;
            }

            if (index == selector.Parts.Length - 1)
            {
                return true;
            }

            return element.Parent is { Parent: not null } parent
                && (selector.Child[index] ? Matches(index + 1, parent) : InAncestors(index + 1, parent));
        }

        /// <summary>Whether <paramref name="element"/> or one of its ancestors matches the selector from <paramref name="index"/> on.</summary>
        private bool InAncestors(int index, HtmlNode element)
        {
            var path = new List<HtmlNode>();
            var found = false;
            for (var node = element; node is { Parent: not null }; node = node.Parent)
            {
                var slot = index * count + node.Index;
                if (_known[slot])
                {
                    found = _found[slot];
                    break;
                }

                path.Add(node);
                if (Matches(index, node))
                {
                    found = true;
                    break;
                }
            }

            foreach (var node in path)
            {
                _known[index * count + node.Index] = true;
                _found[index * count + node.Index] = found;
            }

            return found;
        }
    }

    private static readonly HashSet<string> NoClasses = [];

    private static bool Matches(Compound compound, HtmlNode element, HashSet<string> classes)
    {
        if (compound.Tag is not null && compound.Tag != element.Name
            || compound.Id is not null && compound.Id != element.Attribute("id"))
        {
            return false;
        }

        if (compound.Classes.Length == 0)
        {
            return true;
        }

        return compound.Classes.All(classes.Contains);
    }
}
