using System.IO.Compression;
using System.Text;
using Reglet;

/// <summary>
/// A Word table of contents copied to RTF: the TOC field Word writes opens in the first entry and
/// closes in the last, so the reader keeps every entry (the first included) with its page number; the
/// RTF writer puts the entries inside the field's result, and a link to a bookmark carries an empty
/// data field, without which Word rebuilds the link while it reads the file and every page number
/// shows 1.
/// </summary>
internal static class TocCopyChecks
{
    internal static int Run()
    {
        try
        {
            ReadsATableOfContentsOverParagraphs();
            KeepsTheRestOfAnUnfinishedField();
            WritesRtfEntriesInsideTheField();
            ReadsTheRtfEntriesBack();
            Console.WriteLine("TOC copies: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("TOC copies: " + exception);
            return 1;
        }
    }

    private static readonly string TocBody =
        "<w:p><w:pPr><w:pStyle w:val='TOC1'/></w:pPr>"
        + "<w:r><w:fldChar w:fldCharType='begin'/></w:r><w:r><w:instrText xml:space='preserve'> TOC \\o \"1-2\" \\h \\z \\u </w:instrText></w:r><w:r><w:fldChar w:fldCharType='separate'/></w:r>"
        + Entry("_Toc1", "Intro", "3") + "</w:p>"
        + "<w:p><w:pPr><w:pStyle w:val='TOC2'/></w:pPr>" + Entry("_Toc2", "Detail", "4") + "</w:p>"
        + "<w:p><w:r><w:fldChar w:fldCharType='end'/></w:r></w:p>"
        + "<w:p><w:pPr><w:pStyle w:val='Heading1'/></w:pPr><w:bookmarkStart w:id='1' w:name='_Toc1'/><w:r><w:t>Intro</w:t></w:r><w:bookmarkEnd w:id='1'/></w:p>"
        + "<w:p><w:pPr><w:pStyle w:val='Heading2'/></w:pPr><w:bookmarkStart w:id='2' w:name='_Toc2'/><w:r><w:t>Detail</w:t></w:r><w:bookmarkEnd w:id='2'/></w:p>"
        + "<w:p><w:r><w:t>Body text</w:t></w:r></w:p>";

    private static string Entry(string bookmark, string text, string page) =>
        $"<w:hyperlink w:anchor='{bookmark}' w:history='1'><w:r><w:t>{text}</w:t></w:r><w:r><w:tab/></w:r>"
        + $"<w:r><w:fldChar w:fldCharType='begin'/></w:r><w:r><w:instrText xml:space='preserve'> PAGEREF {bookmark} \\h </w:instrText></w:r>"
        + $"<w:r><w:fldChar w:fldCharType='separate'/></w:r><w:r><w:t>{page}</w:t></w:r><w:r><w:fldChar w:fldCharType='end'/></w:r></w:hyperlink>";

    private static void ReadsATableOfContentsOverParagraphs()
    {
        var blocks = ReadDocx(TocBody).Sections[0].Blocks;
        var toc = blocks.OfType<TableOfContents>().Single();
        Require(toc.MaxLevel == 2, "levels: " + toc.MaxLevel);
        Require(toc.Entries is { Count: 2 }, "both entries, the first included: " + toc.Entries?.Count);
        var pages = toc.Entries!.Select(entry => entry.Inlines.OfType<Hyperlink>().Single().Inlines.OfType<PageRefField>().Single()).ToList();
        Require(pages[0].BookmarkName == "_Toc1" && pages[0].Result == "3" && pages[1].Result == "4",
            $"page references keep their numbers: {pages[0].BookmarkName} {pages[0].Result} {pages[1].Result}");
        Require(Text(toc.Entries![0]).StartsWith("Intro", StringComparison.Ordinal), "the first entry's text: " + Text(toc.Entries![0]));
        Require(blocks.OfType<Paragraph>().Any(paragraph => Text(paragraph) == "Body text"), "the text after the table of contents is still read");
    }

    private static void KeepsTheRestOfAnUnfinishedField()
    {
        // A TOC field that never ends is not a table of contents: its paragraphs are read as they are.
        var body = TocBody.Replace("<w:p><w:r><w:fldChar w:fldCharType='end'/></w:r></w:p>", string.Empty, StringComparison.Ordinal);
        var blocks = ReadDocx(body).Sections[0].Blocks;
        Require(!blocks.OfType<TableOfContents>().Any(), "no table of contents from an unfinished field");
        Require(blocks.OfType<Paragraph>().Any(paragraph => Text(paragraph) == "Body text"), "nothing is lost after an unfinished field");
    }

    private static void WritesRtfEntriesInsideTheField()
    {
        var rtf = WriteRtf(ReadDocx(TocBody));
        var toc = rtf.IndexOf(@"{\field{\*\fldinst TOC \\o", StringComparison.Ordinal);
        var first = rtf.IndexOf("Intro", StringComparison.Ordinal);
        Require(toc >= 0 && first > toc, "the TOC field opens before the first entry");
        var link = rtf.IndexOf(@"HYPERLINK \\l ""_Toc1""", StringComparison.Ordinal);
        Require(link >= 0 && rtf.AsSpan(link).StartsWith(@"HYPERLINK \\l ""_Toc1""{\*\datafield }"),
            "a bookmark link carries an empty data field: " + (link < 0 ? "no link" : rtf.Substring(link, Math.Min(60, rtf.Length - link))));
        var detail = rtf.IndexOf("Detail", StringComparison.Ordinal);
        var heading = rtf.IndexOf("Intro", detail, StringComparison.Ordinal);
        Require(detail > first && heading > detail, "the entries come before the headings");
    }

    private static void ReadsTheRtfEntriesBack()
    {
        var read = new RtfDocumentReader().Read(new MemoryStream(Encoding.Latin1.GetBytes(WriteRtf(ReadDocx(TocBody))))).Document;
        var pages = read.Sections.SelectMany(section => section.Blocks).OfType<Paragraph>()
            .SelectMany(paragraph => Flatten(paragraph.Inlines)).OfType<PageRefField>().ToList();
        Require(pages.Count == 2 && pages[0].Result == "3" && pages[1].Result == "4",
            "the entries' page numbers survive the round trip: " + string.Join(",", pages.Select(page => page.Result)));
    }

    private static IEnumerable<Inline> Flatten(IEnumerable<Inline> inlines) =>
        inlines.SelectMany(inline => inline is Hyperlink link ? Flatten(link.Inlines).Prepend(inline) : [inline]);

    private static string Text(Paragraph paragraph) => string.Concat(Flatten(paragraph.Inlines).OfType<TextRun>().Select(run => run.Text));

    private static string WriteRtf(PortableDocument document)
    {
        using var output = new MemoryStream();
        new RtfDocumentWriter().WriteAsync(document, output).GetAwaiter().GetResult();
        return Encoding.Latin1.GetString(output.ToArray());
    }

    private static PortableDocument ReadDocx(string body)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(xml);
            }

            Add("[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'>"
                + "<Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>"
                + "<Default Extension='xml' ContentType='application/xml'/>"
                + "<Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/></Types>");
            Add("_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>"
                + "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>");
            Add("word/document.xml", "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body>" + body + "</w:body></w:document>");
        }

        buffer.Position = 0;
        return new DocxDocumentReader().Read(buffer).Document;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
