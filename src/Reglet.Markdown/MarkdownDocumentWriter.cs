using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Reglet;

/// <summary>Options for the Markdown writer (ADR-0053).</summary>
public sealed record MarkdownWriteOptions : WriteOptions
{
    /// <summary>The default options.</summary>
    public static MarkdownWriteOptions Default { get; } = new();

    /// <summary>Whether images are written as <c>data:</c> URIs (default); false drops them with a report.</summary>
    public bool EmbedImages { get; init; } = true;
}

/// <summary>
/// Writes a <see cref="PortableDocument"/> as Markdown (CommonMark with GFM tables and strikethrough, ADR-0053):
/// headings, paragraphs with bold, italic, strikethrough, code and links, lists, tables, code blocks (paragraphs set in a
/// monospaced font), images as <c>data:</c> URIs, footnotes in GFM syntax and page breaks as thematic breaks.
/// </summary>
public sealed class MarkdownDocumentWriter : IDocumentWriter
{
    /// <summary>Writes the document as UTF-8 Markdown to the stream.</summary>
    public Task<WriteResult> WriteAsync(
        PortableDocument document,
        Stream output,
        MarkdownWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        var effective = options ?? MarkdownWriteOptions.Default;
        DocumentLimits.Enforce(document, effective.Limits);
        var warnings = new List<WriteWarning>();
        var handler = new UnsupportedFeatureHandler(effective.UnsupportedContent, warnings);
        return WriterOutput.Write(
            output,
            stream =>
            {
                TableScan.ReportEmptyTables(document, handler, "Markdown");
                var markdown = new MarkdownBuilder(document, effective, handler, cancellationToken).Build();
                stream.Write(new UTF8Encoding(false).GetBytes(markdown));
                return null;
            },
            warnings,
            effective,
            cancellationToken);
    }

    Task<WriteResult> IDocumentWriter.WriteAsync(PortableDocument document, Stream output, CancellationToken cancellationToken)
        => WriteAsync(document, output, null, cancellationToken);
}

internal sealed partial class MarkdownBuilder(PortableDocument document, MarkdownWriteOptions options, UnsupportedFeatureHandler handler, CancellationToken cancellationToken)
{
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly List<IReadOnlyList<Block>> _notes = [];
    private readonly Dictionary<string, ListKind> _kinds = document.Numbering.ToDictionary(
        definition => definition.Name,
        definition => definition.Levels.Count > 0 ? definition.Levels[0].Kind : ListKind.Bullet,
        StringComparer.Ordinal);

    // In a table cell a pipe is escaped (text, link targets) or written as a character reference (code).
    private bool _inCell;

    // A link's own text cannot become another link: there the autolink triggers stay unescaped.
    private bool _inLink;

    private sealed record Segment(string Text, bool Bold, bool Italic, bool Strike, bool Code, Hyperlink? Link, string? Raw);

    internal string Build()
    {
        var chunks = new List<string>();
        foreach (var section in document.Sections)
        {
            if (section.Header is not null || section.Footer is not null || section.FirstHeader is not null || section.FirstFooter is not null
                || section.EvenHeader is not null || section.EvenFooter is not null)
            {
                Report("headers and footers");
            }

            chunks.Add(Blocks(section.Blocks, tight: false, topLevel: true));
        }

        // Notes may hold notes: each definition is written once, in the order of its reference.
        for (var i = 0; i < _notes.Count; i++)
        {
            var body = Blocks(_notes[i], tight: false, topLevel: false);
            chunks.Add($"[^{i + 1}]: " + Indent(body, "    ", first: false));
        }

        var markdown = string.Join("\n\n", chunks.Where(chunk => chunk.Length > 0));
        return markdown.Length == 0 ? string.Empty : markdown + "\n";
    }

    private void Report(string what)
    {
        if (_reported.Add(what))
        {
            handler.Report($"Markdown: {what} is not written.");
        }
    }

    private static string Indent(string text, string indent, bool first)
    {
        var lines = text.Split('\n');
        return string.Join('\n', lines.Select((line, index) => (index == 0 && !first) || line.Length == 0 ? line : indent + line));
    }

    /// <summary>
    /// The blocks separated by blank lines; in a <paramref name="tight"/> list item a nested list follows directly. At the
    /// top, an indented paragraph is a block quote (the readers read a quote as an indented paragraph).
    /// </summary>
    private string Blocks(IEnumerable<Block> blocks, bool tight, bool topLevel)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReaderGuard.EnsureStack();
        var output = new StringBuilder();
        Block? previous = null;

        // Two lists of the same level one after the other take different markers, or Markdown would join them.
        var alternate = new Dictionary<int, bool>();
        foreach (var block in blocks)
        {
            string text;
            if (block is ListBlock list)
            {
                var level = list.NestingLevel;
                if (previous is not ListBlock before)
                {
                    alternate.Clear();
                }
                else if (before.NestingLevel == level)
                {
                    // Lists of different kinds (bullets, numbers) stay apart anyway.
                    alternate[level] = Ordered(before) == Ordered(list) && !alternate.GetValueOrDefault(level);
                }
                else if (before.NestingLevel < level)
                {
                    alternate[level] = false;
                }

                // At the top, a deeper level of a flat list (as DOCX has them) is indented under the list before it.
                text = topLevel && level > 1 && previous is ListBlock
                    ? Indent(List(list, alternate.GetValueOrDefault(level)), new string(' ', 4 * (level - 1)), first: true)
                    : List(list, alternate.GetValueOrDefault(level));
            }
            else
            {
                text = Block(block);
            }

            if (topLevel && block is Paragraph { Style.LeftIndent.Points: > 0 } && text.Length > 0 && !text.StartsWith("```", StringComparison.Ordinal))
            {
                text = string.Join('\n', text.Split('\n').Select(line => "> " + line));
            }
            if (text.Length == 0)
            {
                continue;
            }

            if (output.Length > 0)
            {
                // A deeper level of a list stays in it, and so does a nested list in a tight item.
                output.Append((topLevel && block is ListBlock { NestingLevel: > 1 } && previous is ListBlock) || (tight && block is ListBlock && previous is not ListBlock) ? "\n" : "\n\n");
            }

            output.Append(text);
            previous = block;
        }

        return output.ToString();
    }

    private string Block(Block block)
    {
        switch (block)
        {
            case Heading heading:
                var title = Inlines(heading.Inlines, inHeading: true);
                if (title.EndsWith('#') && !title.EndsWith("\\#", StringComparison.Ordinal))
                {
                    // A closing # would be taken as the end of an ATX heading.
                    title = title[..^1] + "\\#";
                }

                return title.Length == 0 ? string.Empty : new string('#', Math.Clamp((int)heading.Level, 1, 6)) + " " + title;
            case Paragraph paragraph when IsCode(paragraph.Inlines):
                return CodeBlock(string.Concat(paragraph.Inlines.Cast<TextRun>().Select(run => run.Text)));
            case Paragraph paragraph:
                return Inlines(paragraph.Inlines, inHeading: false);
            case ListBlock list:
                return List(list, alternate: false);
            case TableBlock table:
                return Table(table);
            case ImageBlock image:
                return Image(image);
            case PageBreak:
                return "---";
            case ColumnBreak:
                return string.Empty;
            default:
                Report(block.GetType().Name);
                return string.Empty;
        }
    }

    private static bool IsMonospace(string? family) => family is { Length: > 0 }
        && (family.Contains("Mono", StringComparison.OrdinalIgnoreCase) || family.Contains("Courier", StringComparison.OrdinalIgnoreCase)
            || family.Contains("Consolas", StringComparison.OrdinalIgnoreCase) || family.Contains("Menlo", StringComparison.OrdinalIgnoreCase)
            || family.Contains("Monaco", StringComparison.OrdinalIgnoreCase) || family.Contains("Code", StringComparison.OrdinalIgnoreCase));

    /// <summary>A paragraph of text runs that are all monospaced, as the readers make of a code block.</summary>
    private static bool IsCode(IReadOnlyList<Inline> inlines)
        => inlines.Count > 0 && inlines.All(inline => inline is TextRun run && IsMonospace(run.FontFamily))
            && inlines.Cast<TextRun>().Any(run => run.Text.Trim().Length > 0);

    private static string CodeBlock(string code)
    {
        var fence = new string('`', Math.Max(3, LongestRun(code, '`') + 1));
        return fence + "\n" + code.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n') + "\n" + fence;
    }

    private static int LongestRun(string text, char c)
    {
        var longest = 0;
        var current = 0;
        foreach (var character in text)
        {
            current = character == c ? current + 1 : 0;
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    private bool Ordered(ListBlock list) => _kinds.GetValueOrDefault(list.NumberingName, ListKind.Bullet) == ListKind.Number;

    private string List(ListBlock list, bool alternate)
    {
        var ordered = Ordered(list);
        var items = new List<string>();
        var loose = false;
        for (var index = 0; index < list.Items.Count; index++)
        {
            var item = list.Items[index];
            var marker = ordered ? (index + 1).ToString(CultureInfo.InvariantCulture) + (alternate ? ") " : ". ") : alternate ? "* " : "- ";

            // A paragraph followed by a nested list stays tight; other blocks in an item make the list loose.
            loose |= item.Blocks.Count > 1 && !item.Blocks.Skip(1).All(block => block is ListBlock);
            var body = Blocks(item.Blocks, tight: !loose, topLevel: false);
            body = TaskMarker().Replace(body, match => match.Value[0] == '☐' ? "[ ] " : "[x] ", 1);
            items.Add(body.Length == 0 ? marker.TrimEnd() : marker + Indent(body, new string(' ', marker.Length), first: false));
        }

        return string.Join(loose ? "\n\n" : "\n", items);
    }

    [GeneratedRegex(@"^[☐☑] ")]
    private static partial Regex TaskMarker();

    private string Table(TableBlock table)
    {
        var rows = table.Rows;
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var columns = rows.Max(row => row.Cells.Sum(cell => Math.Max(1, cell.ColumnSpan)));
        if (columns == 0)
        {
            return string.Empty;
        }

        var cells = rows.Select(row =>
        {
            var line = new List<string>();
            foreach (var cell in row.Cells)
            {
                if (cell.ColumnSpan > 1 || cell.RowSpan > 1)
                {
                    Report("a merged table cell (written as single cells)");
                }

                line.Add(Cell(cell, row.IsHeader));
                line.AddRange(Enumerable.Repeat(string.Empty, Math.Max(1, cell.ColumnSpan) - 1));
            }

            line.AddRange(Enumerable.Repeat(string.Empty, columns - line.Count));
            return line;
        }).ToList();

        var header = rows[0].IsHeader ? cells[0] : Enumerable.Repeat(string.Empty, columns).ToList();
        var body = rows[0].IsHeader ? cells.Skip(1) : cells;
        var alignments = Enumerable.Range(0, columns).Select(column =>
        {
            var cell = rows[0].Cells.ElementAtOrDefault(column);
            return cell?.Alignment switch
            {
                TextAlignment.Center => ":---:",
                TextAlignment.Right => "---:",
                _ => "---",
            };
        });
        var output = new StringBuilder();
        output.Append("| ").Append(string.Join(" | ", header)).Append(" |\n");
        output.Append("| ").Append(string.Join(" | ", alignments)).Append(" |");
        foreach (var row in body)
        {
            output.Append("\n| ").Append(string.Join(" | ", row)).Append(" |");
        }

        return output.ToString();
    }

    /// <summary>A cell on one line: paragraphs joined by <c>&lt;br&gt;</c>, pipes escaped.</summary>
    private string Cell(TableCell cell, bool header)
    {
        // Restored, not cleared: a table inside a list of a cell must leave the outer cell's pipes escaped.
        var outer = _inCell;
        _inCell = true;
        try
        {
            return CellText(cell, header);
        }
        finally
        {
            _inCell = outer;
        }
    }

    private string CellText(TableCell cell, bool header)
    {
        var parts = new List<string>();
        foreach (var block in cell.Blocks)
        {
            if (block is not (Paragraph or Heading))
            {
                Report("a list, table or image in a table cell (written as text)");
            }

            // A paragraph stays inline: a cell of code is a code span, not a code block.
            // A table in a cell would end the outer row with its pipes: its cells are written as text, a row a line.
            var text = block switch
            {
                Paragraph paragraph => Inlines(paragraph.Inlines, inHeading: false, header),
                TableBlock inner => string.Join("<br>", inner.Rows.Select(row => string.Join(' ', row.Cells.Select(innerCell => CellText(innerCell, header: false))))),
                _ => Block(block),
            };
            if (text.Length > 0)
            {
                parts.Add(text);
            }
        }

        // A line break (written as a backslash and a newline) becomes <br>, the only break a table row can hold.
        return string.Join("<br>", parts).Replace("\\\n", "<br>", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal);
    }

    private string Image(ImageBlock image)
    {
        ImageGuard.Check(image, options.Limits);
        if (!options.EmbedImages)
        {
            Report("an image (EmbedImages is off)");
            return string.Empty;
        }

        var mime = image.MediaType switch
        {
            ImageMediaType.Png => "image/png",
            ImageMediaType.Jpeg => "image/jpeg",
            ImageMediaType.Svg => "image/svg+xml",
            _ => null,
        };
        if (mime is null)
        {
            Report("an image of this type");
            return string.Empty;
        }

        return "![" + Escape(image.AltText ?? string.Empty) + "](data:" + mime + ";base64," + Convert.ToBase64String(image.Data.Span) + ")";
    }

    private string Inlines(IEnumerable<Inline> inlines, bool inHeading, bool headerCell = false)
    {
        var segments = new List<Segment>();
        Flatten(inlines, null, segments, inHeading);

        // A header cell is bold anyway: bold over all of its text is not written again.
        if (headerCell && segments.Where(segment => segment.Raw is null && segment.Text.Trim().Length > 0).All(segment => segment.Bold))
        {
            segments = [.. segments.Select(segment => segment with { Bold = false })];
        }
        var text = Emit(segments).Trim(' ', '\t');
        while (text.EndsWith("\\\n", StringComparison.Ordinal))
        {
            // A line break at the end of a paragraph has no line after it to break to.
            text = text[..^2].TrimEnd(' ', '\t');
        }

        // What starts a line could start a block: a heading, quote, list, thematic break or table delimiter row.
        var lines = text.Split('\n').Select(line =>
        {
            line = line.TrimStart(' ', '\t');
            return line.Length > 0 && line[0] is '#' or '>' or '+' or '-' or '=' or '|' or ':' ? "\\" + line : OrderedMarker().Replace(line, "$1\\$2", 1);
        });
        return string.Join('\n', lines);
    }

    [GeneratedRegex(@"^(\d{1,9})([.)])")]
    private static partial Regex OrderedMarker();

    private void Flatten(IEnumerable<Inline> inlines, Hyperlink? link, List<Segment> segments, bool inHeading)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextRun run:
                    var text = inHeading ? run.Text.Replace('\n', ' ').Replace('\r', ' ') : run.Text;
                    segments.Add(new Segment(text, run.Bold == true, run.Italic == true, run.Strikethrough is { } strike && strike != TextStrikethrough.None,
                        IsMonospace(run.FontFamily), link, null));
                    break;
                case Hyperlink hyperlink:
                    var allowed = ReaderGuard.IsAllowedLinkTarget(hyperlink.Target);
                    if (!allowed)
                    {
                        Report("a link with a disallowed target (kept as text)");
                    }

                    Flatten(hyperlink.Inlines, allowed && link is null ? hyperlink : link, segments, inHeading);
                    break;
                case InlineImage image:
                    var markdown = Image(image.Image);
                    if (markdown.Length > 0)
                    {
                        segments.Add(new Segment(string.Empty, false, false, false, false, link, markdown));
                    }

                    break;
                case Footnote note:
                    _notes.Add(note.Blocks);
                    segments.Add(new Segment(string.Empty, false, false, false, false, null, $"[^{_notes.Count}]"));
                    break;
                case Bookmark or BookmarkEnd:
                    break;
                default:
                    Report(inline.GetType().Name);
                    break;
            }
        }
    }

    private string Emit(List<Segment> segments)
    {
        var output = new StringBuilder();
        var start = 0;
        while (start < segments.Count)
        {
            var link = segments[start].Link;
            var end = start;
            while (end < segments.Count && segments[end].Link == link)
            {
                end++;
            }

            var group = segments.GetRange(start, end - start);
            if (link is null)
            {
                output.Append(Formatted(group, 0));
            }
            else
            {
                _inLink = true;
                var text = Formatted(group, 0);
                _inLink = false;
                output.Append('[').Append(text).Append("](").Append(Destination(link.Target)).Append(')');
            }

            start = end;
        }

        return output.ToString();
    }

    /// <summary>Wraps runs of bold, then italic, then strikethrough segments; code and text are the leaves.</summary>
    private string Formatted(List<Segment> segments, int level)
    {
        if (level == 3)
        {
            return string.Concat(segments.Select(segment => segment.Raw ?? (segment.Code ? Code(segment.Text) : Escape(segment.Text))));
        }

        static bool Flag(Segment segment, int level) => level switch
        {
            0 => segment.Bold,
            1 => segment.Italic,
            _ => segment.Strike,
        };

        var pieces = new List<(string Inner, bool On, bool Mixed)>();
        var start = 0;
        while (start < segments.Count)
        {
            var on = Flag(segments[start], level);
            var end = start;
            while (end < segments.Count && Flag(segments[end], level) == on)
            {
                end++;
            }

            var group = segments.GetRange(start, end - start);
            pieces.Add((Formatted(group, level + 1), on, group.Any(segment => segment.Italic != group[0].Italic)));
            start = end;
        }

        var output = new StringBuilder();
        for (var index = 0; index < pieces.Count; index++)
        {
            var (inner, on, mixed) = pieces[index];
            if (!on)
            {
                output.Append(inner);
                continue;
            }

            // Asterisks side by side form one delimiter run, which reads as written only where one emphasis lies wholly
            // inside another (***x***): next to a neighbour's marker, or around italics that cover a part, the element.
            var touches = level < 2 && inner.Length > 0 && ((inner[0] == '*' || inner[^1] == '*') && mixed
                || (!char.IsWhiteSpace(inner[0]) && output.Length > 0 && output[^1] == '*')
                || (!char.IsWhiteSpace(inner[^1]) && index + 1 < pieces.Count && pieces[index + 1].Inner.StartsWith('*')));
            output.Append(Wrap(inner, level, touches));
        }

        return output.ToString();
    }

    /// <summary>
    /// Emphasis markers around the text, with its outer spaces outside them; where Markdown would not take the markers as
    /// emphasis (punctuation at an end, a line break inside), the HTML element instead.
    /// </summary>
    private static string Wrap(string inner, int level, bool element)
    {
        var core = inner.Trim(' ', '\t');
        if (core.Length == 0)
        {
            return inner;
        }

        var lead = inner[..inner.IndexOf(core, StringComparison.Ordinal)];
        var trail = inner[(lead.Length + core.Length)..];
        var (marker, tag) = level switch
        {
            0 => ("**", "strong"),
            1 => ("*", "em"),
            _ => ("~~", "del"),
        };
        // Nested asterisks (***x***) form one delimiter run and are fine; other punctuation next to a marker, ~ too
        // (x**~~a~~**), may keep it from being emphasis.
        static bool Safe(string text, int index) => text[index] == '*' || !MarkdownSyntax.IsPunctuation(text, index);
        var plain = !element && Safe(core, 0) && Safe(core, core.Length - 1) && !core.Contains('\n', StringComparison.Ordinal);
        return plain ? lead + marker + core + marker + trail : $"{lead}<{tag}>{core}</{tag}>{trail}";
    }

    private string Code(string text)
    {
        text = text.Replace('\n', ' ').Replace('\r', ' ');
        if (text.Length == 0)
        {
            return string.Empty;
        }

        if (_inCell && text.Contains('|', StringComparison.Ordinal))
        {
            // GFM unescapes \| in a cell before code is read, so a backslash before a pipe could not be kept in a code span.
            // Between the tags Markdown still applies (a backslash, an asterisk): the text is escaped like any other.
            return "<code>" + Escape(text) + "</code>";
        }

        var ticks = new string('`', LongestRun(text, '`') + 1);
        var pad = text.Trim(' ').Length > 0 && (text[0] is '`' or ' ' || text[^1] is '`' or ' ') ? " " : string.Empty;
        return ticks + pad + text + pad + ticks;
    }

    [GeneratedRegex(@"[\\`*_\[\]<>~]|&(?=#?[A-Za-z0-9]+;)|!$")]
    private static partial Regex Special();

    [GeneratedRegex(@"&(?=#?[A-Za-z0-9]+;)")]
    private static partial Regex EntityLike();

    /// <summary>Where text would become an extended autolink: the dot of www., the colon of http://, the @ of an address.</summary>
    [GeneratedRegex(@"(?<=\bwww)\.|(?<=\bhttps?):(?=//)|(?<=[A-Za-z0-9._+-])@(?=[A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex AutolinkTrigger();

    /// <summary>Text with the characters Markdown would take as markup escaped; a line break as a backslash break.</summary>
    private string Escape(string text)
    {
        // A ! at the end could make a following link an image.
        // A lone carriage return ends a line in Markdown too: left as it is, the text after it could start a block.
        var escaped = Special().Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'), "\\$0").Replace("\n", "\\\n", StringComparison.Ordinal);

        // Plain text that looks like a link stays text: an escaped character interrupts an autolink.
        escaped = _inLink ? escaped : AutolinkTrigger().Replace(escaped, "\\$0");
        return _inCell ? escaped.Replace("|", "\\|", StringComparison.Ordinal) : escaped;
    }

    private string Destination(string target)
    {
        var angle = target.Any(c => c <= ' ' || c is '(' or ')' or '<' or '>' or '\\');
        var escaped = angle
            ? target.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("<", "\\<", StringComparison.Ordinal).Replace(">", "\\>", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal)
            : target;

        // A character reference in a target would be decoded when read: its & is escaped.
        escaped = EntityLike().Replace(escaped, "\\&");
        escaped = _inCell ? escaped.Replace("|", "\\|", StringComparison.Ordinal) : escaped;
        return angle ? "<" + escaped + ">" : escaped;
    }
}
