using System.Text;

namespace Reglet;

/// <summary>
/// Reads plain text into the content model (ADR-0053): each line is a paragraph (an empty line an empty paragraph), a
/// form feed a page break. The character set comes from a byte order mark, else UTF-8, else Windows-1252.
/// </summary>
public sealed class TextDocumentReader : IDocumentReader
{
    /// <inheritdoc />
    public ReadResult Read(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReaderGuard.ReadAllBounded(input, "Text");
        var warnings = new List<ReadWarning>();
        var text = PlainText.Decode(bytes, "Text", warnings);
        if (text.Length > ReaderGuard.MaxTextLength)
        {
            throw new DocumentValidationException("The text is too long.", "input");
        }

        // Line by line without splitting the whole text first (a file of line breaks would need many times its size).
        var blocks = new List<Block>();
        var start = 0;
        var lineNumber = 0;
        while (start < text.Length)
        {
            if ((++lineNumber & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var end = text.IndexOfAny(['\r', '\n'], start);
            var line = end < 0 ? text[start..] : text[start..end];
            start = end < 0 ? text.Length : end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
            var pages = line.Split('\f');
            for (var page = 0; page < pages.Length; page++)
            {
                if (page > 0)
                {
                    blocks.Add(new PageBreak());
                }

                // A form feed on a line of its own is only the page break, not an empty paragraph around it.
                if (pages[page].Length > 0 || pages.Length == 1)
                {
                    blocks.Add(new Paragraph(new TextRun(pages[page])));
                }
            }

            if (blocks.Count > ResourceLimits.Default.MaxBlocks)
            {
                throw new DocumentValidationException("The text has too many lines.", "input");
            }
        }

        if (blocks.Count == 0)
        {
            blocks.Add(new Paragraph(new TextRun(string.Empty)));
        }

        return new ReadResult(new PortableDocument(new DocumentMetadata(), new Section(blocks)), warnings);
    }
}

/// <summary>Options for the plain text writer (ADR-0053).</summary>
public sealed record TextWriteOptions : WriteOptions
{
    /// <summary>The default options.</summary>
    public static TextWriteOptions Default { get; } = new();
}

/// <summary>
/// Writes a <see cref="PortableDocument"/> as UTF-8 plain text (ADR-0053), as Word saves plain text: a line per paragraph
/// and heading, list items with their bullet (•) or number, table cells separated by tabs, a form feed for a page break.
/// Images and other content without text are reported.
/// </summary>
public sealed class TextDocumentWriter : IDocumentWriter
{
    /// <summary>Writes the document as plain text to the stream.</summary>
    public Task<WriteResult> WriteAsync(
        PortableDocument document,
        Stream output,
        TextWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        var effective = options ?? TextWriteOptions.Default;
        DocumentLimits.Enforce(document, effective.Limits);
        var warnings = new List<WriteWarning>();
        var handler = new UnsupportedFeatureHandler(effective.UnsupportedContent, warnings);
        return WriterOutput.Write(
            output,
            stream =>
            {
                TableScan.ReportEmptyTables(document, handler, "Text");
                var text = new StringBuilder();
                var reported = new HashSet<string>(StringComparer.Ordinal);
                var counters = new ListCounters();
                var depth = 0;
                void Report(string what)
                {
                    if (reported.Add(what))
                    {
                        handler.Report($"Text: {what} is not written.");
                    }
                }

                void Blocks(IEnumerable<Block> blocks, string prefix)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReaderGuard.EnsureStack();
                    foreach (var block in blocks)
                    {
                        switch (block)
                        {
                            case Paragraph paragraph:
                                text.Append(prefix).Append(Inlines(paragraph.Inlines, Report)).Append('\n');
                                prefix = Continuation(prefix);
                                break;
                            case Heading heading:
                                text.Append(prefix).Append(Inlines(heading.Inlines, Report)).Append('\n');
                                prefix = Continuation(prefix);
                                break;
                            case ListBlock list:
                                // Inside an item a list takes the item's indentation; at the top its nesting level gives it.
                                var indent = prefix.Length > 0 ? Continuation(prefix) : new string('\t', list.NestingLevel - 1);

                                // The number follows the level's format and start, and continues a list of the same definition.
                                // A list without a definition stays a bullet list, as before.
                                var definition = document.Numbering.FirstOrDefault(each => each.Name == list.NumberingName);
                                var level = Math.Clamp(Math.Max(list.NestingLevel, depth + 1), 1, NumberingDefinition.MaxLevels);
                                var parent = depth;
                                depth = level;
                                foreach (var item in list.Items)
                                {
                                    Blocks(item.Blocks, indent + (definition is null ? "•" : counters.Next(definition, level - 1, "•")) + "\t");
                                }

                                depth = parent;
                                break;
                            case TableBlock table:
                                foreach (var row in table.Rows)
                                {
                                    text.Append(prefix).AppendJoin('\t', row.Cells.Select(cell => Cell(cell, Report))).Append('\n');
                                }

                                break;
                            case PageBreak:
                                text.Append('\f');
                                break;
                            case ColumnBreak:
                                break;
                            case ImageBlock:
                                Report("an image");
                                break;
                            default:
                                Report(block.GetType().Name);
                                break;
                        }
                    }
                }

                foreach (var section in document.Sections)
                {
                    Blocks(section.Blocks, string.Empty);
                }

                stream.Write(new UTF8Encoding(false).GetBytes(text.ToString()));
                return null;
            },
            warnings,
            effective,
            cancellationToken);
    }

    Task<WriteResult> IDocumentWriter.WriteAsync(PortableDocument document, Stream output, CancellationToken cancellationToken)
        => WriteAsync(document, output, null, cancellationToken);

    /// <summary>The indentation of the lines after a list item's first: its tabs, without the marker.</summary>
    private static string Continuation(string prefix) => new('\t', prefix.Count(c => c == '\t'));

    private static string Cell(TableCell cell, Action<string> report)
        => string.Join(' ', cell.Blocks.Select(block => block switch
        {
            Paragraph paragraph => Inlines(paragraph.Inlines, report),
            Heading heading => Inlines(heading.Inlines, report),
            _ => Nested(report),
        }).Where(text => text.Length > 0)).Replace('\t', ' ').Replace('\n', ' ');

    private static string Nested(Action<string> report)
    {
        report("a list, table or image in a table cell");
        return string.Empty;
    }

    private static string Inlines(IEnumerable<Inline> inlines, Action<string> report)
    {
        var text = new StringBuilder();
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextRun run:
                    text.Append(run.Text.Replace("\r\n", "\n", StringComparison.Ordinal));
                    break;
                case Hyperlink link:
                    text.Append(Inlines(link.Inlines, report));
                    break;
                case Bookmark or BookmarkEnd:
                    break;
                case InlineImage:
                    report("an image");
                    break;
                default:
                    report(inline.GetType().Name);
                    break;
            }
        }

        return text.ToString();
    }
}
