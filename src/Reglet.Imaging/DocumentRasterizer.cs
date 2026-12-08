namespace Reglet;

/// <summary>Pages of a document drawn as PNG images, with what the PDF writer reported while laying them out.</summary>
/// <param name="Pages">The pages drawn, in order.</param>
/// <param name="Warnings">The PDF writer's warnings (content it could not lay out); each page lists what its image left out.</param>
public sealed record DocumentPageImages(IReadOnlyList<PdfPageImage> Pages, IReadOnlyList<WriteWarning> Warnings);

/// <summary>
/// Draws the pages of a document (read from DOCX, ODT, HTML, RTF, Markdown or built in code) as PNG images, laid out as
/// <see cref="PdfDocumentWriter"/> lays them out and drawn by <see cref="PdfRasterizer"/> (ADR-0053 phase 7c).
/// </summary>
public static class DocumentRasterizer
{
    /// <summary>Draws every page.</summary>
    /// <param name="document">The document.</param>
    /// <param name="options">Resolution and fonts for the images; null for the defaults. The password is not used.</param>
    /// <param name="writeOptions">The layout options (fonts, limits); null for the defaults. Encryption and a signature are ignored.</param>
    /// <param name="cancellationToken">Stops the layout or a long page.</param>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The resolution is out of range.</exception>
    /// <exception cref="ImageException">An image would exceed <see cref="ResourceLimits.MaxImagePixels"/>.</exception>
    /// <exception cref="DocumentValidationException">The document exceeds a limit of the layout, or its PDF is larger than 512 MB.</exception>
    /// <exception cref="ArgumentException">The write options do not fit together (as <see cref="PdfDocumentWriter.WriteAsync"/>).</exception>
    /// <exception cref="UnsupportedFeatureException">Content the layout cannot take, with <see cref="WriteOptions.UnsupportedContent"/> set to throw.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <remarks>In the browser (WebAssembly) the layout gives control back between pages; await the task there, do not block on it.</remarks>
    public static async Task<DocumentPageImages> RenderPagesAsync(
        PortableDocument document,
        PdfRasterOptions? options = null,
        PdfWriteOptions? writeOptions = null,
        CancellationToken cancellationToken = default)
    {
        var (pdf, warnings) = await WritePdfAsync(document, options, writeOptions, cancellationToken).ConfigureAwait(false);
        using (pdf)
        {
            return new DocumentPageImages(PdfRasterizer.RenderPages(pdf, RasterOptions(options), cancellationToken), warnings);
        }
    }

    /// <summary>Draws one page; the whole document is laid out to find it.</summary>
    /// <param name="document">The document.</param>
    /// <param name="pageNumber">The page, counted from 1.</param>
    /// <param name="options">Resolution and fonts for the image; null for the defaults. The password is not used.</param>
    /// <param name="writeOptions">The layout options (fonts, limits); null for the defaults. Encryption and a signature are ignored.</param>
    /// <param name="cancellationToken">Stops the layout or a long page.</param>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The page or the resolution is out of range.</exception>
    /// <exception cref="ImageException">The image would exceed <see cref="ResourceLimits.MaxImagePixels"/>.</exception>
    /// <exception cref="DocumentValidationException">The document exceeds a limit of the layout, or its PDF is larger than 512 MB.</exception>
    /// <exception cref="ArgumentException">The write options do not fit together (as <see cref="PdfDocumentWriter.WriteAsync"/>).</exception>
    /// <exception cref="UnsupportedFeatureException">Content the layout cannot take, with <see cref="WriteOptions.UnsupportedContent"/> set to throw.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <remarks>In the browser (WebAssembly) the layout gives control back between pages; await the task there, do not block on it.</remarks>
    public static async Task<DocumentPageImages> RenderPageAsync(
        PortableDocument document,
        int pageNumber,
        PdfRasterOptions? options = null,
        PdfWriteOptions? writeOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        var (pdf, warnings) = await WritePdfAsync(document, options, writeOptions, cancellationToken).ConfigureAwait(false);
        using (pdf)
        {
            return new DocumentPageImages([PdfRasterizer.RenderPage(pdf, pageNumber, RasterOptions(options), cancellationToken)], warnings);
        }
    }

    private static async Task<(MemoryStream Pdf, IReadOnlyList<WriteWarning> Warnings)> WritePdfAsync(
        PortableDocument document, PdfRasterOptions? options, PdfWriteOptions? writeOptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        // Checked before the layout, which can take long.
        PdfRasterizer.CheckResolution(options ?? PdfRasterOptions.Default);

        // The images are drawn from the written PDF, which needs no password or signature for that.
        var layout = (writeOptions ?? PdfWriteOptions.Default) with { Encryption = null, Signature = null };
        var pdf = new MemoryStream();
        var result = await new PdfDocumentWriter().WriteAsync(document, pdf, layout, cancellationToken).ConfigureAwait(false);
        if (pdf.Length > ReaderGuard.MaxInputBytes)
        {
            // Said here: the rasterizer's own message would speak of a PDF file the caller never gave.
            pdf.Dispose();
            throw new DocumentValidationException("The document laid out as PDF is larger than 512 MB, more than the rasterizer reads.");
        }

        pdf.Position = 0;
        return (pdf, result.Warnings);
    }

    private static PdfRasterOptions RasterOptions(PdfRasterOptions? options)
        => (options ?? PdfRasterOptions.Default) with { Password = null };
}
