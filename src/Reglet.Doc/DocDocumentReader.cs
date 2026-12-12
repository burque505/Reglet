namespace Reglet;

/// <summary>
/// Reads Word 97–2003 binary documents (<c>.doc</c>, MS-DOC) into a <see cref="PortableDocument"/> (ADR-0053 phase 9):
/// text with its character and paragraph formatting, styles and headings, lists, tables with merged and nested cells,
/// pictures, links and other fields with their result, bookmarks, footnotes and endnotes, comments, tracked changes,
/// headers, footers and sections, and the document properties. The file is translated into the RTF Word would write for
/// it and read as RTF. Encrypted documents and Word 6.0/95 files are refused; what the model cannot hold is reported.
/// </summary>
public sealed class DocDocumentReader : IDocumentReader
{
    /// <inheritdoc />
    public ReadResult Read(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReaderGuard.ReadAllBounded(input, "DOC");
        return ReaderGuard.Run("DOC", () =>
        {
            if (!CompoundFile.IsCompoundFile(bytes))
            {
                throw new DocumentValidationException("DOC: the file is not a Word 97–2003 document (no compound file).");
            }

            var warnings = new List<string>();
            var rtf = DocRtf.Translate(DocFile.Load(bytes), warnings, cancellationToken);
            var read = RtfReader.Read(rtf, cancellationToken);
            var all = warnings.Concat(read.Warnings.Select(warning => warning.Message.StartsWith("RTF: ", StringComparison.Ordinal) ? "DOC: " + warning.Message[5..] : warning.Message));
            return new ReadResult(read.Document, all.Distinct().Select(message => new ReadWarning(message)));
        });
    }
}
