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

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
