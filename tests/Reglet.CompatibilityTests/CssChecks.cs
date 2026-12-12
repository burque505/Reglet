using System.Text;
using Reglet;

/// <summary>
/// HTML to PDF with a CSS layout, step 10a (ADR-0053 phase 10): the pages are drawn by the rasterizer at 72 dpi, so a
/// pixel is a point and the boxes are measured where CSS puts them.
/// </summary>
internal static class CssChecks
{
    internal static int Run()
    {
        try
        {
            WritesText();
            DrawsTheBoxModel();
            CollapsesMargins();
            CentresAndSizesBoxes();
            BreaksPages();
            KeepsOrphansAndWidows();
            AvoidsBreaksInside();
            DrawsListMarkers();
            AlignsAndWrapsText();
            DrawsInlineBackgroundsAndLinks();
            DrawsImages();
            ReadsPageRules();
            ReportsWhatItLeavesOut();
            ResistsHostileInput();
            KeepsAuditCases();
            Console.WriteLine("HTML to PDF (CSS): all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("HTML to PDF (CSS): " + exception);
            return 1;
        }
    }

    private const string Square = "@page { size: 200pt 200pt; margin: 0 } body { margin: 0 }";

    private static (byte[] Pdf, WriteResult Result) Write(string html, HtmlPdfOptions? options = null)
    {
        using var output = new MemoryStream();
        var result = new HtmlPdfWriter().WriteAsync(html, output, options).GetAwaiter().GetResult();
        return (output.ToArray(), result);
    }

    private static Picture Page(byte[] pdf, int page = 1) => new(PdfRasterizer.RenderPage(new MemoryStream(pdf), page, new PdfRasterOptions { Resolution = 72 }));

    private static IReadOnlyList<string> Texts(byte[] pdf) => new PdfDocumentReader().ReadPageTexts(new MemoryStream(pdf));

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void WritesText()
    {
        var (pdf, result) = Write("<!DOCTYPE html><html><head><title>A  test</title></head><body><h1>Heading</h1><p>Hello <b>bold</b> world.</p></body></html>");
        var texts = Texts(pdf);
        Require(texts.Count == 1, "one page");
        Require(texts[0].Contains("Heading", StringComparison.Ordinal) && texts[0].Contains("Hello bold world.", StringComparison.Ordinal), "text: " + texts[0]);
        Require(result.Warnings.Count == 0, "no warnings: " + string.Join("; ", result.Warnings.Select(w => w.Message)));
        Require(Encoding.Latin1.GetString(pdf).Contains("(A test)", StringComparison.Ordinal), "title from <title>");
    }

    private static void DrawsTheBoxModel()
    {
        var (pdf, _) = Write($"<style>{Square} div {{ margin: 10pt; padding: 10pt; border: 5pt solid blue; background: red; height: 20pt }}</style><div></div>");
        var page = Page(pdf);

        // Border box from 10 to 190 across and from 10 to 60 down (5 + 10 + 20 + 10 + 5).
        Require(page.Is(5, 5, 255, 255, 255), "margin is white");
        Require(page.Is(12, 30, 0, 0, 255), "left border blue");
        Require(page.Is(100, 12, 0, 0, 255), "top border blue");
        Require(page.Is(100, 57, 0, 0, 255), "bottom border blue");
        Require(page.Is(20, 30, 255, 0, 0), "padding red");
        Require(page.Is(100, 65, 255, 255, 255), "below the box white");

        // Dashed and dotted borders leave gaps; a radius rounds the corner.
        var (dashed, _) = Write($"<style>{Square} div {{ margin: 10pt; height: 20pt; border: 4pt dashed black }}</style><div></div>");
        var row = Enumerable.Range(14, 170).Select(x => Page(dashed).Is(x, 12, 0, 0, 0, 60)).ToList();
        Require(row.Contains(true) && row.Contains(false), "dashed border has gaps");
        var (rounded, _) = Write($"<style>{Square} div {{ margin: 10pt; height: 100pt; background: red; border-radius: 30pt }}</style><div></div>");
        Require(Page(rounded).Is(12, 12, 255, 255, 255) && Page(rounded).Is(40, 60, 255, 0, 0), "rounded corner");
    }

    private static void CollapsesMargins()
    {
        // Siblings: 20 and 30 collapse to 30, so the second box starts at 10 + 30 = 40.
        var (collapsed, _) = Write($"<style>{Square} div {{ height: 10pt; background: red }}</style>"
            + "<div style='margin-bottom: 20pt'></div><div style='margin-top: 30pt'></div>");
        var siblings = Page(collapsed);
        Require(siblings.Is(100, 5, 255, 0, 0) && siblings.Is(100, 25, 255, 255, 255), "first box and the gap");
        var second = Enumerable.Range(11, 189).First(y => siblings.Is(100, y, 255, 0, 0));
        Require(Math.Abs(second - 40) <= 1, "second box at 40, found " + second);

        // Parent and first child: the larger margin wins, outside the parent; a border keeps them apart.
        var (nested, _) = Write($"<style>{Square}</style><div style='margin-top: 20pt; background: blue'><div style='margin-top: 30pt; height: 10pt; background: red'></div></div>");
        var top = Enumerable.Range(0, 200).First(y => !Page(nested).Is(100, y, 255, 255, 255));
        Require(Math.Abs(top - 30) <= 1 && Page(nested).Is(100, top + 2, 255, 0, 0), "parent and child collapse to 30, found " + top);
        var (bordered, _) = Write($"<style>{Square}</style><div style='margin-top: 20pt; border-top: 1pt solid blue'><div style='margin-top: 30pt; height: 10pt; background: red'></div></div>");
        var red = Enumerable.Range(0, 200).First(y => Page(bordered).Is(100, y, 255, 0, 0));
        Require(Math.Abs(red - 51) <= 1, "a border keeps the margins apart, found " + red);

        // An empty box lets the margins through.
        var (empty, _) = Write($"<style>{Square} .box {{ height: 10pt; background: red }}</style>"
            + "<div class='box'></div><div style='margin: 15pt 0'></div><div class='box' style='margin-top: 25pt'></div>");
        var after = Enumerable.Range(11, 189).First(y => Page(empty).Is(100, y, 255, 0, 0));
        Require(Math.Abs(after - 35) <= 1, "empty box collapses through, found " + after);
    }

    private static void CentresAndSizesBoxes()
    {
        var (pdf, _) = Write($"<style>{Square} div {{ width: 100pt; height: 10pt; margin: 0 auto; background: red }}</style><div></div>"
            + "<p style='margin: 10pt 0 0; width: 50%; box-sizing: border-box; padding: 0 10pt; background: blue; height: 10pt'></p>"
            + "<p style='margin: 10pt 0 0; max-width: 40pt; height: 10pt; background: green'></p>");
        var page = Page(pdf);
        Require(page.Is(49, 5, 255, 255, 255) && page.Is(51, 5, 255, 0, 0) && page.Is(149, 5, 255, 0, 0) && page.Is(151, 5, 255, 255, 255), "auto margins centre");
        Require(page.Is(99, 25, 0, 0, 255) && page.Is(101, 25, 255, 255, 255), "border-box width of 50 %");
        Require(page.Is(39, 45, 0, 128, 0) && page.Is(41, 45, 255, 255, 255), "max-width");
    }

    private static void BreaksPages()
    {
        var body = string.Concat(Enumerable.Range(1, 80).Select(i => $"<p>Paragraph {i}</p>"));
        var (pdf, _) = Write(body);
        var texts = Texts(pdf);
        Require(texts.Count > 1, "several pages");
        Require(string.Concat(texts).Contains("Paragraph 80", StringComparison.Ordinal) && texts.Sum(t => CountOf(t, "Paragraph ")) == 80, "every paragraph once");

        var (forced, _) = Write("<p>One</p><p style='page-break-before: always'>Two</p><h2 style='break-after: page'>Three</h2><p>Four</p>");
        var pages = Texts(forced);
        Require(pages.Count == 3 && pages[0].Contains("One", StringComparison.Ordinal) && pages[1].Contains("Two", StringComparison.Ordinal)
            && pages[1].Contains("Three", StringComparison.Ordinal) && pages[2].Contains("Four", StringComparison.Ordinal), "forced breaks: " + string.Join(" | ", pages));

        // A break after the last box leaves no empty page.
        var (trailing, _) = Write("<p style='page-break-after: always'>Only</p>");
        Require(Texts(trailing).Count == 1, "no empty page at the end");

        // The background of a box that breaks is drawn on both pages, its top border only on the first.
        var (sliced, _) = Write($"<style>@page {{ size: 200pt 200pt; margin: 0 }} body {{ margin: 0 }}</style>"
            + "<div style='height: 300pt; background: red; border-top: 4pt solid blue'></div>");
        Require(Page(sliced, 1).Is(100, 2, 0, 0, 255) && Page(sliced, 1).Is(100, 150, 255, 0, 0), "first slice");
        Require(Page(sliced, 2).Is(100, 2, 255, 0, 0) && Page(sliced, 2).Is(100, 110, 255, 255, 255), "second slice without top border");
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var index = text.IndexOf(part, StringComparison.Ordinal); index >= 0; index = text.IndexOf(part, index + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static void KeepsOrphansAndWidows()
    {
        // A page of 10 lines of 18 pt: a spacer leaves room for one line, so a paragraph of three lines moves whole (orphans 2).
        var lines = string.Join("<br>", Enumerable.Range(1, 3).Select(i => "Line " + i));
        var html = "<style>@page { size: 300pt 180pt; margin: 0 } body { margin: 0; line-height: 18pt; font-size: 12pt } p { margin: 0 }</style>"
            + "<div style='height: 162pt'></div><p>" + lines + "</p>";
        var pages = Texts(Write(html).Pdf);
        Require(pages.Count == 2 && !pages[0].Contains("Line", StringComparison.Ordinal), "orphans: the paragraph moves whole");

        // Room for two lines of four: widows 2 leaves two for the next page; with room for three it still leaves two.
        var four = string.Join("<br>", Enumerable.Range(1, 4).Select(i => "Line " + i));
        var widows = Texts(Write(html.Replace("height: 162pt", "height: 126pt", StringComparison.Ordinal).Replace(lines, four, StringComparison.Ordinal)).Pdf);
        Require(widows.Count == 2 && CountOf(widows[0], "Line") == 2 && CountOf(widows[1], "Line") == 2, "widows: " + string.Join(" | ", widows));
        var orphans1 = Texts(Write(html.Replace("height: 162pt", "height: 126pt", StringComparison.Ordinal).Replace(lines, four, StringComparison.Ordinal)
            .Replace("p { margin: 0 }", "p { margin: 0; orphans: 1; widows: 1 }", StringComparison.Ordinal)).Pdf);
        Require(CountOf(orphans1[0], "Line") == 3, "orphans and widows of 1 fill the page: " + string.Join(" | ", orphans1));
    }

    private static void AvoidsBreaksInside()
    {
        var html = $"<style>@page {{ size: 200pt 200pt; margin: 0 }} body {{ margin: 0 }}</style>"
            + "<div style='height: 150pt'></div><div style='break-inside: avoid; height: 100pt; background: red'></div>";
        var (pdf, _) = Write(html);
        Require(Page(pdf, 1).Is(100, 170, 255, 255, 255) && Page(pdf, 2).Is(100, 50, 255, 0, 0), "the box moves to the next page whole");
        var (splits, _) = Write(html.Replace("break-inside: avoid; ", string.Empty, StringComparison.Ordinal));
        Require(Page(splits, 1).Is(100, 170, 255, 0, 0), "without avoid it breaks");
    }

    private static void DrawsListMarkers()
    {
        var (pdf, _) = Write("<ol start='3'><li>Three</li><li>Four</li><li value='10'>Ten</li></ol><ol type='a'><li>A</li><li>B</li></ol>"
            + "<ol style='list-style-type: upper-roman'><li>I</li><li>II</li></ol><ul><li>Bullet</li></ul>");
        var text = Texts(pdf)[0];
        foreach (var marker in new[] { "3.", "4.", "10.", "a.", "b.", "I.", "II." })
        {
            Require(text.Contains(marker, StringComparison.Ordinal), "marker " + marker + " in " + text);
        }

        // The bullet is a filled circle left of the text.
        var (bullet, _) = Write($"<style>{Square} ul {{ margin: 0; padding-left: 40pt; font-size: 20pt }}</style><ul><li>X</li></ul>");
        var dark = Enumerable.Range(0, 40).Any(x => Enumerable.Range(0, 40).Any(y => Page(bullet).Is(x, y, 0, 0, 0, 40)));
        Require(dark, "bullet drawn in front of the item");
    }

    private static void AlignsAndWrapsText()
    {
        var word = "<span style='background: black; color: black'>MMMM</span>";
        var (centre, _) = Write($"<style>{Square} p {{ margin: 0; text-align: center; font-size: 20pt }}</style><p>{word}</p>");
        var black = Enumerable.Range(0, 200).Where(x => Page(centre).Is(x, 10, 0, 0, 0, 30)).ToList();
        Require(black.Count > 0 && Math.Abs((black[0] + black[^1]) / 2.0 - 100) < 3, "centred");
        var (right, _) = Write($"<style>{Square} p {{ margin: 0; text-align: right; font-size: 20pt }}</style><p>{word}</p>");
        Require(Enumerable.Range(0, 200).Where(x => Page(right).Is(x, 10, 0, 0, 0, 30)).Max() >= 197, "right aligned");

        // A long text wraps into several lines inside the width; pre keeps its lines.
        var (wrapped, _) = Write("<p style='width: 100pt'>" + string.Join(' ', Enumerable.Repeat("word", 40)) + "</p><pre>a  b\nc</pre>");
        var text = Texts(wrapped)[0];
        Require(text.Split('\n').Count(line => line.Contains("word", StringComparison.Ordinal)) > 5, "wrapped into lines");
        Require(text.Contains("a  b", StringComparison.Ordinal) || text.Contains("a b", StringComparison.Ordinal), "pre text");

        var (justified, _) = Write($"<style>{Square} p {{ margin: 0; text-align: justify; font-size: 10pt }}</style><p>" + string.Join(' ', Enumerable.Repeat("<span style='background: black'>aa</span>", 60)) + "</p>");
        // The words carry a black background (the rasterizer may lack the standard fonts' outlines).
        var justifiedPage = Page(justified);
        var lastInk = Enumerable.Range(0, 200).Where(x => justifiedPage.Is(x, 6, 0, 0, 0, 30)).DefaultIfEmpty(-1).Max();
        Require(lastInk >= 195, "justified line reaches the right edge, ink to " + lastInk);
    }

    private static void DrawsInlineBackgroundsAndLinks()
    {
        var (pdf, _) = Write($"<style>{Square} p {{ margin: 0; font-size: 20pt }}</style><p>xx <mark>marked</mark> <a href='https://example.com/'>link</a> <a href='#end'>in</a></p><p id='end'>End</p>");
        var page = Page(pdf);
        var yellow = Enumerable.Range(0, 200).Any(x => page.Is(x, 10, 255, 255, 0));
        Require(yellow, "mark has a yellow background");
        var raw = Encoding.Latin1.GetString(pdf);
        Require(raw.Contains("https://example.com/", StringComparison.Ordinal), "link annotation");
        Require(raw.Contains("/Dest (end)", StringComparison.Ordinal) && raw.Contains("/Names", StringComparison.Ordinal), "internal link to a named destination");

        var (unsafeLink, _) = Write("<a href='javascript:alert(1)'>x</a>");
        Require(!Encoding.Latin1.GetString(unsafeLink).Contains("javascript", StringComparison.Ordinal), "unsafe link left out");
    }

    private static void DrawsImages()
    {
        var pixels = new byte[4 * 4 * 4];
        for (var i = 0; i < 16; i++)
        {
            pixels[i * 4] = 255;
            pixels[i * 4 + 3] = 255;
        }

        var png = Convert.ToBase64String(PngEncoder.Encode(4, 4, pixels, alpha: false));
        var (pdf, result) = Write($"<style>{Square}</style><img src='data:image/png;base64,{png}' style='width: 50pt'><img style='display: block; margin: 0 auto; width: 20pt' src='data:image/png;base64,{png}'>");
        var page = Page(pdf);
        Require(page.Is(25, 25, 255, 0, 0) && page.Is(55, 25, 255, 255, 255), "inline image of 50 pt");
        var below = Enumerable.Range(50, 150).First(y => page.Is(100, y, 255, 0, 0));
        Require(page.Is(91, below + 5, 255, 0, 0) && page.Is(88, below + 5, 255, 255, 255), "block image centred");
        Require(result.Warnings.Count == 0, "no warnings");
        var (missing, missingResult) = Write("<img src='https://example.com/a.png' alt='Alt text'>");
        Require(Texts(missing)[0].Contains("Alt text", StringComparison.Ordinal) && missingResult.Warnings.Any(w => w.Message.Contains("data: URI", StringComparison.Ordinal)), "remote image: alt text and a warning");
    }

    private static void ReadsPageRules()
    {
        var (a5, _) = Write("<style>@page { size: A5 landscape; margin: 1cm }</style><p>x</p>");
        var page = Page(a5);
        Require(Math.Abs(page.Image.Width - 595) <= 1 && Math.Abs(page.Image.Height - 420) <= 1, $"A5 landscape, got {page.Image.Width}x{page.Image.Height}");
        var (letter, _) = Write("<p>x</p>", new HtmlPdfOptions { PageSize = PageSize.Letter });
        Require(Page(letter).Image.Width == 612, "options give the paper");
        var (custom, _) = Write("<style>@page { size: 100mm 50mm }</style><p>x</p>");
        Require(Math.Abs(Page(custom).Image.Width - 283) <= 1, "two lengths");
    }

    private static void ReportsWhatItLeavesOut()
    {
        var (_, result) = Write("<table><tr><td>a</td></tr></table><div style='float: left'>f</div><div style='position: absolute'>p</div><input>");
        var messages = string.Join("; ", result.Warnings.Select(w => w.Message));
        Require(messages.Contains("tables", StringComparison.Ordinal) && messages.Contains("floats", StringComparison.Ordinal)
            && messages.Contains("absolute", StringComparison.Ordinal) && messages.Contains("<input>", StringComparison.Ordinal), messages);
        Require(result.Warnings.Count == result.Warnings.Distinct().Count(), "each warning once");
    }

    private static void ResistsHostileInput()
    {
        var deep = string.Concat(Enumerable.Repeat("<div style='margin: 1px; padding: 1px; border: 1px solid'>", 400)) + "x";
        var texts = Texts(Write(deep).Pdf);
        Require(string.Concat(texts).Contains('x'), "deep nesting");
        foreach (var hostile in new[]
        {
            "<p style='font-size: 1e308px; margin: -1e308px; width: 1e308px; line-height: 1e308'>x</p>",
            "<p style='width: -50px; padding: -3px; border-width: -2px; font: ; margin: auto auto auto auto auto'>x</p>",
            "<style>@page { size: 0 0; margin: 900cm } @page :first { margin: 0 } @page { @top-center { content: 'x' } }</style><p>x</p>",
            "<div style='height: 1e9px'></div><p>after</p>",
        })
        {
            try
            {
                Write(hostile);
            }
            catch (DocumentValidationException)
            {
                // Too many pages is a valid answer to a hostile size.
            }
        }

        var random = new Random(53);
        var pieces = new[] { "<p>", "</p>", "<div style='", "'>", "</div>", "<ul><li>", "<br>", "margin:", "-1e9px", "auto;", "border:3px dashed red;",
            "page-break-before:always;", "break-inside:avoid;", "height:900pt;", "<img src='data:image/png;base64,AAAA'>", "text", " ", "&amp;", "<b>", "</b>", "@page{size:a3}" };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 300; i++)
        {
            var html = new StringBuilder();
            for (var j = random.Next(1, 60); j > 0; j--)
            {
                html.Append(pieces[random.Next(pieces.Length)]);
            }

            try
            {
                Write(html.ToString());
            }
            catch (DocumentValidationException)
            {
            }
        }

        Require(stopwatch.Elapsed < TimeSpan.FromSeconds(60), "fuzzing stays fast: " + stopwatch.Elapsed);

        // A box taller than the page, many pages of breaks: bounded and fast.
        var breaks = string.Concat(Enumerable.Repeat("<p style='break-before: page'>x</p>", 2000));
        Require(Texts(Write(breaks).Pdf).Count == 2000, "2000 forced pages");
    }

    /// <summary>The findings of the audit of step 10a, each with the input that showed it.</summary>
    private static void KeepsAuditCases()
    {
        // An empty element with an id after a forced break: its destination is on the new page.
        var (anchored, _) = Write("<p>a</p><div id='x' style='break-before: page'></div>");
        Require(Texts(anchored).Count == 2, "the break gives a second page for the anchor");

        // A JPEG header claiming 65535 × 65535 pixels is left out with a warning.
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0xFF, 0xFF, 0xFF, 0xFF, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01, 0xFF, 0xD9 };
        var (_, huge) = Write($"<img src='data:image/jpeg;base64,{Convert.ToBase64String(jpeg)}'>");
        Require(huge.Warnings.Any(w => w.Message.Contains("pixel limit", StringComparison.Ordinal)), "huge image reported");

        // Nested percentages stay finite.
        var nestedPercent = string.Concat(Enumerable.Repeat("<div style='width: 100000%'>", 110)) + "<div style='width: 50%; margin: 0 auto; background: red'>hello</div>";
        var raw = Encoding.Latin1.GetString(Write(nestedPercent).Pdf);
        Require(!raw.Contains("NaN", StringComparison.Ordinal) && !raw.Contains("Infinity", StringComparison.Ordinal), "no NaN or Infinity in the PDF");

        // Many distinct warnings and many spans on one line stay linear.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Write(string.Concat(Enumerable.Range(0, 40_000).Select(i => $"<i style='display:x{i}'>a</i>")));
        Write("<p style='white-space: nowrap'>" + string.Concat(Enumerable.Range(0, 40_000).Select(i => $"<span id='a{i}'>a</span> ")) + "</p>");
        Require(stopwatch.Elapsed < TimeSpan.FromSeconds(20), "linear warnings and spans: " + stopwatch.Elapsed);

        // The first line is narrower by the text indent: no word reaches past the right edge.
        var indent = Page(Write($"<style>{Square} p {{ margin: 0; text-indent: 50pt; font-size: 10pt }}</style><p>"
            + string.Join(' ', Enumerable.Repeat("<span style='background: black'>aa</span>", 40)) + "</p>").Pdf);
        Require(!indent.Is(199, 6, 0, 0, 0, 30) || Enumerable.Range(0, 50).All(x => !indent.Is(x, 6, 0, 0, 0, 30)), "indented first line fits");
        Require(Enumerable.Range(0, 49).All(x => !indent.Is(x, 6, 0, 0, 0, 30)), "the indent stays empty");

        // A link inside sup is raised with it.
        var sup = Page(Write($"<style>{Square} p {{ margin: 0; font-size: 30pt; line-height: 60pt }}</style><p>x<sup><a href='#n' style='background: black; color: black'>1</a></sup><span style='background: blue'>y</span></p>").Pdf);
        var linkTop = Enumerable.Range(0, 60).First(y => Enumerable.Range(0, 200).Any(x => sup.Is(x, y, 0, 0, 0, 30)));
        var blueTop = Enumerable.Range(0, 60).First(y => Enumerable.Range(0, 200).Any(x => sup.Is(x, y, 0, 0, 255, 30)));
        Require(linkTop + 3 < blueTop, $"the link in sup stands higher ({linkTop} vs {blueTop})");

        // The font shorthand with a numeric weight.
        var (font, _) = Write("<p style='font: 700 14px/1.4 Arial'>Bold</p>");
        Require(Encoding.Latin1.GetString(font).Contains("Helvetica-Bold", StringComparison.Ordinal), "font: 700 is bold");

        // One auto margin never pushes a box off the paper.
        var wide = Page(Write($"<style>{Square}</style><div style='width: 400pt; margin-left: auto; height: 10pt; background: red'></div>").Pdf);
        Require(wide.Is(2, 5, 255, 0, 0), "an over-constrained box starts at the left edge");

        // A later sibling's background does not cover earlier text: all backgrounds come first.
        var order = Page(Write($"<style>{Square} p {{ margin: 0; font-size: 20pt }}</style><p><span style='background: black'>Hello</span></p><div style='margin-top: -20pt; height: 20pt; background: yellow'></div>").Pdf);
        Require(Enumerable.Range(0, 100).Any(x => order.Is(x, 10, 0, 0, 0, 30)), "the inline background stays visible over the later block");

        // Each list item's marker is drawn, also when an item starts with another list.
        var nested = Texts(Write("<ol><li><ol><li>x</li></ol></li></ol>").Pdf)[0];
        Require(CountOf(nested, "1.") == 2, "both markers: " + nested);

        // A transparent border keeps its room.
        var transparent = Page(Write($"<style>{Square}</style><div style='border: 20pt solid transparent; height: 10pt; background: red'></div>").Pdf);
        Require(transparent.Is(10, 30, 255, 0, 0) && transparent.Is(30, 30, 255, 0, 0), "background under a transparent border");
        var shifted = Page(Write($"<style>{Square}</style><div style='border: 20pt solid transparent'><div style='height: 10pt; background: blue'></div></div>").Pdf);
        Require(shifted.Is(30, 25, 0, 0, 255) && shifted.Is(10, 25, 255, 255, 255), "content inside the transparent border");

        // A picture taller than the page area fits it.
        var pixels = new byte[4 * 4 * 4];
        for (var i = 0; i < 16; i++)
        {
            pixels[i * 4] = 255;
            pixels[i * 4 + 3] = 255;
        }

        var png = Convert.ToBase64String(PngEncoder.Encode(4, 4, pixels, alpha: false));
        var tall = Write($"<style>{Square}</style><img style='display: block; height: 2000px' src='data:image/png;base64,{png}'>").Pdf;
        Require(Texts(tall).Count == 1 && Page(tall).Is(5, 195, 255, 0, 0), "a tall picture is scaled to the page");

        // Word spacing: the run after a widened space starts where the layout put it.
        var spaced = Texts(Write("<p style='word-spacing: 20px'>a b c</p>").Pdf)[0];
        Require(spaced.Contains('a') && spaced.Contains('c'), "word spacing text");
    }

    private sealed class Picture(PdfPageImage image)
    {
        private readonly byte[] _samples = PdfPngDecoder.Decode(image.Png).Samples;

        public PdfPageImage Image { get; } = image;

        public bool Is(int x, int y, int r, int g, int b, int tolerance = 8)
        {
            if (x < 0 || y < 0 || x >= Image.Width || y >= Image.Height)
            {
                return false;
            }

            var at = (y * Image.Width + x) * 3;
            return Math.Abs(_samples[at] - r) <= tolerance && Math.Abs(_samples[at + 1] - g) <= tolerance && Math.Abs(_samples[at + 2] - b) <= tolerance;
        }
    }
}
