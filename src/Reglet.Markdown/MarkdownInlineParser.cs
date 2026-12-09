using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Reglet;

/// <summary>Patterns shared by the block and inline phase (CommonMark 0.31.2, section 6.6 raw HTML).</summary>
internal static class MarkdownSyntax
{
    private const string TagName = "[A-Za-z][A-Za-z0-9-]*";
    private const string AttributeName = "[a-zA-Z_:][a-zA-Z0-9:._-]*";
    private const string AttributeValue = "(?:[^\"'=<>`\\x00-\\x20]+|'[^']*'|\"[^\"]*\")";
    private const string Attribute = "(?:\\s+" + AttributeName + "(?:\\s*=\\s*" + AttributeValue + ")?)";
    internal const string OpenTag = "<" + TagName + Attribute + "*\\s*/?>";
    internal const string CloseTag = "</" + TagName + "\\s*[>]";
    private const string Comment = "<!-->|<!--->|<!--[\\s\\S]*?-->";
    private const string ProcessingInstruction = "[<][?][\\s\\S]*?[?][>]";
    private const string Declaration = "<![A-Za-z]+[^>]*>";
    private const string CData = "<!\\[CDATA\\[[\\s\\S]*?\\]\\]>";
    internal const string HtmlTag = "(?:" + OpenTag + "|" + CloseTag + "|" + Comment + "|" + ProcessingInstruction + "|" + Declaration + "|" + CData + ")";

    /// <summary>ASCII punctuation, the characters a backslash escapes.</summary>
    internal static bool IsEscapable(char c) => c is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~';

    /// <summary>Unicode punctuation as CommonMark 0.31 defines it: the P and S categories.</summary>
    internal static bool IsPunctuation(string text, int index)
    {
        if (index < 0 || index >= text.Length)
        {
            return false;
        }

        var category = char.IsSurrogatePair(text, index) || (index > 0 && char.IsSurrogatePair(text, index - 1))
            ? CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(text, char.IsLowSurrogate(text[index]) ? index - 1 : index))
            : CharUnicodeInfo.GetUnicodeCategory(text[index]);
        return category is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol
            or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol;
    }

    /// <summary>Unicode whitespace: the Zs category, tab, line feed, form feed, carriage return; outside the text counts too.</summary>
    internal static bool IsWhitespace(string text, int index)
        => index < 0 || index >= text.Length || text[index] is '\t' or '\n' or '\f' or '\r'
            || CharUnicodeInfo.GetUnicodeCategory(text[index]) == UnicodeCategory.SpaceSeparator;
}

/// <summary>
/// The inline phase of CommonMark 0.31.2 with the delimiter-stack algorithm of its appendix, plus GFM strikethrough
/// (<c>~</c>, <c>~~</c>) and extended autolinks (<c>www.</c>, <c>http://</c>, <c>https://</c>, e-mail addresses).
/// </summary>
internal sealed partial class MarkdownInlineParser(Dictionary<string, (string Destination, string Title)> references, bool autolinks, CancellationToken cancellationToken)
{
    private sealed class Delimiter
    {
        internal char Character { get; init; }

        internal int Count { get; set; }

        internal int OriginalCount { get; init; }

        internal required MarkdownNode Node { get; init; }

        internal Delimiter? Previous { get; set; }

        internal Delimiter? Next { get; set; }

        internal bool CanOpen { get; init; }

        internal bool CanClose { get; init; }
    }

    private sealed class Bracket
    {
        internal required MarkdownNode Node { get; init; }

        internal Bracket? Previous { get; init; }

        internal Delimiter? PreviousDelimiter { get; init; }

        internal int Index { get; init; }

        internal bool Image { get; init; }

        internal int Sequence { get; init; }

        internal bool BracketAfter { get; set; }
    }

    private string _subject = string.Empty;
    private int _position;
    private Delimiter? _delimiters;
    private Bracket? _brackets;
    private readonly Dictionary<int, int> _noTicksAfter = [];
    private readonly Dictionary<string, int> _nextTerminator = new(StringComparer.Ordinal);
    private int _bracketSequence;

    // After a link every link opener before it is inactive (no links in links): one number marks them all, so
    // deactivating does not walk the bracket stack, which was quadratic for many [ before many links.
    private int _inactiveUpTo = -1;

    [GeneratedRegex(@"^&(?:#[xX][a-fA-F0-9]{1,6}|#[0-9]{1,7}|[a-zA-Z][a-zA-Z0-9]{1,31});")]
    private static partial Regex EntityHere();

    [GeneratedRegex(@"\\[!""#$%&'()*+,./:;<=>?@\[\\\]^_`{|}~-]|&(?:#[xX][a-fA-F0-9]{1,6}|#[0-9]{1,7}|[a-zA-Z][a-zA-Z0-9]{1,31});")]
    private static partial Regex EntityOrEscapedCharacter();

    [GeneratedRegex(@"^(?:""(\\[\s\S]|[^\\\x00""])*""|'(\\[\s\S]|[^\\\x00'])*'|\((\\[\s\S]|[^\\\x00()])*\))")]
    private static partial Regex LinkTitle();

    [GeneratedRegex(@"^(?:<(?:[^<>\n\\\x00]|\\.)*>)")]
    private static partial Regex LinkDestinationBraces();

    [GeneratedRegex(@"^\[(?:[^\\\[\]]|\\.){0,1000}\]", RegexOptions.Singleline)]
    private static partial Regex LinkLabel();

    [GeneratedRegex(@"^[^\n`\[\]\\!<&*_~]+")]
    private static partial Regex MainText();

    [GeneratedRegex(@"^<([a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*)>")]
    private static partial Regex EmailAutolink();

    [GeneratedRegex(@"^<[A-Za-z][A-Za-z0-9.+-]{1,31}:[^<>\x00-\x20]*>")]
    private static partial Regex Autolink();

    private static readonly Regex HtmlTagHere = new("^" + MarkdownSyntax.HtmlTag, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Parses the inline content of every paragraph, heading and table cell below <paramref name="root"/>.</summary>
    internal void ProcessBlocks(MarkdownNode root)
    {
        var stack = new Stack<MarkdownNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = stack.Pop();
            if (node.Kind is MarkdownKind.Paragraph or MarkdownKind.Heading or MarkdownKind.TableCell)
            {
                Parse(node);
                continue;
            }

            for (var child = node.LastChild; child is not null; child = child.Previous)
            {
                stack.Push(child);
            }
        }
    }

    private void Parse(MarkdownNode block)
    {
        _subject = block.Content.ToString().Trim(' ', '\t', '\n');
        block.Content.Clear();
        _position = 0;
        _delimiters = null;
        _brackets = null;
        _noTicksAfter.Clear();
        _nextTerminator.Clear();
        _inactiveUpTo = -1;

        // A task list item is decided on the source: an escaped \[x\] is not one, which the merged text cannot tell.
        block.Task = block.Kind == MarkdownKind.Paragraph && block.Parent is { Kind: MarkdownKind.Item } item && item.FirstChild == block
            && _subject.Length >= 4 && _subject[0] == '[' && _subject[1] is ' ' or 'x' or 'X' && _subject[2] == ']' && _subject[3] is ' ' or '\t';
        while (ParseInline(block))
        {
        }

        ProcessEmphasis(null);
        if (autolinks)
        {
            MarkdownAutolinks.Apply(block);
        }
    }

    private int Peek() => _position < _subject.Length ? _subject[_position] : -1;

    private string? Match(Regex regex)
    {
        var match = regex.Match(_subject, _position, _subject.Length - _position);
        if (!match.Success)
        {
            return null;
        }

        _position = match.Index + match.Length;
        return match.Value;
    }

    private static MarkdownNode Text(string text) => new(MarkdownKind.Text) { Literal = text };

    private bool ParseInline(MarkdownNode block)
    {
        var c = Peek();
        if (c == -1)
        {
            return false;
        }

        var handled = c switch
        {
            '\n' => ParseNewline(block),
            '\\' => ParseBackslash(block),
            '`' => ParseBackticks(block),
            '*' or '_' or '~' => HandleDelimiter((char)c, block),
            '[' => ParseOpenBracket(block),
            '!' => ParseBang(block),
            ']' => ParseCloseBracket(block),
            '<' => ParseAutolink(block) || ParseHtmlTag(block),
            '&' => ParseEntity(block),
            _ => ParseString(block),
        };
        if (!handled)
        {
            _position++;
            block.AppendChild(Text(((char)c).ToString()));
        }

        return true;
    }

    private bool ParseNewline(MarkdownNode block)
    {
        _position++;
        if (block.LastChild is { Kind: MarkdownKind.Text } last && last.Literal.EndsWith(' '))
        {
            var hard = last.Literal.Length >= 2 && last.Literal[^2] == ' ';
            last.Literal = last.Literal.TrimEnd(' ');
            block.AppendChild(new MarkdownNode(hard ? MarkdownKind.LineBreak : MarkdownKind.SoftBreak));
        }
        else
        {
            block.AppendChild(new MarkdownNode(MarkdownKind.SoftBreak));
        }

        while (Peek() == ' ')
        {
            _position++;
        }

        return true;
    }

    private bool ParseBackslash(MarkdownNode block)
    {
        _position++;
        if (Peek() == '\n')
        {
            _position++;
            block.AppendChild(new MarkdownNode(MarkdownKind.LineBreak));
        }
        else if (_position < _subject.Length && MarkdownSyntax.IsEscapable(_subject[_position]))
        {
            block.AppendChild(new MarkdownNode(MarkdownKind.Text) { Literal = _subject[_position].ToString(), Escaped = true });
            _position++;
        }
        else
        {
            block.AppendChild(Text("\\"));
        }

        return true;
    }

    private bool ParseBackticks(MarkdownNode block)
    {
        var start = _position;
        while (Peek() == '`')
        {
            _position++;
        }

        var ticks = _position - start;
        var afterOpen = _position;

        // A run of this length was not found after an earlier position: no need to search again (linear time).
        if (!_noTicksAfter.TryGetValue(ticks, out var searchedFrom) || afterOpen < searchedFrom)
        {
            var i = afterOpen;
            while (i < _subject.Length)
            {
                if (_subject[i] != '`')
                {
                    i++;
                    continue;
                }

                var runStart = i;
                while (i < _subject.Length && _subject[i] == '`')
                {
                    i++;
                }

                if (i - runStart == ticks)
                {
                    var contents = _subject[afterOpen..runStart].Replace('\n', ' ');
                    // One space comes off each end when both ends have one and the span is not only spaces.
                    if (contents.Length > 2 && contents[0] == ' ' && contents[^1] == ' ' && contents.Trim(' ').Length > 0)
                    {
                        contents = contents[1..^1];
                    }

                    block.AppendChild(new MarkdownNode(MarkdownKind.Code) { Literal = contents });
                    _position = i;
                    return true;
                }
            }

            _noTicksAfter[ticks] = afterOpen;
        }

        _position = afterOpen;
        block.AppendChild(Text(new string('`', ticks)));
        return true;
    }

    private bool HandleDelimiter(char c, MarkdownNode block)
    {
        var start = _position;
        while (Peek() == c)
        {
            _position++;
        }

        var count = _position - start;
        var before = start - 1;
        var after = _position;
        var afterWhitespace = MarkdownSyntax.IsWhitespace(_subject, after);
        var afterPunctuation = MarkdownSyntax.IsPunctuation(_subject, after);
        var beforeWhitespace = MarkdownSyntax.IsWhitespace(_subject, before);
        var beforePunctuation = MarkdownSyntax.IsPunctuation(_subject, before);
        var leftFlanking = !afterWhitespace && (!afterPunctuation || beforeWhitespace || beforePunctuation);
        var rightFlanking = !beforeWhitespace && (!beforePunctuation || afterWhitespace || afterPunctuation);
        bool canOpen, canClose;
        if (c == '_')
        {
            canOpen = leftFlanking && (!rightFlanking || beforePunctuation);
            canClose = rightFlanking && (!leftFlanking || afterPunctuation);
        }
        else
        {
            canOpen = leftFlanking;
            canClose = rightFlanking;
        }

        var node = Text(_subject[start.._position]);
        block.AppendChild(node);

        // GFM strikethrough takes one or two tildes; a longer run is text.
        if (c == '~' && count > 2)
        {
            return true;
        }

        _delimiters = new Delimiter
        {
            Character = c,
            Count = count,
            OriginalCount = count,
            Node = node,
            Previous = _delimiters,
            CanOpen = canOpen,
            CanClose = canClose,
        };
        if (_delimiters.Previous is { } previous)
        {
            previous.Next = _delimiters;
        }

        return true;
    }

    /// <summary>
    /// Shortens the text of a delimiter run to the markers that are left. Done once, when the run leaves the stack: per
    /// match it copied the run each time, quadratic for a long run closed one marker at a time.
    /// </summary>
    private static void Settle(Delimiter delimiter)
    {
        if (delimiter.Count < delimiter.Node.Literal.Length)
        {
            delimiter.Node.Literal = delimiter.Node.Literal[..delimiter.Count];
        }
    }

    private void RemoveDelimiter(Delimiter delimiter)
    {
        Settle(delimiter);
        if (delimiter.Previous is { } previous)
        {
            previous.Next = delimiter.Next;
        }

        if (delimiter.Next is { } next)
        {
            next.Previous = delimiter.Previous;
        }
        else
        {
            _delimiters = delimiter.Previous;
        }
    }

    private void ProcessEmphasis(Delimiter? stackBottom)
    {
        var openersBottom = new Delimiter?[16];
        Array.Fill(openersBottom, stackBottom);
        var closer = _delimiters;
        while (closer is not null && closer.Previous != stackBottom)
        {
            closer = closer.Previous;
        }

        while (closer is not null)
        {
            if (!closer.CanClose)
            {
                closer = closer.Next;
                continue;
            }

            var index = closer.Character switch
            {
                '_' => 0 + (closer.CanOpen ? 3 : 0) + (closer.OriginalCount % 3),
                '*' => 6 + (closer.CanOpen ? 3 : 0) + (closer.OriginalCount % 3),
                _ => 12 + Math.Min(closer.OriginalCount, 2),
            };
            var opener = closer.Previous;
            var found = false;
            while (opener is not null && opener != stackBottom && opener != openersBottom[index])
            {
                if (opener.Character == closer.Character && opener.CanOpen)
                {
                    if (closer.Character == '~')
                    {
                        if (opener.Count == closer.Count)
                        {
                            found = true;
                            break;
                        }
                    }
                    else
                    {
                        var oddMatch = (closer.CanOpen || opener.CanClose) && closer.OriginalCount % 3 != 0
                            && (opener.OriginalCount + closer.OriginalCount) % 3 == 0;
                        if (!oddMatch)
                        {
                            found = true;
                            break;
                        }
                    }
                }

                opener = opener.Previous;
            }

            var oldCloser = closer;
            if (found)
            {
                var used = closer.Character == '~' ? closer.Count : closer.Count >= 2 && opener!.Count >= 2 ? 2 : 1;
                var openerNode = opener!.Node;
                var closerNode = closer.Node;
                opener.Count -= used;
                closer.Count -= used;
                var kind = closer.Character == '~' ? MarkdownKind.Strikethrough : used == 1 ? MarkdownKind.Emphasis : MarkdownKind.Strong;
                var emphasis = new MarkdownNode(kind);
                var node = openerNode.Next;
                while (node is not null && node != closerNode)
                {
                    var next = node.Next;
                    emphasis.AppendChild(node);
                    node = next;
                }

                openerNode.InsertAfter(emphasis);
                if (opener.Next != closer)
                {
                    for (var skipped = opener.Next; skipped is not null && skipped != closer; skipped = skipped.Next)
                    {
                        Settle(skipped);
                    }

                    opener.Next = closer;
                    closer.Previous = opener;
                }

                if (opener.Count == 0)
                {
                    openerNode.Unlink();
                    RemoveDelimiter(opener);
                }

                if (closer.Count == 0)
                {
                    closerNode.Unlink();
                    var next = closer.Next;
                    RemoveDelimiter(closer);
                    closer = next;
                }
            }
            else
            {
                closer = closer.Next;
                openersBottom[index] = oldCloser.Previous;
                if (!oldCloser.CanOpen)
                {
                    RemoveDelimiter(oldCloser);
                }
            }
        }

        while (_delimiters is not null && _delimiters != stackBottom)
        {
            RemoveDelimiter(_delimiters);
        }
    }

    private void AddBracket(MarkdownNode node, int index, bool image)
    {
        if (_brackets is not null)
        {
            _brackets.BracketAfter = true;
        }

        _brackets = new Bracket { Node = node, Previous = _brackets, PreviousDelimiter = _delimiters, Index = index, Image = image, Sequence = ++_bracketSequence };
    }

    private bool ParseOpenBracket(MarkdownNode block)
    {
        var start = _position;
        _position++;
        var node = Text("[");
        block.AppendChild(node);
        AddBracket(node, start, false);
        return true;
    }

    private bool ParseBang(MarkdownNode block)
    {
        var start = _position;
        _position++;
        if (Peek() == '[')
        {
            _position++;
            var node = Text("![");
            block.AppendChild(node);
            AddBracket(node, start + 1, true);
        }
        else
        {
            block.AppendChild(Text("!"));
        }

        return true;
    }

    private bool ParseCloseBracket(MarkdownNode block)
    {
        _position++;
        var start = _position;
        var opener = _brackets;
        if (opener is null)
        {
            block.AppendChild(Text("]"));
            return true;
        }

        if (!opener.Image && opener.Sequence <= _inactiveUpTo)
        {
            block.AppendChild(Text("]"));
            _brackets = opener.Previous;
            return true;
        }

        var image = opener.Image;
        var saved = _position;
        string? destination = null;
        string? title = null;
        var matched = false;
        if (Peek() == '(')
        {
            _position++;
            SkipSpacesAndNewline();
            if ((destination = ParseLinkDestination()) is not null)
            {
                SkipSpacesAndNewline();
                if (_position > 0 && _position <= _subject.Length && char.IsWhiteSpace(_subject[_position - 1]))
                {
                    title = ParseLinkTitle();
                }

                SkipSpacesAndNewline();
                if (Peek() == ')')
                {
                    _position++;
                    matched = true;
                }
            }

            if (!matched)
            {
                _position = saved;
            }
        }

        if (!matched)
        {
            var beforeLabel = _position;
            var length = ParseLinkLabel();
            string? label = null;
            if (length > 2)
            {
                label = _subject.Substring(beforeLabel, length);
            }
            else if (!opener.BracketAfter)
            {
                label = _subject[opener.Index..start];
            }

            if (length == 0)
            {
                _position = saved;
            }

            if (label is not null && references.TryGetValue(NormalizeLabel(label), out var reference))
            {
                destination = reference.Destination;
                title = reference.Title;
                matched = true;
            }
        }

        if (!matched)
        {
            _brackets = opener.Previous;
            _position = start;
            block.AppendChild(Text("]"));
            return true;
        }

        var link = new MarkdownNode(image ? MarkdownKind.Image : MarkdownKind.Link) { Destination = destination!, Title = title ?? string.Empty };
        var node = opener.Node.Next;
        while (node is not null)
        {
            var next = node.Next;
            link.AppendChild(node);
            node = next;
        }

        block.AppendChild(link);
        ProcessEmphasis(opener.PreviousDelimiter);
        _brackets = opener.Previous;
        opener.Node.Unlink();

        // No links inside links: earlier link openers can no longer become links.
        if (!image)
        {
            _inactiveUpTo = _bracketSequence;
        }

        return true;
    }

    private void SkipSpacesAndNewline()
    {
        while (Peek() is ' ' or '\t')
        {
            _position++;
        }

        if (Peek() == '\n')
        {
            _position++;
            while (Peek() is ' ' or '\t')
            {
                _position++;
            }
        }
    }

    private string? ParseLinkDestination()
    {
        if (Match(LinkDestinationBraces()) is { } braced)
        {
            return NormalizeUri(Unescape(braced[1..^1]));
        }

        if (Peek() == '<')
        {
            return null;
        }

        var start = _position;
        var parentheses = 0;
        int c;
        while ((c = Peek()) != -1)
        {
            if (c == '\\' && _position + 1 < _subject.Length && MarkdownSyntax.IsEscapable(_subject[_position + 1]))
            {
                _position += 2;
            }
            else if (c == '(')
            {
                _position++;
                if (++parentheses > 32)
                {
                    return null;
                }
            }
            else if (c == ')')
            {
                if (parentheses < 1)
                {
                    break;
                }

                _position++;
                parentheses--;
            }
            else if (c <= ' ' || c == 0x7F)
            {
                break;
            }
            else
            {
                _position++;
            }
        }

        if ((_position == start && c != ')') || parentheses != 0)
        {
            _position = start;
            return null;
        }

        return NormalizeUri(Unescape(_subject[start.._position]));
    }

    private string? ParseLinkTitle() => Match(LinkTitle()) is { } title ? Unescape(title[1..^1]) : null;

    private int ParseLinkLabel()
    {
        var match = LinkLabel().Match(_subject, _position, _subject.Length - _position);
        if (!match.Success || match.Length > 1001)
        {
            return 0;
        }

        _position += match.Length;
        return match.Length;
    }

    private bool ParseAutolink(MarkdownNode block)
    {
        if (Match(EmailAutolink()) is { } email)
        {
            var address = email[1..^1];
            var link = new MarkdownNode(MarkdownKind.Link) { Destination = NormalizeUri("mailto:" + address) };
            link.AppendChild(Text(address));
            block.AppendChild(link);
            return true;
        }

        if (Match(Autolink()) is { } uri)
        {
            var target = uri[1..^1];
            var link = new MarkdownNode(MarkdownKind.Link) { Destination = NormalizeUri(target) };
            link.AppendChild(Text(target));
            block.AppendChild(link);
            return true;
        }

        return false;
    }

    private bool ParseHtmlTag(MarkdownNode block)
    {
        // Every kind of tag needs its terminator later in the text; without one the pattern would scan to the end
        // for each '<', which is quadratic.
        var terminator = string.CompareOrdinal(_subject, _position, "<!--", 0, 4) == 0 ? "-->"
            : string.CompareOrdinal(_subject, _position, "<?", 0, 2) == 0 ? "?>"
            : string.CompareOrdinal(_subject, _position, "<![CDATA[", 0, 9) == 0 ? "]]>"
            : ">";
        if (terminator == "-->" && (string.CompareOrdinal(_subject, _position, "<!-->", 0, 5) == 0 || string.CompareOrdinal(_subject, _position, "<!--->", 0, 6) == 0))
        {
            terminator = ">";
        }

        // The next terminator found is kept (-1: none from there on), so each one is searched for once.
        if (!_nextTerminator.TryGetValue(terminator, out var next) || (next >= 0 && next <= _position))
        {
            next = _subject.IndexOf(terminator, _position + 1, StringComparison.Ordinal);
            _nextTerminator[terminator] = next;
        }

        if (next < 0)
        {
            return false;
        }

        if (Match(HtmlTagHere) is { } tag)
        {
            block.AppendChild(new MarkdownNode(MarkdownKind.HtmlInline) { Literal = tag });
            return true;
        }

        return false;
    }

    private bool ParseEntity(MarkdownNode block)
    {
        if (Match(EntityHere()) is { } entity)
        {
            block.AppendChild(new MarkdownNode(MarkdownKind.Text) { Literal = DecodeEntity(entity), Escaped = true });
            return true;
        }

        return false;
    }

    private bool ParseString(MarkdownNode block)
    {
        if (Match(MainText()) is { } text)
        {
            block.AppendChild(Text(text));
            return true;
        }

        return false;
    }

    /// <summary>A character reference as its character; a name HTML does not know stays as written.</summary>
    internal static string DecodeEntity(string entity)
    {
        if (entity.Length > 3 && entity[1] == '#')
        {
            var hex = entity[2] is 'x' or 'X';
            var digits = entity[(hex ? 3 : 2)..^1];
            var code = int.Parse(digits, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture);
            return code is 0 or > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF ? "\uFFFD" : char.ConvertFromUtf32(code);
        }

        return WebUtility.HtmlDecode(entity);
    }

    /// <summary>Resolves backslash escapes and character references (link destinations, titles, info strings).</summary>
    internal static string Unescape(string text)
        => text.Contains('\\', StringComparison.Ordinal) || text.Contains('&', StringComparison.Ordinal)
            ? EntityOrEscapedCharacter().Replace(text, match => match.Value[0] == '\\' ? match.Value[1..] : DecodeEntity(match.Value))
            : text;

    /// <summary>A link label for matching: without brackets, whitespace collapsed, case folded (CommonMark 4.7).</summary>
    internal static string NormalizeLabel(string label)
    {
        var inner = label[1..^1].Trim(' ', '\t', '\n', '\r');
        var builder = new StringBuilder(inner.Length);
        var space = false;
        foreach (var c in inner)
        {
            if (c is ' ' or '\t' or '\n' or '\r')
            {
                space = true;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        // Unicode case folding maps ß and ẞ to "ss", which ToUpperInvariant alone does not.
        return builder.ToString().ToLowerInvariant().Replace("ß", "ss", StringComparison.Ordinal).ToUpperInvariant();
    }

    /// <summary>Percent-encodes what a URL may not contain, keeping existing escapes (as the reference implementations).</summary>
    internal static string NormalizeUri(string uri)
    {
        var builder = new StringBuilder(uri.Length);
        var bytes = new byte[4];
        for (var i = 0; i < uri.Length; i++)
        {
            var c = uri[i];
            if (c == '%' && i + 2 < uri.Length && Uri.IsHexDigit(uri[i + 1]) && Uri.IsHexDigit(uri[i + 2]))
            {
                builder.Append(c);
            }
            else if (char.IsAsciiLetterOrDigit(c) || ";/?:@&=+$,-_.!~*'()#".Contains(c, StringComparison.Ordinal))
            {
                builder.Append(c);
            }
            else
            {
                var length = char.IsHighSurrogate(c) && i + 1 < uri.Length && char.IsLowSurrogate(uri[i + 1])
                    ? Encoding.UTF8.GetBytes(uri.AsSpan(i++, 2), bytes)
                    : Encoding.UTF8.GetBytes(char.IsSurrogate(c) ? "\uFFFD" : c.ToString(), bytes);
                for (var b = 0; b < length; b++)
                {
                    builder.Append('%').Append(bytes[b].ToString("X2", CultureInfo.InvariantCulture));
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Parses one link reference definition at <paramref name="start"/> of <paramref name="text"/> into
    /// <paramref name="map"/> (the first definition of a label wins); returns its length, 0 when there is none.
    /// </summary>
    internal static int ParseReference(string text, int start, Dictionary<string, (string Destination, string Title)> map)
    {
        var parser = new MarkdownInlineParser(map, false, CancellationToken.None) { _subject = text, _position = start };
        var end = parser.ParseReferenceHere();
        return end == 0 ? 0 : end - start;
    }

    private int ParseReferenceHere()
    {
        var start = _position;
        var length = ParseLinkLabel();
        if (length == 0)
        {
            return 0;
        }

        var label = _subject.Substring(start, length);

        // [^…]: is a GFM footnote definition, which Reglet keeps as text rather than taking it as a link.
        if (label.StartsWith("[^", StringComparison.Ordinal) || Peek() != ':')
        {
            return 0;
        }

        _position++;
        SkipSpacesAndNewline();
        var destination = ParseLinkDestination();
        if (destination is null)
        {
            return 0;
        }

        var beforeTitle = _position;
        SkipSpacesAndNewline();
        string? title = null;
        if (_position != beforeTitle)
        {
            title = ParseLinkTitle();
        }

        if (title is null)
        {
            title = string.Empty;
            _position = beforeTitle;
        }

        var atLineEnd = AtLineEnd();
        if (!atLineEnd && title.Length > 0)
        {
            title = string.Empty;
            _position = beforeTitle;
            atLineEnd = AtLineEnd();
        }

        if (!atLineEnd)
        {
            return 0;
        }

        var normalized = NormalizeLabel(label);
        if (normalized.Length == 0)
        {
            return 0;
        }

        references.TryAdd(normalized, (destination, title));
        return _position;
    }

    private bool AtLineEnd()
    {
        var position = _position;
        while (position < _subject.Length && _subject[position] is ' ' or '\t')
        {
            position++;
        }

        if (position == _subject.Length || _subject[position] == '\n')
        {
            _position = Math.Min(position + 1, _subject.Length);
            return true;
        }

        return false;
    }
}
