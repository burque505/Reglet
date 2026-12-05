using System.Text;

namespace Reglet;

/// <summary>
/// Reads Markdown into the content model (ADR-0053): CommonMark 0.31.2 with the GFM tables, strikethrough, task list
/// and autolink extensions. The Markdown is turned into HTML and read by the HTML reader, so both map alike: a thematic
/// break is a page break, a task list item starts with ☐ or ☑, images are read from <c>data:</c> URIs only (nothing is
/// fetched), raw HTML is read as the HTML reader reads it.
/// </summary>
public sealed class MarkdownDocumentReader : IDocumentReader
{
    /// <inheritdoc />
    public ReadResult Read(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReaderGuard.ReadAllBounded(input, "Markdown");
        return ReaderGuard.Run("Markdown", () =>
        {
            var warnings = new List<ReadWarning>();
            var markdown = PlainText.Decode(bytes, "Markdown", warnings);
            var html = ToHtml(markdown, cancellationToken, forReading: true);
            var root = HtmlParser.Parse("<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" + html + "</body></html>");
            var htmlWarnings = new List<ReadWarning>();
            HtmlStylesheet.Apply(root, message => HtmlConverter.Warn(htmlWarnings, message), cancellationToken);
            var result = new HtmlConverter(htmlWarnings, cancellationToken).Convert(root);

            // The HTML reader's findings are about the Markdown the user wrote.
            warnings.AddRange(result.Warnings.Select(warning => warning.Message.StartsWith("HTML: ", StringComparison.Ordinal)
                ? new ReadWarning("Markdown: " + warning.Message[6..])
                : warning));
            return new ReadResult(result.Document, warnings);
        });
    }

    /// <summary>Markdown as HTML, as the CommonMark reference renderer writes it, without GFM's extended autolinks (for the spec tests).</summary>
    internal static string ToHtml(string markdown) => ToHtml(markdown, CancellationToken.None, forReading: false);

    internal static string ToHtml(string markdown, CancellationToken cancellationToken, bool forReading)
    {
        if (markdown.Length > ReaderGuard.MaxTextLength)
        {
            throw new DocumentValidationException("The Markdown document is too long.", "input");
        }

        return MarkdownHtml.Render(MarkdownBlockParser.Parse(markdown, autolinks: forReading, cancellationToken), forReading);
    }
}

/// <summary>The character set of a text file: a byte order mark, else UTF-8, else Windows-1252.</summary>
internal static class PlainText
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string Decode(byte[] bytes, string format, List<ReadWarning> warnings)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            warnings.Add(new ReadWarning($"{format}: the file is not UTF-8; it is read as Windows-1252."));
            return HtmlEncoding.DecodeWindows1252(bytes);
        }
    }
}
