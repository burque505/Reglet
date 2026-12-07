using System.Text;

namespace Reglet;

/// <summary>Options for the RTF writer (ADR-0053).</summary>
public sealed record RtfWriteOptions : WriteOptions
{
    /// <summary>The default options.</summary>
    public static RtfWriteOptions Default { get; } = new();
}

/// <summary>
/// Writes a <see cref="PortableDocument"/> as RTF 1.9 (ADR-0053 phase 4): sections with page size, margins, columns,
/// headers and footers; paragraphs and headings with their formatting and named styles; lists through the list table;
/// tables with merged and nested cells; PNG and JPEG pictures; links, bookmarks, fields, footnotes and endnotes,
/// comments and tracked changes. Text outside the ANSI range is written as <c>\u</c> escapes.
/// </summary>
public sealed class RtfDocumentWriter : IDocumentWriter
{
    /// <summary>Writes the document as RTF to the stream.</summary>
    public Task<WriteResult> WriteAsync(
        PortableDocument document,
        Stream output,
        RtfWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        var effective = options ?? RtfWriteOptions.Default;
        DocumentLimits.Enforce(document, effective.Limits);
        var warnings = new List<WriteWarning>();
        var handler = new UnsupportedFeatureHandler(effective.UnsupportedContent, warnings);
        return WriterOutput.Write(
            output,
            stream =>
            {
                TableScan.ReportEmptyTables(document, handler, "RTF");
                var rtf = new RtfBuilder(document, effective, handler, cancellationToken).Build();

                // Every character is ASCII: the rest is escaped.
                stream.Write(Encoding.ASCII.GetBytes(rtf));
                return null;
            },
            warnings,
            effective,
            cancellationToken);
    }

    Task<WriteResult> IDocumentWriter.WriteAsync(PortableDocument document, Stream output, CancellationToken cancellationToken)
        => WriteAsync(document, output, null, cancellationToken);
}
