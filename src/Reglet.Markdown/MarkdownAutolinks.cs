using System.Text;

namespace Reglet;

/// <summary>
/// GFM extended autolinks: <c>www.</c>, <c>http://</c> and <c>https://</c> links and e-mail addresses in plain text
/// become links (outside links, images and code), with the trailing-punctuation rules of the GFM spec.
/// </summary>
internal static class MarkdownAutolinks
{
    internal static void Apply(MarkdownNode parent)
    {
        ReaderGuard.EnsureStack();
        MergeTexts(parent);
        for (var node = parent.FirstChild; node is not null;)
        {
            var next = node.Next;
            if (node.Kind == MarkdownKind.Text)
            {
                Split(node);
            }
            else if (node.Kind is not (MarkdownKind.Link or MarkdownKind.Image or MarkdownKind.Code or MarkdownKind.HtmlInline))
            {
                Apply(node);
            }

            node = next;
        }
    }

    private static void MergeTexts(MarkdownNode parent)
    {
        for (var node = parent.FirstChild; node is not null; node = node.Next)
        {
            // Escaped characters stay apart, so "www\." or "foo\@bar" written to keep text from linking stays text.
            if (node.Kind != MarkdownKind.Text || node.Escaped || node.Next is not { Kind: MarkdownKind.Text, Escaped: false })
            {
                continue;
            }

            // One builder for the whole run of texts: appending to the string each time is quadratic.
            var text = new StringBuilder(node.Literal);
            while (node.Next is { Kind: MarkdownKind.Text, Escaped: false } following)
            {
                text.Append(following.Literal);
                following.Unlink();
            }

            node.Literal = text.ToString();
        }
    }

    private static void Split(MarkdownNode text)
    {
        var literal = text.Literal;
        var anchor = text;
        var done = 0;
        for (var i = 0; i < literal.Length; i++)
        {
            var (start, end, target, scanned) = Find(literal, i, done);
            if (end <= start)
            {
                // shortcut: a domain that failed is not scanned again from a later "www." inside it (after an
                // underscore), which keeps this linear; GFM would still link such a rare inner domain.
                i = Math.Max(i, scanned - 1);
                continue;
            }

            if (start > done)
            {
                var before = new MarkdownNode(MarkdownKind.Text) { Literal = literal[done..start] };
                anchor.InsertAfter(before);
                anchor = before;
            }

            var link = new MarkdownNode(MarkdownKind.Link) { Destination = MarkdownInlineParser.NormalizeUri(target) };
            link.AppendChild(new MarkdownNode(MarkdownKind.Text) { Literal = literal[start..end] });
            anchor.InsertAfter(link);
            anchor = link;
            done = end;
            i = end - 1;
        }

        if (done == 0)
        {
            return;
        }

        if (done < literal.Length)
        {
            anchor.InsertAfter(new MarkdownNode(MarkdownKind.Text) { Literal = literal[done..] });
        }

        text.Unlink();
    }

    /// <summary>A link starting at <paramref name="i"/>, and how far the text was scanned for it.</summary>
    private static (int Start, int End, string Target, int Scanned) Find(string text, int i, int done)
    {
        var precededWell = i == 0 || text[i - 1] is ' ' or '\t' or '\n' or '*' or '_' or '~' or '(';
        if (precededWell && Starts(text, i, "www."))
        {
            var (end, scanned) = Url(text, i);
            return end > i ? (i, end, "http://" + text[i..end], end) : (0, 0, string.Empty, scanned);
        }

        foreach (var scheme in (string[])["http://", "https://"])
        {
            if (precededWell && Starts(text, i, scheme))
            {
                var (end, scanned) = Url(text, i + scheme.Length);
                return end > i + scheme.Length ? (i, end, text[i..end], end) : (0, 0, string.Empty, scanned);
            }
        }

        if (text[i] == '@')
        {
            var start = i;
            while (start > done && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] is '.' or '-' or '_' or '+'))
            {
                start--;
            }

            if (start == i)
            {
                return (0, 0, string.Empty, i);
            }

            var end = i + 1;
            var periods = 0;
            while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '-' or '_' || (text[end] == '.' && end + 1 < text.Length && char.IsAsciiLetterOrDigit(text[end + 1]))))
            {
                periods += text[end] == '.' ? 1 : 0;
                end++;
            }

            if (periods == 0 || end == i + 1 || text[end - 1] is '-' or '_')
            {
                return (0, 0, string.Empty, i);
            }

            return (start, end, "mailto:" + text[start..end], end);
        }

        return (0, 0, string.Empty, i);
    }

    private static bool Starts(string text, int i, string prefix)
        => text.Length - i >= prefix.Length && text.AsSpan(i, prefix.Length).Equals(prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The end of a link whose domain starts at <paramref name="domainStart"/> (the start when the domain is not valid)
    /// and the end of the scanned domain.
    /// </summary>
    private static (int End, int Scanned) Url(string text, int domainStart)
    {
        var end = domainStart;
        var segments = new List<(int Start, int End)>();
        var segmentStart = end;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '-' or '_' or '.'))
        {
            if (text[end] == '.')
            {
                segments.Add((segmentStart, end));
                segmentStart = end + 1;
            }

            end++;
        }

        segments.Add((segmentStart, end));

        // A trailing period ends the sentence, not the domain.
        while (segments.Count > 1 && segments[^1].Start == segments[^1].End)
        {
            segments.RemoveAt(segments.Count - 1);
            end--;
        }

        if (segments.Count < 2 || segments.Any(segment => segment.Start == segment.End)
            || segments.TakeLast(2).Any(segment => text.AsSpan(segment.Start, segment.End - segment.Start).Contains('_')))
        {
            return (domainStart, end);
        }

        while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != '<')
        {
            end++;
        }

        // Trailing punctuation, an unbalanced closing parenthesis and an entity-like ending are not part of the link.
        var scannedEnd = end;
        var opening = text.AsSpan(domainStart, end - domainStart).Count('(');
        var closing = text.AsSpan(domainStart, end - domainStart).Count(')');
        while (end > domainStart)
        {
            var last = text[end - 1];
            if (last is '?' or '!' or '.' or ',' or ':' or '*' or '_' or '~' or '\'' or '"')
            {
                end--;
            }
            else if (last == ')' && closing > opening)
            {
                end--;
                closing--;
            }
            else if (last == ';')
            {
                var amp = end - 2;
                while (amp > domainStart && char.IsAsciiLetterOrDigit(text[amp]))
                {
                    amp--;
                }

                if (amp >= domainStart && text[amp] == '&' && amp < end - 2)
                {
                    // The entity has only letters and digits: no parenthesis is cut with it.
                    end = amp;
                }
                else
                {
                    break;
                }
            }
            else
            {
                break;
            }
        }

        return (end, scannedEnd);
    }
}
