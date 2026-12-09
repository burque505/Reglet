using System.Globalization;
using System.Text;
using Reglet;

/// <summary>HTML as a format (ADR-0032): reader subset, security, writer, round trip, conversion.</summary>
internal static class HtmlChecks
{
    internal static int Run()
    {
        try
        {
            ReadsStructure();
            ReadsEntitiesAndEncodings();
            IsSafe();
            WriterKeepsCssClosed();
            ReadsTables();
            ReadsStylesheets();
            KeepsAuditCases();
            ReadsMarginsAndTableLayout();
            WritesXhtml();
            ReadsAndWritesFormFields();
            ReadsPageFields();
            WritesAndRoundTrips();
            ConvertsToOtherFormats();
            Console.WriteLine("HTML: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("HTML: " + exception);
            return 1;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void WriterKeepsCssClosed()
    {
        // ' and ; were removed from a font name, but browsers decode &#39 and &#59 in the attribute: the name could
        // add any declaration (position:fixed, url() of a foreign server).
        var family = "x&#39&#59background-image:url(https://attacker.example/t)&#59position:fixed&#59x:&#39";
        var document = new PortableDocument(new DocumentMetadata(), new Section(new Paragraph(new TextRun("hello") { FontFamily = family })));
        using var output = new MemoryStream();
        new HtmlDocumentWriter().WriteAsync(document, output).GetAwaiter().GetResult();
        var html = Encoding.UTF8.GetString(output.ToArray());
        var style = html[(html.IndexOf("style=\"", StringComparison.Ordinal) + 7)..];
        style = System.Net.WebUtility.HtmlDecode(style[..style.IndexOf('"')]);
        Require(System.Text.RegularExpressions.Regex.IsMatch(style, "^font-family:'[A-Za-z0-9 ._-]*';$"),
            "HTML: a font name cannot end the CSS string: " + style);
        Require(!html.Contains("&#39&", StringComparison.Ordinal) && !html.Contains("&#59", StringComparison.Ordinal), "HTML: no unterminated character reference in a style: " + html);
    }

    private static ReadResult Read(string html, Encoding? encoding = null)
        => new HtmlDocumentReader().Read(new MemoryStream((encoding ?? new UTF8Encoding(false)).GetBytes(html)));

    private static IReadOnlyList<Block> Blocks(ReadResult result) => result.Document.Sections[0].Blocks;

    private static string Text(Paragraph paragraph) => string.Concat(paragraph.Inlines.OfType<TextRun>().Select(run => run.Text));

    private static void ReadsStructure()
    {
        var result = Read("<html><head><title>Title</title><style>p{color:red}</style></head><body><h1>Head</h1><p>One <b>bold</b> and <i>slanted</i><br>Line<p>Two <a href=\"https://example.org\">Link</a>"
            + "<ul><li>a<ul><li>b</li></ul></li><li>c</ol></body></html>");
        var blocks = Blocks(result);
        Require(result.Document.Metadata.Title == "Title", "title");
        Require(blocks[0] is Heading { Level: HeadingLevel.Level1 }, "heading");
        var first = (Paragraph)blocks[1];
        Require(Text(first) == "One bold and slanted\nLine", "text: " + Text(first));
        Require(first.Inlines.OfType<TextRun>().Any(run => run.Bold == true && run.Text == "bold"), "bold");
        Require(first.Inlines.OfType<TextRun>().Any(run => run.Italic == true), "italic");
        Require(((Paragraph)blocks[2]).Inlines.OfType<Hyperlink>().Single().Target == "https://example.org", "link");
        var list = (ListBlock)blocks[3];
        Require(list.Items.Count == 2 && list.Items[0].Blocks.OfType<ListBlock>().Count() == 1, "nested list");
        Require(!result.Document.Sections[0].Blocks.OfType<Paragraph>().Any(p => Text(p).Contains("color:red", StringComparison.Ordinal)), "style dropped");
        var styled = Blocks(Read("<p style=\"text-align:center\"><span style=\"color:#ff0000;font-size:14pt\">Rot</span></p>"));
        var run = (TextRun)((Paragraph)styled[0]).Inlines[0];
        Require(((Paragraph)styled[0]).Style.Alignment == TextAlignment.Center && run.Color is { Red: 255 } && run.FontSize?.Points == 14, "css subset");
    }

    private static void ReadsEntitiesAndEncodings()
    {
        Require(Text((Paragraph)Blocks(Read("<p>a &amp; b &lt; &#65;&#x42; &auml; &euro; &bogus;</p>"))[0]) == "a & b < AB ä € &bogus;", "entities");
        var latin = Read("<meta charset=\"iso-8859-1\"><p>Crème brûlée</p>", Encoding.Latin1);
        Require(Text((Paragraph)Blocks(latin)[0]) == "Crème brûlée", "latin1");
        var bom = Read("﻿<p>Ü</p>", new UTF8Encoding(true));
        Require(Text((Paragraph)Blocks(bom)[0]) == "Ü", "bom");
        Require(Text((Paragraph)Blocks(Read("<p>a\n   b\t c</p>"))[0]) == "a b c", "whitespace");
    }

    private static void IsSafe()
    {
        var result = Read("<p onclick=\"x()\">T<script>alert(1)</script><a href=\"javascript:alert(1)\">bad</a><img src=\"http://example.org/a.png\" alt=\"Picture\"><iframe src=\"x\"></iframe></p>");
        var paragraph = (Paragraph)Blocks(result)[0];
        Require(!paragraph.Inlines.OfType<Hyperlink>().Any(), "javascript link dropped");
        Require(Text(paragraph).Contains("bad", StringComparison.Ordinal) && Text(paragraph).Contains("Picture", StringComparison.Ordinal), "text kept");
        Require(!Text(paragraph).Contains("alert", StringComparison.Ordinal), "script dropped");
        Require(result.Warnings.Count >= 2, "warnings");
        var deep = Read(string.Concat(Enumerable.Repeat("<div>", 5000)) + "deep");
        Require(Blocks(deep).Count >= 1, "deep nesting survives");
        var image = Blocks(Read("<img src=\"data:image/png;base64," + Convert.ToBase64String(Png()) + "\" alt=\"x\">"));
        Require(image.OfType<ImageBlock>().Count() == 1, "data uri image");
    }

    private static byte[] Png() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    /// <summary>What the audit of the whole repository found.</summary>
    private static void KeepsAuditCases()
    {
        // At-rules without a block are skipped one by one without cutting out the text up to the next brace each time.
        var atRules = "<style>" + string.Concat(Enumerable.Repeat("@a;", 20_000)) + "p{font-weight:bold}</style><p>x";
        var before = GC.GetAllocatedBytesForCurrentThread();
        var bold = Read(atRules);
        Require(GC.GetAllocatedBytesForCurrentThread() - before < 100 << 20, "At-rules without a block are not quadratic.");
        Require(Blocks(bold).OfType<Paragraph>().Single().Inlines.OfType<TextRun>().Single().Bold == true, "The rule after at-rules without a block applies.");
        var stray = Read("<style>;@import url(x); ; @charset \"a\";p{font-weight:bold}</style><p>x");
        Require(Blocks(stray).OfType<Paragraph>().Single().Inlines.OfType<TextRun>().Single().Bold == true, "Stray semicolons and at-rules before a rule are skipped.");

        // The work limit counts the classes of a compound: each is looked up for every element.
        var classes = "<style>" + string.Concat(Enumerable.Repeat(string.Concat(Enumerable.Repeat(".a", 2_500)) + ".zz{color:red}\n", 100)) + "</style>" + string.Concat(Enumerable.Repeat("<p class=a>x", 100));
        Require(Read(classes).Warnings.Any(warning => warning.Message.Contains("stylesheet is too large", StringComparison.Ordinal)), "A sheet of long class compounds counts against the work limit.");

        // Values that the model refuses are left out instead of ending the read with an argument error.
        Require(Text(Blocks(Read("<p><a href=' '>x</a></p>")).OfType<Paragraph>().Single()) == "x", "A link to nothing but a space stays text.");
        var huge = Read("<div style='position:relative;height:100pt'><div style='position:absolute;left:1e308pt;width:1e308pt;height:10pt;border:1pt solid red'>x</div></div>");
        Require(huge.Warnings.Any(warning => warning.Message.Contains("positioned area", StringComparison.Ordinal)), "A positioned area of no finite width is left out.");

        // Warnings do not carry what the file says: many different values give one warning.
        var fields = Read("<input type=t1><input type=t2><img src='data:image/x-a,x'><img src='data:image/x-b,x'><meta charset=x-c>").Warnings.Select(warning => warning.Message).ToList();
        Require(fields.Count(message => message.Contains("form field", StringComparison.Ordinal)) == 1 && fields.Count(message => message.Contains("an image of a type", StringComparison.Ordinal)) == 1
            && !fields.Any(message => message.Contains("t1", StringComparison.Ordinal) || message.Contains("x-", StringComparison.Ordinal)), "Warnings name no values of the file: " + string.Join(" | ", fields));
        // The same warning is added once, also to a list that already holds it.
        var list = new List<ReadWarning> { new("a") };
        foreach (var message in new[] { "a", "b", "b" })
        {
            ReaderGuard.Warn(list, message);
        }

        Require(list.Select(warning => warning.Message).SequenceEqual(["a", "b"]), "A warning is added once.");
    }

    private static void ReadsStylesheets()
    {
        // ADR-0049: rules of <style> by type, class, id, compound and descendant; specificity, then order; the style attribute wins.
        const string html = """
            <html><head><style type="text/css">
            /* comment */
            html { font-size: 10px }
            @media screen { td { font-size: 30px } }
            @media print { td.name { font-weight: bold } }
            h1 { margin: 0; font-size: 1.7em }
            .wide { width: 60% }
            table.data td.wide { color: #ff0000 }
            #x { font-style: italic }
            td { color: #0000ff }
            p:hover, p { text-align: right }
            div > p { text-decoration: underline }
            @page { margin: 1cm }
            </style></head><body>
            <h1>Title</h1>
            <table class="data"><tr><td class="name wide">Label<td id="x" style="color:#00ff00">Value</table>
            <div><p>child</p><section><p>grandchild</p></section></div>
            </body></html>
            """;
        var result = Read(html);
        var blocks = Blocks(result);
        var title = (TextRun)((Heading)blocks[0]).Inlines[0];
        Require(title.FontSize?.Points == 12.75, "h1 1.7em of html 10px: " + title.FontSize);
        var table = (TableBlock)blocks[1];
        Require(table.ColumnWidthPercents is [60, 40], "a class gives the width: " + string.Join(",", table.ColumnWidthPercents ?? []));
        var label = (TextRun)((Paragraph)table.Rows[0].Cells[0].Blocks[0]).Inlines[0];
        Require(label.Bold == true && label.FontSize?.Points == 7.5, "td.name in @media print is bold, @media screen is left out: " + label.Bold + " " + label.FontSize);
        Require(label.Color == new Color(255, 0, 0), "the more specific rule wins over the later one: " + label.Color);
        var value = (TextRun)((Paragraph)table.Rows[0].Cells[1].Blocks[0]).Inlines[0];
        Require(value.Italic == true && value.Color == new Color(0, 255, 0), "an id matches; the style attribute wins: " + value.Color);
        var child = (Paragraph)blocks[2];
        var grandchild = (Paragraph)blocks[3];
        Require(child.Style.Alignment == TextAlignment.Right, "a selector list with an unsupported selector keeps the others");
        Require(((TextRun)child.Inlines[0]).Underline == true && ((TextRun)grandchild.Inlines[0]).Underline != true, "> matches a child, not a grandchild");
        Require(result.Warnings.Any(warning => warning.Message.Contains("pseudo-classes", StringComparison.Ordinal)), "an unsupported selector is reported");
        var pre = (Paragraph)Blocks(Read("<pre>a<style>p{color:red}</style>b</pre>"))[0];
        Require(Text(pre) == "ab", "a stylesheet in pre is not its text: " + Text(pre));

        // A stray ";" between rules does not swallow the next one; a <style media="screen"> is left out.
        var stray = (Paragraph)Blocks(Read("<style>p{color:#ff0000}; p{font-weight:bold}</style><style media=\"screen\">p{font-style:italic}</style><p>x"))[0];
        Require(((TextRun)stray.Inlines[0]).Bold == true && ((TextRun)stray.Inlines[0]).Italic != true, "stray semicolon, screen-only style element");

        // Review: each ancestor search is remembered, so a long descendant selector on a deep tree that never matches is quick.
        var deep = "<style>z * * * * * * * * * * * {color:#ff0000}</style>" + string.Concat(Enumerable.Repeat("<div>", 250)) + "x";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Read(deep);
        Require(watch.Elapsed < TimeSpan.FromSeconds(2), "a long selector on a deep tree: " + watch.Elapsed);
        var huge = Read("<style>" + string.Concat(Enumerable.Repeat("p{color:#ff0000}", 20_000)) + "</style>" + string.Concat(Enumerable.Repeat("<p>x</p>", 2_000)));
        Require(huge.Warnings.Any(warning => warning.Message.Contains("too large", StringComparison.Ordinal)), "rules times elements past the limit leave the stylesheet out");

        // Crafted sheets read quickly (review of the Java port): a sheet without ";" (the search for one ran to its end for
        // every rule), a long class attribute (split again for every rule), many declarations on many elements (copied into
        // every style until the memory ran out).
        static void Quick(string html, string what, bool tooLarge = false)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var result = Read(html);
            Require(started.Elapsed < TimeSpan.FromSeconds(2), what + ": " + started.Elapsed);
            Require(!tooLarge || result.Warnings.Any(warning => warning.Message.Contains("too large", StringComparison.Ordinal)), what + " is left out with a warning");
        }

        Quick("<style>" + string.Concat(Enumerable.Repeat("a{}", 400_000)) + "</style><p>x</p>", "a long sheet without semicolons");
        Quick("<style>" + string.Concat(Enumerable.Repeat(".y{}", 16_000)) + "</style><p class=\"" + string.Concat(Enumerable.Repeat("z ", 24_000)) + "\">x</p>",
            "many class rules and a long class attribute");
        Quick("<style>*{" + string.Join(";", Enumerable.Range(0, 100_000).Select(index => $"x{index}:1")) + "}</style>" + string.Concat(Enumerable.Repeat("<p>x</p>", 2_000)),
            "many declarations on many elements", tooLarge: true);
    }

    private static void ReadsAndWritesFormFields()
    {
        // ADR-0051: form controls are form fields; a field in a paragraph ends it, as DOCX and ODT place a field.
        var result = Read("""
            <p>Name: <input name="name" value="Ada" maxlength="20" required title="Your name" style="width:60mm;font-size:9pt"> rest</p>
            <p><input type="checkbox" name="news" checked> <input type="radio" name="size" value="s"><input type="radio" name="size" value="l" checked></p>
            <select name="country"><option>DE</option><optgroup label="x"><option selected>CH</option></optgroup></select>
            <textarea name="note" readonly>Line 1
            Line 2</textarea>
            <table><tr><td>City</td><td><input name="a.b"></td></tr></table>
            <input type="submit" value="Send"><select name="empty"></select><input>
            """);
        var blocks = Blocks(result);
        Require(blocks[0] is Paragraph first && Text(first).TrimEnd() == "Name:" && blocks[2] is Paragraph rest && Text(rest).Trim() == "rest", "a field ends the paragraph: " + string.Join("|", blocks.Select(block => block.GetType().Name)));
        var name = (FormField)blocks[1];
        Require(name.Kind == FormFieldKind.Text && name.Name == "name" && name.Value == "Ada" && name.MaxLength == 20 && name.Required && name.ToolTip == "Your name"
            && Math.Abs(name.Width.Points - 60 * 72 / 25.4) < 0.01 && name.FontSize?.Points == 9, "text field");
        var fields = result.Document.Sections[0].Blocks.OfType<FormField>().ToList();
        var news = fields.Single(field => field.Name == "news");
        Require(news.Kind == FormFieldKind.CheckBox && news.Checked, "check box");
        var sizes = fields.Where(field => field.Name == "size").ToList();
        Require(sizes is [{ Kind: FormFieldKind.RadioButton, ExportValue: "s", Checked: false }, { ExportValue: "l", Checked: true }], "radio group");
        var country = fields.Single(field => field.Name == "country");
        Require(country.Options is ["DE", "CH"] && country.Value == "CH", "drop-down with an option group");
        var note = fields.Single(field => field.Name == "note");
        Require(note.Multiline && note.ReadOnly && note.Value!.StartsWith("Line 1", StringComparison.Ordinal), "text area: " + note.Value);
        var breaks = Blocks(Read("<textarea name=\"t\">\n\nkeep</textarea>")).OfType<FormField>().Single();
        Require(breaks.Value == "\nkeep", "a text area drops one line break after its tag: " + breaks.Value?.Replace("\n", "\\n"));
        var cell = ((TableBlock)blocks.First(block => block is TableBlock)).Rows[0].Cells[1].Blocks.OfType<FormField>().Single();
        Require(cell.Name == "a_b", "a field in a cell, its name without a period: " + cell.Name);
        Require(fields.Any(field => field.Name == "Field1"), "a nameless field is numbered");
        Require(result.Warnings.Any(warning => warning.Message.Contains("type=\"submit\"", StringComparison.Ordinal))
            && result.Warnings.Any(warning => warning.Message.Contains("without options", StringComparison.Ordinal)), "buttons and empty lists are reported");

        // Written as controls and read back the same; the PDF writes them as AcroForm fields without reports.
        using var html = new MemoryStream();
        var written = new HtmlDocumentWriter().WriteAsync(result.Document, html).GetAwaiter().GetResult();
        var again = Read(Encoding.UTF8.GetString(html.ToArray())).Document.Sections[0].Blocks.OfType<FormField>().ToList();
        static string Describe(FormField field) => $"{field.Kind} {field.Name} {field.Value} {field.Checked} {field.ExportValue} {field.Multiline} {field.MaxLength} {field.ReadOnly} {field.Required} {field.ToolTip} {field.Width.Points:0.##} {field.FontSize?.Points} {string.Join(",", field.Options ?? [])}";
        Require(written.Warnings.Count == 0 && again.Select(Describe).SequenceEqual(fields.Select(Describe)),
            "round trip: " + string.Join(" / ", again.Select(Describe)) + " <> " + string.Join(" / ", fields.Select(Describe)));
        using var pdf = new MemoryStream();
        var pdfReports = DocumentWriter.WriteAsync(result.Document, pdf, DocumentFormat.Pdf).GetAwaiter().GetResult();
        Require(pdfReports.Warnings.Count == 0 && Encoding.Latin1.GetString(pdf.ToArray()).Contains("/AcroForm", StringComparison.Ordinal), "fields in the PDF: " + string.Join("; ", pdfReports.Warnings.Select(report => report.Message)));

        // A box of a positioned area that holds only a field is the field's frame: the field takes its size and place.
        var area = Read("<div style=\"position:relative;width:100mm;height:20mm\"><p style=\"position:absolute;left:0mm;top:0mm;width:20mm;height:6mm\">City:</p>"
            + "<div style=\"position:absolute;left:22mm;top:2mm;width:50mm;height:6mm\"><input name=\"city\" value=\"Hamburg\"></div></div>").Document;
        var boxed = ((PositionedArea)area.Sections[0].Blocks[0]).Items[1].Content!.OfType<FormField>().Single();
        Require(Math.Abs(boxed.Width.Points - 50 * 72 / 25.4) < 0.01 && Math.Abs(boxed.Height.Points - 6 * 72 / 25.4) < 0.01, "the field takes the box's size");
        using var areaPdf = new MemoryStream();
        DocumentWriter.WriteAsync(area, areaPdf, DocumentFormat.Pdf).GetAwaiter().GetResult();
        var rect = System.Text.RegularExpressions.Regex.Match(Encoding.Latin1.GetString(areaPdf.ToArray()), @"/Rect\s*\[([^\]]*)\]").Groups[1].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        var areaTop = PageSize.A4.Height.Points - 72;
        Require(rect.Length == 4 && Math.Abs(rect[0] - (72 + 22 * 72 / 25.4)) < 0.1 && Math.Abs(rect[3] - (areaTop - 2 * 72 / 25.4)) < 0.1
            && Math.Abs(rect[2] - rect[0] - 50 * 72 / 25.4) < 0.1, "the widget at the box: " + string.Join(" ", rect));
        // ODT writes it as a control of the group (LibreOffice drops a control in a text box of a group) and reads it back.
        using var areaOdt = new MemoryStream();
        DocumentWriter.WriteAsync(area, areaOdt, DocumentFormat.Odt).GetAwaiter().GetResult();
        var odtBack = DocumentReader.Read(new MemoryStream(areaOdt.ToArray()), DocumentFormat.Odt).Document.Sections[0].Blocks
            .SelectMany(block => block is PositionedArea placed ? placed.Items.SelectMany(item => item.Content ?? []) : [block]).OfType<FormField>().ToList();
        Require(odtBack is [{ Name: "city", Value: "Hamburg" }], "ODT round trip of a field in an area: " + odtBack.Count);
    }

    private static void WritesXhtml()
    {
        // ADR-0050: HTML 4 as a program writes it becomes XML an XML parser reads, with the same text and style sheet.
        const string html = """
            <!DOCTYPE HTML PUBLIC "-//W3C//DTD HTML 4.01 Transitional//EN">
            <HTML><head><meta http-equiv="content-type" content="text/html; charset=UTF-8">
            <style type="text/css">div > p { color: red } /* a & b */</style><title>A &amp; B</title>
            <script>alert(1)</script></head>
            <body><!-- note --><p class=lead>One<br>two &nbsp;<o:p>kept</o:p><p title='say "hi"'>A < B
            <table><tr><td>x<td colspan=2>y</table><img src="data:image/png;base64,AA" alt=pic></body></HTML>
            """;
        var xhtml = HtmlDocumentReader.ToXhtml(html);
        var document = System.Xml.Linq.XDocument.Parse(xhtml);
        var root = document.Root!;
        Require(root.Name.LocalName == "html" && root.Name.NamespaceName.Length == 0, "html root without a namespace: " + root.Name);
        Require(xhtml.StartsWith("<!DOCTYPE html>", StringComparison.Ordinal) && !xhtml.Contains("<script", StringComparison.Ordinal) && !xhtml.Contains("note", StringComparison.Ordinal),
            "doctype, no script, no comment: " + xhtml);
        Require(xhtml.Contains("<meta http-equiv=\"content-type\" content=\"text/html; charset=UTF-8\" />", StringComparison.Ordinal), "a void element closes itself: " + xhtml);
        Require(xhtml.Contains("div > p { color: red } /* a &amp; b */", StringComparison.Ordinal), "the style sheet keeps its child combinator: " + xhtml);
        var paragraphs = root.Descendants("p").ToList();
        Require(paragraphs.Count == 2 && paragraphs[0].Attribute("class")?.Value == "lead" && paragraphs[1].Attribute("title")?.Value == "say \"hi\"", "implied end tags, attributes");
        Require(paragraphs[0].Value.Contains("kept", StringComparison.Ordinal) && !xhtml.Contains("o:p", StringComparison.Ordinal), "a tag XML cannot take keeps its content");
        Require(root.Descendants("td").Count() == 2 && root.Descendants("td").Last().Attribute("colspan")?.Value == "2", "implied cell ends");
        Require(paragraphs[1].Value.StartsWith("A < B", StringComparison.Ordinal), "a lone < is text");

        // "]]>" may not stand in XML text: its > is escaped in a style sheet too, the child combinator stays raw.
        var cdataEnd = HtmlDocumentReader.ToXhtml("<style>a[title=\"]]>\"]{color:red} div > p{}</style><p>x</p>");
        Require(cdataEnd.Contains("]]&gt;", StringComparison.Ordinal) && cdataEnd.Contains("div > p", StringComparison.Ordinal), "]]> in a style sheet: " + cdataEnd);
        System.Xml.Linq.XDocument.Parse(cdataEnd);

        // Bytes in their character set: Windows-1252 read as the meta tag says, the XHTML names UTF-8.
        var latin = HtmlDocumentReader.ToXhtml(Encoding.Latin1.GetBytes("<html><head><meta http-equiv=\"content-type\" content=\"text/html; charset=windows-1252\"><meta charset=\"ISO-8859-1\"></head><body><p>Grüße</p></body></html>"));
        Require(latin.Contains("Grüße", StringComparison.Ordinal) && latin.Contains("content=\"text/html; charset=utf-8\"", StringComparison.Ordinal)
            && latin.Contains("<meta charset=\"utf-8\" />", StringComparison.Ordinal), "a Windows-1252 file as XHTML in UTF-8: " + latin);

        // One root: a fragment and text after </html> go into the body.
        var fragment = System.Xml.Linq.XDocument.Parse(HtmlDocumentReader.ToXhtml("<p>a<p>b")).Root!;
        Require(fragment.Name.LocalName == "html" && fragment.Element("body")!.Elements("p").Count() == 2, "a fragment is wrapped: " + fragment);
        var trailing = System.Xml.Linq.XDocument.Parse(HtmlDocumentReader.ToXhtml("<html><body><p>x</p></body></html>tail")).Root!;
        Require(trailing.Element("body")!.Value == "xtail", "text after </html> goes into the body: " + trailing);

        // The XHTML reads as the HTML did.
        static string Texts(ReadResult result) => string.Join("|", result.Document.Sections[0].Blocks.Select(block => block switch
        {
            Paragraph paragraph => Text(paragraph),
            TableBlock table => string.Join(",", table.Rows.SelectMany(row => row.Cells).Select(cell => Text((Paragraph)cell.Blocks[0]))),
            _ => block.GetType().Name,
        }));
        Require(Texts(Read(html)) == Texts(Read(xhtml)), "the same document: " + Texts(Read(html)) + " / " + Texts(Read(xhtml)));
    }

    private static void ReadsMarginsAndTableLayout()
    {
        // margin on a paragraph or heading is its space before and after; a heading with one margin keeps the other default.
        var blocks = Blocks(Read("<h1 style=\"margin:0\">A</h1><h2 style=\"margin-top:0\">B</h2><p style=\"margin:2pt 0 4pt\">c</p><p style=\"margin:1em 0 0 18pt;font-size:10pt\">d</p><h3>E</h3>"));
        var none = ((Heading)blocks[0]).Style;
        Require(none.SpaceBefore == Length.Zero && none.SpaceAfter == Length.Zero, "h1 margin:0: " + none.SpaceBefore + " " + none.SpaceAfter);
        var top = ((Heading)blocks[1]).Style;
        Require(top.SpaceBefore == Length.Zero && top.SpaceAfter == Typography.HeadingSpaceAfter, "h2 margin-top:0 keeps the space after");
        var paragraph = ((Paragraph)blocks[2]).Style;
        Require(paragraph.SpaceBefore?.Points == 2 && paragraph.SpaceAfter?.Points == 4, "p margin 2pt 0 4pt: " + paragraph.SpaceBefore + " " + paragraph.SpaceAfter);
        var four = ((Paragraph)blocks[3]).Style;
        Require(four.SpaceBefore?.Points == 10 && four.LeftIndent?.Points == 18, "em against the font size; the fourth value is the left margin: " + four.SpaceBefore + " " + four.LeftIndent);
        Require(((Heading)blocks[4]).Style.SpaceBefore is null, "a heading without margin keeps the defaults of the writers");

        // table-layout:fixed keeps the given (or equal) widths whatever the content; an absolute table width is a share of the text width.
        var tables = Blocks(Read("<table style=\"table-layout:fixed;width:21cm\"><tr><td>a<td>b</table><table style=\"width:8cm\"><tr><td>a</table><table width=\"50%\"><tr><td>a</table>"));
        var fixedTable = (TableBlock)tables[0];
        Require(fixedTable.FixedColumnWidths && !fixedTable.AutoFit && fixedTable.WidthPercent == 100, "fixed layout, wider than the text: " + fixedTable.WidthPercent);
        var narrow = (TableBlock)tables[1];
        Require(narrow.AutoFit && Math.Abs(narrow.WidthPercent!.Value - (80 / 159.2 * 100)) < 0.01, "8cm of the A4 text width: " + narrow.WidthPercent);
        Require(((TableBlock)tables[2]).WidthPercent == 50, "percent width as before");
    }

    private static void ReadsTables()
    {
        var blocks = Blocks(Read("<table border=1><tr><th>A<th>B<tr><td colspan=2>x</table>"));
        var table = (TableBlock)blocks[0];
        Require(table.Rows.Count == 2 && table.Rows[0].IsHeader && table.Rows[1].Cells[0].ColumnSpan == 2, "table");
        Require(table.Border is { Style: not BorderStyle.None } && table.AutoFit && table.ColumnWidthPercents is null, "border=1 draws a grid, columns by content");

        // As in a browser: no border attribute, no grid; percent widths from the first row, the rest shared.
        var plain = Blocks(Read("<table width=\"100%\"><tr><td style=\"width:50%\">a<td>b<td>c</table><p>after</p>"));
        var widths = (TableBlock)plain[0];
        Require(widths.Border?.Style == BorderStyle.None && !widths.AutoFit && widths.WidthPercent == 100, "plain table: " + widths.Border?.Style);
        Require(widths.ColumnWidthPercents is [50, 25, 25], "first-row percents: " + string.Join(",", widths.ColumnWidthPercents ?? []));
        Require(((Paragraph)plain[1]).Style.SpaceBefore == Typography.ParagraphSpaceAfter, "a paragraph after a table gets space before");

        // Audit 6, nit: a width below 0.1 % is none (a browser keeps the content's width), so the column shares the rest.
        var tiny = (TableBlock)Blocks(Read("<table width=\"100%\"><tr><td width=\"1e-300%\">a<td width=\"50%\">b</table>"))[0];
        Require(tiny.ColumnWidthPercents is [50, 50], "a tiny percent is no width: " + string.Join(",", tiny.ColumnWidthPercents ?? []));

        // col elements win over the cells; a col span repeats its width, a colspan shares it; widths that do not fit are reported and ignored.
        var cols = (TableBlock)Blocks(Read("<table><colgroup><col width=\"20%\"><col span=\"2\" width=\"40%\"></colgroup><tr><td width=\"90%\">a<td>b<td>c</table>"))[0];
        Require(cols.ColumnWidthPercents is [20, 40, 40] && cols.Border?.Style == BorderStyle.None, "col percents: " + string.Join(",", cols.ColumnWidthPercents ?? []));
        var tooWide = Read("<table><tr><td width=\"80%\">a<td width=\"40%\">b<tr><td colspan=\"2\" width=\"10%\">c</table>");
        var shared = (TableBlock)Blocks(Read("<table><tr><td colspan=\"2\" width=\"60%\">a<td>b<tr><td>c<td>d<td>e</table>"))[0];
        Require(shared.ColumnWidthPercents is [30, 30, 40], "colspan shares: " + string.Join(",", shared.ColumnWidthPercents ?? []));

        // A column sized to its longest word keeps the word whole (it was split by rounding: "Pos" | ".").
        using var pdf = new MemoryStream();
        DocumentWriter.WriteAsync(Read("<table><tr><th>Pos.<th>B</table>").Document, pdf, DocumentFormat.Pdf).GetAwaiter().GetResult();
        pdf.Position = 0;
        var text = DocumentReader.ReadPdfPages(pdf)[0];
        Require(text.StartsWith("Pos. B", StringComparison.Ordinal), "an AutoFit column keeps its longest word: " + text);

        // Cells over two columns size them too (all text of this table is in such cells; the columns were as narrow as
        // their padding and broke every word into letters); the empty width:0% columns stay narrow, as in a browser.
        using var spans = new MemoryStream();
        DocumentWriter.WriteAsync(Read("<table><tr><th colspan=2>Kind<th style=\"width: 0%\"><th colspan=2>Reference<th style=\"width: 0%\">"
            + "<tr><td colspan=2>X1<td><td colspan=2>REFERENCE_VALUE_1<td></table>").Document, spans, DocumentFormat.Pdf).GetAwaiter().GetResult();
        spans.Position = 0;
        var spanText = DocumentReader.ReadPdfPages(spans)[0];
        Require(spanText.Contains("Reference", StringComparison.Ordinal) && spanText.Contains("REFERENCE_VALUE_1", StringComparison.Ordinal),
            "cells over several columns size them: " + spanText);
        // A long unbroken value over several columns breaks inside; the label beside it keeps its word whole.
        using var longValue = new MemoryStream();
        DocumentWriter.WriteAsync(Read("<table><tr><td>Description<td colspan=3>" + new string('A', 600) + "<tr><td>a<td>b<td>c<td>d</table>").Document,
            longValue, DocumentFormat.Pdf).GetAwaiter().GetResult();
        longValue.Position = 0;
        var longText = DocumentReader.ReadPdfPages(longValue)[0];
        Require(longText.StartsWith("Description", StringComparison.Ordinal), "a long value over several columns does not squeeze the label: " + longText[..Math.Min(80, longText.Length)]);
        Require(((TableBlock)Blocks(tooWide)[0]).ColumnWidthPercents is null && tooWide.Warnings.Count == 1, "widths over 100 % are ignored and reported");
    }

    private static void ReadsPageFields()
    {
        // <span data-field="page|pages"> become page fields; the paragraph takes the font around the first field.
        var html = "<p><span style=\"font-size:8pt\">Seite <span data-field=\"page\">9</span> von <span data-field=\"pages\">9</span></span></p>";
        var paragraph = (Paragraph)Blocks(Read(html))[0];
        Require(paragraph.Inlines is [TextRun { Text: "Seite " }, PageNumberField, TextRun { Text: " von " }, PageCountField],
            "page fields: " + string.Join("|", paragraph.Inlines.Select(inline => inline.GetType().Name)));
        Require(paragraph.Style.FontSize == Length.FromPoints(8), "the field's font size reaches the paragraph");
        Require(Blocks(Read("<p><span data-field=\"other\">x</span></p>"))[0] is Paragraph { Inlines: [TextRun { Text: "x" }] }, "an unknown field stays text");

        // Audit 6, H1: text around the field keeps its own size; only the field takes the paragraph's.
        var big = (Paragraph)Blocks(Read("<p>Seite <span data-field=\"page\" style=\"font-size:30pt\">1</span> von <a href=\"https://example.org\">x</a></p>"))[0];
        Require(big.Style.FontSize == Length.FromPoints(30) && big.Inlines[0] is TextRun { FontSize.Points: 11 }
            && big.Inlines[2] is TextRun { FontSize.Points: 11 } && big.Inlines[3] is Hyperlink { Inlines: [TextRun { FontSize.Points: 11 }] },
            "text around a 30 pt field stays at the default size: " + string.Join("|", big.Inlines.Select(inline => (inline as TextRun)?.FontSize?.Points)));
        var small = (Paragraph)Blocks(Read("<p><span style=\"font-size:8pt\">Seite <span data-field=\"page\">1</span></span> and more text</p>"))[0];
        Require(small.Style.FontSize == Length.FromPoints(8) && small.Inlines[0] is TextRun { FontSize.Points: 8 } && small.Inlines[^1] is TextRun { Text: " and more text", FontSize.Points: 11 },
            "text outside the 8 pt span keeps the default size");

        var document = new PortableDocument(new DocumentMetadata(), new Section(new Block[] { new Paragraph(new TextRun("a")), new PageBreak(), new Paragraph(new TextRun("b")) })
        {
            Footer = new HeaderFooter(paragraph),
        });
        using var pdf = new MemoryStream();
        DocumentWriter.WriteAsync(document, pdf, DocumentFormat.Pdf).GetAwaiter().GetResult();
        pdf.Position = 0;
        var pages = DocumentReader.ReadPdfPages(pdf);
        Require(pages.Count == 2 && pages[1].Contains("Seite 2 von 2", StringComparison.Ordinal), "footer fields in the PDF: " + string.Join(" / ", pages));
    }

    private static PortableDocument Sample()
        => new(new DocumentMetadata { Title = "A & B" }, new Section(new Block[]
        {
            new Heading(HeadingLevel.Level2, new TextRun("Head <1>")),
            new Paragraph(new Inline[] { new TextRun("Bold") { Bold = true }, new TextRun(" and "), new Hyperlink("https://example.org/?a=1&b=2", "Link") }),
            new TableBlock(new[] { new TableRow(new TableCell("x"), new TableCell("y")) { IsHeader = true } }),
            new ImageBlock(Png(), ImageMediaType.Png) { AltText = "Pixel" },
            new Equation(new MathText("x")),
        }));

    private static void WritesAndRoundTrips()
    {
        var stream = new MemoryStream();
        var write = new HtmlDocumentWriter().WriteAsync(Sample(), stream).GetAwaiter().GetResult();
        var html = Encoding.UTF8.GetString(stream.ToArray());
        Require(html.Contains("<title>A &amp; B</title>", StringComparison.Ordinal) && html.Contains("Head &lt;1&gt;", StringComparison.Ordinal), "escaping");
        Require(html.Contains("data:image/png;base64,", StringComparison.Ordinal) && html.Contains("<b>Bold</b>", StringComparison.Ordinal), "content");
        Require(write.Warnings.Any(w => w.Message.Contains("Equation", StringComparison.Ordinal)), "equation reported");
        var back = Blocks(new HtmlDocumentReader().Read(new MemoryStream(stream.ToArray())));
        Require(back[0] is Heading && back.OfType<TableBlock>().Count() == 1 && back.OfType<ImageBlock>().Count() == 1, "round trip");
        Require(((Paragraph)back[1]).Inlines.OfType<Hyperlink>().Single().Target == "https://example.org/?a=1&b=2", "link round trip");
    }

    private static void ConvertsToOtherFormats()
    {
        var html = Encoding.UTF8.GetBytes("<h1>Hello</h1><p>World <b>bold</b></p><ul><li>one</li></ul>");
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Odt, DocumentFormat.Pdf })
        {
            var read = DocumentReader.Read(new MemoryStream(html), DocumentFormat.Html);
            var output = new MemoryStream();
            DocumentWriter.WriteAsync(read.Document, output, format).GetAwaiter().GetResult();
            Require(output.Length > 200, "convert " + format);
        }

        Require(DocumentReader.Read(new MemoryStream(html), DocumentFormat.Html).Document.Sections[0].Blocks.Count == 3, "facade read");
    }
}
