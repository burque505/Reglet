using System.Text.RegularExpressions;
using Reglet;

/// <summary>
/// An RTF copy of a manual table of contents (a DOCX of headings and numbered entries with dotted right tabs, numbered
/// in lower Roman) is laid out by Word as the DOCX is. The section's page numbers keep their start and format
/// (<see cref="Section.PageNumberFormat"/>, DOCX <c>w:pgNumType</c>, RTF <c>\pgnlcrm</c>). A heading style the document
/// defines is what it says: what it leaves unset is off or zero, not the writers' heading defaults. A list entry under
/// Word's default level indents keeps the level's hanging indent and its own zero spacing, and the tab after its number
/// goes to the hanging indent (RTF <c>\noindnmbrts</c>), not to the dotted tab at the end of the line.
/// </summary>
internal static class ContentsTemplateChecks
{
    // A heading 2 as a contents template defines it: 12 pt, no bold, no space.
    private const string HeadingStyle =
        "<w:style w:type='paragraph' w:styleId='Heading2'><w:name w:val='heading 2'/><w:basedOn w:val='Standard'/>"
        + "<w:pPr><w:spacing w:after='0' w:line='240' w:lineRule='auto'/><w:outlineLvl w:val='1'/></w:pPr>"
        + "<w:rPr><w:sz w:val='24'/></w:rPr></w:style>";

    internal static int Run()
    {
        try
        {
            KeepsThePageNumbering();
            HeadingsAreAsTheirStyleSays();
            EntriesKeepTheLevelsHangingAndTheirSpacing();
            OdtCopiesAreAsWordLaysThemOut();
            OdtContentsKeepTheDocumentsEntryStyles();
            OdtContentsKeepTheirEntries();
            OdtPagesKeepTheirFooterInWord();
            OdtNumbersAndMarksAsWordShowsThem();
            Console.WriteLine("Contents template copies: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Contents template copies: " + exception);
            return 1;
        }
    }

    private static void KeepsThePageNumbering()
    {
        var document = ListIndentChecks.ReadDocx(
            "<w:p><w:r><w:t>Contents</w:t></w:r></w:p>"
            + "<w:sectPr><w:pgSz w:w='12240' w:h='15840'/><w:pgNumType w:fmt='lowerRoman' w:start='3'/></w:sectPr>");
        var section = document.Sections[0];
        Require(section.PageNumberFormat == ListNumberFormat.LowerRoman && section.PageNumberStart == 3,
            $"DOCX: the page numbering read: {section.PageNumberFormat} {section.PageNumberStart}");

        var rtf = ListIndentChecks.WriteRtf(document);
        Require(rtf.Contains(@"\pgnrestart\pgnstarts3\pgnlcrm", StringComparison.Ordinal), "RTF: the page numbering written");
        var back = ListIndentChecks.ReadRtf(rtf).Sections[0];
        Require(back.PageNumberFormat == ListNumberFormat.LowerRoman && back.PageNumberStart == 3,
            $"RTF: the page numbering read: {back.PageNumberFormat} {back.PageNumberStart}");

        var xml = ListIndentChecks.Part(document, "word/document.xml");
        Require(Regex.IsMatch(xml, @"<w:pgNumType w:fmt=""lowerRoman"" w:start=""3"""), "DOCX: the page numbering written");

        var footed = document with
        {
            Sections = [section with { Footer = new HeaderFooter([new Paragraph([new TextRun("Page "), new PageNumberField()])]) }],
        };
        using var pdf = new MemoryStream();
        new PdfDocumentWriter().WriteAsync(footed, pdf).GetAwaiter().GetResult();
        var text = string.Join("\n", new PdfDocumentReader().ReadPageTexts(new MemoryStream(pdf.ToArray())));
        Require(text.Contains("Page iii", StringComparison.Ordinal), "PDF: the page number as the section shows it: " + text);
    }

    private static void HeadingsAreAsTheirStyleSays()
    {
        var document = ListIndentChecks.ReadDocx("<w:p><w:pPr><w:pStyle w:val='Heading2'/></w:pPr><w:r><w:t>ABSTRACT</w:t></w:r></w:p>", HeadingStyle);
        var heading = document.Sections[0].Blocks.OfType<Heading>().Single();
        Require(heading.Style.Bold == false && heading.Style.SpaceBefore?.Points == 0 && heading.Style.KeepWithNext == false,
            $"the style's heading: {heading.Style.Bold} {heading.Style.SpaceBefore} {heading.Style.KeepWithNext}");

        var paragraph = ListIndentChecks.ParagraphOf(ListIndentChecks.WriteRtf(document), "ABSTRACT");
        Require(!Regex.IsMatch(paragraph, @"\\b(?![a-z])") && !paragraph.Contains(@"\sb", StringComparison.Ordinal)
            && !paragraph.Contains(@"\keepn", StringComparison.Ordinal), "RTF: not bold, no space before, not kept: " + paragraph);
    }

    private static void EntriesKeepTheLevelsHangingAndTheirSpacing()
    {
        var document = ListIndentChecks.ReadDocx(
            "<w:p><w:pPr><w:pStyle w:val='ListParagraph'/><w:numPr><w:ilvl w:val='0'/><w:numId w:val='6'/></w:numPr>"
            + "<w:tabs><w:tab w:val='right' w:leader='dot' w:pos='9101'/></w:tabs><w:spacing w:after='0'/></w:pPr>"
            + "<w:r><w:t>INTRODUCTION</w:t></w:r><w:r><w:tab/><w:t>1</w:t></w:r></w:p>");
        var item = document.Sections[0].Blocks.OfType<ListBlock>().Single().Items[0].Blocks.OfType<Paragraph>().Single().Style;
        Require(item.FirstLineIndent is null && item.SpaceAfter?.Points == 0,
            $"the level's hanging and the entry's zero spacing: {item.FirstLineIndent} {item.SpaceAfter}");
        var level = document.Numbering.Single(definition => definition.Name == "Numbering6").Levels[0];
        Require(level.LeftIndent is null && level.FirstLineIndent is null, $"the default level indents are unset: {level.LeftIndent} {level.FirstLineIndent}");

        var rtf = ListIndentChecks.WriteRtf(document);
        var paragraph = ListIndentChecks.ParagraphOf(rtf, "INTRODUCTION");
        Require(paragraph.Contains(@"\li720\fi-360\sa0", StringComparison.Ordinal), "RTF: the entry's indents and spacing: " + paragraph);
        Require(rtf.Contains(@"\noindnmbrts", StringComparison.Ordinal), "RTF: the number's tab goes to the hanging indent");
    }

    /// <summary>
    /// An ODT copy as LibreOffice lays out the DOCX: the dotted leader drawn (<c>style:leader-style</c>, not only its
    /// text), the entries' indents restated beside their tab stops (ODF counts a tab stop from the indent), entries
    /// alike sharing one style although each has its own tab stop list, the numbers in the paragraph mark's font
    /// (<c>loext:marker-style-name</c> with settings LibreOffice applies only under a declared <c>ooo</c> prefix), the
    /// page numbers in the section's format and the footer in its paragraph's font (declared in styles.xml).
    /// </summary>
    private static void OdtCopiesAreAsWordLaysThemOut()
    {
        const string Entry = "<w:p><w:pPr><w:pStyle w:val='ListParagraph'/><w:numPr><w:ilvl w:val='0'/><w:numId w:val='6'/></w:numPr>"
            + "<w:tabs><w:tab w:val='right' w:leader='dot' w:pos='9101'/></w:tabs><w:spacing w:after='0'/>"
            + "<w:rPr><w:rFonts w:ascii='Times New Roman' w:hAnsi='Times New Roman'/><w:sz w:val='24'/></w:rPr></w:pPr>"
            + "<w:r><w:rPr><w:rFonts w:ascii='Times New Roman' w:hAnsi='Times New Roman'/></w:rPr><w:t>{0}</w:t></w:r>"
            + "<w:r><w:tab/><w:t>#</w:t></w:r></w:p>";
        var document = ListIndentChecks.ReadDocx(
            string.Format(Entry, "INTRODUCTION") + string.Format(Entry, "METHODOLOGY") + string.Format(Entry, "RESULTS")
            + string.Format(Entry, "DISCUSSION")
            + "<w:sectPr><w:pgSz w:w='12240' w:h='15840'/><w:pgNumType w:fmt='lowerRoman' w:start='3'/></w:sectPr>");
        var section = document.Sections[0];
        document = document with
        {
            Sections =
            [
                section with
                {
                    Footer = new HeaderFooter([new Paragraph([new PageNumberField()]) { Style = new ParagraphStyle { FontFamily = "Garamond" } }]),
                },
            ],
        };

        var (content, styles, settings) = Odt(document);
        Require(Regex.IsMatch(content, @"<style:tab-stop [^>]*style:leader-style=""dotted"" style:leader-text=""\."""),
            "ODT: the leader drawn dotted");
        var tabbed = Regex.Matches(content, @"<style:style style:name=""(P\d+)""[^>]*><style:paragraph-properties ([^>]*)><style:tab-stops>")
            .Select(match => (Name: match.Groups[1].Value, Properties: match.Groups[2].Value)).ToList();
        // The middle entries are alike (the first also starts the page numbering, the last ends the list).
        string StyleOf(string text) => Regex.Match(content, $@"<text:p text:style-name=""(P\d+)""[^>]*>(?:<text:span[^>]*>)?{text}<").Groups[1].Value;
        Require(StyleOf("METHODOLOGY") is { Length: > 0 } middle && middle == StyleOf("RESULTS"),
            $"ODT: the entries alike share one style: {StyleOf("METHODOLOGY")} {StyleOf("RESULTS")}");
        Require(tabbed.Count > 0 && tabbed[0].Properties.Contains("fo:margin-left=\"36pt\"", StringComparison.Ordinal)
            && tabbed[0].Properties.Contains("fo:text-indent=\"-18pt\"", StringComparison.Ordinal),
            "ODT: the entry's indents beside its tab stops: " + tabbed[0].Properties);

        var marker = Regex.Match(content, @"<text:p text:style-name=""P\d+"" loext:marker-style-name=""(T\d+)""");
        Require(marker.Success, "ODT: the number takes the paragraph mark's formatting");
        Require(Regex.IsMatch(content, $@"<style:style style:name=""{marker.Groups[1].Value}""[^>]*><style:text-properties [^>]*style:font-name=""Times New Roman"""),
            "ODT: the mark's style names its font");
        Require(settings.Contains("xmlns:ooo=\"http://openoffice.org/2004/office\"", StringComparison.Ordinal)
            && Regex.IsMatch(settings, @"config:name=""ooo:configuration-settings""")
            && Regex.IsMatch(settings, @"config:name=""ApplyParagraphMarkFormatToNumbering"" config:type=""boolean"">true<")
            && Regex.IsMatch(settings, @"config:name=""AddExternalLeading"" config:type=""boolean"">true<")
            && Regex.IsMatch(settings, @"config:name=""UseFormerLineSpacing"" config:type=""boolean"">false<")
            && Regex.IsMatch(settings, @"config:name=""IgnoreFirstLineIndentInNumbering"" config:type=""boolean"">false<"),
            "ODT: the Word layout settings, under the ooo prefix: " + settings);

        Require(Regex.IsMatch(styles, @"<style:page-layout-properties [^>]*style:num-format=""i"""), "ODT: the page numbers in lower Roman");
        Require(Regex.IsMatch(styles, @"<style:font-face style:name=""Garamond"""), "ODT: styles.xml declares the footer paragraph's font");
        using var stream = new MemoryStream(OdtBytes(document));
        var back = new OdtDocumentReader().Read(stream).Document.Sections[0];
        Require(back.PageNumberFormat == ListNumberFormat.LowerRoman, "ODT: the page number format read: " + back.PageNumberFormat);
    }

    /// <summary>
    /// A table of contents in a document with its own TOC styles (from Word) uses them: no automatic style of the same
    /// name hides them; the levels the document lacks still get theirs.
    /// </summary>
    private static void OdtContentsKeepTheDocumentsEntryStyles()
    {
        var document = PortableDocument.Create().Build() with
        {
            Styles = [new ParagraphStyle { StyleName = "TOC2", SpaceAfter = Length.FromPoints(5) }],
            Sections = [new Section([new TableOfContents(), new Heading(HeadingLevel.Level1, new TextRun("One")), new Heading(HeadingLevel.Level2, new TextRun("Two"))])],
        };
        var (content, styles, _) = Odt(document);
        Require(!content.Contains("style:name=\"TOC2\"", StringComparison.Ordinal), "ODT: no automatic TOC2 hides the document's");
        Require(content.Contains("style:name=\"TOC1\"", StringComparison.Ordinal), "ODT: the missing TOC1 still written");
        Require(styles.Contains("style:name=\"TOC2\"", StringComparison.Ordinal), "ODT: the document's TOC2 written");
    }

    /// <summary>
    /// A table of contents read with its entries (Word's last result) keeps them in the ODT: text, tab and page
    /// number, linked to the heading through LibreOffice's index link style (no formatting of its own, so the entry
    /// is not drawn as a blue underlined link), which styles.xml defines.
    /// </summary>
    private static void OdtContentsKeepTheirEntries()
    {
        var entry = new Paragraph([new Hyperlink("#_Toc1", [new TextRun("Foreword"), new TextRun("\t7")])])
        {
            Style = new ParagraphStyle { TabStops = [new TabStop(Length.FromPoints(400), TabStopAlignment.Right, TabStopLeader.Dot)] },
        };
        var document = PortableDocument.Create().Build() with
        {
            Sections = [new Section([new TableOfContents { Entries = [entry] }, new Heading(HeadingLevel.Level1, new TextRun("Foreword"))])],
        };
        var (content, styles, _) = Odt(document);
        var body = Regex.Match(content, "<text:index-body>.*?</text:index-body>").Value;
        Require(Regex.IsMatch(body, @"<text:a [^>]*text:style-name=""Index_20_Link"" text:visited-style-name=""Index_20_Link""[^>]*>Foreword<text:tab />7</text:a>"),
            "ODT: the entry as read, linked through the index link style: " + body);
        Require(Regex.IsMatch(styles, @"<style:style style:name=""Index_20_Link"" style:display-name=""Index Link"" style:family=""text"""),
            "ODT: styles.xml defines the index link style");
    }

    /// <summary>
    /// Word, opening the .odt, keeps a page's footer only when the first paragraph names the master page, and takes
    /// the page margin plus the footer's minimum height as its bottom margin: the minimum height is the whole band,
    /// its spacing within it (dynamic spacing).
    /// </summary>
    private static void OdtPagesKeepTheirFooterInWord()
    {
        var document = PortableDocument.Create().Paragraph("Body").Build();
        document = document with
        {
            Sections = [document.Sections[0] with { Footer = new HeaderFooter([new Paragraph([new TextRun("Page "), new PageNumberField()])]) }],
        };
        var (content, styles, _) = Odt(document);
        Require(Regex.IsMatch(content, @"<style:style style:name=""P\d+"" style:family=""paragraph""[^>]* style:master-page-name=""Standard"""),
            "ODT: the first paragraph names the master page");
        var band = Regex.Match(styles, @"<style:footer-style><style:header-footer-properties fo:min-height=""([\d.]+)pt"" fo:margin-top=""([\d.]+)pt"" style:dynamic-spacing=""true""");
        var margin = Regex.Match(styles, @"<style:page-layout-properties [^>]*fo:margin-bottom=""([\d.]+)pt""");
        Require(band.Success && margin.Success, "ODT: the footer band with dynamic spacing: " + styles);
        var bottom = double.Parse(margin.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
            + double.Parse(band.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Require(Math.Abs(bottom - document.Sections[0].Margins.Bottom.Points) < 0.01,
            $"ODT: page margin plus the band is the section's bottom margin: {bottom} {document.Sections[0].Margins.Bottom}");
    }

    /// <summary>
    /// Word, opening the .odt, ignores loext:marker-style-name: it takes a number's formatting from its list level's
    /// text style, and a paragraph mark's (last line's) size from the paragraph style. So the level names the items'
    /// mark style, the paragraph style states the mark's size, and a run without a size of its own states the text's.
    /// </summary>
    private static void OdtNumbersAndMarksAsWordShowsThem()
    {
        var document = ListIndentChecks.ReadDocx(
            "<w:p><w:pPr><w:numPr><w:ilvl w:val='0'/><w:numId w:val='6'/></w:numPr>"
            + "<w:rPr><w:b/><w:sz w:val='20'/></w:rPr></w:pPr>"
            + "<w:r><w:rPr><w:b/><w:sz w:val='20'/></w:rPr><w:t>Formation.</w:t></w:r><w:r><w:t>Plain text</w:t></w:r></w:p>");
        var item = document.Sections[0].Blocks.OfType<ListBlock>().Single().Items[0].Blocks.OfType<Paragraph>().Single();
        var textSize = item.Style.FontSize?.Points ?? document.Defaults.FontSize.Points;
        Require(item.Style.MarkFontSize?.Points == 10 && Math.Abs(textSize - 10) > 0.01, $"the mark is 10 pt, the text {textSize} pt");

        var (content, _, _) = Odt(document);
        var marker = Regex.Match(content, @"loext:marker-style-name=""(T\d+)""").Groups[1].Value;
        Require(marker.Length > 0 && Regex.IsMatch(content, $@"<text:list-level-style-number text:level=""1"" text:style-name=""{marker}"""),
            "ODT: the level's number takes the mark style");
        var paragraphStyle = Regex.Match(content, @"<text:p text:style-name=""(P\d+)"" loext:marker").Groups[1].Value;
        Require(Regex.IsMatch(content, $@"<style:style style:name=""{paragraphStyle}""[^>]*>.*?<style:text-properties [^>]*fo:font-size=""10pt""[^>]*/></style:style>"),
            "ODT: the paragraph style states the mark's size");
        var plain = Regex.Match(content, @"<text:span text:style-name=""(T\d+)"">Plain<text:s />text</text:span>").Groups[1].Value;
        var size = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{textSize:0.##}pt");
        Require(plain.Length > 0 && Regex.IsMatch(content, $@"<style:style style:name=""{plain}""[^>]*><style:text-properties [^>]*fo:font-size=""{size}"""),
            $"ODT: the run without a size states the text's ({size})");
    }

    private static byte[] OdtBytes(PortableDocument document)
    {
        using var buffer = new MemoryStream();
        new OdtDocumentWriter().WriteAsync(document, buffer).GetAwaiter().GetResult();
        return buffer.ToArray();
    }

    private static (string Content, string Styles, string Settings) Odt(PortableDocument document)
    {
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(OdtBytes(document)));
        string Entry(string name)
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open(), System.Text.Encoding.UTF8);
            return reader.ReadToEnd();
        }

        return (Entry("content.xml"), Entry("styles.xml"), Entry("settings.xml"));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
