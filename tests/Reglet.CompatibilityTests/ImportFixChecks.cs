using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Reglet;

/// <summary>
/// import fixes: RTF paragraph styles stay named styles, an explicit empty tab list writes no empty w:tabs, and a list
/// item that only holds a nested list (as Word writes deeper ODT levels) writes no empty numbered paragraph.
/// </summary>
internal static class ImportFixChecks
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    internal static int Run()
    {
        try
        {
            KeepsRtfParagraphStyles();
            KeepsRtfStylesInDocx();
            KeepsACustomHeadingStyle();
            TurnsOffWhatTheStyleTurnsOn();
            WritesNoEmptyTabs();
            ClearsTabsOfTheNamedStyle();
            WritesNoEmptyItemBeforeANestedList();
            ReadsWordOdtNestedLists();
            KeepsLevelsOfAListStartingDeeper();
            Console.WriteLine("Import fixes: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Import fixes: " + exception);
            return 1;
        }
    }

    private const string StyledRtf =
        @"{\rtf1\ansi\deff0{\fonttbl{\f0 Calibri;}{\f1 Cambria;}}"
        + @"{\stylesheet{\s0\f0\fs22 Normal;}{\s1\sb240\sa60\keepn\outlinelevel0\b\f1\fs28 heading 1;}{\s2\qj\li360\f0\fs22 Body Text 2;}}"
        + @"\pard\plain\s1\sb240\sa60\keepn\outlinelevel0\b\f1\fs28 Title {\b0 plain}\par"
        + @"\pard\plain\s2\qj\li360\f0\fs22 Body\par"
        + @"\pard\plain\s2\qc\li360\f0\fs22 Centred\par"
        + @"\pard\plain\f0\fs22 Plain\par}";

    private static PortableDocument ReadRtf(string rtf) => new RtfDocumentReader().Read(new MemoryStream(Encoding.Latin1.GetBytes(rtf))).Document;

    private static void KeepsRtfParagraphStyles()
    {
        var document = ReadRtf(StyledRtf);
        var blocks = document.Sections[0].Blocks;

        var heading = blocks.OfType<Heading>().Single();
        Require(heading.Style.StyleName == "Heading1", "the heading names its style: " + heading.Style.StyleName);
        Require(heading.Style.SpaceBefore is null && heading.Style.KeepWithNext is null, "the heading carries no formatting of its style");
        var runs = heading.Inlines.OfType<TextRun>().ToList();
        Require(runs[0].Bold is null && runs[0].FontSize is null && runs[0].FontFamily is null, "a run as its style states nothing");
        Require(runs.Single(run => run.Text == "plain").Bold == false, "not bold in a bold heading is said");

        var paragraphs = blocks.OfType<Paragraph>().ToList();
        Require(paragraphs[0].Style.StyleName == "BodyText2", "Body Text 2 becomes BodyText2: " + paragraphs[0].Style.StyleName);
        Require(paragraphs[0].Style.Alignment is null && paragraphs[0].Style.LeftIndent is null, "the style's alignment and indent are not repeated");
        Require(paragraphs[1].Style.StyleName == "BodyText2" && paragraphs[1].Style.Alignment == TextAlignment.Center, "what differs from the style is kept");
        Require(paragraphs[2].Style.StyleName is null, "Normal names no style");

        var styles = document.Styles.ToDictionary(style => style.StyleName!);
        Require(styles.Count == 2 && !styles.ContainsKey("Normal"), "the style sheet's styles but Normal: " + string.Join(", ", styles.Keys));
        var headingStyle = styles["Heading1"];
        Require(headingStyle.Bold == true && headingStyle.FontSize?.Points == 14 && headingStyle.FontFamily == "Cambria", "the heading style's run formatting");
        Require(headingStyle.SpaceBefore?.Points == 12 && headingStyle.KeepWithNext == true, "the heading style's paragraph formatting");
        Require(styles["BodyText2"].Alignment == TextAlignment.Justify && styles["BodyText2"].LeftIndent?.Points == 18, "the body style's formatting");
    }

    /// <summary>A paragraph or run that turns off what its style turns on says so, rather than inheriting the style's.</summary>
    private static void TurnsOffWhatTheStyleTurnsOn()
    {
        var rtf = @"{\rtf1\ansi\deff0{\fonttbl{\f0 Calibri;}}"
            + @"{\stylesheet{\s0\f0\fs22 Normal;}{\s2\nowidctlpar\tx720\brdrb\brdrs\brdrw10\super\expndtw20\charscalex80\up4 Body Text 2;}}"
            + @"\pard\plain\s2\widctlpar\f0\fs22 {\nosupersub\expndtw0\charscalex100\up0 plain}\par}";
        var paragraph = ReadRtf(rtf).Sections[0].Blocks.OfType<Paragraph>().Single();
        Require(paragraph.Style.StyleName == "BodyText2", "the paragraph names its style");
        Require(paragraph.Style.WidowControl == true, "widow control on against a style without: " + paragraph.Style.WidowControl);
        Require(paragraph.Style.TabStops is { Count: 0 }, "no tabs against a style with tabs");
        Require(paragraph.Style.Borders == ParagraphBorders.None, "no borders against a style with borders");
        var run = paragraph.Inlines.OfType<TextRun>().Single();
        Require(run.Baseline == TextBaseline.Normal && run.CharacterSpacing?.Points == 0 && run.HorizontalScaling == 100 && run.Position?.Points == 0,
            $"the run turns off the style's superscript, spacing, scaling and position: {run.Baseline} {run.CharacterSpacing} {run.HorizontalScaling} {run.Position}");
    }

    private static void KeepsRtfStylesInDocx()
    {
        var body = DocumentXml(ReadRtf(StyledRtf));
        var paragraphs = body.Descendants(W + "p").ToList();
        var title = paragraphs.First(paragraph => Text(paragraph).StartsWith("Title", StringComparison.Ordinal));
        Require(StyleOf(title) == "Heading1", "the DOCX heading has pStyle Heading1: " + StyleOf(title));
        Require(title.Descendants(W + "r").First().Element(W + "rPr")?.Element(W + "b") is null, "the heading's text is bold through its style, not directly");
        Require(StyleOf(paragraphs.First(paragraph => Text(paragraph) == "Body")) == "BodyText2", "the body paragraph has pStyle BodyText2");
    }

    private static void KeepsACustomHeadingStyle()
    {
        // A heading made by a custom style: the outline level is the style's, the runs state nothing of their own.
        var document = ReadRtf(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Calibri;}}"
            + @"{\stylesheet{\s0\f0\fs22 Normal;}{\s15\outlinelevel0\i\f0\fs40 Chapter Title;}}"
            + @"\pard\plain\s15\outlinelevel0\i\f0\fs40 Beginnings\par\pard\plain\f0\fs22 Text\par}");
        var heading = document.Sections[0].Blocks.OfType<Heading>().Single();
        Require(heading.Level == HeadingLevel.Level1, "the outline level makes a first-level heading: " + heading.Level);
        Require(heading.Style.StyleName == "ChapterTitle", "the heading keeps its own style: " + heading.Style.StyleName);
        var run = heading.Inlines.OfType<TextRun>().Single();
        Require(run.Italic is null && run.FontSize is null, "the run states nothing of its style");
        var style = document.Styles.Single(style => style.StyleName == "ChapterTitle");
        Require(style.Italic == true && style.FontSize?.Points == 20, "the style is italic, 20 pt");

        var title = DocumentXml(document).Descendants(W + "p").First();
        Require(StyleOf(title) == "ChapterTitle", "the DOCX heading has pStyle ChapterTitle: " + StyleOf(title));
    }

    private static void WritesNoEmptyTabs()
    {
        var paragraph = new Paragraph(new TextRun("No tabs")) { Style = ParagraphStyle.Default with { TabStops = [] } };
        var body = DocumentXml(new PortableDocument(new DocumentMetadata(), new Section([paragraph])));
        Require(!body.Descendants(W + "tabs").Any(), "an empty tab list with nothing to clear writes no w:tabs");
    }

    private static void ClearsTabsOfTheNamedStyle()
    {
        var tabbed = ParagraphStyle.Default with
        {
            StyleName = "Tabbed",
            TabStops = [new TabStop(Length.FromPoints(72), TabStopAlignment.Left, TabStopLeader.None)],
        };
        var paragraph = new Paragraph(new TextRun("Cleared")) { Style = ParagraphStyle.Default with { StyleName = "Tabbed", TabStops = [] } };
        var body = DocumentXml(new PortableDocument(new DocumentMetadata(), new Section([paragraph])) { Styles = [tabbed] });
        var tabs = body.Descendants(W + "p").Single().Descendants(W + "tabs").SingleOrDefault();
        Require(tabs is not null, "an empty tab list clears the named style's stops");
        var tab = tabs!.Elements(W + "tab").Single();
        Require((string?)tab.Attribute(W + "val") == "clear" && (string?)tab.Attribute(W + "pos") == "1440", "w:tab val=clear at 1440: " + tab);
    }

    private static void WritesNoEmptyItemBeforeANestedList()
    {
        var definition = new NumberingDefinition("Nested", [
            new NumberingLevel { Kind = ListKind.Number },
            new NumberingLevel { Kind = ListKind.Number, Format = ListNumberFormat.LowerLetter },
        ]);
        var inner = new ListBlock("Nested", [new ListItem(new Paragraph(new TextRun("Inner")))]);
        var outer = new ListBlock("Nested", [new ListItem(new Paragraph(new TextRun("First"))), new ListItem(inner), new ListItem(new Paragraph(new TextRun("Second")))]);
        var document = new PortableDocument(new DocumentMetadata(), new Section([outer])) { Numbering = [definition] };
        var body = DocumentXml(document);
        var numbered = body.Descendants(W + "p").Where(paragraph => paragraph.Descendants(W + "numPr").Any()).Select(Text).ToList();
        Require(numbered.SequenceEqual(["First", "Inner", "Second"]), "only the items with text are numbered: " + string.Join(" | ", numbered));

        // RTF too: no empty numbered paragraph, so the item after the nested list is 2.
        using var rtf = new MemoryStream();
        new RtfDocumentWriter().WriteAsync(document, rtf).GetAwaiter().GetResult();
        var read = new RtfDocumentReader().Read(new MemoryStream(rtf.ToArray())).Document;
        using var text = new MemoryStream();
        new TextDocumentWriter().WriteAsync(read, text).GetAwaiter().GetResult();
        var lines = Encoding.UTF8.GetString(text.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Require(lines.SequenceEqual(["1.\tFirst", "a.\tInner", "2.\tSecond"]), "RTF numbers: " + string.Join(" | ", lines));
    }

    private static void ReadsWordOdtNestedLists()
    {
        // Word writes a level 3 item so: each outer level is a list item holding only the next list.
        const string Body =
            "<text:list text:style-name='L1'><text:list-item><text:p>One</text:p></text:list-item>"
            + "<text:list-item><text:list><text:list-item><text:list><text:list-item><text:p>Deep</text:p></text:list-item>"
            + "</text:list></text:list-item></text:list></text:list-item>"
            + "<text:list-item><text:p>Two</text:p></text:list-item></text:list>";
        var body = DocumentXml(ReadOdt(Body));
        var numbered = body.Descendants(W + "p").Where(paragraph => paragraph.Descendants(W + "numPr").Any()).ToList();
        Require(numbered.Select(Text).SequenceEqual(["One", "Deep", "Two"]), "no empty numbered paragraphs: " + string.Join(" | ", numbered.Select(Text)));
        var levels = numbered.Select(paragraph => (string?)paragraph.Descendants(W + "ilvl").Single().Attribute(W + "val")).ToList();
        Require(levels.SequenceEqual(["0", "2", "0"]), "Deep sits at level 3: " + string.Join(",", levels));
    }

    private static void KeepsLevelsOfAListStartingDeeper()
    {
        // The list opens at level 2 (Word does so under an unnumbered heading): two level 3 items stay side by side.
        const string Rtf = @"{\rtf1\ansi{\*\listtable{\list{\listlevel\levelnfc0{\leveltext\'02\'00.;}}{\listlevel\levelnfc4{\leveltext\'02\'01.;}}"
            + @"{\listlevel\levelnfc2{\leveltext\'02\'02.;}}\listid1}}{\*\listoverridetable{\listoverride\listid1\ls1}}"
            + @"\pard\ls1\ilvl1 Bee\par\pard\ls1\ilvl2 First\par\pard\ls1\ilvl2 Second\par\pard\ls1\ilvl1 Sea\par}";
        var document = ReadRtf(Rtf);
        var body = DocumentXml(document);
        var numbered = body.Descendants(W + "p").Where(paragraph => paragraph.Descendants(W + "numPr").Any()).ToList();
        var levels = numbered.Select(paragraph => Text(paragraph) + ":" + (string?)paragraph.Descendants(W + "ilvl").Single().Attribute(W + "val")).ToList();
        Require(levels.SequenceEqual(["Bee:1", "First:2", "Second:2", "Sea:1"]), "each item at its own level: " + string.Join(", ", levels));
        using var text = new MemoryStream();
        new TextDocumentWriter().WriteAsync(document, text).GetAwaiter().GetResult();
        var written = Encoding.UTF8.GetString(text.ToArray());
        Require(written.Contains("ii.", StringComparison.Ordinal) && written.Contains("b.", StringComparison.Ordinal), "Second is ii. and Sea is b.: " + written);
    }

    private static PortableDocument ReadOdt(string bodyXml)
    {
        const string Namespaces = " xmlns:office='urn:oasis:names:tc:opendocument:xmlns:office:1.0'"
            + " xmlns:text='urn:oasis:names:tc:opendocument:xmlns:text:1.0'"
            + " xmlns:style='urn:oasis:names:tc:opendocument:xmlns:style:1.0'";
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("content.xml").Open(), new UTF8Encoding(false));
            writer.Write($"<office:document-content{Namespaces}><office:body><office:text>{bodyXml}</office:text></office:body></office:document-content>");
        }

        buffer.Position = 0;
        return DocumentReader.Read(buffer, DocumentFormat.Odt).Document;
    }

    private static XElement DocumentXml(PortableDocument document)
    {
        using var buffer = new MemoryStream();
        new DocxDocumentWriter().WriteAsync(document, buffer).GetAwaiter().GetResult();
        var package = buffer.ToArray();
        var errors = DocxPackageValidator.Validate(package);
        Require(errors.Count == 0, "valid package: " + string.Join(" | ", errors));
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        using var stream = zip.GetEntry("word/document.xml")!.Open();
        return XDocument.Load(stream).Root!;
    }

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
