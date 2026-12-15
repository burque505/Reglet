using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Reglet;

/// <summary>
/// List paragraphs keep the place Word gives them. A list level has indents of its own
/// (<see cref="NumberingLevel.LeftIndent"/>, <see cref="NumberingLevel.FirstLineIndent"/>), read from DOCX
/// <c>w:lvl/w:pPr/w:ind</c>, RTF <c>\listlevel</c> and ODT list level properties and written to all three; a list
/// paragraph's own indent is stated against its level's (its left indent adds to the level's, its first-line indent
/// replaces it) and the DOCX reader works it out as Word lays it out (the paragraph's <c>w:ind</c> over the level's over
/// the style's). A list paragraph keeps its other formatting (spacing, alignment, the bold of its mark, which its number
/// has). Word 6's numbering (<c>w:legacy</c>) puts the text right after the number when it has no legacy indent, as Word lays it out; a
/// definition that only names a list style (<c>w:numStyleLink</c>) has that style's levels. A paragraph without a style
/// has the document's default paragraph style.
/// </summary>
internal static class ListIndentChecks
{
    internal static int Run()
    {
        try
        {
            UnstyledParagraphsHaveTheDefaultStyle();
            ReadsTheLevelsIndents();
            ListParagraphsKeepWordsIndent();
            WritesTheIndentsToRtf();
            ListParagraphsKeepTheirFormatting();
            ContextualSpacingIsLeftToTheList();
            LegacyNumberingFollowsTheNumber();
            LegacyIndentLeavesTheStylesHanging();
            FollowsTheListStyleLink();
            TheNumberHasTheMarksBold();
            WritesTheIndentsToDocx();
            ReadsTheRtfIndentsBack();
            ReadsWordsLegacyRtf();
            OdtStatesWholeIndents();
            WritesAPdf();
            Console.WriteLine("List indents: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("List indents: " + exception);
            return 1;
        }
    }

    private const string Styles =
        "<w:docDefaults><w:pPrDefault><w:pPr><w:spacing w:after='160' w:line='278' w:lineRule='auto'/></w:pPr></w:pPrDefault></w:docDefaults>"
        + "<w:style w:type='paragraph' w:default='1' w:styleId='Standard'><w:name w:val='Normal'/>"
        + "<w:pPr><w:spacing w:after='0' w:line='240' w:lineRule='auto'/><w:jc w:val='both'/></w:pPr>"
        + "<w:rPr><w:rFonts w:ascii='Times New Roman' w:hAnsi='Times New Roman'/></w:rPr></w:style>"
        + "<w:style w:type='paragraph' w:styleId='ListParagraph'><w:name w:val='List Paragraph'/><w:basedOn w:val='Standard'/>"
        + "<w:pPr><w:ind w:left='720'/><w:contextualSpacing/></w:pPr></w:style>"
        + "<w:style w:type='paragraph' w:styleId='LawParagraph'><w:name w:val='Law Paragraph'/><w:basedOn w:val='Standard'/>"
        + "<w:pPr><w:ind w:left='780' w:hanging='420'/></w:pPr></w:style>";

    // numId 1: a level with its own indent (1080, hanging 360); 2: Word 6's numbering without a legacy indent; 3: with
    // one; 4: a definition that names the list style 'Harvard', defined by abstractNum 5 (upper Roman, 1440/720); 6: Word's
    // default indents (720, hanging 360), as a manual table of contents has.
    private const string Numbering =
        "<w:abstractNum w:abstractNumId='1'><w:lvl w:ilvl='0'><w:start w:val='1'/><w:numFmt w:val='decimal'/><w:lvlText w:val='%1.'/>"
        + "<w:pPr><w:ind w:left='1080' w:hanging='360'/></w:pPr></w:lvl></w:abstractNum>"
        + "<w:abstractNum w:abstractNumId='2'><w:lvl w:ilvl='0'><w:start w:val='1'/><w:numFmt w:val='decimal'/><w:lvlText w:val='%1.'/>"
        + "<w:legacy w:legacy='1' w:legacySpace='0' w:legacyIndent='0'/></w:lvl></w:abstractNum>"
        + "<w:abstractNum w:abstractNumId='3'><w:lvl w:ilvl='0'><w:start w:val='1'/><w:numFmt w:val='decimal'/><w:lvlText w:val='%1.'/>"
        + "<w:legacy w:legacy='1' w:legacySpace='0' w:legacyIndent='360'/></w:lvl></w:abstractNum>"
        + "<w:abstractNum w:abstractNumId='4'><w:numStyleLink w:val='Harvard'/></w:abstractNum>"
        + "<w:abstractNum w:abstractNumId='5'><w:styleLink w:val='Harvard'/><w:lvl w:ilvl='0'><w:start w:val='1'/><w:numFmt w:val='upperRoman'/>"
        + "<w:lvlText w:val='%1.'/><w:pPr><w:ind w:left='1440' w:hanging='720'/></w:pPr></w:lvl></w:abstractNum>"
        + "<w:num w:numId='1'><w:abstractNumId w:val='1'/></w:num><w:num w:numId='2'><w:abstractNumId w:val='2'/></w:num>"
        + "<w:abstractNum w:abstractNumId='6'><w:lvl w:ilvl='0'><w:start w:val='1'/><w:numFmt w:val='decimal'/><w:lvlText w:val='%1.'/>"
        + "<w:pPr><w:ind w:left='720' w:hanging='360'/></w:pPr></w:lvl></w:abstractNum>"
        + "<w:num w:numId='3'><w:abstractNumId w:val='3'/></w:num><w:num w:numId='4'><w:abstractNumId w:val='4'/></w:num>"
        + "<w:num w:numId='6'><w:abstractNumId w:val='6'/></w:num>";

    private static string Item(int numId, string text, string style = "ListParagraph", string more = "", string mark = "") =>
        $"<w:p><w:pPr><w:pStyle w:val='{style}'/><w:numPr><w:ilvl w:val='0'/><w:numId w:val='{numId}'/></w:numPr>{more}"
        + (mark.Length == 0 ? string.Empty : $"<w:rPr>{mark}</w:rPr>")
        + $"</w:pPr><w:r><w:t>{text}</w:t></w:r></w:p>";

    private static void UnstyledParagraphsHaveTheDefaultStyle()
    {
        var paragraph = ReadDocx("<w:p><w:r><w:t>Plain</w:t></w:r></w:p>").Sections[0].Blocks.OfType<Paragraph>().Single();
        Require(paragraph.Style.FontFamily == "Times New Roman", "the default style's font: " + paragraph.Style.FontFamily);
        Require(paragraph.Style.SpaceAfter?.Points == 0 && paragraph.Style.Alignment == TextAlignment.Justify,
            $"the default style's spacing and alignment: {paragraph.Style.SpaceAfter} {paragraph.Style.Alignment}");
        var rtf = WriteRtf(ReadDocx("<w:p><w:r><w:t>Plain</w:t></w:r></w:p>"));
        var start = rtf.LastIndexOf(@"\pard", rtf.IndexOf("Plain", StringComparison.Ordinal), StringComparison.Ordinal);
        Require(rtf[start..rtf.IndexOf("Plain", StringComparison.Ordinal)].Contains(@"\sa0", StringComparison.Ordinal), "RTF: no space after");
    }

    private static void ReadsTheLevelsIndents()
    {
        var document = ReadDocx(Item(1, "One") + Item(2, "Two"));
        var own = document.Numbering.Single(definition => definition.Name == "Numbering1").Levels[0];
        Require(own.LeftIndent?.Points == 54 && own.FirstLineIndent?.Points == -18, $"the level's own indent: {own.LeftIndent} {own.FirstLineIndent}");
        var none = document.Numbering.Single(definition => definition.Name == "Numbering2").Levels[0];
        Require(none.LeftIndent is null && none.FirstLineIndent is null, $"a level without w:ind sets none: {none.LeftIndent} {none.FirstLineIndent}");
        Require(none.Suffix == ListSuffix.Nothing, "Word 6's numbering without a legacy indent: nothing after the number");
    }

    private static void ListParagraphsKeepWordsIndent()
    {
        var items = Items(ReadDocx(Item(1, "Level") + Item(1, "Own", more: "<w:ind w:left='0'/>") + Item(1, "First", more: "<w:ind w:firstLine='0'/>")));
        Require(items[0].LeftIndent is null && items[0].FirstLineIndent is null, $"the level's indent wins over the style's: {items[0].LeftIndent} {items[0].FirstLineIndent}");
        Require(items[1].LeftIndent?.Points == -54 && items[1].FirstLineIndent is null, $"the paragraph's own wins, stated against the level's: {items[1].LeftIndent} {items[1].FirstLineIndent}");
        Require(items[2].LeftIndent is null && items[2].FirstLineIndent?.Points == 0, $"an own first-line indent: {items[2].LeftIndent} {items[2].FirstLineIndent}");
    }

    private static void WritesTheIndentsToRtf()
    {
        var rtf = WriteRtf(ReadDocx(Item(1, "Level") + Item(1, "Own", more: "<w:ind w:left='0'/>")));
        Require(Regex.IsMatch(rtf, @"\{\\listlevel[^{}]*\{\\leveltext[^}]*\}\{\\levelnumbers[^}]*\}\\fi-360\\li1080\}"), "the level's indent in the list table");
        Require(ParagraphOf(rtf, "Level").Contains(@"\li1080\fi-360", StringComparison.Ordinal), "the paragraph at the level: " + ParagraphOf(rtf, "Level"));
        Require(ParagraphOf(rtf, "Own").Contains(@"\li0", StringComparison.Ordinal) && ParagraphOf(rtf, "Own").Contains(@"\fi-360", StringComparison.Ordinal),
            "the paragraph's own: " + ParagraphOf(rtf, "Own"));
    }

    private static void ListParagraphsKeepTheirFormatting()
    {
        var item = Items(ReadDocx(Item(1, "Spaced", more: "<w:spacing w:after='120'/><w:contextualSpacing w:val='0'/>")))[0];
        Require(item.SpaceAfter?.Points == 6 && item.Alignment == TextAlignment.Justify && item.LineSpacing is { Factor: 1 },
            $"the paragraph's spacing and its style's alignment: {item.SpaceAfter} {item.Alignment} {item.LineSpacing}");
    }

    private static void ContextualSpacingIsLeftToTheList()
    {
        var item = Items(ReadDocx(Item(1, "Close", more: "<w:spacing w:after='200'/>")))[0];
        Require(item.SpaceAfter is null && item.SpaceBefore is null, "w:contextualSpacing: the list's own spacing: " + item.SpaceAfter);
    }

    private static void LegacyNumberingFollowsTheNumber()
    {
        var document = ReadDocx(Item(2, "Formation", more: "<w:ind w:left='0'/>"));
        var item = Items(document)[0];
        Require(item.LeftIndent?.Points == -36 && item.FirstLineIndent?.Points == 0, $"no indent: {item.LeftIndent} {item.FirstLineIndent}");
        var rtf = WriteRtf(document);
        Require(rtf.Contains(@"\levelfollow2", StringComparison.Ordinal), "nothing follows the number");
        var paragraph = ParagraphOf(rtf, "Formation");
        Require(paragraph.Contains(@"\li0", StringComparison.Ordinal) && paragraph.Contains(@"\fi0", StringComparison.Ordinal), "a zero indent is stated: " + paragraph);
        Require(paragraph.Contains(" 1.}", StringComparison.Ordinal), "the number text without a tab: " + paragraph);
    }

    private static void LegacyIndentLeavesTheStylesHanging()
    {
        var document = ReadDocx(Item(3, "Statute", style: "LawParagraph"));
        Require(document.Numbering.Single(definition => definition.Name == "Numbering3").Levels[0] is { Suffix: ListSuffix.Tab, FirstLineIndent: null },
            "a legacy indent: a tab after the number, no indent of the level's");
        var paragraph = ParagraphOf(WriteRtf(document), "Statute");
        Require(paragraph.Contains(@"\li780", StringComparison.Ordinal) && paragraph.Contains(@"\fi-420", StringComparison.Ordinal), "the style's hanging, as Word: " + paragraph);
    }

    private static void FollowsTheListStyleLink()
    {
        var document = ReadDocx(Item(4, "Roman"));
        var level = document.Numbering.Single(definition => definition.Name == "Numbering4").Levels[0];
        Require(level.Format == ListNumberFormat.UpperRoman && level.LeftIndent?.Points == 72 && level.FirstLineIndent?.Points == -36,
            $"the list style's level: {level.Format} {level.LeftIndent} {level.FirstLineIndent}");
    }

    private static void TheNumberHasTheMarksBold()
    {
        var document = ReadDocx(Item(1, "Bold", mark: "<w:b/><w:sz w:val='20'/>"));
        Require(Items(document)[0].MarkBold == true, "the mark is bold");
        var paragraph = ParagraphOf(WriteRtf(document), "Bold");
        Require(Regex.IsMatch(paragraph, @"\{\\listtext\\pard\\plain[^ ]*\\fs20\\b 1\.\\tab\}"), "the number in the mark's size and bold: " + paragraph);
        var body = DocumentXml(document);
        var properties = body[body.IndexOf("<w:pPr>", StringComparison.Ordinal)..body.IndexOf("</w:pPr>", StringComparison.Ordinal)];
        Require(Regex.IsMatch(properties, "<w:rPr>.*<w:b />.*</w:rPr>"), "DOCX keeps the mark's bold: " + properties);
    }

    private static void WritesTheIndentsToDocx()
    {
        var document = ReadDocx(Item(1, "Level") + Item(1, "Own", more: "<w:ind w:left='0'/>"));
        var numbering = Part(document, "word/numbering.xml");
        Require(numbering.Contains("<w:ind w:left=\"1080\" w:hanging=\"360\" />", StringComparison.Ordinal), "the level's indent: " + numbering);
        var body = DocumentXml(document);
        var own = body[..body.IndexOf("Own", StringComparison.Ordinal)];
        own = own[own.LastIndexOf("<w:p>", StringComparison.Ordinal)..];
        Require(own.Contains("<w:ind w:left=\"0\" />", StringComparison.Ordinal), "the paragraph's whole indent: " + own);
        var back = Items(new DocxDocumentReader().Read(new MemoryStream(Docx(document))).Document);
        Require(back[1].LeftIndent?.Points == -54 && back[0].LeftIndent is null, "read back: " + back[1].LeftIndent);
    }

    private static void ReadsTheRtfIndentsBack()
    {
        var read = ReadRtf(WriteRtf(ReadDocx(Item(1, "Level") + Item(1, "Own", more: "<w:ind w:left='0'/>"))));
        var level = read.Numbering[0].Levels[0];
        Require(level.LeftIndent?.Points == 54 && level.FirstLineIndent?.Points == -18, $"the level's indent: {level.LeftIndent} {level.FirstLineIndent}");
        var items = Items(read);
        Require(items[0].LeftIndent is null && items[0].FirstLineIndent is null && items[1].LeftIndent?.Points == -54,
            $"the paragraphs against the level: {items[0].LeftIndent} {items[0].FirstLineIndent} {items[1].LeftIndent}");
    }

    private static void ReadsWordsLegacyRtf()
    {
        // As Word writes Word 6's numbering: \levelold with its space and indent, the paragraph's own indent.
        var read = ReadRtf(@"{\rtf1\ansi{\*\listtable{\list\listtemplateid1\listsimple{\listlevel\levelnfc0\levelfollow0\levelstartat1\levelold\levelspace0\levelindent0"
            + @"{\leveltext\'02\'00.;}{\levelnumbers\'01;}}\listid7}}{\*\listoverridetable{\listoverride\listid7\listoverridecount0\ls1}}"
            + @"\pard\li0\ls1 Formation\par}");
        var level = read.Numbering[0].Levels[0];
        Require(level.Suffix == ListSuffix.Nothing && level.LeftIndent is null, $"nothing after the number: {level.Suffix} {level.LeftIndent}");
        var item = Items(read)[0];
        Require(item.LeftIndent?.Points == -36 && item.FirstLineIndent?.Points == 0, $"the paragraph at 0: {item.LeftIndent} {item.FirstLineIndent}");
    }

    private static void OdtStatesWholeIndents()
    {
        var document = ReadDocx(Item(1, "Level") + Item(1, "Own", more: "<w:ind w:left='0'/>"));
        using var buffer = new MemoryStream();
        new OdtDocumentWriter().WriteAsync(document, buffer).GetAwaiter().GetResult();
        var package = buffer.ToArray();
        using (var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read))
        {
            var xml = string.Concat(new[] { "content.xml", "styles.xml" }.Select(name => new StreamReader(zip.GetEntry(name)!.Open()).ReadToEnd()));
            Require(Regex.IsMatch(xml, "<style:list-level-label-alignment [^>]*fo:text-indent=\"-18pt\" fo:margin-left=\"54pt\""), "the level's indent");
            Require(xml.Contains("fo:margin-left=\"0pt\"", StringComparison.Ordinal), "the paragraph's whole indent");
        }

        var items = Items(new OdtDocumentReader().Read(new MemoryStream(package)).Document);
        Require(items[0].LeftIndent is null && items[1].LeftIndent?.Points == -54, $"read back against the level: {items[0].LeftIndent} {items[1].LeftIndent}");
    }

    private static void WritesAPdf()
    {
        // The PDF draws each item's number before its text: nothing follows the legacy number, Harvard's is upper Roman.
        var document = ReadDocx(Item(2, "Formation", more: "<w:ind w:left='0'/>") + Item(1, "Level") + Item(4, "Harvard"));
        using var buffer = new MemoryStream();
        new PdfDocumentWriter().WriteAsync(document, buffer).GetAwaiter().GetResult();
        var text = ListLabelChecks.PdfText(buffer.ToArray());
        var parts = new[] { "1.", "Formation", "1.", "Level", "I.", "Harvard" };
        var at = 0;
        foreach (var part in parts)
        {
            var found = text.IndexOf(part, at, StringComparison.Ordinal);
            Require(found >= 0, $"the PDF shows '{part}' after position {at}: {text}");
            at = found + part.Length;
        }
    }

    private static List<ParagraphStyle> Items(PortableDocument document) =>
        document.Sections.SelectMany(section => section.Blocks).OfType<ListBlock>()
            .SelectMany(list => list.Items).Select(item => item.Blocks.OfType<Paragraph>().First().Style).ToList();

    /// <summary>The RTF of the paragraph that holds <paramref name="text"/>, from its \pard to the text.</summary>
    internal static string ParagraphOf(string rtf, string text)
    {
        // (a paragraph starts on a line of its own; the \pard of its \listtext does not)
        var at = rtf.IndexOf(text, StringComparison.Ordinal);
        var start = rtf.LastIndexOf("\n\\pard\\plain", at, StringComparison.Ordinal);
        return rtf[(start + 1)..at];
    }

    internal static string WriteRtf(PortableDocument document)
    {
        using var output = new MemoryStream();
        new RtfDocumentWriter().WriteAsync(document, output).GetAwaiter().GetResult();
        return Encoding.Latin1.GetString(output.ToArray());
    }

    internal static PortableDocument ReadRtf(string rtf) => new RtfDocumentReader().Read(new MemoryStream(Encoding.Latin1.GetBytes(rtf))).Document;

    /// <summary>The document written to DOCX by the writer itself (without the source package it would copy from).</summary>
    private static byte[] Docx(PortableDocument document)
    {
        using var buffer = new MemoryStream();
        new DocxDocumentWriter().WriteAsync(document with { SourcePackage = null }, buffer).GetAwaiter().GetResult();
        var package = buffer.ToArray();
        var errors = DocxPackageValidator.Validate(package);
        Require(errors.Count == 0, "valid package: " + string.Join(" | ", errors));
        return package;
    }

    internal static string Part(PortableDocument document, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(Docx(document)), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string DocumentXml(PortableDocument document) => Part(document, "word/document.xml");

    /// <summary>A DOCX of <paramref name="body"/> with this suite's styles (and <paramref name="moreStyles"/>) and numbering, read.</summary>
    internal static PortableDocument ReadDocx(string body, string moreStyles = "")
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(xml);
            }

            const string W = "xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'";
            Add("[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'>"
                + "<Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/>"
                + "<Default Extension='xml' ContentType='application/xml'/>"
                + "<Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/>"
                + "<Override PartName='/word/styles.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml'/>"
                + "<Override PartName='/word/numbering.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml'/>"
                + "</Types>");
            Add("_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>"
                + "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>");
            Add("word/_rels/document.xml.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>"
                + "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles' Target='styles.xml'/>"
                + "<Relationship Id='rId2' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering' Target='numbering.xml'/>"
                + "</Relationships>");
            Add("word/styles.xml", $"<w:styles {W}>{Styles}{moreStyles}</w:styles>");
            Add("word/numbering.xml", $"<w:numbering {W}>{Numbering}</w:numbering>");
            Add("word/document.xml", $"<w:document {W}><w:body>{body}</w:body></w:document>");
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
