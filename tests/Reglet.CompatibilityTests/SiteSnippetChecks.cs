using System.Net;
using System.Text.RegularExpressions;
using Reglet;

/// <summary>
/// The C# examples of the website (site/*.html) compile and run: each one is the body of a method below, and a check
/// makes sure every example of the site still appears here line by line, so a site edit without this file fails.
/// </summary>
internal static class SiteSnippetChecks
{
    internal static int Run()
    {
        var root = GoldenPaths.RepositoryRoot;
        var previous = Environment.CurrentDirectory;
        var work = Directory.CreateTempSubdirectory("reglet-site-");
        try
        {
            MatchesSite(root);
            Environment.CurrentDirectory = work.FullName;
            RunSnippets(Path.Combine(root, "site", "images", "reglet-128.png")).GetAwaiter().GetResult();
            Console.WriteLine("Website examples: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Website examples: " + exception);
            return 1;
        }
        finally
        {
            Environment.CurrentDirectory = previous;
            work.Delete(recursive: true);
        }
    }

    /// <summary>Every C# block of the site, without its <c>using Reglet;</c>, appears in this file (lines trimmed).</summary>
    private static void MatchesSite(string root)
    {
        var self = Lines(File.ReadAllText(Path.Combine(root, "tests", "Reglet.CompatibilityTests", "SiteSnippetChecks.cs")));
        var count = 0;
        foreach (var page in Directory.GetFiles(Path.Combine(root, "site"), "*.html"))
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(page), "<code class=\"language-csharp\">(.*?)</code>", RegexOptions.Singleline))
            {
                count++;
                var snippet = Lines(WebUtility.HtmlDecode(match.Groups[1].Value)).Where(line => line != "using Reglet;").ToArray();
                Require(snippet.Length > 0 && IndexOf(self, snippet) >= 0, Path.GetFileName(page) + ": an example is not in SiteSnippetChecks.cs: " + snippet.FirstOrDefault());
            }
        }

        Require(count >= 9, "the site has its C# examples: " + count);
    }

    private static string[] Lines(string text) =>
        text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();

    private static int IndexOf(string[] lines, string[] block)
    {
        for (var start = 0; start + block.Length <= lines.Length; start++)
        {
            if (block.Select((line, index) => lines[start + index] == line).All(same => same))
            {
                return start;
            }
        }

        return -1;
    }

    private static async Task RunSnippets(string logo)
    {
        // A font with a glyph for every ASCII character, named like the family the HTML example asks for.
        var fontPath = Path.GetFullPath("Arial.ttf");
        File.WriteAllBytes(fontPath, PdfAChecks.Font("Arial", Enumerable.Range(0x20, 0x5F).Select(code => (code, (ushort)(code % 6 + 1))).ToArray()));
        var chartPng = File.ReadAllBytes(logo);

        await CreateDocx();
        Require(File.Exists("report.docx") && File.Exists("report.odt") && File.Exists("report.pdf"), "create-word: three files");
        await HtmlToPdf();
        Require(PdfText("invoice.pdf").Contains("Page 1 of 1", StringComparison.Ordinal), "html-to-pdf: page counter in the margin box");
        await ConvertDocx();
        await RenderPages();
        Require(File.Exists("report-page-1.png"), "convert: page image");
        await Excel();
        Require(File.Exists("quotation.xlsx"), "excel: workbook");

        // The form the forms example reads: a text field "name" and a check box "agree".
        var form = DocumentReader.Read(new MemoryStream("<p>Name <input name='name'></p><p><input type='checkbox' name='agree' value='Yes'> I agree</p>"u8.ToArray()), DocumentFormat.Html);
        await DocumentWriter.WriteAsync(form.Document, "application.pdf");
        Forms();
        using (var filled = File.OpenRead("application-filled.pdf"))
        {
            Require(PdfForm.Read(filled).Fields.Any(field => field.Name == "name" && field.Value == "Jane Doe"), "forms: the value is filled");
        }

        await PdfUA(fontPath, chartPng);
        Require(Latin("report-ua.pdf").Contains("<pdfuaid:part>1</pdfuaid:part>", StringComparison.Ordinal), "pdf-ua: the document claims PDF/UA");
        await HtmlPdfUA(fontPath);
        Require(Latin("page-ua.pdf").Contains("<pdfuaid:part>1</pdfuaid:part>", StringComparison.Ordinal), "pdf-ua: the HTML page claims PDF/UA");
    }

    private static string PdfText(string path) => string.Join("\n", DocumentReader.ReadPdfPages(new MemoryStream(File.ReadAllBytes(path))));

    private static string Latin(string path) => System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path));

    private static async Task CreateDocx()
    {
        var document = PortableDocument.Create()
            .Metadata(title: "Monthly report", author: "Example Ltd")
            .Heading("March 2026")
            .Paragraph(p => p.Text("Status: ").Bold("on track"))
            .BulletList("Layout finished", "Proofs sent", "Printing next week")
            .Table(t => t.Header("Metric", "Value").Row("Pages", "40").Row("Pictures", "12"))
            .Build();

        await DocumentWriter.WriteAsync(document, "report.docx");
        await DocumentWriter.WriteAsync(document, "report.odt");
        await DocumentWriter.WriteAsync(document, "report.pdf");
    }

    private static async Task HtmlToPdf()
    {
        var html = """
            <!DOCTYPE html>
            <html lang="en">
            <title>Invoice 2026-041</title>
            <style>
              @page { size: A4; margin: 20mm; font: 9pt Helvetica, sans-serif;
                      @top-left { content: string(title) }
                      @bottom-right { content: "Page " counter(page) " of " counter(pages) } }
              body { font-family: Helvetica, sans-serif; font-size: 10pt }
              h1 { string-set: title content(); color: #1d4f91 }
              table { width: 100%; border-collapse: collapse }
              th, td { border: 1px solid #999; padding: 4pt 6pt; text-align: left }
              td.amount { text-align: right }
            </style>
            <h1>Invoice 2026-041</h1>
            <p>Example Ltd · 12 High Street · Springfield</p>
            <table>
              <thead><tr><th>Item</th><th>Qty</th><th>Amount</th></tr></thead>
              <tr><td>Monitor arm</td><td>4</td><td class="amount">359.60</td></tr>
              <tr><td>Docking station</td><td>2</td><td class="amount">398.00</td></tr>
            </table>
            """;

        await using var output = File.Create("invoice.pdf");
        var result = await new HtmlPdfWriter().WriteAsync(html, output);
        foreach (var warning in result.Warnings)
        {
            Console.WriteLine(warning.Message);
        }
    }

    private static async Task ConvertDocx()
    {
        var read = DocumentReader.Read("report.docx");   // also .doc, .odt, .rtf, .html, .md
        foreach (var warning in read.Warnings)
        {
            Console.WriteLine(warning.Message);
        }

        var result = await DocumentWriter.WriteAsync(read.Document, "report-from-docx.pdf");
        foreach (var warning in result.Warnings)
        {
            Console.WriteLine(warning.Message);
        }
    }

    private static async Task RenderPages()
    {
        var read = DocumentReader.Read("report.docx");
        var images = await DocumentRasterizer.RenderPagesAsync(read.Document, new PdfRasterOptions { Resolution = 96 });
        for (var i = 0; i < images.Pages.Count; i++)
        {
            File.WriteAllBytes($"report-page-{i + 1}.png", images.Pages[i].Png);
        }
    }

    private static async Task Excel()
    {
        var workbook = new Workbook();
        var sheet = workbook.AddWorksheet("Quotation");
        sheet.Cell("A1").Value = "Monitor arm";
        sheet.Cell("B1").Value = 4;
        sheet.Cell("C1").Value = 89.90;
        sheet.Cell("D1").Formula = "B1*C1";
        sheet.Cell("D1").Style = new CellStyle { NumberFormat = "#,##0.00", Font = new CellFont { Bold = true } };

        await using (var file = File.Create("quotation.xlsx"))
        {
            await new XlsxWorkbookWriter().WriteAsync(workbook, file);
        }
    }

    private static void Forms()
    {
        using var source = File.OpenRead("application.pdf");
        var form = PdfForm.Read(source);
        foreach (var field in form.Fields)
        {
            Console.WriteLine($"{field.Name} ({field.Kind}): {field.Value}");
        }

        source.Position = 0;
        using (var filled = File.Create("application-filled.pdf"))
        {
            var values = new Dictionary<string, string> { ["name"] = "Jane Doe", ["agree"] = "Yes" };
            PdfForm.Fill(source, filled, values);
        }

        // Flatten: the values become part of the page, the fields are gone.
        using var input = File.OpenRead("application-filled.pdf");
        using var flat = File.Create("application-flat.pdf");
        PdfForm.Flatten(input, flat);
    }

    private static async Task PdfUA(string fontPath, byte[] chartPng)
    {
        var fonts = FontCollection.Empty.AddDefault(FontFace.LoadFile(fontPath));

        var document = PortableDocument.Create()
            .Metadata(title: "Annual report 2026", language: "en")
            .Heading("Annual report 2026")
            .Paragraph("Revenue grew in every quarter.")
            .Image(chartPng, ImageMediaType.Png, altText: "Revenue by quarter, rising from 1.2 to 1.9 million")
            .Build();

        var result = await DocumentWriter.WriteAsync(document, "report-ua.pdf", new PdfWriteOptions
        {
            PdfUA = true,
            PdfA = PdfAConformance.PdfA2b,
            FontCollection = fonts,
        });
        foreach (var warning in result.Warnings)
        {
            Console.WriteLine(warning.Message);   // a missing title, language or alt text is reported here
        }
    }

    private static async Task HtmlPdfUA(string fontPath)
    {
        var htmlOptions = new HtmlPdfOptions
        {
            Pdf = new PdfWriteOptions { PdfUA = true, FontCollection = FontCollection.Empty.Add(FontFace.LoadFile(fontPath)) },
        };
        await using var output = File.Create("page-ua.pdf");
        await new HtmlPdfWriter().WriteAsync(
            "<html lang='en'><title>Notice</title><style>body { font-family: Arial }</style><h1>Notice</h1><p>Text.</p>",
            output, htmlOptions);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
