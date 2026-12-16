using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Reglet;

/// <summary>
/// list labels: a level's marker text as a pattern (<see cref="NumberingLevel.Label"/>: "ARTICLE %1.", "Section %1.%2",
/// "(%3)"), legal numbering and zero-padded numbers, read and written by DOCX, RTF and ODT and drawn by the text writers.
/// </summary>
internal static class ListLabelChecks
{
    internal static int Run()
    {
        try
        {
            DrawsLabels();
            KeepsLabelsInDocx();
            KeepsLabelsInRtf();
            KeepsLabelsInOdt();
            ReadsWordRtfLabels();
            ReadsWordDocxBullets();
            CapsLongLevelTexts();
            ReadsDefaultsAsNull();
            WritesPdf();
            Console.WriteLine("List labels: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("List labels: " + exception);
            return 1;
        }
    }

    private static NumberingDefinition Legal() => new("Legal", [
        new NumberingLevel { Format = ListNumberFormat.UpperRoman, Label = "ARTICLE %1." },
        new NumberingLevel { Format = ListNumberFormat.DecimalZero, Label = "Section %1.%2", LegalNumbering = true },
        new NumberingLevel { Format = ListNumberFormat.LowerLetter, Label = "(%3)" },
    ]);

    private static NumberingDefinition Bullets() => new("Arrows", [new NumberingLevel { Kind = ListKind.Bullet, Label = "\u27A2" }]);

    private static ListItem Item(string text, params ListBlock[] nested)
        => new([new Paragraph(new TextRun(text)), .. nested]);

    private static PortableDocument Sample()
    {
        var list = new ListBlock("Legal", [
            Item("Definitions", new ListBlock("Legal", [
                Item("Terms"),
                Item("Rules", new ListBlock("Legal", [Item("Alpha"), Item("Beta")])),
            ])),
            Item("Loans", new ListBlock("Legal", [Item("Amount")])),
        ]);
        var bullets = new ListBlock("Arrows", [Item("Arrow")]);
        return new PortableDocument(new DocumentMetadata(), new Section([list, bullets])) { Numbering = [Legal(), Bullets()] };
    }

    private static readonly string[] Expected =
        ["ARTICLE I.", "Definitions", "Section 1.01", "Terms", "Section 1.02", "Rules", "(a)", "Alpha", "(b)", "Beta", "ARTICLE II.", "Loans", "Section 2.01", "Amount", "\u27A2", "Arrow"];

    private static void DrawsLabels()
    {
        RequireInOrder(Text(Sample()), Expected, "text");
        RequireInOrder(Write(new RtfDocumentWriter(), Sample()) is var rtf ? Encoding.Latin1.GetString(rtf) : string.Empty,
            ["ARTICLE I.", "Section 1.01", "(b)", "Section 2.01"], "RTF list text");
    }

    private static void KeepsLabelsInDocx()
    {
        var package = Write(new DocxDocumentWriter(), Sample());
        var numbering = Entry(package, "word/numbering.xml");
        Require(numbering.Contains("w:val=\"ARTICLE %1.\"", StringComparison.Ordinal) && numbering.Contains("w:val=\"Section %1.%2\"", StringComparison.Ordinal),
            "the patterns are lvlText");
        Require(numbering.Contains("<w:isLgl />", StringComparison.Ordinal) || numbering.Contains("<w:isLgl/>", StringComparison.Ordinal), "isLgl");
        Require(numbering.Contains("w:val=\"decimalZero\"", StringComparison.Ordinal), "decimalZero");
        var read = new DocxDocumentReader().Read(new MemoryStream(package)).Document;
        SameLabels(read, "DOCX", keepsLegal: true, keepsZero: true);
        RequireInOrder(Text(read), Expected, "DOCX read back");
    }

    private static void KeepsLabelsInRtf()
    {
        var read = new RtfDocumentReader().Read(new MemoryStream(Write(new RtfDocumentWriter(), Sample()))).Document;
        SameLabels(read, "RTF", keepsLegal: true, keepsZero: true);
        RequireInOrder(Text(read), Expected, "RTF read back");
    }

    private static void KeepsLabelsInOdt()
    {
        var package = Write(new OdtDocumentWriter(), Sample());
        var content = Entry(package, "content.xml");
        Require(content.Contains("style:num-prefix=\"Section \"", StringComparison.Ordinal) && content.Contains("text:display-levels=\"2\"", StringComparison.Ordinal),
            "prefix and display levels");
        Require(content.Contains("style:num-prefix=\"(\"", StringComparison.Ordinal) && content.Contains("style:num-suffix=\")\"", StringComparison.Ordinal), "(%3)");
        Require(content.Contains("text:bullet-char=\"\u27A2\"", StringComparison.Ordinal), "the bullet");

        // A bullet outside the Basic Multilingual Plane is two UTF-16 units; both are written, not half of it.
        var wide = new PortableDocument(new DocumentMetadata(), new Section([new ListBlock("Wide", [Item("Diamond")])]))
        {
            Numbering = [new NumberingDefinition("Wide", [new NumberingLevel { Kind = ListKind.Bullet, Label = "\U0001F539" }])],
        };
        Require(Entry(Write(new OdtDocumentWriter(), wide), "content.xml").Contains("text:bullet-char=\"\U0001F539\"", StringComparison.Ordinal), "a bullet outside the BMP");
        var read = new OdtDocumentReader().Read(new MemoryStream(package)).Document;

        Require(content.Contains("style:num-format=\"01, 02, 03, ...\"", StringComparison.Ordinal), "zero-padded numbers");

        // ODF has no legal numbering: the pattern stays, the article's number keeps its own format.
        SameLabels(read, "ODT", keepsLegal: false, keepsZero: true);
        RequireInOrder(Text(read), ["ARTICLE I.", "Section I.01", "(a)", "ARTICLE II.", "Section II.01", "\u27A2"], "ODT read back");
    }

    private static void ReadsWordRtfLabels()
    {
        const string Rtf = @"{\rtf1\ansi\deff0{\fonttbl{\f0 Times New Roman;}{\f1\fcharset2 Symbol;}{\f2\fcharset2 Wingdings;}}"
            + @"{\*\listtable{\list\listtemplateid1"
            + @"{\listlevel\levelnfc1\levelnfcn1\leveljc0\levelfollow0\levelstartat1{\leveltext\leveltemplateid10\'0aARTICLE \'00.;}{\levelnumbers\'09;}\fi-360\li720}"
            + @"{\listlevel\levelnfc22\levelnfcn22\leveljc0\levelfollow0\levelstartat1\levellegal1{\leveltext\'0bSection \'00.\'01;}{\levelnumbers\'09\'0b;}\fi-360\li1440}"
            + @"{\listlevel\levelnfc4\levelnfcn4\leveljc0\levelfollow0\levelstartat1{\leveltext\'03(\'02);}{\levelnumbers\'02;}\fi-360\li2160}"
            + @"\listid1}"
            + @"{\list\listtemplateid2{\listlevel\levelnfc23\levelnfcn23\leveljc0\levelfollow0\levelstartat1{\leveltext\'01\u-3929 ?;}{\levelnumbers;}\f2\fi-360\li720}"
            + @"{\listlevel\levelnfc23\levelnfcn23\leveljc0\levelfollow0\levelstartat1{\leveltext\'01\u-3913 ?;}{\levelnumbers;}\f1\fi-360\li1440}\listid2}}"
            + @"{\*\listoverridetable{\listoverride\listid1\listoverridecount0\ls1}{\listoverride\listid2\listoverridecount0\ls2}}"
            + @"\pard\ls1\ilvl0 One\par\pard\ls1\ilvl1 Two\par\pard\ls1\ilvl2 Three\par\pard\ls2\ilvl0 Square\par\pard\ls2\ilvl1 Round\par}";
        var document = new RtfDocumentReader().Read(new MemoryStream(Encoding.Latin1.GetBytes(Rtf))).Document;
        var legal = document.Numbering.First(definition => definition.Levels[0].Label is not null);
        Require(legal.Levels[0].Label == "ARTICLE %1." && legal.Levels[0].Format == ListNumberFormat.UpperRoman, "level 1: " + legal.Levels[0].Label);
        Require(legal.Levels[1].Label == "Section %1.%2" && legal.Levels[1].LegalNumbering && legal.Levels[1].Format == ListNumberFormat.DecimalZero,
            "level 2: " + legal.Levels[1].Label);
        Require(legal.Levels[2].Label == "(%3)", "level 3: " + legal.Levels[2].Label);
        var bullets = document.Numbering.First(definition => definition.Levels[0].Kind == ListKind.Bullet);
        Require(bullets.Levels[0].Label == "\u25AA", "the Wingdings square becomes U+25AA: " + bullets.Levels[0].Label);
        Require(bullets.Levels[1].Label == "\u2022", "the Symbol bullet becomes U+2022 (not level 2's default): " + bullets.Levels[1].Label);
        RequireInOrder(Text(document), ["ARTICLE I.", "One", "Section 1.01", "Two", "(a)", "Three", "\u25AA", "Square", "\u2022", "Round"], "Word RTF");
    }

    private static void ReadsWordDocxBullets()
    {
        // As Word writes a bullet: U+F0B7 in Symbol, the square U+F0A7 in Wingdings.
        var numbering = "<w:numbering xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:abstractNum w:abstractNumId='0'>"
            + "<w:lvl w:ilvl='0'><w:start w:val='1'/><w:numFmt w:val='bullet'/><w:lvlText w:val='\uF0B7'/><w:rPr><w:rFonts w:ascii='Symbol' w:hAnsi='Symbol'/></w:rPr></w:lvl>"
            + "<w:lvl w:ilvl='1'><w:start w:val='1'/><w:numFmt w:val='bullet'/><w:lvlText w:val='\uF0A7'/><w:rPr><w:rFonts w:ascii='Wingdings' w:hAnsi='Wingdings'/></w:rPr></w:lvl>"
            + "<w:lvl w:ilvl='2'><w:start w:val='1'/><w:numFmt w:val='bullet'/><w:lvlText w:val='o'/><w:rPr><w:rFonts w:ascii='Courier New' w:hAnsi='Courier New'/></w:rPr></w:lvl>"
            + "</w:abstractNum><w:num w:numId='1'><w:abstractNumId w:val='0'/></w:num></w:numbering>";
        var body = "<w:p><w:pPr><w:numPr><w:ilvl w:val='0'/><w:numId w:val='1'/></w:numPr></w:pPr><w:r><w:t>Item</w:t></w:r></w:p>";
        var document = new DocxDocumentReader().Read(new MemoryStream(Docx(body, numbering))).Document;
        var levels = document.Numbering.Single().Levels;
        Require(levels[0].Label is null, "the Symbol bullet is the default bullet of level 1: " + levels[0].Label);
        Require(levels[1].Label == "\u25AA", "the Wingdings square: " + levels[1].Label);
        Require(levels[2].Label == "o", "a letter in an ordinary font stays: " + levels[2].Label);
    }

    private static void CapsLongLevelTexts()
    {
        // Word and RTF allow 255 characters of level text; a longer one is cut there when read.
        var numbering = "<w:numbering xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:abstractNum w:abstractNumId='0'>"
            + "<w:lvl w:ilvl='0'><w:start w:val='1'/><w:numFmt w:val='decimal'/><w:lvlText w:val='" + new string('x', 10000) + "%1.'/></w:lvl>"
            + "<w:lvl w:ilvl='1'><w:start w:val='1'/><w:numFmt w:val='bullet'/><w:lvlText w:val='" + new string('y', 10000) + "'/></w:lvl>"
            + "</w:abstractNum><w:num w:numId='1'><w:abstractNumId w:val='0'/></w:num></w:numbering>";
        var body = "<w:p><w:pPr><w:numPr><w:ilvl w:val='0'/><w:numId w:val='1'/></w:numPr></w:pPr><w:r><w:t>Item</w:t></w:r></w:p>";
        var document = new DocxDocumentReader().Read(new MemoryStream(Docx(body, numbering))).Document;
        var levels = document.Numbering.Single().Levels;
        Require(levels[0].Label?.Length == ListNumbers.MaxLabelLength, "a long number pattern is capped: " + levels[0].Label?.Length);
        Require(levels[1].Label?.Length == ListNumbers.MaxLabelLength, "a long bullet is capped: " + levels[1].Label?.Length);
    }

    private static void ReadsDefaultsAsNull()
    {
        var definition = new NumberingDefinition("Plain", [new NumberingLevel(), new NumberingLevel { Format = ListNumberFormat.LowerLetter }]);
        var list = new ListBlock("Plain", [Item("One", new ListBlock("Plain", [Item("Two")]))]);
        var document = new PortableDocument(new DocumentMetadata(), new Section([list])) { Numbering = [definition] };
        foreach (var (name, read) in new[]
        {
            ("DOCX", new DocxDocumentReader().Read(new MemoryStream(Write(new DocxDocumentWriter(), document))).Document),
            ("RTF", new RtfDocumentReader().Read(new MemoryStream(Write(new RtfDocumentWriter(), document))).Document),
            ("ODT", new OdtDocumentReader().Read(new MemoryStream(Write(new OdtDocumentWriter(), document))).Document),
        })
        {
            var levels = read.Numbering.SelectMany(each => each.Levels).ToList();
            Require(levels.All(level => level.Label is null && !level.LegalNumbering), name + ": the default labels read as null");
            RequireInOrder(Text(read), ["1.", "One", "a.", "Two"], name + " default labels");
        }
    }

    private static void WritesPdf()
    {
        var pdf = Write(new PdfDocumentWriter(), Sample());
        RequireInOrder(PdfText(pdf), Expected.Where(part => part != "\u27A2"), "PDF text");

        // The same lists in a table cell: the labels count the levels above ("Section 2.01" under ARTICLE II).
        var sample = Sample();
        var cell = new TableBlock([new TableRow([new TableCell(sample.Sections[0].Blocks)])]);
        var inCell = Write(new PdfDocumentWriter(), sample with { Sections = [new Section([cell])] });
        RequireInOrder(PdfText(inCell), Expected.Where(part => part != "\u27A2"), "PDF text in a table cell");
    }

    // The text shown with ( … ) Tj, escapes resolved ("\(a\)" is "(a)"), runs of spaces as one.
    internal static string PdfText(byte[] pdf)
        => Regex.Replace(
            string.Join(" ", Regex.Matches(PdfStreams.Decompress(pdf), @"\(((?:\\.|[^\\)])*)\) Tj")
                .Select(match => Regex.Replace(match.Groups[1].Value, @"\\(.)", "$1"))),
            " +",
            " ");

    private static void SameLabels(PortableDocument read, string format, bool keepsLegal, bool keepsZero)
    {
        var legal = read.Numbering.FirstOrDefault(definition => definition.Levels[0].Label == "ARTICLE %1.")
            ?? throw new InvalidOperationException(format + ": no definition with the ARTICLE label: "
                + string.Join(" | ", read.Numbering.Select(definition => definition.Levels[0].Label)));
        Require(legal.Levels[0].Format == ListNumberFormat.UpperRoman, format + ": level 1 format");
        Require(legal.Levels[1].Label == "Section %1.%2", format + ": level 2 label: " + legal.Levels[1].Label);
        Require(legal.Levels[1].LegalNumbering == keepsLegal, format + ": legal numbering");
        Require(legal.Levels[1].Format == (keepsZero ? ListNumberFormat.DecimalZero : ListNumberFormat.Decimal), format + ": level 2 format " + legal.Levels[1].Format);
        Require(legal.Levels[2].Label == "(%3)" && legal.Levels[2].Format == ListNumberFormat.LowerLetter, format + ": level 3: " + legal.Levels[2].Label);
        Require(read.Numbering.Any(definition => definition.Levels[0] is { Kind: ListKind.Bullet, Label: "\u27A2" }), format + ": the bullet");
    }

    private static string Text(PortableDocument document) => Encoding.UTF8.GetString(Write(new TextDocumentWriter(), document));

    private static byte[] Write(IDocumentWriter writer, PortableDocument document)
    {
        using var buffer = new MemoryStream();
        writer.WriteAsync(document, buffer).GetAwaiter().GetResult();
        return buffer.ToArray();
    }

    private static string Entry(byte[] package, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] Docx(string body, string numbering)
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
                + "<Override PartName='/word/numbering.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml'/></Types>");
            Add("_rels/.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>"
                + "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>");
            Add("word/_rels/document.xml.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>"
                + "<Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering' Target='numbering.xml'/></Relationships>");
            Add("word/document.xml", "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body>" + body + "</w:body></w:document>");
            Add("word/numbering.xml", numbering);
        }

        return buffer.ToArray();
    }

    private static void RequireInOrder(string text, IEnumerable<string> parts, string what)
    {
        var position = 0;
        foreach (var part in parts)
        {
            var found = text.IndexOf(part, position, StringComparison.Ordinal);
            Require(found >= 0, $"{what}: '{part}' after position {position} in: {text}");
            position = found + part.Length;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
