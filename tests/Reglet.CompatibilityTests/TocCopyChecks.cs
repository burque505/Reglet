using System.IO.Compression;
using System.Text;
using Reglet;

/// <summary>
/// A Word table of contents copied to RTF: the TOC field Word writes opens in the first entry and
/// closes in the last, so the reader keeps every entry (the first included) with its page number; the
/// RTF writer puts the entries inside the field's result, and a link to a bookmark carries an empty
/// data field, without which Word rebuilds the link while it reads the file and every page number
/// shows 1. The entries keep the Hyperlink character style by name (Word does not show it in a table
/// of contents, but does show the same formatting given directly), the paragraph where the field
/// closes states its formatting again, and the spacing between paragraphs keeps the source's rule
/// (<c>w:doNotUseHTMLParagraphAutoSpacing</c>, RTF <c>\htmautsp</c>).
/// </summary>
internal static class TocCopyChecks
{
    internal static int Run()
    {
        try
        {
            ReadsATableOfContentsOverParagraphs();
            KeepsTheRestOfAnUnfinishedField();
            ReadsAnEndOutsideARun();
            ReadsManyUnfinishedFieldsInLinearTime();
            WritesRtfEntriesInsideTheField();
            ReadsTheRtfEntriesBack();
            NamesTheHyperlinkStyle();
            RestatesTheParagraphWhereTheFieldCloses();
            KeepsTheParagraphSpacingRule();
            ReadsTheRtfParagraphSpacingRule();
            WritesTheParagraphSpacingRuleToDocx();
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
        $"<w:hyperlink w:anchor='{bookmark}' w:history='1'><w:r><w:rPr><w:rStyle w:val='Hyperlink'/></w:rPr><w:t>{text}</w:t></w:r><w:r><w:tab/></w:r>"
        + $"<w:r><w:fldChar w:fldCharType='begin'/></w:r><w:r><w:instrText xml:space='preserve'> PAGEREF {bookmark} \\h </w:instrText></w:r>"
        + $"<w:r><w:fldChar w:fldCharType='separate'/></w:r><w:r><w:t>{page}</w:t></w:r><w:r><w:fldChar w:fldCharType='end'/></w:r></w:hyperlink>";

    // As Word writes it when the document has no paragraph after the table of contents: the field ends in the last
    // entry, here an indented one.
    private static readonly string EndInLastEntry =
        "<w:p><w:pPr><w:pStyle w:val='TOC1'/></w:pPr>"
        + "<w:r><w:fldChar w:fldCharType='begin'/></w:r><w:r><w:instrText xml:space='preserve'> TOC \\o \"1-2\" \\h \\z \\u </w:instrText></w:r><w:r><w:fldChar w:fldCharType='separate'/></w:r>"
        + Entry("_Toc1", "Intro", "3") + "</w:p>"
        + "<w:p><w:pPr><w:pStyle w:val='TOC2'/><w:ind w:left='440'/></w:pPr>" + Entry("_Toc2", "Detail", "4") + "<w:r><w:fldChar w:fldCharType='end'/></w:r></w:p>"
        + "<w:p><w:pPr><w:pStyle w:val='Heading1'/></w:pPr><w:bookmarkStart w:id='1' w:name='_Toc1'/><w:r><w:t>Intro</w:t></w:r><w:bookmarkEnd w:id='1'/></w:p>"
        + "<w:p><w:pPr><w:pStyle w:val='Heading2'/></w:pPr><w:bookmarkStart w:id='2' w:name='_Toc2'/><w:r><w:t>Detail</w:t></w:r><w:bookmarkEnd w:id='2'/></w:p>";

    private const string AddsSpacing = "<w:compat><w:doNotUseHTMLParagraphAutoSpacing/><w:compatSetting w:name='compatibilityMode' w:uri='http://schemas.microsoft.com/office/word' w:val='15'/></w:compat>";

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

    /// <summary>A field end written straight into the paragraph (not in a run, as no Word writes it) is read, not thrown on.</summary>
    private static void ReadsAnEndOutsideARun()
    {
        var blocks = ReadDocx(TocBody.Replace("<w:p><w:r><w:fldChar w:fldCharType='end'/></w:r></w:p>", "<w:p><w:fldChar w:fldCharType='end'/></w:p>", StringComparison.Ordinal)).Sections[0].Blocks;
        Require(blocks.OfType<Paragraph>().Any(paragraph => Text(paragraph) == "Body text"), "the text after the table of contents is read");
    }

    private static void KeepsTheRestOfAnUnfinishedField()
    {
        // A TOC field that never ends is not a table of contents: its paragraphs are read as they are.
        var body = TocBody.Replace("<w:p><w:r><w:fldChar w:fldCharType='end'/></w:r></w:p>", string.Empty, StringComparison.Ordinal);
        var blocks = ReadDocx(body).Sections[0].Blocks;
        Require(!blocks.OfType<TableOfContents>().Any(), "no table of contents from an unfinished field");
        Require(blocks.OfType<Paragraph>().Any(paragraph => Text(paragraph) == "Body text"), "nothing is lost after an unfinished field");
    }

    private static void ReadsManyUnfinishedFieldsInLinearTime()
    {
        // Each paragraph opens a TOC field that never ends (a hostile file): finding where tables of contents end must
        // not scan forward from every one of them (32,000 took 27 s before).
        const string Open = "<w:p><w:r><w:fldChar w:fldCharType='begin'/></w:r><w:r><w:instrText xml:space='preserve'> TOC \\o </w:instrText></w:r>"
            + "<w:r><w:fldChar w:fldCharType='separate'/></w:r><w:r><w:t>x</w:t></w:r></w:p>";
        var body = new StringBuilder();
        for (var i = 0; i < 32_000; i++)
        {
            body.Append(Open);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var blocks = ReadDocx(body.ToString()).Sections[0].Blocks;
        stopwatch.Stop();
        Require(!blocks.OfType<TableOfContents>().Any() && blocks.OfType<Paragraph>().Count() == 32_000,
            $"the unfinished fields' paragraphs as they are: {blocks.Count}");
        Require(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"read in linear time: {stopwatch.Elapsed.TotalSeconds:0.0} s");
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

    private static void NamesTheHyperlinkStyle()
    {
        var rtf = WriteRtf(ReadDocx(TocBody));
        var definition = System.Text.RegularExpressions.Regex.Match(rtf, @"\{\\\*\\cs(\d+)\\additive[^{}]*\\ul[^{}]* Hyperlink;\}");
        Require(definition.Success, "the stylesheet defines the Hyperlink character style");
        var entry = rtf.IndexOf("Intro", StringComparison.Ordinal);
        var run = rtf.LastIndexOf(@"{\plain", entry, StringComparison.Ordinal);
        Require(rtf[run..entry].Contains(@"\cs" + definition.Groups[1].Value + @"\", StringComparison.Ordinal),
            "the entry's run names the style: " + rtf[run..entry]);
    }

    private static void RestatesTheParagraphWhereTheFieldCloses()
    {
        var rtf = WriteRtf(ReadDocx(EndInLastEntry));
        var detail = rtf.IndexOf("Detail", StringComparison.Ordinal);
        var mark = rtf.IndexOf("\\par\n", detail, StringComparison.Ordinal);
        var tail = rtf[detail..mark];
        var close = tail.IndexOf(@"}}\pard\plain", StringComparison.Ordinal);
        Require(close >= 0 && tail.IndexOf(@"\li440", close, StringComparison.Ordinal) > close,
            "after the field closes the last entry states its indent again: " + tail);
    }

    private static void KeepsTheParagraphSpacingRule()
    {
        var larger = ReadDocx(TocBody);
        Require(!larger.Defaults.AddParagraphSpacing && WriteRtf(larger).Contains(@"\htmautsp", StringComparison.Ordinal),
            "a DOCX without the setting: the larger space, \\htmautsp");
        var adds = ReadDocx(TocBody, AddsSpacing);
        Require(adds.Defaults.AddParagraphSpacing && !WriteRtf(adds).Contains(@"\htmautsp", StringComparison.Ordinal),
            "a DOCX with w:doNotUseHTMLParagraphAutoSpacing: the spaces add up, no \\htmautsp");
        Require(Settings(adds).Contains("doNotUseHTMLParagraphAutoSpacing", StringComparison.Ordinal), "a rewrite keeps the setting");
        var changed = adds with { Defaults = adds.Defaults with { AddParagraphSpacing = false } };
        Require(!Settings(changed).Contains("doNotUseHTMLParagraphAutoSpacing", StringComparison.Ordinal), "a rewrite with the rule changed drops it");
    }

    private static void ReadsTheRtfParagraphSpacingRule()
    {
        PortableDocument Read(string rtf) => new RtfDocumentReader().Read(new MemoryStream(Encoding.Latin1.GetBytes(rtf))).Document;
        Require(!Read(@"{\rtf1\ansi\htmautsp\pard Text\par}").Defaults.AddParagraphSpacing, "\\htmautsp: the larger space");
        Require(Read(@"{\rtf1\ansi\pard Text\par}").Defaults.AddParagraphSpacing, "without \\htmautsp the spaces add up, as in Word");
    }

    private static void WritesTheParagraphSpacingRuleToDocx()
    {
        var built = new PortableDocument(new DocumentMetadata(), new Section([new Paragraph([new TextRun("Text")])]));
        Require(!Settings(built).Contains("doNotUseHTMLParagraphAutoSpacing", StringComparison.Ordinal), "by default no setting (the larger space)");
        var adds = built with { Defaults = built.Defaults with { AddParagraphSpacing = true } };
        Require(Settings(adds).Contains("<w:compat><w:doNotUseHTMLParagraphAutoSpacing />", StringComparison.Ordinal), "the setting, first in w:compat: " + Settings(adds));
    }

    /// <summary>The settings part of the document written to DOCX (a valid package).</summary>
    private static string Settings(PortableDocument document)
    {
        using var buffer = new MemoryStream();
        new DocxDocumentWriter().WriteAsync(document, buffer).GetAwaiter().GetResult();
        var package = buffer.ToArray();
        var errors = DocxPackageValidator.Validate(package);
        Require(errors.Count == 0, "valid package: " + string.Join(" | ", errors));
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry("word/settings.xml")!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static void ReadsTheRtfEntriesBack()
    {
        var read = new RtfDocumentReader().Read(new MemoryStream(Encoding.Latin1.GetBytes(WriteRtf(ReadDocx(TocBody))))).Document;
        var blocks = read.Sections.SelectMany(section => section.Blocks).ToList();
        var toc = blocks.OfType<TableOfContents>().SingleOrDefault()
            ?? throw new InvalidOperationException("the RTF reads back a table of contents: " + string.Join(", ", blocks.Select(block => block.GetType().Name)));
        Require(toc.Entries is { Count: 2 } && Text(toc.Entries[0]).StartsWith("Intro", StringComparison.Ordinal)
            && Text(toc.Entries[1]).StartsWith("Detail", StringComparison.Ordinal),
            "its entries: " + string.Join(" | ", toc.Entries?.Select(Text) ?? []));
        var pages = toc.Entries!.SelectMany(entry => Flatten(entry.Inlines)).OfType<PageRefField>().ToList();
        Require(pages.Count == 2 && pages[0].Result == "3" && pages[1].Result == "4",
            "the entries' page numbers survive the round trip: " + string.Join(",", pages.Select(page => page.Result)));
        Require(blocks.OfType<Paragraph>().All(paragraph => !Flatten(paragraph.Inlines).OfType<PageRefField>().Any()), "no entry is left outside it");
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

    private static PortableDocument ReadDocx(string body, string? settings = null)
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
                + "<Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/>"
                + "<Override PartName='/word/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml'/>"
                + (settings is null ? string.Empty : "<Override PartName='/word/settings.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.settings+xml'/>")
                + "</Types>");
            Add("_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>"
                + "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>");
            Add("word/_rels/document.xml.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>"
                + "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles' Target='styles.xml'/>"
                + (settings is null ? string.Empty : "<Relationship Id='rId2' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/settings' Target='settings.xml'/>")
                + "</Relationships>");
            Add("word/styles.xml", "<w:styles xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'>"
                + "<w:style w:type='character' w:styleId='Hyperlink'><w:name w:val='Hyperlink'/><w:rPr><w:color w:val='0000FF'/><w:u w:val='single'/></w:rPr></w:style></w:styles>");
            if (settings is not null)
            {
                Add("word/settings.xml", "<w:settings xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'>" + settings + "</w:settings>");
            }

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
