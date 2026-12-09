using System.Text.RegularExpressions;

namespace Reglet;

/// <summary>
/// The block phase of CommonMark 0.31.2 (the algorithm of its appendix, as commonmark.js implements it) with the GFM
/// table extension: lines go into the open containers, the rest starts new blocks; inline content is parsed after.
/// </summary>
internal sealed partial class MarkdownBlockParser
{
    private const int CodeIndent = 4;

    private readonly Dictionary<string, (string Destination, string Title)> _references = new(StringComparer.Ordinal);
    private readonly CancellationToken _cancellationToken;
    private MarkdownNode _document = new(MarkdownKind.Document);
    private MarkdownNode _tip;
    private MarkdownNode _oldTip;
    private MarkdownNode _lastMatchedContainer;
    private string _line = string.Empty;
    private int _lineNumber;
    private int _offset;
    private int _column;
    private int _nextNonspace;
    private int _nextNonspaceColumn;
    private int _indent;
    private bool _indented;
    private bool _blank;
    private bool _partiallyConsumedTab;
    private bool _allClosed = true;
    private int _blocks;
    private long _tableCells;

    private MarkdownBlockParser(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _tip = _oldTip = _lastMatchedContainer = _document;
    }

    /// <summary>Parses Markdown into a tree of blocks with their inlines; <paramref name="autolinks"/> adds GFM's extended autolinks.</summary>
    internal static MarkdownNode Parse(string markdown, bool autolinks, CancellationToken cancellationToken = default)
    {
        var parser = new MarkdownBlockParser(cancellationToken);
        return parser.Run(markdown, autolinks);
    }

    private MarkdownNode Run(string markdown, bool autolinks)
    {
        _document = new MarkdownNode(MarkdownKind.Document) { StartLine = 1 };
        _tip = _oldTip = _lastMatchedContainer = _document;
        var lines = LineEnding().Split(markdown);
        var count = lines.Length;
        if (markdown.Length > 0 && markdown[^1] is '\n' or '\r')
        {
            count--;
        }

        for (var i = 0; i < count; i++)
        {
            if ((i & 1023) == 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
            }

            IncorporateLine(lines[i]);
        }

        while (_tip is { } tip && tip != _document)
        {
            Finalize(tip, count);
        }

        Finalize(_document, count);
        new MarkdownInlineParser(_references, autolinks, _cancellationToken).ProcessBlocks(_document);
        return _document;
    }

    [GeneratedRegex(@"\r\n|\n|\r")]
    private static partial Regex LineEnding();

    [GeneratedRegex(@"^#{1,6}(?:[ \t]+|$)")]
    private static partial Regex AtxHeading();

    [GeneratedRegex(@"^`{3,}(?!.*`)|^~{3,}")]
    private static partial Regex CodeFence();

    [GeneratedRegex(@"^(?:`{3,}|~{3,})(?=[ \t]*$)")]
    private static partial Regex ClosingCodeFence();

    [GeneratedRegex(@"^(?:=+|-+)[ \t]*$")]
    private static partial Regex SetextHeadingLine();

    [GeneratedRegex(@"^(?:\*[ \t]*){3,}$|^(?:_[ \t]*){3,}$|^(?:-[ \t]*){3,}$")]
    private static partial Regex ThematicBreak();

    [GeneratedRegex(@"^[*+-]")]
    private static partial Regex BulletListMarker();

    [GeneratedRegex(@"^(\d{1,9})([.)])")]
    private static partial Regex OrderedListMarker();

    [GeneratedRegex(@"^[#`~*+_=<>0-9|:-]")]
    private static partial Regex MaybeSpecial();

    [GeneratedRegex(@"^\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$")]
    private static partial Regex TableDelimiterRow();

    private static readonly Regex[] HtmlBlockOpen =
    [
        new("^$"),
        new(@"^<(?:script|pre|textarea|style)(?:\s|>|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^<!--"),
        new("^<[?]"),
        new("^<![A-Za-z]"),
        new(@"^<!\[CDATA\["),
        new(@"^<[/]?(?:address|article|aside|base|basefont|blockquote|body|caption|center|col|colgroup|dd|details|dialog|dir|div|dl|dt|fieldset|figcaption|figure|footer|form|frame|frameset|h[123456]|head|header|hr|html|iframe|legend|li|link|main|menu|menuitem|nav|noframes|ol|optgroup|option|p|param|search|section|summary|table|tbody|td|tfoot|th|thead|title|tr|track|ul)(?:\s|[/]?[>]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("^(?:" + MarkdownSyntax.OpenTag + "|" + MarkdownSyntax.CloseTag + @")\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
    ];

    private static readonly Regex[] HtmlBlockClose =
    [
        new("^$"),
        new(@"</(?:script|pre|textarea|style)>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new("-->"),
        new(@"\?>"),
        new(">"),
        new(@"\]\]>"),
    ];

    private int Peek(int position) => position < _line.Length ? _line[position] : -1;

    private static bool IsSpaceOrTab(int c) => c is ' ' or '\t';

    private string Rest => _line[_nextNonspace..];

    private void IncorporateLine(string line)
    {
        var container = _document;
        _oldTip = _tip;
        _offset = 0;
        _column = 0;
        _blank = false;
        _partiallyConsumedTab = false;
        _lineNumber++;
        _line = line.Contains('\0', StringComparison.Ordinal) ? line.Replace('\0', '�') : line;

        // 1. The open containers this line continues.
        var allMatched = true;
        while (container.LastChild is { Open: true } last)
        {
            container = last;
            FindNextNonspace();
            switch (Continue(container))
            {
                case 0:
                    break;
                case 1:
                    allMatched = false;
                    break;
                default:
                    return;
            }

            if (!allMatched)
            {
                container = container.Parent!;
                break;
            }
        }

        _allClosed = container == _oldTip;
        _lastMatchedContainer = container;

        // 2. New block starts, unless the matched block is a leaf that takes lines.
        var matchedLeaf = container.Kind is not (MarkdownKind.Paragraph or MarkdownKind.Table) && AcceptsLines(container.Kind);
        while (!matchedLeaf)
        {
            FindNextNonspace();
            if (!_indented && !MaybeSpecial().IsMatch(Rest))
            {
                AdvanceNextNonspace();
                break;
            }

            var result = TryStarts(container);
            if (result == 0)
            {
                AdvanceNextNonspace();
                break;
            }

            container = _tip;
            if (result == 2)
            {
                matchedLeaf = true;
            }
        }

        // 3. The rest of the line is text: a lazy paragraph continuation, a line of the open leaf, or a new paragraph.
        if (!_allClosed && !_blank && _tip.Kind == MarkdownKind.Paragraph)
        {
            AddLine();
        }
        else
        {
            CloseUnmatchedBlocks();
            if (AcceptsLines(container.Kind))
            {
                AddLine();
                if (container.Kind == MarkdownKind.HtmlBlock && container.HtmlBlockType is >= 1 and <= 5
                    && HtmlBlockClose[container.HtmlBlockType].IsMatch(_line[_offset..]))
                {
                    Finalize(container, _lineNumber);
                }
            }
            else if (_offset < _line.Length && !_blank)
            {
                AddChild(MarkdownKind.Paragraph);
                AdvanceNextNonspace();
                AddLine();
            }
        }
    }

    private static bool AcceptsLines(MarkdownKind kind) => kind is MarkdownKind.Paragraph or MarkdownKind.CodeBlock or MarkdownKind.HtmlBlock or MarkdownKind.Table;

    private static bool CanContain(MarkdownKind parent, MarkdownKind child) => parent switch
    {
        MarkdownKind.Document or MarkdownKind.BlockQuote or MarkdownKind.Item => child != MarkdownKind.Item,
        MarkdownKind.List => child == MarkdownKind.Item,
        _ => false,
    };

    /// <summary>0: the line continues the block; 1: it does not; 2: the line is used up (a closing code fence).</summary>
    private int Continue(MarkdownNode container)
    {
        switch (container.Kind)
        {
            case MarkdownKind.BlockQuote:
                if (!_indented && Peek(_nextNonspace) == '>')
                {
                    AdvanceNextNonspace();
                    AdvanceOffset(1, false);
                    if (IsSpaceOrTab(Peek(_offset)))
                    {
                        AdvanceOffset(1, true);
                    }

                    return 0;
                }

                return 1;
            case MarkdownKind.Item:
                var data = container.ListData!;
                if (_blank)
                {
                    if (container.FirstChild is null)
                    {
                        return 1;
                    }

                    AdvanceNextNonspace();
                }
                else if (_indent >= data.MarkerOffset + data.Padding)
                {
                    AdvanceOffset(data.MarkerOffset + data.Padding, true);
                }
                else
                {
                    return 1;
                }

                return 0;
            case MarkdownKind.Heading or MarkdownKind.ThematicBreak:
                return 1;
            case MarkdownKind.CodeBlock:
                if (container.Fenced)
                {
                    if (_indent <= 3 && Peek(_nextNonspace) == container.FenceChar
                        && ClosingCodeFence().Match(Rest) is { Success: true } fence && fence.Length >= container.FenceLength)
                    {
                        Finalize(container, _lineNumber);
                        return 2;
                    }

                    for (var i = container.FenceOffset; i > 0 && IsSpaceOrTab(Peek(_offset)); i--)
                    {
                        AdvanceOffset(1, true);
                    }
                }
                else if (_indent >= CodeIndent)
                {
                    AdvanceOffset(CodeIndent, true);
                }
                else if (_blank)
                {
                    AdvanceNextNonspace();
                }
                else
                {
                    return 1;
                }

                return 0;
            case MarkdownKind.HtmlBlock:
                return _blank && container.HtmlBlockType is 6 or 7 ? 1 : 0;
            case MarkdownKind.Paragraph or MarkdownKind.Table:
                return _blank ? 1 : 0;
            default:
                return 0;
        }
    }

    /// <summary>0: no block starts here; 1: a container started; 2: a leaf started.</summary>
    private int TryStarts(MarkdownNode container)
    {
        if (++_blocks > ResourceLimits.Default.MaxBlocks)
        {
            throw new DocumentValidationException("The Markdown document has too many blocks.", "input");
        }

        var next = Peek(_nextNonspace);
        if (!_indented)
        {
            // Block quote.
            if (next == '>')
            {
                AdvanceNextNonspace();
                AdvanceOffset(1, false);
                if (IsSpaceOrTab(Peek(_offset)))
                {
                    AdvanceOffset(1, true);
                }

                CloseUnmatchedBlocks();
                AddChild(MarkdownKind.BlockQuote);
                return 1;
            }

            // ATX heading.
            if (next == '#' && AtxHeading().Match(Rest) is { Success: true } atx)
            {
                AdvanceNextNonspace();
                AdvanceOffset(atx.Length, false);
                CloseUnmatchedBlocks();
                var heading = AddChild(MarkdownKind.Heading);
                heading.Level = atx.Value.Trim().Length;
                var text = AtxClosingOnly().Replace(_line[_offset..], string.Empty);
                text = AtxClosingSequence().Replace(text, string.Empty);
                heading.Content.Append(text);
                AdvanceOffset(_line.Length - _offset, false);
                return 2;
            }

            // Fenced code block.
            if (next is '`' or '~' && CodeFence().Match(Rest) is { Success: true } fence)
            {
                CloseUnmatchedBlocks();
                var code = AddChild(MarkdownKind.CodeBlock);
                code.Fenced = true;
                code.FenceLength = fence.Length;
                code.FenceChar = fence.Value[0];
                code.FenceOffset = _indent;
                AdvanceNextNonspace();
                AdvanceOffset(fence.Length, false);
                return 2;
            }

            // HTML block.
            if (next == '<')
            {
                for (var type = 1; type <= 7; type++)
                {
                    if (HtmlBlockOpen[type].IsMatch(Rest)
                        && (type < 7 || (container.Kind != MarkdownKind.Paragraph && !(!_allClosed && !_blank && _tip.Kind == MarkdownKind.Paragraph))))
                    {
                        CloseUnmatchedBlocks();
                        var html = AddChild(MarkdownKind.HtmlBlock);
                        html.HtmlBlockType = type;
                        return 2;
                    }
                }
            }

            // GFM table: a delimiter row under a paragraph line with as many cells.
            if (container.Kind == MarkdownKind.Paragraph && next is '|' or ':' or '-' && TableDelimiterRow().IsMatch(Rest)
                && StartTable(container))
            {
                return 2;
            }

            // Setext heading.
            if (container.Kind == MarkdownKind.Paragraph && next is '=' or '-' && SetextHeadingLine().Match(Rest) is { Success: true } setext)
            {
                CloseUnmatchedBlocks();
                RemoveReferenceDefinitions(container);
                if (container.Content.Length > 0)
                {
                    var heading = new MarkdownNode(MarkdownKind.Heading)
                    {
                        Level = setext.Value[0] == '=' ? 1 : 2,
                        StartLine = container.StartLine,
                    };
                    heading.Content.Append(container.Content);
                    container.InsertAfter(heading);
                    container.Unlink();
                    _tip = heading;
                    AdvanceOffset(_line.Length - _offset, false);
                    return 2;
                }
            }

            // Thematic break.
            if (next is '*' or '_' or '-' && ThematicBreak().IsMatch(Rest))
            {
                CloseUnmatchedBlocks();
                AddChild(MarkdownKind.ThematicBreak);
                AdvanceOffset(_line.Length - _offset, false);
                return 2;
            }
        }

        // List item.
        if ((!_indented || container.Kind == MarkdownKind.List) && ParseListMarker(container) is { } data)
        {
            CloseUnmatchedBlocks();
            if (_tip.Kind != MarkdownKind.List || !_tip.ListData!.Matches(data))
            {
                var list = AddChild(MarkdownKind.List);
                list.ListData = data;
            }

            var item = AddChild(MarkdownKind.Item);
            item.ListData = data;
            return 1;
        }

        // Indented code block.
        if (_indented && _tip.Kind != MarkdownKind.Paragraph && !_blank)
        {
            AdvanceOffset(CodeIndent, true);
            CloseUnmatchedBlocks();
            AddChild(MarkdownKind.CodeBlock);
            return 2;
        }

        _blocks--;
        return 0;
    }

    [GeneratedRegex(@"^[ \t]*#+[ \t]*$")]
    private static partial Regex AtxClosingOnly();

    [GeneratedRegex(@"[ \t]+#+[ \t]*$")]
    private static partial Regex AtxClosingSequence();

    private bool StartTable(MarkdownNode paragraph)
    {
        // Only the paragraph's last line is the header: it is read from the end, not by splitting the whole paragraph
        // for every line that looks like a delimiter row (which was quadratic).
        var content = paragraph.Content;
        var end = content.Length;
        while (end > 0 && content[end - 1] == '\n')
        {
            end--;
        }

        var start = end;
        while (start > 0 && content[start - 1] != '\n')
        {
            start--;
        }

        var header = content.ToString(start, end - start);
        var delimiter = Rest;
        var alignments = MarkdownTable.SplitCells(delimiter).Select(cell =>
        {
            var trimmed = cell.Trim();
            return (trimmed.StartsWith(':'), trimmed.EndsWith(':')) switch
            {
                (true, true) => MarkdownAlignment.Center,
                (true, false) => MarkdownAlignment.Left,
                (false, true) => MarkdownAlignment.Right,
                _ => MarkdownAlignment.None,
            };
        }).ToList();
        if (MarkdownTable.SplitCells(header).Count != alignments.Count || (!header.Contains('|') && !delimiter.Contains('|')))
        {
            return false;
        }

        CloseUnmatchedBlocks();

        // The lines above the header stay a paragraph (after its reference definitions are taken out).
        paragraph.Content.Length = start;
        RemoveReferenceDefinitions(paragraph);
        var table = new MarkdownNode(MarkdownKind.Table) { StartLine = _lineNumber - 1, Alignments = alignments };
        table.Content.Append(header).Append('\n');
        paragraph.InsertAfter(table);
        if (paragraph.Content.ToString().Trim().Length == 0)
        {
            paragraph.Unlink();
        }
        else
        {
            paragraph.Open = false;
            paragraph.EndLine = _lineNumber - 2;
        }

        _tip = table;
        AdvanceOffset(_line.Length - _offset, false);
        return true;
    }

    private MarkdownListData? ParseListMarker(MarkdownNode container)
    {
        if (_indent >= CodeIndent)
        {
            return null;
        }

        var rest = Rest;
        var markerOffset = _indent;
        MarkdownListData data;
        int length;
        if (BulletListMarker().Match(rest) is { Success: true } bullet)
        {
            data = new MarkdownListData { Marker = bullet.Value[0] };
            length = 1;
        }
        else if (OrderedListMarker().Match(rest) is { Success: true } ordered
            && (container.Kind != MarkdownKind.Paragraph || ordered.Groups[1].Value == "1"))
        {
            data = new MarkdownListData { Ordered = true, Marker = ordered.Groups[2].Value[0], Start = int.Parse(ordered.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) };
            length = ordered.Length;
        }
        else
        {
            return null;
        }

        var after = Peek(_nextNonspace + length);
        if (after is not (-1 or '\t' or ' '))
        {
            return null;
        }

        // An empty list item cannot interrupt a paragraph.
        if (container.Kind == MarkdownKind.Paragraph && _line[(_nextNonspace + length)..].Trim(' ', '\t').Length == 0)
        {
            return null;
        }

        AdvanceNextNonspace();
        AdvanceOffset(length, true);
        var spacesStartColumn = _column;
        var spacesStartOffset = _offset;
        do
        {
            AdvanceOffset(1, true);
        }
        while (_column - spacesStartColumn < 5 && IsSpaceOrTab(Peek(_offset)));

        var blankItem = Peek(_offset) == -1;
        var spacesAfterMarker = _column - spacesStartColumn;
        if (spacesAfterMarker >= 5 || spacesAfterMarker < 1 || blankItem)
        {
            data.Padding = length + 1;
            _column = spacesStartColumn;
            _offset = spacesStartOffset;
            if (IsSpaceOrTab(Peek(_offset)))
            {
                AdvanceOffset(1, true);
            }
        }
        else
        {
            data.Padding = length + spacesAfterMarker;
        }

        data.MarkerOffset = markerOffset;
        return data;
    }

    private void FindNextNonspace()
    {
        var i = _offset;
        var columns = _column;
        while (i < _line.Length)
        {
            var c = _line[i];
            if (c == ' ')
            {
                i++;
                columns++;
            }
            else if (c == '\t')
            {
                i++;
                columns += 4 - (columns % 4);
            }
            else
            {
                break;
            }
        }

        _blank = i >= _line.Length;
        _nextNonspace = i;
        _nextNonspaceColumn = columns;
        _indent = _nextNonspaceColumn - _column;
        _indented = _indent >= CodeIndent;
    }

    private void AdvanceNextNonspace()
    {
        _offset = _nextNonspace;
        _column = _nextNonspaceColumn;
        _partiallyConsumedTab = false;
    }

    private void AdvanceOffset(int count, bool columns)
    {
        while (count > 0 && _offset < _line.Length)
        {
            if (_line[_offset] == '\t')
            {
                var charsToTab = 4 - (_column % 4);
                if (columns)
                {
                    _partiallyConsumedTab = charsToTab > count;
                    var advance = Math.Min(charsToTab, count);
                    _column += advance;
                    _offset += _partiallyConsumedTab ? 0 : 1;
                    count -= advance;
                }
                else
                {
                    _partiallyConsumedTab = false;
                    _column += charsToTab;
                    _offset++;
                    count--;
                }
            }
            else
            {
                _partiallyConsumedTab = false;
                _offset++;
                _column++;
                count--;
            }
        }
    }

    private void AddLine()
    {
        if (_partiallyConsumedTab)
        {
            _offset++;
            _tip.Content.Append(' ', 4 - (_column % 4));
        }

        if (_tip.Content.Length + _line.Length - _offset > ReaderGuard.MaxTextLength)
        {
            throw new DocumentValidationException("The Markdown document has a block that is too long.", "input");
        }

        _tip.Content.Append(_line, _offset, _line.Length - _offset).Append('\n');
    }

    private MarkdownNode AddChild(MarkdownKind kind)
    {
        while (!CanContain(_tip.Kind, kind))
        {
            Finalize(_tip, _lineNumber - 1);
        }

        var depth = 0;
        for (var node = _tip; node is not null; node = node.Parent)
        {
            depth++;
        }

        if (depth > ResourceLimits.Default.MaxNestingDepth)
        {
            throw new DocumentValidationException("The Markdown document nests too deeply.", "input");
        }

        var block = new MarkdownNode(kind) { StartLine = _lineNumber };
        _tip.AppendChild(block);
        _tip = block;
        return block;
    }

    private void CloseUnmatchedBlocks()
    {
        if (_allClosed)
        {
            return;
        }

        while (_oldTip != _lastMatchedContainer)
        {
            var parent = _oldTip.Parent!;
            Finalize(_oldTip, _lineNumber - 1);
            _oldTip = parent;
        }

        _allClosed = true;
    }

    private void Finalize(MarkdownNode block, int lineNumber)
    {
        var above = block.Parent;
        block.Open = false;
        block.EndLine = lineNumber;
        switch (block.Kind)
        {
            case MarkdownKind.Paragraph:
                if (RemoveReferenceDefinitions(block) && block.Content.ToString().Trim(' ', '\t', '\n').Length == 0)
                {
                    block.Unlink();
                }

                break;
            case MarkdownKind.CodeBlock:
                FinalizeCode(block);
                break;
            case MarkdownKind.HtmlBlock:
                block.Literal = WithoutTrailingBlankLines(block.Content.ToString());
                break;
            case MarkdownKind.Item:
                block.EndLine = block.LastChild?.EndLine ?? block.StartLine;
                break;
            case MarkdownKind.List:
                block.EndLine = block.LastChild?.EndLine ?? block.StartLine;
                block.ListData!.Tight = IsTight(block);
                break;
            case MarkdownKind.Table:
                MarkdownTable.Build(block, ref _tableCells);
                break;
        }

        _tip = above ?? _document;
    }

    /// <summary>The text without the line ends and blank lines at its end; a loop, as a regex retried from every blank line.</summary>
    private static string WithoutTrailingBlankLines(string text)
    {
        var end = text.Length;
        while (true)
        {
            var at = end;
            while (at > 0 && text[at - 1] == ' ')
            {
                at--;
            }

            if (at == 0 || text[at - 1] != '\n')
            {
                return text[..end];
            }

            end = at - 1;
        }
    }

    private static void FinalizeCode(MarkdownNode block)
    {
        var content = block.Content.ToString();
        if (block.Fenced)
        {
            var newline = content.IndexOf('\n', StringComparison.Ordinal);
            var first = newline < 0 ? content : content[..newline];
            block.Info = MarkdownInlineParser.Unescape(first.Trim(' ', '\t', '\n'));
            block.Literal = newline < 0 ? string.Empty : content[(newline + 1)..];
            return;
        }

        var lines = content.Split('\n').ToList();
        while (lines.Count > 0 && lines[^1].Trim(' ', '\t').Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        block.Literal = string.Join('\n', lines) + "\n";
        block.EndLine = block.StartLine + lines.Count - 1;
    }

    private static bool IsTight(MarkdownNode list)
    {
        for (var item = list.FirstChild; item is not null; item = item.Next)
        {
            if (item.Next is not null && EndsWithBlankLine(item))
            {
                return false;
            }

            for (var child = item.FirstChild; child is not null; child = child.Next)
            {
                if (child.Next is not null && EndsWithBlankLine(child))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool EndsWithBlankLine(MarkdownNode block) => block.Next is { } next && block.EndLine != next.StartLine - 1;

    /// <summary>Takes the link reference definitions off the start of a paragraph; true when there were any.</summary>
    private bool RemoveReferenceDefinitions(MarkdownNode paragraph)
    {
        // Parsed from a position: cutting the string after each definition would copy it once per definition.
        var content = paragraph.Content.ToString();
        var position = 0;
        int length;
        while (position < content.Length && content[position] == '[' && (length = MarkdownInlineParser.ParseReference(content, position, _references)) > 0)
        {
            position += length;
        }

        if (position > 0)
        {
            paragraph.Content.Clear().Append(content, position, content.Length - position);
        }

        return position > 0;
    }
}
