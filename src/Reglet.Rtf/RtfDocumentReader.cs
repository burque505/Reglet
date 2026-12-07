namespace Reglet;

/// <summary>
/// Reads RTF into a <see cref="PortableDocument"/> (ADR-0053 phase 5): paragraphs and headings with their character and
/// paragraph formatting, lists (list table and the older <c>\pn</c> lists), tables with merged and nested cells, PNG and
/// JPEG pictures, links, bookmarks, fields with their result, footnotes and endnotes, comments, tracked changes, headers
/// and footers, sections and document properties. What the model cannot hold is reported as a warning.
/// </summary>
public sealed class RtfDocumentReader : IDocumentReader
{
    /// <inheritdoc />
    public ReadResult Read(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReaderGuard.ReadAllBounded(input, "RTF");
        return ReaderGuard.Run("RTF", () => RtfReader.Read(bytes, cancellationToken));
    }
}
