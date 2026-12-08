using Reglet;

/// <summary>
/// Documents as PNG (ADR-0053 phase 7c, fourth step): a document laid out by the PDF writer and drawn by the rasterizer,
/// built in code and read back from DOCX, ODT and HTML, its standard fonts drawn by a stand-in.
/// </summary>
internal static partial class RasterChecks
{
    private static void Documents()
    {
        var document = PortableDocument.Create()
            .Heading("AOA", level: 1)
            .Paragraph("AOAOA OAOAO")
            .PageBreak()
            .Paragraph("AAAA OOOO")
            .Build();
        // The writer leaves the standard fonts unembedded by default; the test font stands in for Helvetica and, as HTML is
        // read with a serif font, for Times (A a square, O a diamond).
        var options = new PdfRasterOptions { Resolution = 36, FontCollection = FontCollection.Empty.Add("Arimo", FontFace.Load(TestTrueType())).Add("Tinos", FontFace.Load(TestTrueType())) };

        var images = DocumentRasterizer.RenderPagesAsync(document, options).GetAwaiter().GetResult();
        Require(images.Warnings.Count == 0 && images.Pages.Count == 2 && images.Pages.All(page => page.Width == 298 && !page.Warnings.Any()), "two A4 pages at 36 dpi, no warning: " + string.Join(" | ", images.Pages.Select(page => $"{page.Width} {string.Join(", ", page.Warnings.Select(warning => warning.Message))}")));
        Require(images.Pages.All(page => Ink(page) > 50), "text is drawn on both pages");

        // The same images as drawing the PDF the writer writes.
        using var pdf = new MemoryStream();
        new PdfDocumentWriter().WriteAsync(document, pdf).GetAwaiter().GetResult();
        pdf.Position = 0;
        var direct = PdfRasterizer.RenderPages(pdf, options);
        Require(images.Pages.Zip(direct).All(pair => pair.First.Png.AsSpan().SequenceEqual(pair.Second.Png)), "the same images as the written PDF");

        var second = DocumentRasterizer.RenderPageAsync(document, 2, options).GetAwaiter().GetResult();
        Require(second.Pages.Single().Png.AsSpan().SequenceEqual(images.Pages[1].Png), "one page drawn alone");
        Require(Throws<ArgumentOutOfRangeException>(() => DocumentRasterizer.RenderPageAsync(document, 3, options).GetAwaiter().GetResult()), "a page beyond the last");
        Require(Throws<ArgumentOutOfRangeException>(() => DocumentRasterizer.RenderPageAsync(document, 0).GetAwaiter().GetResult()), "page 0");
        Require(Throws<ArgumentOutOfRangeException>(() => DocumentRasterizer.RenderPagesAsync(document, new PdfRasterOptions { Resolution = 0 }).GetAwaiter().GetResult()), "a resolution of 0");
        Require(Throws<ArgumentNullException>(() => DocumentRasterizer.RenderPagesAsync(null!).GetAwaiter().GetResult()), "no document");

        // Encryption is not applied to the PDF the images come from.
        var encrypted = DocumentRasterizer.RenderPageAsync(document, 1, options, new PdfWriteOptions { Encryption = new PdfEncryptionOptions { UserPassword = "secret" } }).GetAwaiter().GetResult();
        Require(encrypted.Pages.Single().Png.AsSpan().SequenceEqual(images.Pages[0].Png), "encryption is ignored");

        // Read back from each format and drawn.
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Odt, DocumentFormat.Html })
        {
            using var file = new MemoryStream();
            DocumentWriter.WriteAsync(document, file, format).GetAwaiter().GetResult();
            file.Position = 0;
            var read = DocumentReader.Read(file, format).Document;
            var pages = DocumentRasterizer.RenderPagesAsync(read, options).GetAwaiter().GetResult();
            Require(pages.Pages.Count == 2 && pages.Pages.All(page => Ink(page) > 50 && !page.Warnings.Any()), $"{format}: two pages with text: {pages.Pages.Count} pages, ink {string.Join(", ", pages.Pages.Select(Ink))}, {string.Join(" | ", pages.Pages.SelectMany(page => page.Warnings).Select(warning => warning.Message))}");
        }
    }

    /// <summary>The samples darker than a light grey.</summary>
    private static int Ink(PdfPageImage page) => PdfPngDecoder.Decode(page.Png).Samples.Count(sample => sample < 128);
}
