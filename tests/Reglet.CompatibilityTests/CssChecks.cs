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
            ResetsLetterSpacing();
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
            LaysOutTables();
            BreaksTablesOverPages();
            ResistsHostileTables();
            KeepsTableAuditCases();
            LaysOutFloats();
            KeepsFloatAuditCases();
            PositionsBoxes();
            KeepsPositioningAuditCases();
            ResistsHostilePositioning();
            ResistsHostileFloats();
            DrawsMarginBoxes();
            RunsHeaders();
            NamesPages();
            SizesPages();
            LaysOutFlexboxes();
            WrapsFlexLines();
            BreaksFlexAcrossPages();
            ResistsHostileMarginBoxes();
            KeepsMarginBoxAuditCases();
            TagsThePdf();
            ClaimsPdfUA();
            ResistsHostileTagging();
            KeepsTaggingAuditCases();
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

    /// <summary>letter-spacing is the PDF's character spacing, text state that outlives its text object: text after it is not spaced.</summary>
    private static void ResetsLetterSpacing()
    {
        int RightEdge(string first)
        {
            var page = Page(Write($"<style>{Square}</style><div>{first}</div><p style='margin: 0'>iiiiiiiiiiiiiiiiiiii</p>").Pdf);
            return Enumerable.Range(0, 200).Last(x => Enumerable.Range(20, 15).Any(y => !page.Is(x, y, 255, 255, 255, 120)));
        }

        var after = RightEdge("<span style='letter-spacing: 3pt'>X</span>");
        var plain = RightEdge("X");
        Require(Math.Abs(after - plain) <= 1, $"text after letter-spacing ends at {after}, without at {plain}");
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
        var (_, result) = Write("<span style='display: grid'>a</span><div style='float: left'>f</div><span style='position: relative'>p</span><input>");
        var messages = string.Join("; ", result.Warnings.Select(w => w.Message));
        Require(messages.Contains("'grid'", StringComparison.Ordinal) && !messages.Contains("float", StringComparison.Ordinal)
            && messages.Contains("relatively positioned inline", StringComparison.Ordinal) && messages.Contains("<input>", StringComparison.Ordinal), messages);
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

    /// <summary>Step 10b: tables in the separated and the collapsing model, widths, spans, alignment and captions.</summary>
    private static void LaysOutTables()
    {
        const string cell = "padding: 0; height: 20pt";

        // Separated: the spacing stands around every cell; widths as given.
        var separated = Page(Write($"<style>{Square}</style><table style='border-spacing: 10pt'><tr>"
            + $"<td style='{cell}; width: 50pt; background: red'></td><td style='{cell}; width: 30pt; background: blue'></td></tr></table>").Pdf);
        Require(separated.Is(5, 20, 255, 255, 255) && separated.Is(12, 20, 255, 0, 0) && separated.Is(58, 20, 255, 0, 0), "first cell from 10 to 60");
        Require(separated.Is(65, 20, 255, 255, 255) && separated.Is(72, 20, 0, 0, 255) && separated.Is(98, 20, 0, 0, 255) && separated.Is(103, 20, 255, 255, 255), "second cell from 70 to 100");
        Require(separated.Is(30, 8, 255, 255, 255) && separated.Is(30, 12, 255, 0, 0) && separated.Is(30, 32, 255, 255, 255), "cells from 10 to 30 down");

        // Collapsing: the wider border wins the shared edge, centred on the grid line (1 + 50 + 1 + 3 = 55).
        var collapsed = Page(Write($"<style>{Square}</style><table style='border-collapse: collapse'><tr>"
            + $"<td style='{cell}; width: 50pt; border: 2pt solid red'></td><td style='{cell}; width: 50pt; border: 2pt solid red; border-left: 6pt solid black'></td></tr></table>").Pdf);
        Require(collapsed.Is(53, 10, 0, 0, 0) && collapsed.Is(57, 10, 0, 0, 0) && !collapsed.Is(50, 10, 0, 0, 0, 30), "the wider border wins, centred on the line");
        Require(collapsed.Is(0, 10, 255, 0, 0) && collapsed.Is(30, 0, 255, 0, 0), "outer borders red");

        // A hidden border hides the edge it meets.
        var hidden = Page(Write($"<style>{Square}</style><table style='border-collapse: collapse'><tr>"
            + $"<td style='{cell}; width: 50pt; border: 4pt solid black; border-right-style: hidden'></td><td style='{cell}; width: 50pt; border: 4pt solid black'></td></tr></table>").Pdf);
        Require(!hidden.Is(52, 12, 0, 0, 0, 30) && hidden.Is(30, 1, 0, 0, 0, 30), "hidden wins the shared edge");

        // Automatic widths: a long text takes the room a short one does not need; a percentage is kept.
        var auto = Page(Write($"<style>{Square} table {{ width: 100%; border-spacing: 0 }} td {{ padding: 0 }}</style><table><tr>"
            + "<td style='background: red'>a</td><td>" + string.Join(' ', Enumerable.Repeat("word", 30)) + "</td></tr></table>").Pdf);
        var red = Enumerable.Range(0, 200).Count(x => auto.Is(x, 5, 255, 0, 0));
        Require(red is > 0 and < 40, "the short column stays narrow: " + red);
        var percent = Page(Write($"<style>{Square} table {{ width: 200pt; border-spacing: 0 }} td {{ padding: 0; height: 10pt }}</style><table><tr>"
            + "<td style='width: 25%; background: red'></td><td>" + string.Join(' ', Enumerable.Repeat("word", 30)) + "</td></tr></table>").Pdf);
        Require(percent.Is(48, 5, 255, 0, 0) && !percent.Is(53, 5, 255, 0, 0), "25 % of 200 pt");

        // Fixed layout: the first row decides, the other columns share what is left.
        var fixedLayout = Page(Write($"<style>{Square} table {{ table-layout: fixed; width: 200pt; border-spacing: 0 }} td {{ padding: 0; height: 10pt }}</style><table><tr>"
            + "<td style='width: 50pt; background: red'></td><td style='background: blue'></td><td style='background: lime'></td></tr>"
            + "<tr><td></td><td>" + new string('W', 200) + "</td><td></td></tr></table>").Pdf);
        Require(fixedLayout.Is(48, 5, 255, 0, 0) && fixedLayout.Is(52, 5, 0, 0, 255) && fixedLayout.Is(130, 5, 0, 255, 0), "fixed: 50, 75, 75");

        // Spans: a cell over two rows covers both, one over two columns both columns; cells without a row share one.
        var spans = Page(Write($"<style>{Square} table {{ border-spacing: 0 }} td {{ padding: 0; height: 20pt; width: 40pt }}</style><table>"
            + "<tr><td rowspan='2' style='background: red'></td><td></td><td></td></tr><tr><td colspan='2' style='background: blue'></td></tr></table>").Pdf);
        Require(spans.Is(20, 35, 255, 0, 0) && spans.Is(50, 35, 0, 0, 255) && spans.Is(110, 35, 0, 0, 255) && spans.Is(50, 10, 255, 255, 255), "rowspan and colspan");
        var anonymous = Page(Write($"<style>{Square}</style><table style='border-spacing: 0'><td style='padding: 0; width: 20pt; height: 10pt; background: red'></td>"
            + "<td style='padding: 0; width: 20pt; height: 10pt; background: blue'></td></table>").Pdf);
        Require(anonymous.Is(5, 5, 255, 0, 0) && anonymous.Is(25, 5, 0, 0, 255), "cells without a row share an anonymous one");

        // Vertical alignment: middle by default, bottom on request.
        var aligned = Page(Write($"<style>{Square} table {{ border-spacing: 0 }} td {{ padding: 0; width: 45pt }} span {{ background: black; color: black; font-size: 10pt }}</style><table><tr>"
            + "<td style='height: 90pt'></td><td><span>m</span></td><td style='vertical-align: bottom'><span>b</span></td><td style='vertical-align: top'><span>t</span></td></tr></table>").Pdf);
        int Ink(int x) => Enumerable.Range(0, 100).FirstOrDefault(y => aligned.Is(x + 2, y, 0, 0, 0, 30), -1);
        int InkIn(int left) => Enumerable.Range(left, 30).Select(Ink).Where(y => y >= 0).DefaultIfEmpty(-1).Min();
        var (middle, bottom, top) = (InkIn(45), InkIn(90), InkIn(135));
        Require(top is >= 0 and < 5 && middle is > 35 and < 50 && bottom > 75, $"top {top}, middle {middle}, bottom {bottom}");

        // A cell spanning two rows stands in the middle of both.
        var spanned = Page(Write($"<style>{Square} table {{ border-spacing: 0 }} td {{ padding: 0; width: 40pt }} span {{ background: black; color: black; font-size: 10pt }}</style><table>"
            + "<tr><td rowspan='2'><span>m</span></td><td style='height: 40pt'></td></tr><tr><td style='height: 40pt'></td></tr></table>").Pdf);
        var spannedTop = Enumerable.Range(0, 80).FirstOrDefault(y => Enumerable.Range(0, 40).Any(x => spanned.Is(x, y, 0, 0, 0, 30)), -1);
        Require(spannedTop is > 30 and < 40, "rowspan cell in the middle: " + spannedTop);

        // Captions above and below; empty cells hidden on request; the border attribute draws grey borders.
        var captions = Texts(Write("<table><caption>Above</caption><tr><td>Cell</td></tr></table><table style='caption-side: bottom'><caption>Below</caption><tr><td>Second</td></tr></table>").Pdf)[0];
        Require(captions.IndexOf("Above", StringComparison.Ordinal) < captions.IndexOf("Cell", StringComparison.Ordinal)
            && captions.IndexOf("Second", StringComparison.Ordinal) < captions.IndexOf("Below", StringComparison.Ordinal), captions);
        var empty = Page(Write($"<style>{Square} td {{ width: 40pt; height: 20pt; background: red }}</style><table style='empty-cells: hide'><tr><td></td><td>x</td></tr></table>").Pdf);
        Require(!empty.Is(20, 12, 255, 0, 0) && Enumerable.Range(40, 60).Any(x => empty.Is(x, 12, 255, 0, 0)), "empty cell not drawn");
        var attributes = Page(Write($"<style>{Square}</style><table border='1' cellpadding='10' cellspacing='0'><tr><td>x</td></tr></table>").Pdf);
        Require(Enumerable.Range(0, 20).Any(x => attributes.Is(x, 15, 128, 128, 128, 40)), "border attribute draws grey");

        // Rows, groups and columns paint under the cells; a nested table is measured with its content.
        var layers = Page(Write($"<style>{Square} table {{ border-spacing: 0 }} td {{ padding: 0; width: 40pt; height: 20pt }}</style><table><col style='background: lime'><col>"
            + "<tr style='background: blue'><td></td><td></td></tr><tr><td></td><td style='background: red'></td></tr></table>").Pdf);
        Require(layers.Is(20, 10, 0, 0, 255) && layers.Is(20, 30, 0, 255, 0) && layers.Is(60, 30, 255, 0, 0) && layers.Is(60, 10, 0, 0, 255), "column, row and cell backgrounds");
        var nested = Texts(Write("<table><tr><td><table><tr><td>inner one</td><td>inner two</td></tr></table></td><td>outer</td></tr></table>").Pdf)[0];
        Require(nested.Contains("inner one inner two outer", StringComparison.Ordinal), "nested table on one line: " + nested);
    }

    /// <summary>Step 10b over pages: rows move whole, the header repeats, the first row takes the header with it.</summary>
    private static void BreaksTablesOverPages()
    {
        var rows = string.Concat(Enumerable.Range(1, 60).Select(i => $"<tr><td>Row {i}</td><td>{(i % 7 == 0 ? "two<br>lines" : "one")}</td></tr>"));
        var html = "<style>@page { size: 200pt 200pt; margin: 0 } body { margin: 0; font-size: 10pt }</style>"
            + "<table><thead><tr><th>Head</th><th>Note</th></tr></thead><tbody>" + rows + "</tbody></table>";
        var pages = Texts(Write(html).Pdf);
        Require(pages.Count > 3, "several pages");
        Require(pages.All(page => page.Contains("Head", StringComparison.Ordinal)), "the header on every page");
        var seen = string.Join("\n", pages);
        Require(Enumerable.Range(1, 60).All(i => System.Text.RegularExpressions.Regex.Matches(seen, $"Row {i}(?![0-9])").Count == 1), "every row once");
        Require(pages.All(page => CountOf(page, "two") == CountOf(page, "lines")), "a row of two lines stays on one page");

        // A row that fits moves whole.
        var moved = Write("<style>@page { size: 200pt 200pt; margin: 0 } body { margin: 0 }</style><div style='height: 170pt'></div>"
            + "<table style='border-spacing: 0'><tr><td style='height: 50pt; background: red; padding: 0; width: 50pt'></td></tr></table>").Pdf;
        Require(Page(moved, 1).Is(20, 185, 255, 255, 255) && Page(moved, 2).Is(20, 20, 255, 0, 0), "the row moves to the next page");

        // A header with room for itself only goes along with the first row.
        var lonely = Texts(Write("<style>@page { size: 200pt 200pt; margin: 0 } body { margin: 0; font-size: 10pt }</style><div style='height: 175pt'></div>"
            + "<table><thead><tr><th>Head</th></tr></thead><tbody><tr><td>First</td></tr></tbody></table>").Pdf);
        Require(lonely.Count == 2 && !lonely[0].Contains("Head", StringComparison.Ordinal) && lonely[1].Contains("Head", StringComparison.Ordinal), "header goes with the first row: " + string.Join(" | ", lonely));

        // A row taller than a page breaks inside its cells.
        var tall = Texts(Write("<style>@page { size: 200pt 200pt; margin: 0 }</style><table><tr><td>" + string.Join("<br>", Enumerable.Range(1, 40).Select(i => "Line " + i)) + "</td></tr></table>").Pdf);
        Require(tall.Count >= 2 && CountOf(string.Concat(tall), "Line ") == 40, "a tall row breaks");
    }

    private static void ResistsHostileTables()
    {
        foreach (var hostile in new[]
        {
            "<table>" + string.Concat(Enumerable.Repeat("<tr><td colspan='5000' rowspan='0'>x</td><td rowspan='99999'>y</td></tr>", 50)) + "</table>",
            string.Concat(Enumerable.Repeat("<table><tr><td>", 60)) + "deep",
            "<table style='width: -5px; border-spacing: -3px 1e9px; table-layout: fixed'><col span='0'><col span='99999' style='width: 1e9px'><tr><td style='width: 300%'>a</td></tr></table>",
            "<table><caption><table><caption>x</caption></table></caption><tfoot><tr><td>f</td></tr></tfoot><thead><tr><td>h</td></tr></thead></table>",
            "<tr><td>outside</td></tr><td>cell</td><caption>c</caption>",
            "<table border='999999999' cellpadding='-4' cellspacing='abc'><tr><td nowrap valign='middle' align='right'>x</td></tr></table>",
        })
        {
            try
            {
                Write(hostile);
            }
            catch (DocumentValidationException)
            {
                // A table too large is a valid answer.
            }
        }

        var random = new Random(77);
        var pieces = new[] { "<table>", "</table>", "<tr>", "</tr>", "<td>", "</td>", "<th>", "<thead>", "</thead>", "<tbody>", "<tfoot>", "<caption>",
            "<td rowspan='3'>", "<td colspan='4'>", "<col span='2'>", "<colgroup>", "text", " ", "<p>", "</p>", "<div style='height: 300pt'>", "</div>",
            "<table style='border-collapse: collapse; border: 3px double red'>", "<td style='vertical-align: middle; height: 50pt'>" };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 300; i++)
        {
            var html = new StringBuilder();
            for (var j = random.Next(1, 80); j > 0; j--)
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

        Require(stopwatch.Elapsed < TimeSpan.FromSeconds(60), "table fuzzing stays fast: " + stopwatch.Elapsed);

        // Nested tables whose cells are aligned in the middle: each level is not laid out again for every level around it.
        stopwatch.Restart();
        Write(string.Concat(Enumerable.Repeat("<table><tr><td>x<br>y</td><td>", 40)) + "deep");
        Write(string.Concat(Enumerable.Repeat("<table><tr><td>" + string.Join("<br>", Enumerable.Range(0, 20)) + "</td><td>", 40)) + "deep");
        Write("<style>@page { size: 200pt 200pt; margin: 0 }</style>" + string.Concat(Enumerable.Repeat("<table><tr><td><div style='height: 150pt'></div></td></tr><tr><td>", 30)) + "deep");
        Require(stopwatch.Elapsed < TimeSpan.FromSeconds(20), "nested tables stay fast: " + stopwatch.Elapsed);

        // A large table stays fast.
        stopwatch.Restart();
        var big = "<table>" + string.Concat(Enumerable.Range(0, 3000).Select(i => $"<tr><td>{i}</td><td>Name {i}</td><td>{i * 3}</td></tr>")) + "</table>";
        Require(Texts(Write(big).Pdf).Count > 10, "a large table");
        Require(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "3000 rows: " + stopwatch.Elapsed);
    }

    /// <summary>The findings of the audit of step 10b, each with the input that showed it.</summary>
    private static void KeepsTableAuditCases()
    {
        const string page = "@page { size: 200pt 200pt; margin: 0 } body { margin: 0; font-size: 10pt }";

        // Many tables with many columns and rows take no memory per slot unless their borders collapse; those share one budget.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Write(string.Concat(Enumerable.Repeat("<table><col span='1000'>" + string.Concat(Enumerable.Repeat("<tr></tr>", 4000)) + "</table>", 30)));
        Require(stopwatch.Elapsed < TimeSpan.FromSeconds(20), "wide empty tables: " + stopwatch.Elapsed);
        var refused = false;
        try
        {
            Write(string.Concat(Enumerable.Repeat("<table style='border-collapse: collapse'><col span='1000'>" + string.Concat(Enumerable.Repeat("<tr></tr>", 1000)) + "</table>", 5)));
        }
        catch (DocumentValidationException)
        {
            refused = true;
        }

        Require(refused, "collapsing tables share one slot budget");

        // A list item's marker drawn by a cell that is aligned again stays.
        var marker = Texts(Write("<ol><li><table border=1><tr><td>A</td><td>B<br>C<br>D</td></tr></table></li><li>second</li></ol>").Pdf)[0];
        Require(marker.Contains("1.", StringComparison.Ordinal) && marker.Contains("2.", StringComparison.Ordinal), "both markers: " + marker);

        // break-inside: avoid on a table moves it whole.
        var rows = string.Concat(Enumerable.Range(0, 6).Select(i => $"<tr><td>R{i}</td></tr>"));
        var avoided = Texts(Write($"<style>{page}</style><div style='height: 120pt'></div><table style='page-break-inside: avoid'>{rows}</table>").Pdf);
        Require(avoided.Count == 2 && !avoided[0].Contains('R') && CountOf(avoided[1], "R") == 6, "the table moves whole: " + string.Join(" | ", avoided));

        // When the first row moves, the table's top border and background go along.
        var moved = Write($"<style>{page}</style><div style='height: 175pt'></div><table border=1 style='background: yellow'><thead><tr><th>Head</th></tr></thead><tbody><tr><td>Body</td></tr></tbody></table>").Pdf;
        var first = Page(moved, 1);
        Require(Enumerable.Range(176, 24).All(y => first.Is(20, y, 255, 255, 255)), "nothing of the table left on the first page");
        Require(Page(moved, 2).Is(20, 3, 255, 255, 0, 40) || Page(moved, 2).Is(20, 1, 128, 128, 128, 60), "the table starts at the top of the second page");

        // Rows joined by a rowspan move as one block, and the header still repeats.
        var groups = string.Concat(Enumerable.Range(0, 10).Select(i => $"<tr><td rowspan=3>G{i}</td><td>a{i}</td></tr><tr><td>b{i}</td></tr><tr><td>c{i}</td></tr>"));
        var grouped = Texts(Write($"<style>{page}</style><table border=1><thead><tr><th>H1</th><th>H2</th></tr></thead><tbody>{groups}</tbody></table>").Pdf);
        Require(grouped.Count > 1 && grouped.All(text => text.Contains("H1", StringComparison.Ordinal)), "header on every page: " + string.Join(" | ", grouped));
        Require(Enumerable.Range(0, 10).All(i => grouped.Count(text => text.Contains($"G{i}", StringComparison.Ordinal) && text.Contains($"c{i}", StringComparison.Ordinal)) == 1), "each group on one page");

        // A form between table and rows keeps the rows.
        var form = Texts(Write("<table border=1><form><tr><td>A1</td><td>B1</td></tr><tr><td>A2</td><td>B2</td></tr></form></table>").Pdf)[0];
        Require(form.Contains("A1 B1", StringComparison.Ordinal), "rows inside a form: " + form);

        // A header taller than a quarter of the page does not repeat.
        var header = string.Concat(Enumerable.Range(0, 8).Select(i => $"<tr><th>H{i}</th></tr>"));
        var body = string.Concat(Enumerable.Range(0, 60).Select(i => $"<tr><td>B{i}</td></tr>"));
        var tallHeader = Texts(Write($"<style>{page}</style><table><thead>{header}</thead><tbody>{body}</tbody></table>").Pdf);
        Require(tallHeader.Count > 1 && !tallHeader[^1].Contains("H0", StringComparison.Ordinal), "a tall header stands once");

        // No page holds a header alone: a row that does not fit after the repeated header breaks there.
        var lines = string.Join("<br>", Enumerable.Range(1, 15).Select(i => "L" + i));
        var lone = Texts(Write($"<style>{page}</style><table><thead><tr><th>Head</th></tr></thead><tbody><tr><td>First</td></tr><tr><td>{lines}</td></tr></tbody></table>").Pdf);
        Require(lone.All(text => !text.Contains("Head", StringComparison.Ordinal) || text.Contains('L') || text.Contains("First", StringComparison.Ordinal)), "no lone header: " + string.Join(" | ", lone));

        // break-before on a row starts a page.
        var forced = Texts(Write("<table><tr><td>One</td></tr><tr style='break-before: page'><td>Two</td></tr></table>").Pdf);
        Require(forced.Count == 2 && forced[1].Contains("Two", StringComparison.Ordinal), "a row breaks before");
    }

    private static void LaysOutFloats()
    {
        const string Black = "background: black; color: black";

        // A left float: the text stands to its right, then under it once it ends.
        var left = Page(Write($"<style>{Square} p {{ margin: 0; font-size: 10pt; line-height: 10pt }} span {{ {Black} }}</style>"
            + $"<p><span style='float: left; display: block; width: 50pt; height: 30pt; {Black}'></span><span>x</span><br><span>x</span><br><span>x</span><br><span>x</span></p>").Pdf);
        Require(left.Is(25, 15, 0, 0, 0) && !left.Is(25, 35, 0, 0, 0, 30), "the float stands at the top left");
        Require(Enumerable.Range(50, 12).Any(x => left.Is(x, 5, 0, 0, 0, 60)), "the first line beside the float");
        Require(Enumerable.Range(0, 10).Any(x => left.Is(x, 35, 0, 0, 0, 60)), "the fourth line under the float");

        // A right float stands at the right edge; clear moves a block below it.
        var right = Page(Write($"<style>{Square}</style><div style='float: right; width: 40pt; height: 40pt; {Black}'></div><div style='clear: right; height: 10pt; {Black}'></div>").Pdf);
        Require(right.Is(180, 20, 0, 0, 0) && !right.Is(150, 20, 0, 0, 0), "a right float");
        Require(right.Is(10, 45, 0, 0, 0) && !right.Is(10, 20, 0, 0, 0), "clear moves below it");

        // A box with its own context stands beside the float; a context holds its floats.
        var beside = Page(Write($"<style>{Square}</style><div style='float: left; width: 50pt; height: 50pt; background: red'></div><div style='overflow: hidden; height: 20pt; {Black}'></div>").Pdf);
        Require(beside.Is(100, 10, 0, 0, 0) && beside.Is(25, 10, 255, 0, 0), "a box with overflow hidden stands beside the float");
        var holds = Page(Write($"<style>{Square}</style><div style='display: flow-root; {Black}'><div style='float: left; width: 30pt; height: 60pt; background: red'></div></div>").Pdf);
        Require(holds.Is(100, 50, 0, 0, 0), "flow-root holds its float");
        var spills = Page(Write($"<style>{Square}</style><div style='{Black}'><div style='float: left; width: 30pt; height: 60pt; background: red'></div></div>").Pdf);
        Require(!spills.Is(100, 50, 0, 0, 0), "a plain block does not hold its float");

        // Floats stack beside each other and paint above the backgrounds of the flow.
        var two = Page(Write($"<style>{Square}</style><div style='float: left; width: 30pt; height: 30pt; background: red'></div><div style='float: left; width: 30pt; height: 30pt; background: blue'></div><div style='height: 50pt; background: lime'></div>").Pdf);
        Require(two.Is(15, 15, 255, 0, 0) && two.Is(45, 15, 0, 0, 255) && two.Is(100, 15, 0, 255, 0), "floats side by side, above the flow");

        // An inline-block stands on the line; a shrink-to-fit inline-block is as wide as its content.
        var inline = Page(Write($"<style>{Square} p {{ margin: 0; font-size: 10pt }}</style><p>ab<span style='display: inline-block; width: 30pt; height: 20pt; {Black}'></span>cd</p>").Pdf);
        var inlineLeft = Enumerable.Range(0, 200).FirstOrDefault(x => inline.Is(x, 15, 0, 0, 0), -1);
        Require(inlineLeft is > 5 and < 20 && inline.Is(inlineLeft + 28, 15, 0, 0, 0) && !inline.Is(inlineLeft + 33, 15, 0, 0, 0), "an inline-block on the line: " + inlineLeft);
        var texts = Texts(Write("<p>one <span style='display: inline-block'>two</span> three</p>").Pdf);
        Require(texts[0].Contains("one", StringComparison.Ordinal) && texts[0].Contains("two", StringComparison.Ordinal) && texts[0].Contains("three", StringComparison.Ordinal), "inline-block text on the line");

        // An inline table stands on the line between the words.
        var inlineTable = Texts(Write("<div>before <table style='display: inline-table'><tr><td>cell</td></tr></table> after</div>").Pdf);
        Require(inlineTable[0].Contains("before", StringComparison.Ordinal) && inlineTable[0].IndexOf("cell", StringComparison.Ordinal) > inlineTable[0].IndexOf("before", StringComparison.Ordinal)
            && !inlineTable[0].Contains("before\ncell", StringComparison.Ordinal), "inline table: " + inlineTable[0]);
        var tableLine = Page(Write($"<style>{Square} p {{ margin: 0 }}</style><p><span style='{Black}'>xx</span><span style='display: inline-table; border-spacing: 0'><span style='display: table-cell; width: 20pt; height: 20pt; {Black}'></span></span></p>").Pdf);
        var tableX = Enumerable.Range(0, 200).FirstOrDefault(x => tableLine.Is(x, 3, 0, 0, 0), -1);
        Require(tableX is > 5 and < 30, "inline table beside the text: " + tableX);

        // align on img and table floats; br clear moves below the floats.
        var aligned = Page(Write($"<style>{Square}</style><table align='right' style='border-spacing: 0'><tr><td style='padding: 0; width: 40pt; height: 40pt; {Black}'></td></tr></table><p style='margin: 0'>x<br clear='all'><span style='display: inline-block; width: 10pt; height: 10pt; {Black}'></span></p>").Pdf);
        Require(aligned.Is(180, 20, 0, 0, 0) && aligned.Is(5, 45, 0, 0, 0) && !aligned.Is(5, 30, 0, 0, 0, 60), "table align right floats; br clear");

        // A float between paragraphs stands at the top of the next one; the margins between them do not add up.
        var between = Page(Write($"<style>{Square} p {{ margin: 20pt 0; height: 10pt; {Black} }}</style><p></p><div style='float: right; width: 20pt; height: 20pt; background: red'></div><p></p>").Pdf);
        Require(between.Is(10, 55, 0, 0, 0) && !between.Is(10, 65, 0, 0, 0) && between.Is(190, 55, 255, 0, 0) && !between.Is(190, 45, 255, 0, 0), "a float between paragraphs");

        // A line breaks after a hyphen between letters.
        var hyphen = Texts(Write("<style>@page { size: 75pt 200pt; margin: 0 } body { margin: 0; font-size: 10pt }</style><p>aaaa bbbbbbb-ccccccc</p>").Pdf);
        Require(hyphen[0].Contains("bbbbbbb-\nccccccc", StringComparison.Ordinal) || hyphen[0].Contains("bbbbbbb-\r\nccccccc", StringComparison.Ordinal), "break after a hyphen: " + hyphen[0]);

        // A float that does not fit on the page moves to the next one.
        var paged = Write($"<style>@page {{ size: 200pt 200pt; margin: 0 }} body {{ margin: 0 }}</style><div style='height: 150pt'></div><div style='float: left; width: 50pt; height: 100pt; {Black}'></div>").Pdf;
        Require(Texts(paged).Count == 2 && Page(paged, 2).Is(25, 50, 0, 0, 0), "a float moves to the next page");
    }

    private static void KeepsFloatAuditCases()
    {
        const string Black = "background: black; color: black";

        // An outside marker waits for the item's first line, not for a line inside a float before it.
        var marker = Page(Write($"<style>{Square} ul {{ margin: 0; padding-left: 20pt; font-size: 10pt; line-height: 10pt }}</style><ul><li><div style='float: left; padding-top: 60pt; width: 60pt'>Float</div>Text</li></ul>").Pdf);
        bool Bullet(int top) => Enumerable.Range(0, 20).Any(x => Enumerable.Range(top, 10).Any(y => marker.Is(x, y, 0, 0, 0, 60)));
        Require(Bullet(0) && !Bullet(60), "the marker beside the text, not in the float");

        // An inside marker does not go into the measurement of an inline-block.
        var inside = Page(Write($"<style>{Square} ul {{ margin: 0; padding: 0; font-size: 10pt; line-height: 10pt }}</style><ul style='list-style-position: inside'><li><span style='display: inline-block'>abc def</span> text</li></ul><div style='height: 5pt; {Black}'></div>").Pdf);
        Require(inside.Is(100, 12, 0, 0, 0) && !inside.Is(100, 22, 0, 0, 0), "an inside marker and an inline-block: one line");

        // Anchors alone beside a float take no room.
        var anchors = Page(Write($"<style>{Square} p {{ margin: 0; font-size: 10pt; line-height: 10pt }}</style><div style='float: left; width: 50pt; height: 100pt'></div><p><a name='x'></a></p><p style='{Black}'>after</p>").Pdf);
        Require(anchors.Is(100, 3, 0, 0, 0), "anchors alone beside a float");

        // A table restarted on the next page takes the room there, no longer beside the float.
        var rows = string.Concat(Enumerable.Range(0, 6).Select(_ => $"<tr><td style='padding: 0; height: 20pt; width: 150pt; {Black}'></td></tr>"));
        var restarted = Write($"<style>{Square}</style><div style='height: 140pt'></div><div style='float: left; width: 100pt; height: 50pt'></div><table style='break-inside: avoid; border-spacing: 0'>{rows}</table>").Pdf;
        Require(Page(restarted, 2).Is(10, 10, 0, 0, 0), "a restarted table takes the room of its new page");
    }

    private static void PositionsBoxes()
    {
        const string Black = "background: black; color: black";

        // An absolute box stands against its relatively positioned containing block and takes no room in the flow.
        var absolute = Page(Write($"<style>{Square}</style><div style='position: relative; height: 100pt; margin: 20pt'><div style='position: absolute; right: 10pt; bottom: 10pt; width: 30pt; height: 30pt; {Black}'></div></div><div style='height: 10pt; background: red'></div>").Pdf);
        Require(absolute.Is(155, 105, 0, 0, 0) && !absolute.Is(125, 105, 0, 0, 0) && !absolute.Is(155, 75, 0, 0, 0), "absolute against its containing block");
        Require(absolute.Is(100, 145, 255, 0, 0), "an absolute box takes no room");

        // Without a positioned ancestor it stands against the first page; left and right give its width.
        var page = Page(Write($"<style>{Square}</style><div style='height: 50pt'></div><div style='position: absolute; top: 100pt; left: 20pt; right: 20pt; height: 10pt; {Black}'></div>").Pdf);
        Require(page.Is(25, 105, 0, 0, 0) && page.Is(175, 105, 0, 0, 0) && !page.Is(15, 105, 0, 0, 0) && !page.Is(185, 105, 0, 0, 0), "against the page, width from left and right");

        // Without insets it stays at its static position; shrink-to-fit without a width.
        var stat = Page(Write($"<style>{Square} p {{ margin: 0; height: 40pt }}</style><p></p><div style='position: absolute; {Black}'>xx</div><p style='background: red; height: 10pt'></p>").Pdf);
        Require(stat.Is(2, 45, 0, 0, 0, 40) && !stat.Is(100, 45, 0, 0, 0, 40), "static position, shrink-to-fit");

        // A relatively positioned box moves after the layout; the flow does not.
        var relative = Page(Write($"<style>{Square} div {{ height: 20pt }}</style><div style='position: relative; left: 50pt; top: 30pt; width: 20pt; {Black}'></div><div style='background: red; width: 20pt'></div>").Pdf);
        Require(relative.Is(60, 40, 0, 0, 0) && !relative.Is(10, 10, 0, 0, 0) && relative.Is(10, 30, 255, 0, 0), "relative offset");

        // z-index: higher in front, negative behind the flow; tree order for equal ones.
        var stack = Page(Write($"<style>{Square} i {{ position: absolute; top: 0; width: 50pt; height: 50pt }}</style><div style='height: 100pt; background: lime'></div>"
            + "<i style='left: 0; background: red; z-index: 2'></i><i style='left: 25pt; background: blue; z-index: 1'></i><i style='left: 100pt; background: black; z-index: -1'></i>").Pdf);
        Require(stack.Is(40, 10, 255, 0, 0) && stack.Is(60, 10, 0, 0, 255) && stack.Is(120, 10, 0, 255, 0), "z-index order");

        // overflow hidden clips to the padding box; an absolute box inside a relative clipping box is clipped too.
        var clip = Page(Write($"<style>{Square}</style><div style='overflow: hidden; height: 20pt'><div style='height: 60pt; {Black}'></div></div>"
            + $"<div style='position: relative; overflow: hidden; height: 20pt; margin-top: 30pt'><div style='position: absolute; top: 0; width: 20pt; height: 80pt; {Black}'></div></div>").Pdf);
        Require(clip.Is(100, 10, 0, 0, 0) && !clip.Is(100, 30, 0, 0, 0) && clip.Is(10, 60, 0, 0, 0) && !clip.Is(10, 80, 0, 0, 0), "overflow hidden clips");

        // A fixed box stands on every page.
        var fixedPdf = Write($"<style>{Square}</style><div style='position: fixed; top: 0; right: 0; width: 20pt; height: 20pt; {Black}'></div><div style='height: 500pt'></div>").Pdf;
        Require(Texts(fixedPdf).Count == 3 && Enumerable.Range(1, 3).All(n => Page(fixedPdf, n).Is(190, 10, 0, 0, 0)), "fixed on every page");

        // A link in a relatively positioned box moves with it.
        var link = System.Text.Encoding.Latin1.GetString(Write($"<style>{Square} p {{ margin: 0 }}</style><p style='position: relative; left: 100pt'><a href='https://example.com/'>x</a></p>").Pdf);
        var rect = System.Text.RegularExpressions.Regex.Match(link, @"/Rect\s*\[\s*([\d.]+)");
        Require(rect.Success && double.Parse(rect.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) >= 99, "a link moves with its box: " + rect.Value);
    }

    private static void KeepsPositioningAuditCases()
    {
        const string Black = "background: black; color: black";

        // A fixed box inside a fixed box: both on every page.
        var nested = Write($"<style>{Square}</style><div style='position: fixed; top: 0; left: 0; width: 20pt; height: 20pt; {Black}'><div style='position: fixed; top: 0; right: 0; width: 20pt; height: 20pt; {Black}'></div></div><div style='height: 300pt'></div>").Pdf;
        Require(Enumerable.Range(1, 2).All(n => Page(nested, n).Is(10, 10, 0, 0, 0) && Page(nested, n).Is(190, 10, 0, 0, 0)), "a fixed box inside a fixed box");

        // Percentage heights against the containing block.
        var percent = Page(Write($"<style>{Square}</style><div style='position: relative; height: 100pt'><div style='position: absolute; top: 0; left: 0; width: 50%; height: 50%; {Black}'></div></div>").Pdf);
        Require(percent.Is(50, 45, 0, 0, 0) && !percent.Is(50, 55, 0, 0, 0) && !percent.Is(110, 20, 0, 0, 0), "percentage height of an absolute box");

        // Auto margins centre an absolute box with left, width and right (and top, height and bottom).
        var centred = Page(Write($"<style>{Square}</style><div style='position: absolute; left: 0; right: 0; top: 0; bottom: 0; width: 40pt; height: 40pt; margin: auto; {Black}'></div>").Pdf);
        Require(centred.Is(100, 100, 0, 0, 0) && !centred.Is(10, 10, 0, 0, 0) && !centred.Is(100, 70, 0, 0, 0), "auto margins centre an absolute box");

        // A sticky box keeps its place.
        var sticky = Page(Write($"<style>{Square} p {{ margin: 0; height: 20pt }}</style><p style='position: sticky; top: 100pt; {Black}'></p>").Pdf);
        Require(sticky.Is(10, 10, 0, 0, 0) && !sticky.Is(10, 110, 0, 0, 0), "sticky keeps its place");

        // An absolute box in a repeated table header stands where the header was first laid out.
        var rows = string.Concat(Enumerable.Range(0, 30).Select(i => $"<tr><td>Row {i}</td></tr>"));
        var header = Write($"<style>{Square}</style><table><thead><tr><th>H<span style='position: absolute; left: 150pt; width: 10pt; height: 10pt; {Black}'></span></th></tr></thead><tbody>{rows}</tbody></table>").Pdf;
        Require(Enumerable.Range(0, 30).Any(y => Page(header, 1).Is(155, y, 0, 0, 0)), "an absolute box of a repeated header on the first page");
    }

    private static void ResistsHostilePositioning()
    {
        // Deeply nested positioned and clipping boxes: offsets and clips are applied once per drawing.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var nested = string.Concat(Enumerable.Repeat("<div style='position: relative; left: 1px; overflow: hidden'><div style='position: absolute; top: 1px'>a</div>", 200)) + "x";
        var texts = string.Concat(Texts(Write(nested).Pdf));
        Require(texts.Contains('x') && watch.Elapsed < TimeSpan.FromSeconds(10), $"nested positioned boxes: {watch.Elapsed}");

        // Many fixed boxes on many pages: the copies are bounded.
        watch.Restart();
        var many = Write(string.Concat(Enumerable.Repeat("<div style='position: fixed; top: 0'>f</div>", 2000)) + "<div style='height: 200000px'></div>");
        Require(watch.Elapsed < TimeSpan.FromSeconds(30), $"fixed boxes on many pages: {watch.Elapsed}");
        _ = many;
    }

    private static void ResistsHostileFloats()
    {
        // Nested inline-blocks and floats are measured once per box: linear in the depth.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var nested = string.Concat(Enumerable.Repeat("<div style='display: inline-block; padding: 1px'>", 60)) + "x"
            + string.Concat(Enumerable.Repeat("<div style='float: left; padding: 1px'>", 60)) + "y";
        var texts = string.Concat(Texts(Write(nested).Pdf));
        Require(texts.Contains('x') && texts.Contains('y') && watch.Elapsed < TimeSpan.FromSeconds(10), $"nested inline-blocks and floats: {watch.Elapsed}");

        // Many floats: at most 1,000 float (reported), the others stand in the flow; time stays linear.
        watch.Restart();
        var many = Write("<style>i { float: left; width: 10px; height: 10px; background: red }</style>" + string.Concat(Enumerable.Repeat("<i></i>", 30000)));
        Require(many.Result.Warnings.Any(w => w.Message.Contains("1,000 floats", StringComparison.Ordinal)) && watch.Elapsed < TimeSpan.FromSeconds(10), $"30000 floats: {watch.Elapsed}");

        // Many blocks after a float: each checks its context's lowest float bottom, not every float.
        watch.Restart();
        var blocks = string.Concat(Enumerable.Repeat("<i></i>", 1000)) + string.Concat(Enumerable.Repeat("<p style='clear: left'>x</p>", 5000));
        Require(Texts(Write("<style>i { float: left; width: 1px; height: 1px }</style>" + blocks).Pdf).Count > 1 && watch.Elapsed < TimeSpan.FromSeconds(15), $"blocks after floats: {watch.Elapsed}");
    }

    private const string Margined = "@page { size: 200pt 200pt; margin: 40pt } body { margin: 0 }";

    private static bool Dark(Picture page, int x0, int x1, int y0, int y1)
    {
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                if (page.Is(x, y, 0, 0, 0, 100))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void DrawsMarginBoxes()
    {
        // A middle box alone takes the whole width between the corners; the corners keep theirs.
        var middle = Page(Write($"<style>{Margined} @page {{ @top-center {{ content: ''; background: black }} @top-left-corner {{ content: ''; background: red }} }}</style><p>x</p>").Pdf);
        Require(middle.Is(45, 20, 0, 0, 0) && middle.Is(155, 20, 0, 0, 0) && middle.Is(20, 20, 255, 0, 0) && middle.Is(180, 20, 255, 255, 255), "top-center fills the row, a corner its square");

        // Without a middle box the two others share the row by their content; with one, the middle box is centred.
        var shared = Page(Write($"<style>{Margined} @page {{ @bottom-left {{ content: 'aaaaaaaaaaaaaa'; background: red; font-size: 8pt }} @bottom-right {{ content: 'b'; background: blue; font-size: 8pt }} }}</style><p>x</p>").Pdf);
        Require(shared.Is(130, 180, 255, 0, 0) && shared.Is(155, 180, 0, 0, 255), "shared by content");
        var centred = Page(Write($"<style>{Margined} @page {{ @top-left {{ content: 'aaaaaaaaaaaa'; font-size: 8pt }} @top-center {{ content: 'c'; background: blue; font-size: 8pt }} }}</style><p>x</p>").Pdf);
        Require(centred.Is(100, 20, 0, 0, 255) && !centred.Is(60, 20, 0, 0, 255) && !centred.Is(140, 20, 0, 0, 255), "the middle box is centred");

        // Side boxes stand in the left and right margins; vertical-align places the content in the box's height.
        var side = Page(Write($"<style>{Margined} @page {{ @left-middle {{ content: ''; background: lime }} @top-right {{ content: 'X'; vertical-align: top; font-size: 12pt }} @bottom-right {{ content: 'X'; vertical-align: bottom; font-size: 12pt }} }}</style><p>x</p>").Pdf);
        Require(side.Is(20, 100, 0, 255, 0) && !side.Is(20, 30, 0, 255, 0), "left-middle in the left margin");
        Require(Dark(side, 140, 160, 0, 12) && !Dark(side, 140, 160, 25, 39) && Dark(side, 140, 160, 188, 199) && !Dark(side, 140, 160, 160, 175), "vertical-align top and bottom");

        // counter(page) and counter(pages) with list styles; :first and :left/:right select pages; the cascade by specificity.
        var counted = Texts(Write($"<style>{Margined} @page {{ @top-center {{ content: 'Page ' counter(page) ' of ' counter(pages) }} @bottom-center {{ content: counter(page, upper-roman) '\\2014' counter(page, lower-alpha) }} }}"
            + " @page :first { @top-center { content: none } } @page :left { @top-left { content: 'L' } } @page :right { @top-right { content: 'R' } }</style>"
            + "<p>a</p><p style='break-before: page'>b</p><p style='break-before: page'>c</p>").Pdf);
        Require(counted.Count == 3 && !counted[0].Contains("Page", StringComparison.Ordinal) && counted[1].Contains("Page 2 of 3", StringComparison.Ordinal)
            && counted[2].Contains("III\u2014c", StringComparison.Ordinal) && counted[0].Contains('R') && counted[1].Contains('L') && !counted[1].Contains('R'), string.Join(" | ", counted));

        // Declarations of the page context reach its margin boxes.
        var context = Page(Write($"<style>{Margined} @page {{ color: red; @top-center {{ content: 'XXXX'; font-size: 20pt }} }}</style><p>x</p>").Pdf);
        Require(Enumerable.Range(70, 60).Any(x => context.Is(x, 20, 255, 0, 0, 60)), "the page context's colour");
    }

    /// <summary>Phase 11b: string-set on elements and string() in margin boxes (CSS GCPM §1).</summary>
    private static void RunsHeaders()
    {
        const string Break = "style='break-before: page'";
        string[] Pages(string css, string body) => Texts(Write($"<style>{Margined} h1, h2 {{ margin: 0; font-size: 10pt }} {css}</style>{body}").Pdf).ToArray();

        // content() of a heading; a page without an assignment takes the last value before it.
        var chapters = Pages("h1 { string-set: chapter content() } @page { @top-center { content: 'H:' string(chapter) } }",
            $"<h1>Alpha</h1><p>a</p><p {Break}>b</p><h1 {Break}>Beta</h1>");
        Require(chapters.Length == 3 && chapters[0].Contains("H:Alpha", StringComparison.Ordinal) && chapters[1].Contains("H:Alpha", StringComparison.Ordinal)
            && chapters[2].Contains("H:Beta", StringComparison.Ordinal), string.Join(" | ", chapters));

        // The four keywords: first, last, first-except and start (the first assignment only when it starts the page).
        var policies = Pages("h2 { string-set: s content() } @page { @top-left { content: 'F:' string(s) } @top-right { content: 'L:' string(s, last) }"
            + " @bottom-left { content: 'X:' string(s, first-except) } @bottom-right { content: 'S:' string(s, start) } }",
            $"<h2>One</h2><h2>Two</h2><p {Break}>b</p><p {Break}>c</p><h2>Three</h2>");
        Require(policies.Length == 3, string.Join(" | ", policies));
        Require(policies[0].Contains("F:One", StringComparison.Ordinal) && policies[0].Contains("L:Two", StringComparison.Ordinal) && !policies[0].Contains("X:One", StringComparison.Ordinal)
            && !policies[0].Contains("X:Two", StringComparison.Ordinal) && policies[0].Contains("S:One", StringComparison.Ordinal), "page 1: " + policies[0]);
        Require(policies[1].Contains("F:Two", StringComparison.Ordinal) && policies[1].Contains("X:Two", StringComparison.Ordinal) && policies[1].Contains("S:Two", StringComparison.Ordinal), "page 2: " + policies[1]);
        Require(policies[2].Contains("F:Three", StringComparison.Ordinal) && policies[2].Contains("S:Two", StringComparison.Ordinal), "page 3, not at its start: " + policies[2]);

        // Strings, attr() and content() joined; several names in one declaration; an inline element; document order of nested boxes.
        var mixed = Pages("h1 { string-set: c 'Ch ' attr(data-n) ': ' content(), d 'D' } span { string-set: i content() } section { string-set: n 'Outer' } section h2 { string-set: n content() }"
            + " @page { @top-left { content: string(c) '/' string(d) } @top-right { content: 'I:' string(i) } @bottom-left { content: 'N:' string(n) '+' string(n, last) } }",
            "<h1 data-n='7'>Alpha</h1><p>x <span>Inl</span></p><section><h2>Inner</h2></section>");
        Require(mixed[0].Contains("Ch 7: Alpha/D", StringComparison.Ordinal) && mixed[0].Contains("I:Inl", StringComparison.Ordinal) && mixed[0].Contains("N:Outer+Inner", StringComparison.Ordinal), mixed[0]);

        // A box that moves to the next page takes its assignment along.
        var moved = Pages("h2 { string-set: s content() } @page { @top-center { content: 'M:' string(s) } }",
            "<div style='height: 100pt'></div><div style='break-inside: avoid'><h2>Moved</h2><div style='height: 50pt'></div></div>");
        Require(moved.Length == 2 && !moved[0].Contains("M:Moved", StringComparison.Ordinal) && moved[1].Contains("M:Moved", StringComparison.Ordinal), string.Join(" | ", moved));

        // start with the default margins of headings: the heading after a break, or first on the first page, starts its page.
        var margined = Texts(Write($"<style>{Margined} h1 {{ string-set: c content(); font-size: 10pt }} @page {{ @top-center {{ content: 'S:' string(c, start) }} }}</style>"
            + $"<h1>A</h1><p>a</p><h1 {Break}>B</h1>").Pdf);
        Require(margined.Count == 2 && margined[0].Contains("S:A", StringComparison.Ordinal) && margined[1].Contains("S:B", StringComparison.Ordinal), string.Join(" | ", margined));

        // A repeated table header does not assign again; a row's assignment goes with its first cell.
        var rows = string.Concat(Enumerable.Range(1, 30).Select(i => $"<tr><td class='s'>R{i}</td></tr>"));
        var table = Pages("th, td.s { string-set: c content() } tr.r { string-set: r 'Row ' content() } @page { @top-center { content: 'T:' string(c, last) '|' string(r) } }",
            $"<table><thead><tr><th>Head</th></tr></thead>{rows}<tr class='r'><td>Z</td></tr></table>");
        Require(table.Length > 2 && table.Skip(1).All(text => !text.Contains("T:Head", StringComparison.Ordinal)) && table[^1].Contains("|Row Z", StringComparison.Ordinal), string.Join(" | ", table));

        // A hostile value is cut, not drawn whole on every page.
        var huge = Write($"<style>{Margined} body {{ string-set: c {string.Concat(Enumerable.Repeat("content() ", 10_000))} }} @page {{ @top-center {{ content: string(c) }} }}</style><p>{new string('x', 5000)}</p>");
        Require(huge.Result.Warnings.Any(warning => warning.Message.Contains("cut to 1000", StringComparison.Ordinal)), "a long value is cut");

        // What is not evaluated is reported.
        var (_, result) = Write($"<style>{Margined} h1 {{ string-set: c content(before) }} @page {{ @top-center {{ content: string(c, nonsense) }} }}</style><h1>x</h1>");
        var warnings = string.Join(" | ", result.Warnings.Select(warning => warning.Message));
        Require(warnings.Contains("content(before) in string-set", StringComparison.Ordinal) && warnings.Contains("unknown keyword", StringComparison.Ordinal), warnings);
    }

    private static void NamesPages()
    {
        // A box with another page name starts a page, and so does the box after it; the name selects the margin boxes.
        var named = Write($"<style>{Margined} @page {{ @top-center {{ content: 'plain' }} }} @page wide {{ @top-center {{ content: 'named' }} }} .w {{ page: wide }}</style>"
            + "<p>one</p><div class='w'><p>two</p><p>three</p></div><p>four</p>").Pdf;
        var texts = Texts(named);
        Require(texts.Count == 3 && texts[0].Contains("plain", StringComparison.Ordinal) && texts[1].Contains("named", StringComparison.Ordinal) && texts[1].Contains("three", StringComparison.Ordinal)
            && texts[2].Contains("plain", StringComparison.Ordinal) && texts[2].Contains("four", StringComparison.Ordinal), string.Join(" | ", texts));

        // A named first box names the first page without an empty page before it; nested auto boxes keep the name; in a cell it does nothing.
        var first = Texts(Write($"<style>{Margined} @page cover {{ @top-center {{ content: 'cover' }} }}</style><div style='page: cover'><p>a</p><div><p>b</p></div></div><table><tr><td><p style='page: cover'>c</p></td></tr></table>").Pdf);
        Require(first.Count == 2 && first[0].Contains("cover", StringComparison.Ordinal) && first[0].Contains('b') && !first[1].Contains("cover", StringComparison.Ordinal), string.Join(" | ", first));

        // A named box that avoids breaks inside and moves to the next page keeps its name there.
        var moved = Texts(Write($"<style>{Margined} @page n {{ @top-center {{ content: 'named' }} }}</style><div style='height: 100pt'></div><div style='break-inside: avoid'><p style='page: n; height: 60pt'>x</p></div>").Pdf);
        Require(moved.Count == 2 && moved[1].Contains("named", StringComparison.Ordinal) && !moved[0].Contains("named", StringComparison.Ordinal), string.Join(" | ", moved));

    }

    /// <summary>Phase 14a: flex containers on one line, measured to the point on a 200pt square page.</summary>
    private static void LaysOutFlexboxes()
    {
        const string Red = "background: #f00";
        const string Blue = "background: #00f";
        bool RedAt(byte[] pdf, int x, int y, int page = 1) => Page(pdf, page).Is(x, y, 255, 0, 0);
        bool BlueAt(byte[] pdf, int x, int y) => Page(pdf).Is(x, y, 0, 0, 255);
        bool WhiteAt(byte[] pdf, int x, int y) => Page(pdf).Is(x, y, 255, 255, 255);
        byte[] Flex(string container, string items) => Write($"<style>{Square}</style><div style='display: flex; {container}'>{items}</div>").Pdf;

        // Grow: the item with flex 1 takes what the fixed one leaves; both are stretched to the container's height.
        var grow = Flex("height: 20pt", $"<div style='flex: 1; {Red}'></div><div style='width: 50pt; {Blue}'></div>");
        Require(RedAt(grow, 2, 10) && RedAt(grow, 148, 18) && BlueAt(grow, 152, 10) && BlueAt(grow, 198, 18) && WhiteAt(grow, 75, 22), "grow and stretch");

        // Shrink: two items of 150pt in 200pt lose 50pt each, as flex-shrink weighs them by their size.
        var shrink = Flex("height: 10pt", $"<div style='width: 150pt; {Red}'></div><div style='width: 150pt; {Blue}'></div>");
        Require(RedAt(shrink, 98, 5) && BlueAt(shrink, 102, 5) && BlueAt(shrink, 198, 5), "shrink");
        var weighted = Flex("height: 10pt", $"<div style='flex: 1 3 150pt; {Red}'></div><div style='flex: 1 1 150pt; {Blue}'></div>");
        Require(RedAt(weighted, 72, 5) && BlueAt(weighted, 78, 5), "shrink weighed by the factor (150 - 75, 150 - 25)");
        var bases = Flex("height: 10pt", $"<div style='flex: 0 1 100pt; {Red}'></div><div style='flex: 0 1 200pt; {Blue}'></div>");
        Require(RedAt(bases, 65, 5) && BlueAt(bases, 68, 5), "shrink weighed by the basis (100 - 33.3, 200 - 66.7)");

        // Text around a line break is one item, on two lines; the element after it is the next.
        var broken = Flex("", $"AA<br>BB<div style='width: 20pt; {Red}'></div>");
        var apart = Flex("", $"<div>AA<br>BB</div><div style='width: 20pt; {Red}'></div>");
        Require(Page(broken).Image.Png.SequenceEqual(Page(apart).Image.Png), "a line break in a container's text");

        // justify-content and gaps.
        var two = $"<div style='width: 20pt; height: 10pt; {Red}'></div><div style='width: 20pt; height: 10pt; {Blue}'></div>";
        var center = Flex("justify-content: center", two);
        Require(WhiteAt(center, 78, 5) && RedAt(center, 82, 5) && BlueAt(center, 118, 5) && WhiteAt(center, 122, 5), "center");
        var between = Flex("justify-content: space-between", two);
        Require(RedAt(between, 2, 5) && WhiteAt(between, 100, 5) && BlueAt(between, 198, 5), "space-between");
        var evenly = Flex("justify-content: space-evenly", two);
        Require(WhiteAt(evenly, 50, 5) && RedAt(evenly, 62, 5) && BlueAt(evenly, 138, 5), "space-evenly (thirds of 160)");
        var end = Flex("justify-content: flex-end", two);
        Require(RedAt(end, 162, 5) && BlueAt(end, 198, 5) && WhiteAt(end, 150, 5), "flex-end");
        var gap = Flex("gap: 10pt; height: 10pt", $"<div style='flex: 1; {Red}'></div><div style='flex: 1; {Blue}'></div>");
        Require(RedAt(gap, 93, 5) && WhiteAt(gap, 100, 5) && BlueAt(gap, 107, 5), "gap between items (95 each)");

        // Auto margins take the free space before justify-content; row-reverse starts at the right.
        var pushed = Flex("", $"<div style='width: 20pt; height: 10pt; {Red}'></div><div style='margin-left: auto; width: 20pt; height: 10pt; {Blue}'></div>");
        Require(RedAt(pushed, 2, 5) && BlueAt(pushed, 198, 5) && WhiteAt(pushed, 100, 5), "auto margin");
        var reversed = Flex("flex-direction: row-reverse", two);
        Require(RedAt(reversed, 198, 5) && BlueAt(reversed, 162, 5) && WhiteAt(reversed, 2, 5), "row-reverse");

        // align-items and align-self on the cross axis.
        var aligned = Flex("height: 100pt; align-items: center", $"<div style='width: 20pt; height: 20pt; {Red}'></div><div style='align-self: flex-end; width: 20pt; height: 20pt; {Blue}'></div>");
        Require(WhiteAt(aligned, 10, 38) && RedAt(aligned, 10, 42) && RedAt(aligned, 10, 58) && WhiteAt(aligned, 10, 62) && BlueAt(aligned, 30, 98) && WhiteAt(aligned, 30, 78), "align-items center, align-self flex-end");

        // A column: flex 1 takes the rest of a definite height; items are stretched to the container's width.
        var column = Flex("flex-direction: column; height: 100pt", $"<div style='flex: 1; {Red}'></div><div style='height: 20pt; {Blue}'></div>");
        Require(RedAt(column, 198, 2) && RedAt(column, 100, 78) && BlueAt(column, 100, 82) && BlueAt(column, 198, 98) && WhiteAt(column, 100, 102), "column");
        var centred = Flex("flex-direction: column; align-items: center", $"<div style='width: 20pt; height: 10pt; {Red}'></div>");
        Require(RedAt(centred, 100, 5) && WhiteAt(centred, 85, 5), "column, centred across");

        // Text in the container is an item of its own; the items stand on one line.
        var text = Write($"<style>{Square}</style><div style='display: flex; gap: 20pt'>Alpha<b>Beta</b><span>Gamma</span></div>");
        var line = Texts(text.Pdf)[0];
        Require(line.Contains("Alpha", StringComparison.Ordinal) && line.Contains("Gamma", StringComparison.Ordinal) && !line.Trim().Contains('\n', StringComparison.Ordinal), "one line of items: " + line);
        Require(!text.Result.Warnings.Any(warning => warning.Message.Contains("flex", StringComparison.Ordinal)), "flex is laid out, not reported");

        // inline-flex shrinks to its items on the line; a line that crosses the page break moves to the next page.
        // (spans as items: a div would close the paragraph; spans become blocks as flex items)
        var spans = $"<span style='width: 20pt; height: 10pt; {Red}'></span><span style='width: 20pt; height: 10pt; {Blue}'></span>";
        var inline = Write($"<style>{Square}</style><p style='margin: 0'><span style='display: inline-flex'>{spans}</span></p>").Pdf;
        var row = Enumerable.Range(0, 40).First(y => RedAt(inline, 10, y));
        Require(BlueAt(inline, 30, row) && WhiteAt(inline, 45, row), "inline-flex is as wide as its items");

        // An inline-flex box stands on the line by its first item's baseline: its text on the baseline of the text beside it.
        var badge = Write($"<style>{Square} p {{ margin: 0; font: 24pt Helvetica }}</style><p>H<span style='display: inline-flex; color: #f00'><span>H</span></span>H</p>").Pdf;
        int Top(Func<int, int, bool> ink) => Enumerable.Range(0, 60).First(y => Enumerable.Range(0, 80).Any(x => ink(x, y)));
        var picture = Page(badge);
        Require(Math.Abs(Top((x, y) => picture.Is(x, y, 255, 0, 0, 60)) - Top((x, y) => picture.Is(x, y, 0, 0, 0, 60))) <= 1, "inline-flex on the baseline");
        var moved = Write($"<style>{Square}</style><div style='height: 190pt'></div><div style='display: flex'><div style='width: 10pt; height: 20pt; {Red}'></div></div>").Pdf;
        Require(RedAt(moved, 5, 2, page: 2) && !RedAt(moved, 5, 195), "a line moves to the next page whole");

        // A list item as a flex item keeps its marker; what this step leaves out is reported.
        var list = Texts(Write($"<style>{Square}</style><ol style='display: flex; gap: 40pt'><li>One</li><li>Two</li></ol>").Pdf)[0];
        Require(list.Split('\n').Any(item => item.Contains("1.", StringComparison.Ordinal) && item.Contains("One", StringComparison.Ordinal) && item.Contains("2.", StringComparison.Ordinal) && item.Contains("Two", StringComparison.Ordinal)),
            "markers of flex items, side by side: " + list);

        // Audit: a table as an item keeps its content; a link as an item keeps its link.
        var table = Write($"<style>{Square}</style><div style='display: flex'><table style='{Red}'><tr><td>cell</td></tr></table><div>next</div></div>");
        Require(Texts(table.Pdf)[0].Split('\n').Any(item => item.Contains("cell", StringComparison.Ordinal) && item.Contains("next", StringComparison.Ordinal)), "a table as a flex item: " + Texts(table.Pdf)[0]);
        var links = System.Text.Encoding.Latin1.GetString(Write($"<style>{Square}</style><div style='display: flex'><a href='https://example.com/'>link</a><span>s</span></div>").Pdf);
        Require(links.Contains("/Subtype /Link", StringComparison.Ordinal) && links.Contains("example.com", StringComparison.Ordinal), "a link as a flex item");

        // Audit: an item holding only an absolute box or an anchor is an item; white space around an absolute child is none.
        var holder = Flex("", $"<div style='width: 30pt; height: 20pt; position: relative; {Red}'><span style='position: absolute'>x</span></div><div style='width: 50pt; height: 20pt; {Blue}'><a id='a'></a></div>");
        Require(RedAt(holder, 28, 18) && BlueAt(holder, 32, 18) && BlueAt(holder, 78, 18), "items holding an absolute box or an anchor");
        var spaced = Flex("justify-content: space-between", $"\n  <div style='width: 20pt; height: 10pt; {Red}'></div>\n  <span style='position: absolute'></span>\n  <div style='width: 20pt; height: 10pt; {Blue}'></div>\n  <div style='width: 20pt; height: 10pt; background: #0f0'></div>\n");
        Require(RedAt(spaced, 2, 5) && BlueAt(spaced, 92, 5) && BlueAt(spaced, 108, 5) && Page(spaced).Is(198, 5, 0, 255, 0), "white space around an absolute child is no item");

        // Audit: max-height holds an item and its line; column-reverse over a page break keeps its items apart.
        var held = Write($"<style>{Square}</style><div style='display: flex; align-items: flex-start'><div style='max-height: 20pt; overflow: hidden; {Red}'>{string.Join("<br>", Enumerable.Repeat("line", 8))}</div></div><div style='height: 10pt; {Blue}'></div>").Pdf;
        Require(Enumerable.Range(0, 20).Any(x => RedAt(held, x, 18)) && BlueAt(held, 2, 25) && !Enumerable.Range(0, 20).Any(x => RedAt(held, x, 40)), "max-height in a row");
        // A column item breaks over the page as a block does (14c); one that avoids breaks inside moves whole, in visual order.
        var reversedColumn = Write($"<style>{Square}</style><div style='height: 150pt'></div><div style='display: flex; flex-direction: column-reverse'><div style='height: 30pt; {Red}'></div><div style='height: 30pt; {Blue}'></div><div style='height: 30pt; background: #0f0'></div></div>").Pdf;
        Require(Page(reversedColumn).Is(5, 195, 0, 0, 255) && Page(reversedColumn, 2).Is(5, 5, 0, 0, 255) && RedAt(reversedColumn, 5, 25, page: 2) && Page(reversedColumn).Is(5, 165, 0, 255, 0), "column-reverse over a page break");
        var avoiding = Write($"<style>{Square}</style><div style='height: 150pt'></div><div style='display: flex; flex-direction: column-reverse'><div style='height: 30pt; {Red}'></div><div style='height: 30pt; break-inside: avoid; {Blue}'></div><div style='height: 30pt; background: #0f0'></div></div>").Pdf;
        Require(Page(avoiding, 2).Is(5, 15, 0, 0, 255) && RedAt(avoiding, 5, 45, page: 2) && Page(avoiding).Is(5, 165, 0, 255, 0) && Page(avoiding).Is(5, 195, 255, 255, 255), "an item avoiding breaks inside moves whole");

        // Audit of the port: a card stretched to its line is a column of that height, its foot pushed to the bottom.
        var card = Flex("", $"<div style='display: flex; flex-direction: column; width: 50pt'><div style='height: 10pt; {Red}'></div><div style='margin-top: auto; height: 10pt; {Blue}'></div></div><div style='width: 20pt; height: 100pt; background: #0f0'></div>");
        Require(RedAt(card, 5, 5) && BlueAt(card, 5, 95) && WhiteAt(card, 5, 50), "a stretched column item lays out in its line's height");

        // Preserved white space between items is no item; a no-break space is.
        var preserved = Flex("justify-content: space-between; white-space: pre-wrap", $"\n  <div style='width: 20pt; height: 10pt; {Red}'></div>\n  <div style='width: 20pt; height: 10pt; {Blue}'></div>\n");
        Require(RedAt(preserved, 2, 5) && BlueAt(preserved, 198, 5), "preserved white space is no flex item");
        var spaced2 = Flex("gap: 20pt", $"<div style='width: 20pt; height: 10pt; {Red}'></div>&#160;<div style='width: 20pt; height: 10pt; {Blue}'></div>");
        Require(RedAt(spaced2, 2, 5) && WhiteAt(spaced2, 50, 5) && BlueAt(spaced2, 75, 5), "a no-break space is an item (between two gaps)");

        // An inline-flex box whose first item is a picture stands on the picture's bottom edge.
        var red = Convert.ToBase64String(PngEncoder.Encode(1, 1, [255, 0, 0, 255], alpha: false));
        var pictured = Page(Write($"<style>{Square} p {{ margin: 0; font: 24pt Helvetica }}</style><p>H<span style='display: inline-flex'><img src='data:image/png;base64,{red}' style='width: 10pt; height: 10pt'><span style='font-size: 8pt'>x</span></span>H</p>").Pdf);
        int Bottom(Func<int, int, bool> ink) => Enumerable.Range(0, 60).Last(y => Enumerable.Range(0, 80).Any(x => ink(x, y)));
        Require(Math.Abs(Bottom((x, y) => pictured.Is(x, y, 255, 0, 0, 60)) - Bottom((x, y) => pictured.Is(x, y, 0, 0, 0, 60))) <= 1, "inline-flex on its picture's bottom edge");
        // Hostile input: many items with limits (each round of §9.7 freezes some), deep nesting, huge factors and lengths.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var many = Write("<div style='display: flex'>" + string.Concat(Enumerable.Range(0, 20000).Select(index => $"<i style='flex: {index % 7 + 1}; max-width: {index % 50 + 1}pt'>x</i>")) + "</div>");
        var deepRow = string.Concat(Enumerable.Repeat("<div style='display: flex'>", 200)) + "<div style='flex: 1'>deep</div>";
        var deepColumn = string.Concat(Enumerable.Repeat("<div style='display: flex; flex-direction: column'>", 200)) + "<div>deep</div>";
        Require(Texts(Write(deepRow).Pdf)[0].Contains("deep", StringComparison.Ordinal) && Texts(Write(deepColumn).Pdf)[0].Contains("deep", StringComparison.Ordinal)
            && Texts(many.Pdf)[0].Contains('x', StringComparison.Ordinal) && watch.Elapsed < TimeSpan.FromSeconds(10), $"many and nested flex items: {watch.Elapsed}");
        var huge = Write("<div style='display: flex; gap: 1e9pt'><div style='flex: 1e300 1e300 1e9pt'>a</div><div style='flex-grow: 999999999; min-width: -5pt'>b</div></div>");
        Require(Texts(huge.Pdf).Count >= 1, "huge factors and lengths");

        var reported = string.Join(" | ", Write("<div style='display: flex; flex-wrap: wrap'><div style='order: 2'>a</div><div style='align-self: baseline'>b</div></div>").Result.Warnings.Select(warning => warning.Message));
        Require(reported.Length == 0, "wrap, order and baselines are laid out (14b): " + reported);
    }

    /// <summary>Phase 14c: flex lines and items over page breaks, on a 200pt square page.</summary>
    private static void BreaksFlexAcrossPages()
    {
        const string Red = "background: #f00";
        const string Green = "background: #0f0";
        var lines = string.Join("<br>", Enumerable.Range(1, 30).Select(i => $"line {i}")) + "<br>END";

        // The page and the order on it of two words: what follows a broken item stands after its last line.
        static (int Page, int At) Where(IReadOnlyList<string> pages, string word)
        {
            var page = pages.ToList().FindIndex(text => text.Contains(word, StringComparison.Ordinal));
            return (page, page < 0 ? -1 : pages[page].IndexOf(word, StringComparison.Ordinal));
        }

        bool After(IReadOnlyList<string> pages, string first, string second) => Where(pages, first) is var (p1, a1) && Where(pages, second) is var (p2, a2) && p1 >= 0 && p2 >= 0 && (p2 > p1 || (p2 == p1 && a2 > a1));

        // A row item higher than a page breaks inside; the stretched item beside it goes along; what follows comes after.
        var row = Write($"<style>{Square}</style><div style='display: flex'><div style='width: 100pt'>{lines}</div><div style='width: 50pt; {Red}'></div></div><p>AFTER</p>").Pdf;
        var rowPages = Texts(row);
        Require(rowPages.Count >= 3 && After(rowPages, "END", "AFTER") && Page(row, 2).Is(120, 100, 255, 0, 0), "a row item higher than a page: " + string.Join(" | ", rowPages));

        // A column item breaks inside as a block does; the next item follows its last line.
        var column = Texts(Write($"<style>{Square}</style><div style='display: flex; flex-direction: column'><div>{lines}</div><div>AFTER</div></div><p>LAST</p>").Pdf);
        Require(After(column, "END", "AFTER") && After(column, "AFTER", "LAST"), "a column item over pages: " + string.Join(" | ", column));

        // Measured from a page top an item's unbreakable blocks break once (it is 320pt high); from 90pt down they break
        // twice and it ends at 520pt, on page 3 at 120: the stretched item beside it and what follows go along.
        var spacer = "<div style='height: 90pt'></div>";
        var inner = "<div style='height: 120pt; break-inside: avoid'></div><div style='height: 120pt; break-inside: avoid'></div>";
        var grownRow = Write($"<style>{Square}</style>{spacer}<div style='display: flex'><div style='width: 100pt'>{inner}</div><div style='width: 50pt; {Red}'></div></div>").Pdf;
        Require(Page(grownRow, 3).Is(120, 110, 255, 0, 0) && Page(grownRow, 3).Is(120, 130, 255, 255, 255), "a row item grows across a break inside");
        var grownColumn = Write($"<style>{Square}</style>{spacer}<div style='display: flex; flex-direction: column'><div>{inner}</div><div style='height: 10pt; {Green}'></div></div>").Pdf;
        Require(Page(grownColumn, 3).Is(5, 125, 0, 255, 0) && Page(grownColumn, 3).Is(5, 15, 255, 255, 255), "a column item grows across a break inside");

        // Audit: a card's footer held at its bottom by margin-top: auto stays there when the line grows (the free space
        // takes up the push); a row of definite height and a column item with max-height keep their heights.
        var card = Write($"<style>{Square}</style>{spacer}<div style='display: flex'><div style='display: flex; flex-direction: column; width: 60pt; {Green}'><div>{inner}</div>"
            + $"<div style='margin-top: auto; height: 10pt; background: #00f'></div></div><div style='width: 50pt; {Red}'></div></div>").Pdf;
        Require(Page(card, 3).Is(5, 125, 0, 0, 255) && Texts(card).Count == 3, "a card's footer stays at its bottom");
        var definite = Write($"<style>{Square}</style><div style='height: 100pt'></div><div style='display: flex; height: 250pt'><div style='width: 60pt'>{lines}</div><div style='width: 50pt; {Red}'></div></div>").Pdf;
        Require(Page(definite, 2).Is(80, 140, 255, 0, 0) && Page(definite, 2).Is(80, 160, 255, 255, 255), "a row of definite height keeps it across a break");
        var clamped = Write($"<style>{Square}</style><div style='height: 170pt'></div><div style='display: flex; flex-direction: column'><div style='max-height: 40pt; overflow: hidden; {Red}'>{inner}{inner}</div>"
            + $"<div style='height: 10pt; {Green}'></div></div>").Pdf;
        Require(Page(clamped, 2).Is(30, 5, 255, 0, 0) && Page(clamped, 2).Is(30, 15, 0, 255, 0), "a column item keeps its max-height across a break");

        // break-before and break-after on items: a row's line, a column's item.
        var three = $"<div style='width: 80pt; height: 10pt; {Red}'></div><div style='width: 80pt; height: 10pt; {Red}'></div><div style='width: 80pt; height: 10pt; break-before: page; {Green}'></div>";
        var forcedRow = Write($"<style>{Square}</style><div style='display: flex; flex-wrap: wrap'>{three}</div>").Pdf;
        Require(Page(forcedRow, 2).Is(5, 5, 0, 255, 0) && Page(forcedRow).Is(5, 15, 255, 255, 255), "break-before on an item starts its line on a new page");
        var forcedColumn = Write($"<style>{Square}</style><div style='display: flex; flex-direction: column'><div style='height: 10pt; break-after: page; {Red}'></div><div style='height: 10pt; {Green}'></div></div>").Pdf;
        Require(Page(forcedColumn, 2).Is(5, 5, 0, 255, 0) && Page(forcedColumn).Is(5, 15, 255, 255, 255), "break-after on a column item");

        // The container takes over the breaks at its ends; in wrapping and reversed order too. Nothing else moves.
        string[] Order(string html) => [.. Texts(Write($"<style>{Square}</style>{html}").Pdf).Select(text => string.Concat(text.Where(c => !char.IsWhiteSpace(c))))];
        void Pages(string what, string html, params string[] expected)
        {
            var got = Order(html);
            Require(got.SequenceEqual(expected.Select(page => page.Replace(" ", "", StringComparison.Ordinal))), $"{what}: {string.Join(" | ", got)}");
        }

        const string Before = "break-before: page";
        const string Behind = "break-after: page";
        Pages("the first item's break-before", $"<p>A</p><div style='display: flex; padding: 5pt'><div style='{Before}'>B</div><div>C</div></div><p>D</p>", "A", "B C D");
        Pages("any item of a single line", $"<p>A</p><div style='display: flex'><div>B</div><div style='{Before}'>C</div></div>", "A", "B C");
        Pages("the last item's break-after", $"<p>A</p><div style='display: flex; flex-direction: column'><div>B</div><div style='{Behind}'>C</div></div><p>D</p>", "A B C", "D");
        Pages("the visual last item's break-after", $"<div style='display: flex; flex-direction: column-reverse'><div style='{Behind}'>B</div><div>C</div></div><p>D</p>", "C B", "D");
        Pages("through a nested container", $"<p>A</p><div style='display: flex; flex-direction: column'><div>B</div><div style='display: flex'><div style='{Before}'>C</div></div></div>", "A B", "C");

        // Forced breaks inside an item: it breaks there, beside its neighbour, and what follows comes after it.
        Pages("a break inside a row item", $"<div style='display: flex'><div>A<p style='{Before}'>B</p></div><div>C</div></div><p>D</p>", "A C", "B D");
        Pages("a break inside a column item", $"<div style='display: flex; flex-direction: column'><div><p style='{Behind}'>A</p><p>B</p></div><div>C</div></div><p>D</p>", "A", "B C D");
        Pages("a break in nested containers", $"<div style='display: flex'><div style='display: flex; flex-direction: column'><div><p>A</p><p style='{Before}'>B</p></div><div>C</div></div></div><p>D</p>", "A", "B C D");
        foreach (var direction in new[] { "row", "column" })
        {
            var open = string.Concat(Enumerable.Repeat($"<div style='display: flex; flex-direction: {direction}'><div>", 12));
            var close = string.Concat(Enumerable.Repeat("</div></div>", 12));
            Pages($"breaks in twelve nested containers ({direction})", $"{open}<p>A</p><p style='{Before}'>B</p><p style='{Before}'>C</p>{close}<p>D</p>", "A", "B", "C D");
        }

        Pages("a break after an item's last child", $"<div style='display: flex; flex-direction: column'><div><p style='{Behind}'>A</p></div><div>B</div></div>", "A", "B");
        Pages("a break between table rows in an item", $"<div style='display: flex'><table><tr><td>A</td></tr><tr style='{Before}'><td>B</td></tr></table></div><p>D</p>", "A", "B D");
        Pages("no break in a table cell or float in an item", $"<div style='display: flex'><div><table><tr><td><p>A</p><p style='{Before}'>B</p></td></tr></table><div style='float: left'><p style='{Before}'>C</p></div></div></div>", "A B C");
        var lowLine = $"<style>p {{ margin: 0 }}</style><div style='height: 150pt'></div><div style='display: flex'><div><p>A</p><div style='height: 30pt'></div><p style='{Before}'>B</p></div></div><p>D</p>";
        Pages("a line with a break inside does not move whole", lowLine, "A", "B D");

        // Audit: the rest of a page before a break is no free space to share out in a container stretched over it: its
        // content starts where it did, and a footer still ends at the bottom, beside a higher neighbour too.
        var steps = $"<div>{string.Concat(Enumerable.Range(1, 4).Select(i => $"<div style='height: 20pt; {Red}; {(i > 1 ? Before : "")}'>{i}</div>"))}</div>";
        foreach (var (outer, inside) in new[] { ("", "justify-content: center"), ("", "justify-content: flex-end"), ("", "flex-direction: column-reverse"), ("", "justify-content: space-around"), ("flex-direction: column", "justify-content: center") })
        {
            var nested = Write($"<style>{Square}</style><div style='display: flex; {outer}'><div style='display: flex; flex-direction: column; {inside}'>{steps}</div></div><p>D</p>").Pdf;
            Require(Texts(nested).Count == 4 && Page(nested).Is(5, 1, 255, 0, 0) && Page(nested, 4).Is(5, 18, 255, 0, 0) && Texts(nested)[3].Contains('D'), $"breaks in a stretched column ({outer} {inside}): {Texts(nested).Count}");
        }

        var footer = $"<div style='margin-top: auto; height: 10pt; {Green}'></div>";
        var high = Write($"<style>{Square}</style><div style='display: flex'><div style='display: flex; flex-direction: column; width: 60pt'>{steps}{footer}</div><div style='width: 50pt; height: 700pt'></div></div>").Pdf;
        Require(Page(high).Is(5, 1, 255, 0, 0) && Page(high, 4).Is(5, 98, 0, 255, 0) && Page(high, 4).Is(5, 88, 255, 255, 255), "a footer beside a higher neighbour");
        var held = Write($"<style>{Square}</style><div style='height: 100pt'></div><div style='display: flex; height: 60pt'><div style='display: flex; flex-direction: column; justify-content: center; width: 60pt'>{steps}</div></div>").Pdf;
        Require(Page(held).Is(5, 92, 255, 0, 0) && Page(held).Is(5, 80, 255, 255, 255) && Page(held, 4).Is(5, 18, 255, 0, 0), "breaks in a row of definite height");

        // A picture beside an item with a break is not cut: its line moves. A break that falls at a page top changes no alignment.
        var picture = $"<img style='width: 50pt; height: 100pt' src=\"data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='10' height='20'%3E%3Crect width='10' height='20' fill='red'/%3E%3C/svg%3E\">";
        var beside = Write($"<style>{Square}</style><div style='height: 150pt'></div><div style='display: flex'>{picture}<div>A<p style='{Before}'>B</p></div></div>").Pdf;
        Require(Page(beside, 2).Is(25, 2, 255, 0, 0) && Page(beside, 2).Is(25, 97, 255, 0, 0) && Texts(beside).Count == 3, "a picture beside a break");
        var centred = Write($"<style>{Square}</style><div style='display: flex; align-items: center'><div style='height: 100pt; width: 50pt'></div><div><div style='height: 20pt; width: 20pt; {Before}; {Red}'></div></div></div>").Pdf;
        Require(Page(centred).Is(60, 42, 255, 0, 0) && Page(centred).Is(60, 38, 255, 255, 255), "a break at a page top keeps the alignment");

        Pages("wrap-reverse: the first line shown is the last of the document", $"<p>A</p><div style='display: flex; flex-wrap: wrap-reverse'><div style='width: 100%; {Before}'>B</div><div style='width: 100%'>C</div></div><p>D</p>", "A C", "B D");
        Pages("a table's first row has no break before it", $"<style>p {{ margin: 0 }}</style><div style='height: 150pt'></div><div style='display: flex'><table><tr style='{Before}'><td>A</td></tr></table><div style='height: 100pt'></div></div><p>D</p>", "", "A D");
        Pages("a positioned table is not clipped", "<table style='position: relative; overflow: hidden'><tr><td>A<div style='position: absolute; top: 250pt'>B</div></td></tr></table><p>D</p>", "A D", "B");
        var many = string.Concat(Enumerable.Repeat("<div style='display: flex; flex-direction: column'>", 5)) + string.Concat(Enumerable.Repeat($"<div><p>A</p><p style='{Before}'>B</p></div>", 1100)) + string.Concat(Enumerable.Repeat("</div>", 5));
        Require(Order(many + "<p>END</p>") is { Length: 1101 } all && all[^1] == "BEND", "more items with breaks than trials in nested containers");

        // Clipped content takes no pages, and links to it still have a target; content that is not clipped keeps its own.
        var clippedBlock = Order($"<div style='height: 50pt; overflow: hidden'>{lines}<p id='x'>X</p></div><p>D</p><a href='#x'>E</a>");
        Require(clippedBlock.Length == 1 && clippedBlock[0].Contains('D') && clippedBlock[0].Contains('E'), "a clipped block: " + string.Join(" | ", clippedBlock));
        var tall = "<div style='height: 900pt'></div>";
        Pages("clipped items", $"<div style='display: flex'><div style='height: 50pt; overflow: hidden'>A{tall}</div></div><p>D</p>", "A D");
        Pages("a clipped absolute box", $"<div style='position: relative; height: 50pt; overflow: hidden'>A<div style='position: absolute'>{tall}B</div></div><p>D</p>", "A D");
        Pages("a clipped column item", $"<div style='display: flex; flex-direction: column'><div style='max-height: 50pt; overflow: hidden'>A{tall}</div><div>B</div></div>", "A B");
        Require(Order($"<div style='overflow: hidden'>A{tall}</div>").Length == 5, "an unclipped block keeps its pages");

        // Hostile input: nested containers over many pages are laid out a bounded number of times.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var long_ = string.Join("<br>", Enumerable.Range(1, 400).Select(i => $"l{i}"));
        var nestedRows = Write(string.Concat(Enumerable.Repeat("<div style='display: flex'><div>", 30)) + long_ + "<p>NESTED</p>");
        var nestedColumns = Write(string.Concat(Enumerable.Repeat("<div style='display: flex; flex-direction: column'><div>", 30)) + long_ + "<p>NESTED</p>");
        var bare = Write(string.Concat(Enumerable.Repeat("<div style='display: flex'>", 200)) + "<div>" + long_ + "</div>");
        _ = Write(string.Concat(Enumerable.Repeat("<div style='display: flex; flex-direction: column; min-height: 300pt; justify-content: center'><div style='display: flex; margin: auto 0'>", 40)) + $"<div>{long_}<p style='{Before}'>B</p></div>");
        Require(Texts(nestedRows.Pdf).Any(text => text.Contains("NESTED", StringComparison.Ordinal)) && Texts(nestedColumns.Pdf).Any(text => text.Contains("NESTED", StringComparison.Ordinal))
            && Texts(bare.Pdf).Any(text => text.Contains("l400", StringComparison.Ordinal))
            && watch.Elapsed < TimeSpan.FromSeconds(30), $"nested containers over pages: {watch.Elapsed}");
    }

    /// <summary>Phase 14b: several lines (flex-wrap, align-content), order and baseline alignment, on a 200pt square page.</summary>
    private static void WrapsFlexLines()
    {
        const string Red = "background: #f00";
        const string Blue = "background: #00f";
        const string Green = "background: #0f0";
        bool At(byte[] pdf, int x, int y, int r, int g, int b) => Page(pdf).Is(x, y, r, g, b);
        bool RedAt(byte[] pdf, int x, int y) => At(pdf, x, y, 255, 0, 0);
        bool BlueAt(byte[] pdf, int x, int y) => At(pdf, x, y, 0, 0, 255);
        bool GreenAt(byte[] pdf, int x, int y) => At(pdf, x, y, 0, 255, 0);
        bool WhiteAt(byte[] pdf, int x, int y) => At(pdf, x, y, 255, 255, 255);
        byte[] Flex(string container, string items) => Write($"<style>{Square}</style><div style='display: flex; {container}'>{items}</div>").Pdf;
        var three = $"<div style='width: 80pt; height: 10pt; {Red}'></div><div style='width: 80pt; height: 10pt; {Blue}'></div><div style='width: 80pt; height: 10pt; {Green}'></div>";

        // Two items of 80pt fit the 200pt line, the third starts the next; without wrap all three shrink onto one.
        var wrapped = Flex("flex-wrap: wrap", three);
        Require(RedAt(wrapped, 5, 5) && BlueAt(wrapped, 85, 5) && WhiteAt(wrapped, 165, 5) && GreenAt(wrapped, 5, 15) && WhiteAt(wrapped, 5, 25), "wrap");
        var single = Flex("", three);
        Require(GreenAt(single, 195, 5) && WhiteAt(single, 5, 15), "nowrap keeps one line");
        var gapped = Flex("flex-wrap: wrap; gap: 10pt 0", three);
        Require(WhiteAt(gapped, 5, 15) && GreenAt(gapped, 5, 25), "row-gap between lines");
        var reversed = Flex("flex-wrap: wrap-reverse", three);
        Require(GreenAt(reversed, 5, 5) && RedAt(reversed, 5, 15), "wrap-reverse stacks the lines upwards");

        // align-content shares a definite height among the lines; stretch (the default) grows them.
        var centered = Flex("flex-wrap: wrap; height: 100pt; align-content: center", three);
        Require(WhiteAt(centered, 5, 35) && RedAt(centered, 5, 45) && GreenAt(centered, 5, 55) && WhiteAt(centered, 5, 65), "align-content center");
        var between = Flex("flex-wrap: wrap; height: 100pt; align-content: space-between", three);
        Require(RedAt(between, 5, 5) && WhiteAt(between, 5, 50) && GreenAt(between, 5, 95), "align-content space-between");
        var grown = Flex("flex-wrap: wrap; height: 100pt", $"<div style='width: 80pt; {Red}'></div><div style='width: 80pt; {Blue}'></div><div style='width: 80pt; {Green}'></div>");
        Require(RedAt(grown, 5, 45) && GreenAt(grown, 5, 55) && GreenAt(grown, 5, 98), "align-content stretch");
        var packedLow = Flex("flex-wrap: wrap-reverse; height: 100pt; align-content: flex-start", three);
        Require(RedAt(packedLow, 5, 95) && GreenAt(packedLow, 5, 85) && WhiteAt(packedLow, 5, 50), "flex-start is the far side with wrap-reverse");
        var packedHigh = Flex("flex-wrap: wrap-reverse; height: 100pt; align-content: start", three);
        Require(GreenAt(packedHigh, 5, 5) && RedAt(packedHigh, 5, 15) && WhiteAt(packedHigh, 5, 50), "start stays at the top with wrap-reverse");
        var alignedLow = Flex("flex-wrap: wrap-reverse; height: 40pt; align-items: flex-start; align-content: stretch", three);
        Require(RedAt(alignedLow, 5, 38) && WhiteAt(alignedLow, 5, 22) && GreenAt(alignedLow, 5, 18), "align-items flex-start is the line's bottom with wrap-reverse");

        // Audit: start stays at the top of a line with wrap-reverse; align-content baseline falls back to start.
        var alignedHigh = Flex("flex-wrap: wrap-reverse; height: 40pt; align-items: start; align-content: stretch", three);
        Require(RedAt(alignedHigh, 5, 25) && WhiteAt(alignedHigh, 5, 38) && GreenAt(alignedHigh, 5, 5), "align-items start stays at the line's top with wrap-reverse");
        var baselinePacked = Flex("flex-wrap: wrap-reverse; height: 100pt; align-content: baseline", three);
        Require(GreenAt(baselinePacked, 5, 5) && RedAt(baselinePacked, 5, 15) && WhiteAt(baselinePacked, 5, 50), "align-content baseline is start");

        // Audit: with wrap-reverse the baseline-aligned items stand at the line's bottom (its cross start).
        var low = Page(Write($"<style>{Square} body {{ font-family: Helvetica }}</style><div style='display: flex; flex-wrap: wrap-reverse; align-items: baseline'><div style='align-self: flex-start; width: 20pt; height: 60pt; {Red}'></div><div style='font-size: 10pt; color: #00f'>H</div></div>").Pdf);
        Require(Enumerable.Range(0, 80).Last(y => Enumerable.Range(20, 60).Any(x => low.Is(x, y, 0, 0, 255, 120))) > 45, "baselines at the line's bottom with wrap-reverse");

        // Audit: a wrapping column's min-height wins over its max-height when it breaks the items into columns.
        var minimum = Flex("flex-direction: column; flex-wrap: wrap; min-height: 100pt; max-height: 50pt", $"<div style='width: 40pt; height: 30pt; {Red}'></div><div style='width: 40pt; height: 30pt; {Blue}'></div><div style='width: 40pt; height: 30pt; {Green}'></div>");
        Require(RedAt(minimum, 5, 5) && BlueAt(minimum, 5, 45) && GreenAt(minimum, 5, 75), "min-height wins over max-height in a wrapping column");

        // A column wraps where its height ends; the columns share the width.
        var columns = Flex("flex-direction: column; flex-wrap: wrap; height: 30pt", $"<div style='width: 40pt; height: 20pt; {Red}'></div><div style='width: 40pt; height: 20pt; {Blue}'></div>");
        Require(RedAt(columns, 5, 5) && WhiteAt(columns, 5, 25) && WhiteAt(columns, 50, 5) && BlueAt(columns, 105, 5), "a column wraps");

        // A wrapping row is as narrow as its widest item in a shrink-to-fit box.
        var cell = Write($"<style>{Square}</style><table style='width: 1pt'><tr><td><div style='display: flex; flex-wrap: wrap'>{three}</div></td></tr></table>").Pdf;
        Require(Enumerable.Range(0, 40).Any(y => BlueAt(cell, 10, y)) && !Enumerable.Range(0, 40).Any(y => BlueAt(cell, 100, y)), "a wrapping row's minimum width is its widest item's");

        // order moves the boxes; the reading order stays the document's.
        var ordered = Flex("", $"<div style='order: 2; width: 20pt; height: 10pt; {Red}'></div><div style='order: 1; width: 20pt; height: 10pt; {Blue}'></div><div style='width: 20pt; height: 10pt; {Green}'></div>");
        Require(GreenAt(ordered, 5, 5) && BlueAt(ordered, 25, 5) && RedAt(ordered, 45, 5), "order");
        var reading = Write($"<style>{Square}</style><div style='display: flex; gap: 20pt'><p style='order: 2'>Alpha</p><p style='order: 1'>Beta</p></div>").Pdf;
        var tree = Structure(reading).Tree;
        Require(tree.IndexOf("Alpha", StringComparison.Ordinal) is >= 0 and var alpha && alpha < tree.IndexOf("Beta", StringComparison.Ordinal), "order keeps the reading order: " + tree);
        var drawn = LayoutFidelityChecks.AllText(ordered);
        Require(drawn.IndexOf("1 0 0 rg", StringComparison.Ordinal) is >= 0 and var red && red < drawn.IndexOf("0 0 1 rg", StringComparison.Ordinal), "order keeps the drawing order of the document");

        // Baseline alignment: a big and a small letter stand on one baseline; the line is as high as both need.
        var letters = Page(Write($"<style>{Square} body {{ font-family: Helvetica }}</style><div style='display: flex; align-items: baseline'><div style='font-size: 40pt; color: #f00'>H</div><div style='font-size: 10pt; color: #00f'>H</div></div>").Pdf);
        int Bottom(Func<int, int, bool> ink) => Enumerable.Range(0, 80).Last(y => Enumerable.Range(0, 120).Any(x => ink(x, y)));
        Require(Math.Abs(Bottom((x, y) => letters.Is(x, y, 255, 0, 0, 120)) - Bottom((x, y) => letters.Is(x, y, 0, 0, 255, 120))) <= 1, "baseline alignment");

        // Hostile input: many wrapping items, deep wrapping nests, huge gaps.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var many = Write("<div style='display: flex; flex-wrap: wrap; gap: 1pt'>" + string.Concat(Enumerable.Range(0, 20000).Select(i => $"<i style='order: {i % 5}; width: {i % 50 + 1}pt'>x</i>")) + "</div>");
        var nested = Write(string.Concat(Enumerable.Repeat("<div style='display: flex; flex-wrap: wrap; align-items: baseline'>", 200)) + "<div>deep</div>");
        var huge = Write("<div style='display: flex; flex-wrap: wrap; flex-direction: column; height: 1e9pt; gap: 1e9pt; align-content: space-around'><div>a</div><div>b</div></div>");
        Require(Texts(many.Pdf).Count > 0 && Texts(nested.Pdf)[0].Contains("deep", StringComparison.Ordinal) && Texts(huge.Pdf).Count > 0 && watch.Elapsed < TimeSpan.FromSeconds(20),
            $"hostile wrapping input: {watch.Elapsed}");
    }

    private static void SizesPages()
    {
        const string Red = "background: #f00";
        bool RedAt(byte[] pdf, int page, int x, int y) => Page(pdf, page).Is(x, y, 255, 0, 0);
        int PageCount(byte[] pdf) => Texts(pdf).Count;

        // :first has its own paper and top margin; each page holds the height of its own page area (140pt, then 120pt each).
        var (first, firstResult) = Write($"<style>{Margined} @page :first {{ size: 300pt 200pt; margin-top: 20pt }}</style><div style='height: 300pt; {Red}'></div>");
        var one = Page(first);
        Require(one.Image.Width == 300 && one.Image.Height == 200 && Page(first, 2).Image.Width == 200, "paper per page");
        Require(PageCount(first) == 3 && RedAt(first, 1, 45, 25) && !RedAt(first, 1, 45, 15) && RedAt(first, 1, 45, 155) && !RedAt(first, 1, 45, 165)
            && RedAt(first, 2, 45, 45) && RedAt(first, 2, 45, 155) && !RedAt(first, 2, 45, 165) && RedAt(first, 3, 45, 75) && !RedAt(first, 3, 45, 85), "page areas of their own height");
        Require(firstResult.Warnings.Any(w => w.Message.Contains("wider or narrower", StringComparison.Ordinal)), "another area width is reported");

        // Mirrored margins: the flow keeps its width and moves to each page's left margin; nothing reported.
        // The page background covers the whole paper all the same.
        var (mirrored, mirroredResult) = Write($"<style>{Margined} @page :right {{ margin: 40pt 20pt 40pt 60pt }} @page :left {{ margin: 40pt 60pt 40pt 20pt }}"
            + $" html {{ background: #00f }} .bar {{ height: 10pt; {Red} }}</style><div class='bar'></div><div class='bar' style='break-before: page'></div>");
        Require(Page(mirrored).Is(5, 100, 0, 0, 255) && Page(mirrored).Is(195, 100, 0, 0, 255) && Page(mirrored, 2).Is(5, 100, 0, 0, 255) && Page(mirrored, 2).Is(195, 100, 0, 0, 255),
            "background over the whole paper");
        Require(RedAt(mirrored, 1, 62, 45) && RedAt(mirrored, 1, 178, 45) && !RedAt(mirrored, 1, 58, 45) && !RedAt(mirrored, 1, 182, 45), "right page: left margin 60pt");
        Require(RedAt(mirrored, 2, 22, 45) && RedAt(mirrored, 2, 138, 45) && !RedAt(mirrored, 2, 18, 45) && !RedAt(mirrored, 2, 142, 45), "left page: left margin 20pt");
        Require(!mirroredResult.Warnings.Any(w => w.Message.Contains("wider or narrower", StringComparison.Ordinal)), "same width, no warning");

        // A named page has the paper of its rule, the page after it that of the rules without a name; the margin boxes follow the paper.
        var named = Write($"<style>{Margined} @page wide {{ size: 300pt 150pt }} @page {{ @top-right-corner {{ content: ''; {Red} }} }} .w {{ page: wide }}</style>"
            + "<p>one</p><p class='w'>two</p><p>three</p>").Pdf;
        Require(PageCount(named) == 3 && Page(named, 2).Image.Width == 300 && Page(named, 2).Image.Height == 150 && Page(named, 3).Image.Width == 200, "named paper");
        Require(RedAt(named, 1, 180, 20) && RedAt(named, 2, 280, 20) && !RedAt(named, 2, 180, 20) && RedAt(named, 3, 180, 20), "margin boxes on each paper");

        // A float that reaches onto the next page keeps that page's paper: the named page starts after it.
        var floated = Write($"<style>{Margined} @page wide {{ size: 300pt 150pt }} .w {{ page: wide }}</style>"
            + $"<div style='float: left; width: 10pt; height: 200pt; {Red}'></div><p>one</p><p class='w'>two</p>").Pdf;
        var floatedTexts = Texts(floated);
        Require(floatedTexts.Count == 3 && Page(floated, 2).Image.Width == 200 && RedAt(floated, 2, 45, 45) && floatedTexts[2].Contains("two", StringComparison.Ordinal)
            && Page(floated, 3).Image.Width == 300, string.Join(" | ", floatedTexts));

        // A named page of another width lays its content out in its own area; the page after it has the first width again.
        var (wide, wideResult) = Write($"<style>{Margined} @page wide {{ size: 300pt 200pt }} .w {{ page: wide }} .bar {{ height: 10pt; {Red} }}</style>"
            + "<div class='bar'></div><div class='w'><div class='bar'></div></div><div class='bar' style='break-before: page'></div>");
        Require(PageCount(wide) == 3 && RedAt(wide, 1, 158, 45) && !RedAt(wide, 1, 162, 45) && RedAt(wide, 2, 258, 45) && !RedAt(wide, 2, 262, 45)
            && RedAt(wide, 3, 158, 45) && !RedAt(wide, 3, 162, 45), "each part in the width of its page");
        Require(!wideResult.Warnings.Any(w => w.Message.Contains("wider or narrower", StringComparison.Ordinal)), "named width, no warning");

        // A box around the split point comes in each part: its sides on every page, its top border on the first, its bottom border on the last.
        var framed = Write($"<style>{Margined} @page wide {{ size: 300pt 200pt }} .w {{ page: wide; height: 20pt }} section {{ border: 2pt solid #00f }}</style>"
            + "<section id='s'><p>one</p><div class='w'></div><p>three</p></section>").Pdf;
        bool BlueAt(int page, int x, int y) => Page(framed, page).Is(x, y, 0, 0, 255);
        bool BlueIn(int page, int x, int from, int to) => Enumerable.Range(from, to - from).Any(y => BlueAt(page, x, y));
        Require(PageCount(framed) == 3 && BlueAt(1, 100, 41) && BlueAt(1, 41, 60) && BlueAt(1, 159, 60) && !BlueIn(1, 100, 45, 160), "first part: top border, no bottom border");
        Require(BlueAt(2, 41, 50) && BlueAt(2, 259, 50) && !BlueIn(2, 100, 40, 160), "middle part: sides in the wide area only");
        Require(BlueAt(3, 41, 45) && BlueAt(3, 159, 45) && !BlueAt(3, 100, 41) && BlueIn(3, 100, 45, 100) && !BlueIn(3, 259, 40, 160), "last part: bottom border");

        // An ancestor with its own page name: the wide part still takes the width of the wide page.
        var (nested, nestedResult) = Write($"<style>{Margined} @page wide {{ size: 300pt 200pt }} .w {{ page: wide }} .bar {{ height: 10pt; {Red} }}</style>"
            + "<div style='page: x'><div class='bar'></div><div class='w'><div class='bar'></div></div><div class='bar'></div></div>");
        Require(PageCount(nested) == 3 && RedAt(nested, 2, 258, 45) && RedAt(nested, 3, 158, 45) && !RedAt(nested, 3, 162, 45)
            && !nestedResult.Warnings.Any(w => w.Message.Contains("wider or narrower", StringComparison.Ordinal)), "ancestor with a page name");

        // A box split twice: its middle part starts at the top of its page too.
        var twice = Write($"<style>{Margined} @page wide {{ size: 300pt 200pt }} .w {{ page: wide; height: 20pt }} section {{ border: 2pt solid #00f }} .m {{ margin-top: 20pt }}</style>"
            + "<section><p>a</p><div class='w'></div><p class='m'>b</p><div class='w'></div><p class='m'>c</p></section>").Pdf;
        Require(PageCount(twice) == 5 && Page(twice, 3).Is(41, 45, 0, 0, 255) && Page(twice, 3).Is(159, 45, 0, 0, 255), "middle part from the top of its page");

        // A fixed box keeps its place to the top of each page's area.
        var fixedBox = Write($"<style>{Margined} @page :first {{ margin-top: 20pt }} .f {{ position: fixed; top: 0; left: 0; width: 10pt; height: 10pt; {Red} }}</style>"
            + "<div class='f'></div><p>a</p><p style='break-before: page'>b</p>").Pdf;
        Require(RedAt(fixedBox, 1, 45, 25) && !RedAt(fixedBox, 1, 45, 45) && RedAt(fixedBox, 2, 45, 45) && !RedAt(fixedBox, 2, 45, 25), "fixed box on pages with other margins");
    }

    private static void ResistsHostileMarginBoxes()
    {
        // Broken rules, unknown selectors and functions, bad escapes and unclosed blocks are reported or ignored.
        foreach (var css in new[]
        {
            "@page { @top-center { content: 'a",
            "@page :nth(2) { @top-center { content: 'x' } } @page ::first {} @page a b {} @page :left:right { @top-left { content: 'never' } }",
            "@page { @top-center { content: counter(chapter) string(title) attr(x) counters(a, '.') '\\110000\\D800\\0' } @foo { content: 'x' } }",
            "@page { @top-center { content: counter(page, unknown-style) counter(page, none) counter(page, lower-roman) } @page { } }",
            "@page { background: red; @bottom-center { content: ''; margin: -500pt; padding: 1e9pt; border: 1e9pt solid red } }",
            "@page { @left-top { content: 'x'; font-size: 1e9pt } @right-bottom { content: 'y'; line-height: 1e9 } }",
        })
        {
            var (pdf, _) = Write($"<style>{Margined} {css}</style><p>x</p>");
            Require(Texts(pdf).Count >= 1 && !Texts(pdf)[0].Contains("never", StringComparison.Ordinal), css);
        }

        // Many pages with a different counter on each, and many rules: bounded time.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var rules = string.Concat(Enumerable.Range(0, 2000).Select(i => $"@page p{i} {{ @top-left {{ content: '{i}' }} }} "));
        var many = Write($"<style>{Margined} {rules} @page {{ @top-center {{ content: counter(page) ' / ' counter(pages) }} @bottom-center {{ content: 'static' }} }} p {{ break-after: page; margin: 0 }}</style>"
            + string.Concat(Enumerable.Range(0, 1000).Select(i => $"<p style='page: p{i % 3000}'>{i}</p>"))).Pdf;
        var all = Texts(many);
        Require(all.Count == 1000 && all[999].Contains("1000 / 1000", StringComparison.Ordinal) && all[5].Contains('5'), "many pages");
        Require(watch.Elapsed < TimeSpan.FromSeconds(30), $"many pages took {watch.Elapsed}");
    }

    private static void KeepsMarginBoxAuditCases()
    {
        // Border, padding and width of the page context belong to the page box, not to its margin boxes.
        var context = Page(Write($"<style>{Margined} @page {{ border: 3pt solid red; padding: 20pt; width: 50pt; @top-center {{ content: 'X'; font-size: 10pt }} }}</style><p>x</p>").Pdf);
        Require(!Enumerable.Range(0, 200).Any(x => context.Is(x, 1, 255, 0, 0, 60)) && Dark(context, 95, 105, 10, 30), "page-context border, padding and width stay off the margin boxes");

        // A named first child inside a padded wrapper names the first page; no blank page before it.
        var cover = Texts(Write($"<style>{Margined} body {{ padding: 20px; border-top: 2px solid }} @page cover {{ @top-center {{ content: 'cover' }} }} .c {{ page: cover }}</style><section class='c'><p>Cover</p></section><p>body</p>"
            + "<table style='margin-top: 30pt'><caption style='page: cap'>Cap</caption><tr><td>t</td></tr></table>").Pdf);
        Require(cover.Count == 3 && cover[0].Contains("cover", StringComparison.Ordinal) && cover[0].Contains("Cover", StringComparison.Ordinal) && cover[2].Contains("Cap", StringComparison.Ordinal) && cover[2].Contains('t'), string.Join(" | ", cover));

        // An at-rule without a block ends at its semicolon; the margin box after it stays.
        var recovered = Texts(Write($"<style>{Margined} @page {{ @top-left; @bottom-center {{ content: 'B' }} @top-center {{ content: 'T' }} }}</style><p>x</p>").Pdf);
        Require(recovered[0].Contains('B') && recovered[0].Contains('T'), recovered[0]);

        // !important wins over a more specific rule; a backslash at the end of the input is dropped.
        var important = Write($"<style>{Margined} @page {{ @top-center {{ content: 'A' !important }} }} @page :first {{ @top-center {{ content: 'B' }} @bottom-center {{ content: 'q\\ }} }}</style><p>x</p>");
        var texts = Texts(important.Pdf);
        Require(texts[0].Contains('A') && !texts[0].Contains('B') && texts[0].Contains('q') && !texts[0].Contains('\\') && !important.Result.Warnings.Any(w => w.Message.Contains("important", StringComparison.Ordinal)), texts[0]);
    }

    /// <summary>
    /// The structure tree as text: each element's role with its kids in brackets, marked content as its text in quotes,
    /// an annotation as OBJR; and the number of text operators drawn outside both marked content and artifacts.
    /// </summary>
    private static (string Tree, int Untagged) Structure(byte[] pdf)
    {
        var file = PdfFile.Load(pdf);
        var catalog = file.Dictionary(file.Trailer.Get("Root"))!;
        var pageObjects = new List<int>();
        var pending = new Stack<PdfValue>();
        pending.Push(catalog.Get("Pages")!);
        while (pending.TryPop(out var node))
        {
            var dictionary = file.Dictionary(node)!;
            if (file.Name(dictionary.Get("Type")) == "Pages")
            {
                foreach (var kid in file.Array(dictionary.Get("Kids"))!.Items.Reverse())
                {
                    pending.Push(kid);
                }
            }
            else
            {
                pageObjects.Add(((PdfReference)node).ObjectNumber);
            }
        }

        var texts = new Dictionary<(int Page, long Mcid), string>();
        var untagged = 0;
        foreach (var page in pageObjects)
        {
            var dictionary = file.Dictionary(file.GetObject(page))!;
            var contents = file.Resolve(dictionary.Get("Contents"));
            var streams = contents is PdfArray array ? array.Items : [contents];
            var content = string.Concat(streams.Select(stream => System.Text.Encoding.Latin1.GetString(file.DecodeStream(file.GetStream(stream)!))));
            var stack = new Stack<long?>();
            foreach (System.Text.RegularExpressions.Match token in System.Text.RegularExpressions.Regex.Matches(content,
                @"/\w+\s*<<\s*/MCID\s+(\d+)\s*>>\s*BDC|/\w+\s+BMC|\bEMC\b|\((?:\\.|[^\\)])*\)\s*Tj|\[[^\]]*\]\s*TJ|<[0-9A-Fa-f\s]*>\s*Tj|(?<=\s)(?:f\*?|S|B\*?|b\*?|Do)(?=\s)"))
            {
                var value = token.Value;
                if (value.EndsWith("BDC", StringComparison.Ordinal))
                {
                    stack.Push(long.Parse(token.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (value.EndsWith("BMC", StringComparison.Ordinal))
                {
                    stack.Push(null);
                }
                else if (value == "EMC")
                {
                    stack.TryPop(out _);
                }
                else if (stack.Count == 0)
                {
                    untagged++;
                }
                else if (!value.EndsWith("Tj", StringComparison.Ordinal) && !value.EndsWith("TJ", StringComparison.Ordinal))
                {
                    // A painting inside marked content or an artifact.
                }
                else if (stack.All(item => item is not null))
                {
                    var text = string.Concat(System.Text.RegularExpressions.Regex.Matches(value, @"\((?:\\.|[^\\)])*\)").Select(literal => System.Text.RegularExpressions.Regex.Unescape(literal.Value[1..^1].Replace("\\(", "(").Replace("\\)", ")"))));
                    texts[(page, stack.Peek()!.Value)] = texts.GetValueOrDefault((page, stack.Peek()!.Value), "") + text;
                }
            }
        }

        var tree = new System.Text.StringBuilder();
        void Element(PdfValue value, int page)
        {
            var element = file.Dictionary(value)!;
            page = element.Get("Pg") is PdfReference pg ? pg.ObjectNumber : page;
            tree.Append(file.Name(element.Get("S")));
            if (file.Dictionary(element.Get("A")) is { } attributes && file.Name(attributes.Get("Scope")) is { } scope)
            {
                tree.Append('(').Append(scope).Append(')');
            }
            if (element.Get("Alt") is PdfString alt)
            {
                tree.Append('{').Append(System.Text.Encoding.Latin1.GetString(alt.Bytes)).Append('}');
            }

            var k = file.Resolve(element.Get("K"));
            var kids = k is PdfArray list ? list.Items : k is PdfNull ? [] : [element.Get("K")!];
            tree.Append('[');
            foreach (var kid in kids)
            {
                var resolved = file.Resolve(kid);
                if (resolved is PdfInteger mcid)
                {
                    tree.Append('\'').Append(texts.GetValueOrDefault((page, mcid.Value))).Append('\'');
                }
                else if (resolved is PdfDictionary dictionary && file.Name(dictionary.Get("Type")) is "MCR" or "OBJR")
                {
                    if (file.Name(dictionary.Get("Type")) == "OBJR")
                    {
                        tree.Append("OBJR");
                    }
                    else
                    {
                        var mcrPage = dictionary.Get("Pg") is PdfReference mp ? mp.ObjectNumber : page;
                        tree.Append('\'').Append(texts.GetValueOrDefault((mcrPage, file.Integer(dictionary.Get("MCID")) ?? -1))).Append("'@").Append(pageObjects.IndexOf(mcrPage) + 1);
                    }
                }
                else
                {
                    Element(kid, page);
                }

                tree.Append(' ');
            }

            tree.Append(']');
        }

        // Every link annotation is part of the structure.
        foreach (var page in pageObjects)
        {
            foreach (var annotation in file.Array(file.Dictionary(file.GetObject(page))!.Get("Annots"))?.Items ?? [])
            {
                untagged += file.Dictionary(annotation)!.Get("StructParent") is null ? 1 : 0;
            }
        }

        var root = file.Dictionary(catalog.Get("StructTreeRoot"))!;
        Element(file.Array(root.Get("K"))!.Items[0], 0);
        return (System.Text.RegularExpressions.Regex.Replace(tree.ToString(), @" \]", "]"), untagged);
    }

    /// <summary>Phase 11a: the PDF/UA claim of the PDF options reaches the CSS layout, with its checks.</summary>
    private static void ClaimsPdfUA()
    {
        const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
        var options = new HtmlPdfOptions { Pdf = new PdfWriteOptions { PdfUA = true, Fonts = new Dictionary<string, byte[]> { ["Times New Roman"] = PdfAChecks.Font() } } };
        string[] Warnings(WriteResult result) => result.Warnings.Select(warning => warning.Message).Where(message => message.StartsWith("PDF/UA", StringComparison.Ordinal)).ToArray();

        var (pdf, result) = Write($"<html lang='en'><template><title>T</title></template><svg><title>Icon</title></svg><math><title>M</title></math><title>Report</title><p>Hello</p><img alt='dot' src='{Png}'><img alt='' src='{Png}'>", options);
        Require(System.Text.Encoding.Latin1.GetString(pdf).Contains("<pdfuaid:part>1</pdfuaid:part>", StringComparison.Ordinal), "the CSS layout claims PDF/UA.");
        Require(System.Text.Encoding.Latin1.GetString(pdf).Contains("(Report)", StringComparison.Ordinal), "the title without <head> is the document title, not one of SVG, MathML or a template.");
        Require(System.Text.Encoding.Latin1.GetString(Write("<body><p>Hello</p><title>Late</title></body>", options).Pdf).Contains("(Late)", StringComparison.Ordinal), "a title in the body counts.");
        Require(Warnings(result).Length == 0, "a title, alternative text and a decorative image give no warning: " + string.Join(" | ", Warnings(result)));

        // Without the fonts the standard fonts are drawn and the claim is left out.
        var (standard, standardResult) = Write("<html lang='en'><title>T</title><p>Hello</p>", new HtmlPdfOptions { Pdf = new PdfWriteOptions { PdfUA = true } });
        Require(!System.Text.Encoding.Latin1.GetString(standard).Contains("pdfuaid", StringComparison.Ordinal)
            && Warnings(standardResult).Any(warning => warning.Contains("does not claim PDF/UA", StringComparison.Ordinal)), "standard fonts: no claim, a warning.");

        var (_, missing) = Write($"<p>Hello</p><img src='{Png}'>", options);
        Require(Warnings(missing).Any(warning => warning.Contains("no title", StringComparison.Ordinal)) && Warnings(missing).Any(warning => warning.Contains("alternative text", StringComparison.Ordinal)) && Warnings(missing).Any(warning => warning.Contains("no language", StringComparison.Ordinal)), "a missing title, language and alt are reported: " + string.Join(" | ", Warnings(missing)));
    }

    private static void TagsThePdf()
    {
        const string Png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

        // Headings, paragraphs, a link with its annotation, lists with labels and bodies, tables, figures; decorations are artifacts.
        var (tree, untagged) = Structure(Write($"<style>{Margined} @page {{ @bottom-center {{ content: counter(page) }} }}</style><h1>Title</h1><p>Intro <a href='https://example.com/'>link</a> end.</p>"
            + $"<ol><li>One</li></ol><table><thead><tr><th>H</th></tr></thead><tr><td>c</td></tr></table><img alt='dot' src='{Png}'><p><img alt='' src='{Png}'>x</p>").Pdf);
        Require(tree == "Document[H1['Title'] P['Intro ' Link['link' OBJR] ' end.'] L[LI[Lbl['1. '] LBody['One']]] Table[THead[TR[TH(Column)['H']]] TBody[TR[TD['c']]]] P[Figure{dot}['']] P['x']]" && untagged == 0, tree);

        // The kids follow the document, not the painting: an absolute box painted last, a float painted before the text.
        var (order, _) = Structure(Write($"<style>{Margined}</style><p>first</p><div style='position: absolute; top: 0; z-index: 5'>abs</div><p>second <span style='float: right'>float</span> text</p>").Pdf);
        Require(order == "Document[P['first'] P['abs'] P['second text' P['float']]]", order);

        // A paragraph over two pages: one element, its second part marked on the second page.
        var (split, _) = Structure(Write($"<style>{Margined} p {{ orphans: 1; widows: 1; margin: 0; line-height: 50pt; width: 10pt }}</style><p>one two three four</p>", null).Pdf);
        Require(split.Contains("'@2", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.Matches(split, @"\bP\[").Count == 1, split);

        // A header repeated on every page and a fixed box are tagged once; margin boxes are artifacts.
        var rows = string.Concat(Enumerable.Range(0, 30).Select(i => $"<tr><td>r{i}</td></tr>"));
        var (repeated, repeatedUntagged) = Structure(Write($"<style>{Margined} @page {{ @top-center {{ content: 'head' }} }}</style><div style='position: fixed; top: 0'>fixed</div><table><thead><tr><th>H</th></tr></thead>{rows}</table>").Pdf);
        Require(Texts(Write($"<style>{Margined}</style><table><thead><tr><th>H</th></tr></thead>{rows}</table>").Pdf).Count > 2 && System.Text.RegularExpressions.Regex.Matches(repeated, "'H'").Count == 1 && System.Text.RegularExpressions.Regex.Matches(repeated, "'fixed'").Count == 1
            && !repeated.Contains("head'", StringComparison.Ordinal) && repeatedUntagged == 0, repeated);
    }

    private static void ResistsHostileTagging()
    {
        // Deep nesting and many links: the tree is made without recursion over the depth, in bounded time.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var deep = Structure(Write(string.Concat(Enumerable.Repeat("<div>", 240)) + "x" + string.Concat(Enumerable.Repeat("</div>", 240))).Pdf);
        Require(deep.Tree.Contains("'x'", StringComparison.Ordinal) && deep.Untagged == 0, "deep nesting");
        var links = Structure(Write(string.Concat(Enumerable.Range(0, 3000).Select(i => $"<a href='https://example.com/{i}'>l{i}</a> "))).Pdf);
        Require(System.Text.RegularExpressions.Regex.Matches(links.Tree, "OBJR").Count == 3000 && links.Untagged == 0, "many links");
        Require(watch.Elapsed < TimeSpan.FromSeconds(30), $"tagging took {watch.Elapsed}");
    }

    private static void KeepsTaggingAuditCases()
    {
        // Underlines, line-throughs and inline backgrounds are artifacts, not untagged paintings.
        var decorated = Structure(Write($"<style>{Margined}</style><p><u>u</u> <s>s</s> <span style='background: #0f0'>b</span> <a href='https://example.com/'>l</a></p>").Pdf);
        Require(decorated.Untagged == 0, decorated.Tree);

        // A link in a repeated header, a fixed box and a margin box: every annotation has its structure parent.
        var rows = string.Concat(Enumerable.Range(0, 30).Select(i => $"<tr><td>r{i}</td></tr>"));
        var repeated = Structure(Write($"<style>{Margined} @page {{ @top-center {{ content: 'x' }} }}</style><div style='position: fixed; top: 0'><a href='https://example.com/f'>f</a></div>"
            + $"<table><thead><tr><th><a href='https://example.com/h'>h</a></th></tr></thead>{rows}</table>").Pdf);
        Require(repeated.Untagged == 0 && System.Text.RegularExpressions.Regex.Matches(repeated.Tree, "'h'").Count == 1, repeated.Tree);

        // A link split by a block has an element in each paragraph, in reading order; a link inside another stands inside it.
        var split = Structure(Write($"<style>{Margined}</style><div>pre <a href='https://u/'>in <div>blk</div> post</a> after</div>").Pdf).Tree;
        Require(split == "Document[Div[P['pre ' Link['in' OBJR]] P['blk'] P[Link['post' OBJR] ' after']]]", split);
        var nested = Structure(Write($"<style>{Margined}</style><p>o <a href='https://a/'>outer <a href='https://b/'>inner</a> tail</a></p>").Pdf).Tree;
        Require(nested == "Document[P['o ' Link['outer ' Link['inner' OBJR] ' tail' OBJR]]]", nested);

        // Row groups in the order the table lays them out, whatever their order in the source; header cells with a scope.
        var groups = Structure(Write($"<style>{Margined}</style><table><tbody><tr><th>b</th></tr></tbody><tfoot><tr><td>f</td></tr></tfoot><thead><tr><th>h</th></tr></thead></table>").Pdf).Tree;
        Require(groups == "Document[Table[THead[TR[TH(Column)['h']]] TBody[TR[TH(Row)['b']]] TFoot[TR[TD['f']]]]]", groups);

        // The language of <html lang> is the document's.
        var file = PdfFile.Load(Write("<html lang='de-DE'><body><p>x</p></body></html>").Pdf);
        Require(file.Dictionary(file.Trailer.Get("Root"))!.Get("Lang") is PdfString lang && System.Text.Encoding.Latin1.GetString(lang.Bytes).Contains("de-DE", StringComparison.Ordinal), "language");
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
