using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Reglet;

/// <summary>
/// ODT import: a table of contents keeps its entries (page numbers as page references to the
/// headings), LibreOffice style names become Word's, a tenth list level does not replace the first,
/// dates keep their format, references keep their kind, and the content of nested sections and of
/// the other indexes is read.
/// </summary>
internal static class OdtImportChecks
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    internal static int Run()
    {
        try
        {
            ReadsTableOfContentsEntries();
            WritesTableOfContentsEntriesAsTheFieldResult();
            ReadsTheTitleRegletWrites();
            MapsLibreOfficeStyleNames();
            KeepsWordIdsThatAreLibreOfficeNames();
            SkipsListLevelsPastNine();
            KeepsDateFormats();
            ShowsDatePictures();
            KeepsReferenceFormats();
            KeepsPageReferenceResults();
            ReadsNestedSectionsAndOtherIndexes();
            KeepsALoneSurrogateEncoded();
            Console.WriteLine("ODT import: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("ODT import: " + exception);
            return 1;
        }
    }

    private const string Contents =
        "<text:table-of-content text:name='Contents'><text:table-of-content-source text:outline-level='2'/><text:index-body>"
        + "<text:index-title><text:p text:style-name='Contents_20_Heading'>Contents</text:p></text:index-title>"
        + "<text:p text:style-name='P1'><text:a xlink:href='#_Toc1'>Intro<text:tab/>3</text:a></text:p>"
        + "<text:p text:style-name='Contents_20_2'><text:a xlink:href='#gone'>Detail<text:tab/>4</text:a></text:p>"
        + "</text:index-body></text:table-of-content>"
        + "<text:h text:outline-level='1'><text:bookmark-start text:name='_Toc1'/>Intro<text:bookmark-end text:name='_Toc1'/></text:h>"
        + "<text:p text:style-name='Text_20_body'>Body</text:p>";

    private const string ContentsStyles =
        "<style:style style:name='Contents_20_Heading' style:display-name='Contents Heading' style:family='paragraph'/>"
        + "<style:style style:name='Contents_20_1' style:display-name='Contents 1' style:family='paragraph'/>"
        + "<style:style style:name='Contents_20_2' style:display-name='Contents 2' style:family='paragraph'/>"
        + "<style:style style:name='Text_20_body' style:display-name='Text body' style:family='paragraph'><style:paragraph-properties fo:margin-bottom='0.1in'/></style:style>"
        + "<style:style style:name='Heading_20_1' style:display-name='Heading 1' style:family='paragraph'><style:text-properties fo:font-size='16pt'/></style:style>"
        + "<style:style style:name='Footnote' style:family='paragraph'/>";

    private const string ContentsAutomatic = "<style:style style:name='P1' style:family='paragraph' style:parent-style-name='Contents_20_1'/>";

    private static void ReadsTableOfContentsEntries()
    {
        var document = ReadOdt(Contents, ContentsStyles, ContentsAutomatic);
        var toc = document.Sections[0].Blocks.OfType<TableOfContents>().Single();
        Require(toc.MaxLevel == 2 && toc.Title == "Contents", $"levels and title: {toc.MaxLevel} '{toc.Title}'");
        Require(toc.Entries is { Count: 2 }, "two entries: " + toc.Entries?.Count);
        var linked = (Hyperlink)toc.Entries![0].Inlines.Single();
        var pageRef = linked.Inlines.OfType<PageRefField>().Single();
        Require(pageRef.BookmarkName == "_Toc1" && pageRef.Result == "3", $"the page number is a page reference: {pageRef.BookmarkName} {pageRef.Result}");
        Require(toc.Entries[0].Style.StyleName == "Contents_20_1", "the entry keeps its contents style: " + toc.Entries[0].Style.StyleName);
        var unlinked = (Hyperlink)toc.Entries[1].Inlines.Single();
        Require(!unlinked.Inlines.OfType<PageRefField>().Any(), "a link to no bookmark keeps its page number as text");
    }

    private static void WritesTableOfContentsEntriesAsTheFieldResult()
    {
        var (body, styles) = DocxParts(ReadOdt(Contents, ContentsStyles, ContentsAutomatic));
        var paragraphs = body.Descendants(W + "p").ToList();
        var title = paragraphs.First();
        Require(Text(title) == "Contents" && StyleOf(title) == "TOCHeading", $"the title: '{Text(title)}' {StyleOf(title)}");
        var first = paragraphs[1];
        Require(Instructions(first).First().Contains("TOC \\o \"1-2\"", StringComparison.Ordinal), "the field begins in the first entry: " + string.Join(" | ", Instructions(first)));
        Require(StyleOf(first) == "TOC1" && Text(first) == "Intro3", $"the first entry: {StyleOf(first)} '{Text(first)}'");
        Require(Instructions(first).Any(code => code.Trim() == "PAGEREF _Toc1 \\h"), "a PAGEREF to the heading: " + string.Join(" | ", Instructions(first)));
        var last = paragraphs[2];
        Require(StyleOf(last) == "TOC2" && last.Descendants(W + "fldChar").Last().Attribute(W + "fldCharType")?.Value == "end", "the field ends in the last entry");
        Require(paragraphs.All(paragraph => Text(paragraph).Length > 0), "no empty paragraph around the entries");
        var ids = styles.Elements(W + "style").Select(style => (string?)style.Attribute(W + "styleId")).ToList();
        Require(ids.Count == ids.Distinct().Count(), "every style id once: " + string.Join(",", ids));
    }

    private static void ReadsTheTitleRegletWrites()
    {
        var heading = new Heading(HeadingLevel.Level1, new TextRun("Intro"));
        var written = new PortableDocument(new DocumentMetadata(), new Section([new TableOfContents { Title = "Contents" }, heading]));
        using var odt = new MemoryStream();
        new OdtDocumentWriter().WriteAsync(written, odt).GetAwaiter().GetResult();
        odt.Position = 0;
        var toc = DocumentReader.Read(odt, DocumentFormat.Odt).Document.Sections[0].Blocks.OfType<TableOfContents>().Single();
        Require(toc.Title == "Contents", "the title comes back: " + toc.Title);
        var entries = toc.Entries?.Select(entry => string.Concat(entry.Inlines.OfType<TextRun>().Select(run => run.Text))).ToList() ?? [];
        Require(entries.SequenceEqual(["Intro"]), "the title is no entry: " + string.Join(" | ", entries));
    }

    private static void MapsLibreOfficeStyleNames()
    {
        var (body, styles) = DocxParts(ReadOdt(Contents, ContentsStyles, ContentsAutomatic));
        var paragraph = body.Descendants(W + "p").Single(paragraph => Text(paragraph) == "Body");
        Require(StyleOf(paragraph) == "BodyText", "Text body is Word's Body Text: " + StyleOf(paragraph));
        var bodyText = styles.Elements(W + "style").Single(style => (string?)style.Attribute(W + "styleId") == "BodyText");
        Require((string?)bodyText.Element(W + "name")?.Attribute(W + "val") == "Body Text", "with Word's name");
        Require(styles.Elements(W + "style").Count(style => (string?)style.Attribute(W + "styleId") == "Heading1") == 1, "Heading 1 once");
        Require(styles.Elements(W + "style").Count(style => (string?)style.Attribute(W + "styleId") == "FootnoteText") == 1, "Footnote is FootnoteText, once");
    }

    private static void KeepsWordIdsThatAreLibreOfficeNames()
    {
        // From ODT, LibreOffice's Quotations is Word's Quote.
        var fromOdt = ReadOdt(
            "<text:p text:style-name='Quotations'>Quoted</text:p>",
            "<style:style style:name='Quotations' style:family='paragraph'><style:paragraph-properties fo:margin-left='0.4in'/></style:style>");
        var (odtBody, _) = DocxParts(fromOdt);
        Require(StyleOf(odtBody.Descendants(W + "p").Single()) == "Quote", "ODT Quotations is Quote: " + StyleOf(odtBody.Descendants(W + "p").Single()));

        // A Word document's own Quotations and Word's Quote are two styles.
        var word = new PortableDocument(new DocumentMetadata(), new Section([
            new Paragraph(new TextRun("Own")) { Style = ParagraphStyle.Default with { StyleName = "Quotations" } },
            new Paragraph(new TextRun("Word's")) { Style = ParagraphStyle.Default with { StyleName = "Quote" } },
            new Paragraph(new TextRun("Note")) { Style = ParagraphStyle.Default with { StyleName = "Footnote" } },
        ]))
        {
            Styles =
            [
                ParagraphStyle.Default with { StyleName = "Quotations", Italic = true },
                ParagraphStyle.Default with { StyleName = "Quote", LeftIndent = Length.FromPoints(36) },
                ParagraphStyle.Default with { StyleName = "Footnote", FontSize = Length.FromPoints(8) },
            ],
        };
        var (body, styles) = DocxParts(word);
        var used = body.Descendants(W + "p").Select(StyleOf).ToList();
        Require(used.SequenceEqual(["Quotations", "Quote", "Footnote"]), "each paragraph keeps its own style: " + string.Join(" | ", used));
        var ids = styles.Elements(W + "style").Select(style => (string?)style.Attribute(W + "styleId")).ToList();
        Require(ids.Contains("Quotations") && ids.Contains("Quote") && ids.Contains("Footnote"),
            "every style is written under its own id: " + string.Join(", ", ids));
    }

    private static void SkipsListLevelsPastNine()
    {
        // LibreOffice writes ten levels; the tenth must not replace the first.
        const string Styles =
            "<text:list-style style:name='L1'><text:list-level-style-bullet text:level='1' text:bullet-char='\u2022'/>"
            + "<text:list-level-style-number text:level='2' style:num-format='a' style:num-suffix=')'/>"
            + "<text:list-level-style-number text:level='10' style:num-format='1' style:num-suffix='.'/></text:list-style>";
        var document = ReadOdt("<text:list text:style-name='L1'><text:list-item><text:p>Item</text:p></text:list-item></text:list>", Styles);
        var levels = document.Numbering.Single().Levels;
        Require(levels[0].Kind == ListKind.Bullet, "level 1 stays a bullet: " + levels[0].Kind);
        Require(levels[1].Format == ListNumberFormat.LowerLetter, "level 2 is a) b) c)");
    }

    private static void KeepsDateFormats()
    {
        const string Automatic =
            "<number:date-style style:name='N1'><number:month/><number:text>/</number:text><number:day/><number:text>/</number:text><number:year/></number:date-style>"
            + "<number:date-style style:name='N2'><number:month number:textual='true' number:style='long'/><number:text> </number:text><number:day/>"
            + "<number:text>, </number:text><number:year number:style='long'/></number:date-style>"
            + "<number:date-style style:name='N3'><number:quarter/></number:date-style>";
        var document = ReadOdt(
            "<text:p><text:date style:data-style-name='N1' text:date-value='2026-10-18T08:00:00'>10/18/26</text:date></text:p>"
            + "<text:p><text:date style:data-style-name='N2' text:date-value='2026-10-18T08:00:00'>October 18, 2026</text:date></text:p>"
            + "<text:p><text:date style:data-style-name='N3' text:date-value='2026-10-18T08:00:00'>Q4</text:date></text:p>",
            automaticStyles: Automatic);
        var dates = document.Sections[0].Blocks.OfType<Paragraph>().Select(paragraph => paragraph.Inlines.OfType<DateField>().Single()).ToList();
        Require(dates[0].Format == "M/d/yy" && dates[1].Format == "MMMM d, yyyy" && dates[2].Format is null, $"pictures: {dates[0].Format} | {dates[1].Format} | {dates[2].Format}");
        var (body, _) = DocxParts(document);
        var codes = body.Descendants(W + "instrText").Select(code => code.Value.Trim()).ToList();
        Require(codes.SequenceEqual(["DATE \\@ \"M/d/yy\"", "DATE \\@ \"MMMM d, yyyy\"", "DATE"]), "the field codes: " + string.Join(" | ", codes));
        var shown = body.Descendants(W + "p").Select(Text).ToList();
        Require(shown[0] == "10/18/26" && shown[1] == "October 18, 2026", "the cached results: " + string.Join(" | ", shown));
    }

    private static void ShowsDatePictures()
    {
        var value = new DateTimeOffset(2026, 3, 5, 14, 7, 0, TimeSpan.Zero);
        // (the DOCX cached result shows the date with the picture)
        static string Shown(DateTimeOffset value, string picture)
            => Text(DocxParts(new PortableDocument(new DocumentMetadata(), new Section([new Paragraph(new DateField(value) { Format = picture })]))).Body
                .Descendants(W + "p").Single());

        foreach (var (picture, expected) in new[]
        {
            ("dddd, MMMM d, yyyy", "Thursday, March 5, 2026"),
            ("h:mm am/pm", "2:07 pm"),
            ("HH:mm AM/PM", "14:07 PM"),
            ("d 'de' MMMM", "5 de March"),
            ("yyyy-MM-dd", "2026-03-05"),
            ("d", "5"),
            ("D", "5"),
            ("M", "3"),
            ("h", "2"),
            ("H", "14"),
            ("m", "7"),
            ("s", "0"),
            ("y", "26"),
        })
        {
            var shown = Shown(value, picture);
            Require(shown == expected, $"{picture}: '{shown}', expected '{expected}'");
        }
    }

    private static void KeepsReferenceFormats()
    {
        var document = ReadOdt(
            "<text:p><text:bookmark text:name='b'/>Target</text:p>"
            + "<text:p><text:bookmark-ref text:reference-format='number' text:ref-name='b'>2</text:bookmark-ref></text:p>"
            + "<text:p><text:bookmark-ref text:reference-format='number-all-superior' text:ref-name='b'>1.2</text:bookmark-ref></text:p>"
            + "<text:p><text:bookmark-ref text:reference-format='page' text:ref-name='b'>7</text:bookmark-ref></text:p>"
            + "<text:p><text:bookmark-ref text:reference-format='chapter' text:ref-name='b'>Chapter one</text:bookmark-ref></text:p>");
        var paragraphs = document.Sections[0].Blocks.OfType<Paragraph>().Skip(1).ToList();
        Require(paragraphs[0].Inlines.Single() is Field { Instruction: "REF b \\r \\h", Result: "2" }, "number is REF \\r");
        Require(paragraphs[1].Inlines.Single() is Field { Instruction: "REF b \\w \\h", Result: "1.2" }, "number-all-superior is REF \\w");
        Require(paragraphs[2].Inlines.Single() is PageRefField { BookmarkName: "b", Result: "7" }, "page is a page reference with its number");
        Require(paragraphs[3].Inlines.Single() is TextRun { Text: "Chapter one" }, "a format Word has no switch for keeps its text");

        // The ODT writer writes REF \r back as a reference to the paragraph number (a model of
        // its own: a document read from ODT is written from its source XML).
        var model = new PortableDocument(new DocumentMetadata(), new Section([
            new Paragraph([new Bookmark("b"), new TextRun("Target")]),
            new Paragraph(new Field("REF b \\r \\h", "2")),
            new Paragraph(new Field("REF b \\w \\h", "1.2")),
            new Paragraph(new PageRefField("b") { Result = "7" }),
        ]));
        using var odt = new MemoryStream();
        new OdtDocumentWriter().WriteAsync(model, odt).GetAwaiter().GetResult();
        using var zip = new ZipArchive(new MemoryStream(odt.ToArray()), ZipArchiveMode.Read);
        using var stream = zip.GetEntry("content.xml")!.Open();
        XNamespace text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        var formats = XDocument.Load(stream).Descendants(text + "bookmark-ref").Select(reference => (string?)reference.Attribute(text + "reference-format")).ToList();
        Require(formats.SequenceEqual(["number", "number-all-superior", "page"]), "REF \\r and \\w are written back as numbers: " + string.Join(", ", formats));
    }

    private static void KeepsPageReferenceResults()
    {
        var paragraph = new Paragraph([new Bookmark("b"), new TextRun("See page "), new PageRefField("b") { Result = "7" }]);
        using var buffer = new MemoryStream();
        new DocxDocumentWriter().WriteAsync(new PortableDocument(new DocumentMetadata(), new Section([paragraph])), buffer).GetAwaiter().GetResult();
        buffer.Position = 0;
        var read = new DocxDocumentReader().Read(buffer).Document;
        var pageRef = read.Sections[0].Blocks.OfType<Paragraph>().SelectMany(block => block.Inlines).OfType<PageRefField>().Single();
        Require(pageRef.Result == "7", "the cached page number comes back from DOCX: " + pageRef.Result);
    }

    private static void ReadsNestedSectionsAndOtherIndexes()
    {
        var document = ReadOdt(
            "<text:section text:name='Outer'><text:p>Outer</text:p><text:section text:name='Inner'><text:p>Inner</text:p></text:section></text:section>"
            + "<text:alphabetical-index text:name='Index'><text:alphabetical-index-source/><text:index-body>"
            + "<text:index-title><text:p>Index</text:p></text:index-title><text:p>apple, 3</text:p></text:index-body></text:alphabetical-index>");
        var texts = document.Sections.SelectMany(section => section.Blocks).OfType<Paragraph>()
            .Select(paragraph => string.Concat(paragraph.Inlines.OfType<TextRun>().Select(run => run.Text))).ToList();
        Require(texts.SequenceEqual(["Outer", "Inner", "Index", "apple, 3"]), "all text is read: " + string.Join(" | ", texts));
    }

    private const string Namespaces = " xmlns:office='urn:oasis:names:tc:opendocument:xmlns:office:1.0'"
        + " xmlns:text='urn:oasis:names:tc:opendocument:xmlns:text:1.0'"
        + " xmlns:style='urn:oasis:names:tc:opendocument:xmlns:style:1.0'"
        + " xmlns:fo='urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0'"
        + " xmlns:number='urn:oasis:names:tc:opendocument:xmlns:datastyle:1.0'"
        + " xmlns:xlink='http://www.w3.org/1999/xlink'";

    private static PortableDocument ReadOdt(string bodyXml, string? styles = null, string? automaticStyles = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("content.xml").Open(), new UTF8Encoding(false)))
            {
                writer.Write($"<office:document-content{Namespaces}><office:automatic-styles>{automaticStyles}</office:automatic-styles>"
                    + $"<office:body><office:text>{bodyXml}</office:text></office:body></office:document-content>");
            }

            if (styles is not null)
            {
                using var writer = new StreamWriter(zip.CreateEntry("styles.xml").Open(), new UTF8Encoding(false));
                writer.Write($"<office:document-styles{Namespaces}><office:styles>{styles}</office:styles></office:document-styles>");
            }
        }

        buffer.Position = 0;
        return DocumentReader.Read(buffer, DocumentFormat.Odt).Document;
    }

    /// <summary>An encoded style name that decodes to a lone surrogate (no character) stays encoded, not a replacement character.</summary>
    private static void KeepsALoneSurrogateEncoded()
    {
        var document = ReadOdt("<text:p text:style-name='Odd_D800_'>X</text:p>", "<style:style style:name='Odd_D800_' style:display-name='Odd_D800_' style:family='paragraph'/>");
        var (_, styles) = DocxParts(document);
        var names = styles.Descendants(W + "name").Select(name => (string?)name.Attribute(W + "val") ?? string.Empty).Where(name => name.StartsWith("Odd", StringComparison.Ordinal)).ToList();
        Require(names.SequenceEqual(["Odd_D800_"]), "the name stays encoded: " + string.Join(", ", names));
    }

    private static (XElement Body, XElement Styles) DocxParts(PortableDocument document)
    {
        using var buffer = new MemoryStream();
        new DocxDocumentWriter().WriteAsync(document, buffer).GetAwaiter().GetResult();
        var package = buffer.ToArray();
        var errors = DocxPackageValidator.Validate(package);
        Require(errors.Count == 0, "valid package: " + string.Join(" | ", errors));
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        XElement Load(string name)
        {
            using var stream = zip.GetEntry(name)!.Open();
            return XDocument.Load(stream).Root!;
        }

        return (Load("word/document.xml"), Load("word/styles.xml"));
    }

    private static IEnumerable<string> Instructions(XElement paragraph) => paragraph.Descendants(W + "instrText").Select(code => code.Value);

    private static string Text(XElement paragraph) => string.Concat(paragraph.Descendants(W + "t").Select(text => text.Value));

    private static string? StyleOf(XElement paragraph) => (string?)paragraph.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val");

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
