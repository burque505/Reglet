using System.Diagnostics;
using System.Text;
using Reglet;

/// <summary>RTF written (ADR-0053 phase 4): the structure of the file, the facade, and what LibreOffice and macOS read.</summary>
internal static class RtfChecks
{
    internal const string Soffice = "/Applications/LibreOffice.app/Contents/MacOS/soffice";

    internal static int Run()
    {
        try
        {
            EscapesText();
            WritesWellFormedRtf();
            WorksThroughTheFacade();
            ReportsWhatItCannotWrite();
            KeepsSecondAuditCases();
            ReadsBackInLibreOffice();
            ReadsBackInTextEdit();
            KeepsAuditCases();
            Console.WriteLine("RTF: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("RTF: " + exception);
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

    internal const string Unicode = "Grüße – Ελληνικά 日本語 😀";

    private static void EscapesText()
    {
        Require(RtfBuilder.Escape(@"a\b{c}") == @"a\\b\{c\}", "control characters");
        Require(RtfBuilder.Escape("ü") == @"\u252?", "Latin-1 as \\u");
        Require(RtfBuilder.Escape("😀") == @"\u-10179?\u-8704?", "a surrogate pair as two signed units: " + RtfBuilder.Escape("😀"));
        Require(RtfBuilder.Escape("a\tb\r\nc\nd") == @"a\tab b\line c\line d", "tab and line breaks: " + RtfBuilder.Escape("a\tb\r\nc\nd"));
        Require(RtfBuilder.Escape("\u00A0\u00AD\u2011\u0001") == @"\~\-\_", "special spaces and hyphens, other controls dropped");
    }

    private static readonly byte[] Png = TestImages.RgbPng(4, 2, 200, 30, 30);

    private static ListBlock Numbered(params ListItem[] items) => new("Numbers", items);

    private static ListBlock Bullets(params ListItem[] items) => new("Bullets", items);

    /// <summary>A document with every kind of content the writer maps.</summary>
    internal static PortableDocument Sample()
    {
        var nested = new TableBlock([new TableRow(new TableCell("inner 1"), new TableCell("inner 2"))]);
        var table = new TableBlock(
        [
            new TableRow(new TableCell("Head A"), new TableCell("Head B"), new TableCell("Head C")) { IsHeader = true },
            new TableRow(new TableCell("wide") { ColumnSpan = 2, Background = Color.FromHex("#FFEE88") }, new TableCell("tall") { RowSpan = 2 }),
            new TableRow(new TableCell("c1"), new TableCell([new Paragraph(new TextRun("with nested")), nested])),
        ]);
        var body = new List<Block>
        {
            new Heading(HeadingLevel.Level1, new TextRun("Report title")),
            new Paragraph(
            [
                new TextRun("Plain, "),
                new TextRun("bold") { Bold = true },
                new TextRun(", "),
                new TextRun("italic") { Italic = true },
                new TextRun(", "),
                new TextRun("red 14pt") { Color = Color.FromHex("#CC0000"), FontSize = Length.FromPoints(14) },
                new TextRun(", "),
                new TextRun("mono") { FontFamily = "Courier New" },
                new TextRun(" x"),
                new TextRun("2") { Baseline = TextBaseline.Superscript },
                new TextRun(" " + Unicode + "\tafter tab\nnext line"),
            ]) { Style = ParagraphStyle.Default with { Alignment = TextAlignment.Justify, LeftIndent = Length.FromPoints(18) } },
            new Paragraph(
            [
                new TextRun("See "),
                new Hyperlink("https://example.com/a?b=1", "the site"),
                new TextRun(" and the note"),
                new Footnote(new Paragraph(new TextRun("The footnote text."))),
                new TextRun(". "),
                new Bookmark("target"),
                new TextRun("Marked"),
                new BookmarkEnd("target"),
                new TextRun(" on page "),
                new PageRefField("target"),
                new TextRun("."),
            ]),
            Numbered(
                new ListItem(new Paragraph(new TextRun("first"))),
                new ListItem([new Paragraph(new TextRun("second")), Bullets(new ListItem(new Paragraph(new TextRun("sub bullet"))))]),
                new ListItem(new Paragraph(new TextRun("third")))),
            table,
            new ImageBlock(Png, ImageMediaType.Png) { Width = Length.FromPoints(80), Height = Length.FromPoints(40), AltText = "red" },
            new Paragraph(
            [
                new TextRun("Reviewed "),
                new Comment(1, "Ann Example", "Check this."),
                new TextRun("text"),
                new CommentEnd(1),
                new TextRun(" "),
                new TrackedChange(2, TrackedChangeKind.Insertion, "Bob") { Date = new DateTimeOffset(2026, 12, 6, 10, 30, 0, TimeSpan.Zero) },
                new TextRun("added"),
                new TrackedChangeEnd(2),
                new TrackedChange(3, TrackedChangeKind.Deletion, "Bob"),
                new TextRun("removed"),
                new TrackedChangeEnd(3),
            ]),
            new PageBreak(),
            new Paragraph(new TextRun("After the page break")),
        };
        var first = new Section(body)
        {
            PageSize = PageSize.A4,
            Margins = new PageMargins(Length.FromCentimeters(2)),
            Header = new HeaderFooter(new Paragraph([new TextRun("Header page "), new PageNumberField()])),
            Footer = new HeaderFooter(new Paragraph(new TextRun("Footer text"))),
        };
        var second = new Section(new Paragraph(new TextRun("Landscape section")))
        {
            PageSize = PageSize.A4,
            Orientation = PageOrientation.Landscape,
        };
        return new PortableDocument(new DocumentMetadata { Title = "RTF sample", Author = "Reglet" }, [first, second])
        {
            Numbering =
            [
                new NumberingDefinition("Numbers", [new NumberingLevel { Kind = ListKind.Number, Format = ListNumberFormat.Decimal }, new NumberingLevel { Kind = ListKind.Bullet }]),
                new NumberingDefinition("Bullets", [new NumberingLevel { Kind = ListKind.Bullet }]),
            ],
        };
    }

    private static (string Rtf, WriteResult Result) Write(PortableDocument document, RtfWriteOptions? options = null)
    {
        using var stream = new MemoryStream();
        var result = new RtfDocumentWriter().WriteAsync(document, stream, options).GetAwaiter().GetResult();
        return (Encoding.ASCII.GetString(stream.ToArray()), result);
    }

    private static void WritesWellFormedRtf()
    {
        var (rtf, _) = Write(Sample());
        Require(rtf.StartsWith(@"{\rtf1\ansi\ansicpg1252\deff0\uc1", StringComparison.Ordinal), "header");
        Require(rtf.All(character => character < 0x80), "ASCII only");
        var depth = 0;
        for (var i = 0; i < rtf.Length; i++)
        {
            if (rtf[i] == '\\')
            {
                i++;
                continue;
            }

            depth += rtf[i] switch { '{' => 1, '}' => -1, _ => 0 };
            Require(depth > 0 || i >= rtf.Length - 2, "the groups close only at the end: " + i);
        }

        Require(depth == 0, "balanced groups");
        foreach (var keyword in new[]
        {
            @"{\fonttbl{\f0", @"\f1\fnil\fcharset0 Courier New;", @"{\colortbl;", @"{\stylesheet", @"heading 1;", @"{\*\listtable", @"\ls1\ilvl0",
            @"{\listtext", @"\ilvl1", @"\trowd", @"\clvmgf", @"\clvmrg", @"\trhdr", @"\nestcell", @"\nestrow", @"\row", @"{\pict\pngblip",
            @"{\field{\*\fldinst HYPERLINK ""https://example.com/a?b=1""}", @"{\*\bkmkstart target}", @"PAGEREF target \\h", @"{\footnote",
            @"{\*\atrfstart 1}", @"{\*\annotation", @"\revised", @"\deleted", @"{\*\revtbl{Unknown;}{Bob;}}", @"\page ", @"\sect",
            @"\lndscpsxn", @"{\header", @"{\footer", @"{\*\fldinst PAGE}", @"{\title RTF sample}", @"\qj", @"\li360", @"\super",
            @"\u26085?",
        })
        {
            Require(rtf.Contains(keyword, StringComparison.Ordinal), "missing " + keyword);
        }

        Require(!rtf.Contains("\\par\n\\cell", StringComparison.Ordinal), "a cell's last paragraph ends with \\cell");
    }

    private static void WorksThroughTheFacade()
    {
        Require(DocumentWriter.FormatFromPath("Letter.RTF") == DocumentFormat.Rtf, ".rtf recognised");
        var directory = Directory.CreateTempSubdirectory("reglet-rtf-");
        try
        {
            var path = Path.Combine(directory.FullName, "sample.rtf");
            DocumentWriter.WriteAsync(Sample(), path).GetAwaiter().GetResult();
            Require(File.ReadAllText(path).StartsWith(@"{\rtf1", StringComparison.Ordinal), "written through the facade");
            CheckSample(DocumentReader.Read(path).Document, "read through the facade");
            var wrongOptions = false;
            try
            {
                using var stream = new MemoryStream();
                DocumentWriter.WriteAsync(Sample(), stream, DocumentFormat.Rtf, new HtmlWriteOptions()).GetAwaiter().GetResult();
            }
            catch (DocumentValidationException)
            {
                wrongOptions = true;
            }

            Require(wrongOptions, "options of another format are refused");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void ReportsWhatItCannotWrite()
    {
        var document = new PortableDocument(new DocumentMetadata(), new Section(
        [
            new Paragraph(new TextRun("before")),
            new ImageBlock(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'/>"), ImageMediaType.Svg),
            new TableOfContents(),
        ]));
        var (rtf, result) = Write(document);
        Require(result.Warnings.Any(warning => warning.Message.Contains("SVG", StringComparison.Ordinal)), "an SVG without fallback is reported");
        Require(result.Warnings.Any(warning => warning.Message.Contains("table of contents", StringComparison.Ordinal)), "the table of contents is noted");
        Require(rtf.Contains(@"TOC \\o ""1-3""", StringComparison.Ordinal), "the TOC field: " + rtf);
    }

    /// <summary>LibreOffice opens the RTF and saves it as DOCX; Reglet reads that DOCX back.</summary>
    private static void ReadsBackInLibreOffice()
    {
        if (!File.Exists(Soffice))
        {
            Console.WriteLine("RTF: LibreOffice is not installed; the check with a foreign reader is skipped.");
            return;
        }

        var work = Directory.CreateTempSubdirectory("reglet-rtf-lo-");
        try
        {
            var source = Path.Combine(work.FullName, "sample.rtf");
            File.WriteAllText(source, Write(Sample()).Rtf, Encoding.ASCII);
            using (var process = Process.Start(new ProcessStartInfo(Soffice, ["--headless", $"-env:UserInstallation=file://{work.FullName}/profile", "--convert-to", "docx", "--outdir", work.FullName, source])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!)
            {
                process.WaitForExit(120_000);
            }

            CheckSample(DocumentReader.Read(Path.Combine(work.FullName, "sample.docx")).Document, "LibreOffice");
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    /// <summary>The sample as a reader gives it back: the RTF written by Reglet, or the file LibreOffice made of it.</summary>
    internal static void CheckSample(PortableDocument document, string what, bool headerRow = true)
    {
        var blocks = document.Sections[0].Blocks;
        Require(what, document.Sections.Count == 2 && document.Sections[1].Orientation == PageOrientation.Landscape, "two sections, the second landscape: " + document.Sections.Count);
        Require(what, blocks[0] is Heading { Level: HeadingLevel.Level1 } heading && Text(heading.Inlines) == "Report title", "the heading: " + blocks[0]);
        var styled = (Paragraph)blocks[1];
        var runs = styled.Inlines.OfType<TextRun>().ToList();
        Require(what, Text(styled.Inlines).Contains(Unicode, StringComparison.Ordinal), "Unicode text: " + Text(styled.Inlines));
        Require(what, runs.Any(run => run.Text == "bold" && run.Bold == true) && runs.Any(run => run.Text == "italic" && run.Italic == true), "bold and italic");
        Require(what, runs.Any(run => run.Text == "red 14pt" && run.Color == Color.FromHex("#CC0000") && run.FontSize?.Points == 14), "colour and size");
        Require(what, runs.Any(run => run.Text == "mono" && run.FontFamily == "Courier New"), "font");
        Require(what, runs.Any(run => run.Text == "2" && run.Baseline == TextBaseline.Superscript), "superscript");
        Require(what, styled.Style.Alignment == TextAlignment.Justify && Math.Abs((styled.Style.LeftIndent?.Points ?? 0) - 18) < 0.1, "alignment and indent");
        var links = (Paragraph)blocks[2];
        Require(what, links.Inlines.OfType<Hyperlink>().Any(link => link.Target == "https://example.com/a?b=1"), "the link");
        Require(what, links.Inlines.OfType<Footnote>().Any(note => Text(((Paragraph)note.Blocks[0]).Inlines).Contains("The footnote text.", StringComparison.Ordinal)), "the footnote");
        Require(what, links.Inlines.OfType<Bookmark>().Any(bookmark => bookmark.Name == "target"), "the bookmark");
        var lists = blocks.OfType<ListBlock>().ToList();
        Require(what, lists.Count > 0 && document.Numbering.Any(definition => definition.Name == lists[0].NumberingName && definition.Levels[0].Kind == ListKind.Number), "a numbered list");
        Require(what, lists.Sum(list => list.Items.Count) >= 3, "the list items: " + lists.Sum(list => list.Items.Count));
        var table = blocks.OfType<TableBlock>().First();
        Require(what, table.Rows.Count == 3 && (table.Rows[0].IsHeader || !headerRow), "the table rows and its header: " + table.Rows.Count);
        Require(what, table.Rows[1].Cells[0].ColumnSpan == 2 && table.Rows[1].Cells[1].RowSpan == 2, "merged cells");
        Require(what, table.Rows[1].Cells[0].Background == Color.FromHex("#FFEE88"), "cell background");
        Require(what, table.Rows[2].Cells.Any(cell => cell.Blocks.OfType<TableBlock>().Any()), "the nested table");
        Require(what, blocks.OfType<ImageBlock>().Any() || blocks.OfType<Paragraph>().Any(paragraph => paragraph.Inlines.OfType<InlineImage>().Any()), "the picture");
        var review = blocks.OfType<Paragraph>().First(paragraph => Text(paragraph.Inlines).StartsWith("Reviewed", StringComparison.Ordinal));
        Require(what, review.Inlines.OfType<Comment>().Any(comment => comment.Author == "Ann Example" && comment.Paragraphs[0] == "Check this."), "the comment");
        Require(what, review.Inlines.OfType<TrackedChange>().Any(change => change.Kind == TrackedChangeKind.Insertion && change.Author == "Bob"), "the insertion");
        Require(what, review.Inlines.OfType<TrackedChange>().Any(change => change.Kind == TrackedChangeKind.Deletion), "the deletion");
        Require(what, document.Sections[0].Header is { } header && header.Blocks.OfType<Paragraph>().Any(paragraph => paragraph.Inlines.OfType<PageNumberField>().Any()), "the header with its page number");
        Require(what, Math.Abs(document.Sections[0].Margins.Left.Points - Length.FromCentimeters(2).Points) < 0.5, "the margins");
        Require(what, document.Metadata.Title == "RTF sample", "the title");
    }

    private static void Require(string what, bool condition, string message) => Require(condition, what + ": " + message);

    /// <summary>The findings of the phase audit, each with its case.</summary>
    private static void KeepsAuditCases()
    {
        static PortableDocument One(params Block[] blocks) => new(new DocumentMetadata(), new Section(blocks));

        // Formatting the paragraph mark switches on does not reach a run that switches it off.
        var (marked, _) = Write(One(new Paragraph([new TextRun("on"), new TextRun("off") { Bold = false, Hidden = false }])
        {
            Style = ParagraphStyle.Default with { Bold = true, Hidden = true },
        }));
        Require(marked.Contains(@"{\plain\f0\fs22 off}", StringComparison.Ordinal) && marked.Contains(@"{\plain\f0\fs22\b\v on}", StringComparison.Ordinal), "runs start plain: " + marked);

        // Index entries are XE fields; a field argument with a backslash is quoted; a semicolon cannot end a table entry.
        var (fields, _) = Write(One(new Paragraph([new TextRun("x") { FontFamily = "Foo;Bar" }, new IndexEntry("Term"), new DocPropertyField(@"a\b")])));
        Require(fields.Contains(@"{\field{\*\fldinst XE ""Term""}{\fldrslt }}", StringComparison.Ordinal), "XE field");
        Require(fields.Contains(@"DOCPROPERTY ""a\\\\b""", StringComparison.Ordinal), "quoted backslash: " + fields);
        Require(fields.Contains(@"\fcharset0 Foo,Bar;}", StringComparison.Ordinal), "font name without its semicolon");

        // Overlapping tracked changes: a run belongs to the change opened last.
        var (changes, _) = Write(One(new Paragraph(
        [
            new TrackedChange(1, TrackedChangeKind.Insertion, "A"), new TrackedChange(2, TrackedChangeKind.Insertion, "B"),
            new TrackedChangeEnd(1), new TrackedChange(3, TrackedChangeKind.Insertion, "C"), new TextRun("text"),
            new TrackedChangeEnd(3), new TrackedChangeEnd(2),
        ])));
        Require(changes.Contains(@"\revised\revauth1 text", StringComparison.Ordinal) && changes.Contains(@"{\*\revtbl{Unknown;}{C;}}", StringComparison.Ordinal), "the innermost change: " + changes);

        // A nested table fits its cell.
        var nested = new TableBlock([new TableRow(new TableCell("n1"), new TableCell("n2"))]);
        var (cells, _) = Write(One(new TableBlock([new TableRow(new TableCell([new Paragraph(new TextRun("o")), nested]), new TableCell("right"))])));
        var inner = cells[cells.IndexOf(@"{\*\nesttableprops", StringComparison.Ordinal)..];
        var innerEdge = int.Parse(inner[(inner.LastIndexOf(@"\cellx", StringComparison.Ordinal) + 6)..].TakeWhile(char.IsDigit).ToArray());
        var outerEdge = int.Parse(cells[(cells.IndexOf(@"\cellx", StringComparison.Ordinal) + 6)..].TakeWhile(char.IsDigit).ToArray());
        Require(innerEdge <= outerEdge, $"nested table {innerEdge} inside its cell {outerEdge}");

        // Even pages: a section without an even band repeats its default one.
        var (bands, _) = Write(new PortableDocument(new DocumentMetadata(),
        [
            new Section(new Paragraph(new TextRun("one"))) { Header = new HeaderFooter(new Paragraph(new TextRun("HDR1"))) },
            new Section(new Paragraph(new TextRun("two"))) { Header = new HeaderFooter(new Paragraph(new TextRun("HDR2"))), EvenHeader = new HeaderFooter(new Paragraph(new TextRun("EVEN2"))) },
        ]));
        Require(bands.Split(@"{\headerl").Length == 3 && bands.Split("HDR1").Length == 3, "even band of the first section: " + bands);

        if (!File.Exists(Soffice))
        {
            return;
        }

        // In LibreOffice: two tables in a list item stay two, and a section without a header shows none.
        var work = Directory.CreateTempSubdirectory("reglet-rtf-audit-");
        try
        {
            var document = new PortableDocument(new DocumentMetadata(),
            [
                new Section(
                [
                    new ListBlock("Bullets", [new ListItem([new Paragraph(new TextRun("item")), new TableBlock([new TableRow(new TableCell("T1"))]), new TableBlock([new TableRow(new TableCell("U1"), new TableCell("U2"))])])]),
                    new Paragraph([new TextRun("on "), new TextRun("off") { Bold = false }]) { Style = ParagraphStyle.Default with { Bold = true } },
                ]) { Header = new HeaderFooter(new Paragraph(new TextRun("HDR1"))) },
                new Section(new Paragraph(new TextRun("two"))),
            ]) { Numbering = [new NumberingDefinition("Bullets", [new NumberingLevel { Kind = ListKind.Bullet }])] };
            var source = Path.Combine(work.FullName, "audit.rtf");
            File.WriteAllText(source, Write(document).Rtf, Encoding.ASCII);
            using (var process = Process.Start(new ProcessStartInfo(Soffice, ["--headless", $"-env:UserInstallation=file://{work.FullName}/profile", "--convert-to", "docx", "--outdir", work.FullName, source])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!)
            {
                process.WaitForExit(120_000);
            }

            var back = DocumentReader.Read(Path.Combine(work.FullName, "audit.docx")).Document;
            var tables = BlockTables(back.Sections[0].Blocks).ToList();
            Require(tables.Count == 2 && tables[0].Rows.Count == 1 && tables[1].Rows[0].Cells.Count == 2, "two tables in a list item: " + tables.Count);
            var runs = back.Sections[0].Blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines.OfType<TextRun>()).ToList();
            Require(runs.Any(run => run.Text.Contains("off", StringComparison.Ordinal) && run.Bold != true), "a run switched off stays off");
            Require(back.Sections.Count == 2 && (back.Sections[1].Header is null || !back.Sections[1].Header!.Blocks.OfType<Paragraph>().Any(paragraph => Text(paragraph.Inlines).Contains("HDR1", StringComparison.Ordinal))), "the second section shows no header");
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    /// <summary>The cases of the audit of 2026-12-09: what a round trip through RTF changed.</summary>
    private static void KeepsSecondAuditCases()
    {
        static PortableDocument Read(string rtf) => new RtfDocumentReader().Read(new MemoryStream(Encoding.Latin1.GetBytes(rtf))).Document;

        // A backslash is the escape character of a field: Word writes it doubled, and the reader takes it so.
        foreach (var target in new[] { @"dir\", @"a\\b", @"http://x/{}\", @"dir\file.docx", "#mark" })
        {
            var (rtf, _) = Write(new PortableDocument(new DocumentMetadata(), new Section([new Paragraph(new Hyperlink(target, "t"))])));
            var back = ((Paragraph)Read(rtf).Sections[0].Blocks[0]).Inlines.OfType<Hyperlink>().SingleOrDefault()?.Target;
            Require(back == target, "a link target with backslashes: " + target + " → " + back);
        }

        var (file, _) = Write(new PortableDocument(new DocumentMetadata(), new Section([new Paragraph(new Hyperlink(@"dir\file.docx", "t"))])));
        Require(file.Contains(@"HYPERLINK ""dir\\\\file.docx""", StringComparison.Ordinal), "backslashes are doubled in the field and again for RTF: " + file);

        // Keywords were joined with spaces, which the reader takes as separators when there is no comma.
        var (info, _) = Write(new PortableDocument(new DocumentMetadata { Keywords = ["machine learning", "AI"] }, new Section([new Paragraph(new TextRun("x"))])));
        var keywords = Read(info).Metadata.Keywords;
        Require(keywords is ["machine learning", "AI"], "keywords with spaces: " + string.Join(" | ", keywords ?? []));

        // The initial of a name starting outside the BMP was half a surrogate pair.
        var (noted, _) = Write(new PortableDocument(new DocumentMetadata(), new Section([new Paragraph([new TextRun("x"), new Comment(1, "\U0001D49Clice Bob", "c")])])));
        var initials = ((Paragraph)Read(noted).Sections[0].Blocks[0]).Inlines.OfType<Comment>().SingleOrDefault()?.Initials;
        Require(initials == "\U0001D49CB", "initials of a name outside the BMP: " + initials);
    }

    private static IEnumerable<TableBlock> BlockTables(IEnumerable<Block> blocks) => blocks.SelectMany(block => block switch
    {
        TableBlock table => [table],
        ListBlock list => list.Items.SelectMany(item => BlockTables(item.Blocks)),
        _ => Enumerable.Empty<TableBlock>(),
    });

    /// <summary>macOS reads RTF with its own reader (TextEdit's); the text and its Unicode come through.</summary>
    private static void ReadsBackInTextEdit()
    {
        const string textutil = "/usr/bin/textutil";
        if (!File.Exists(textutil))
        {
            return;
        }

        var work = Directory.CreateTempSubdirectory("reglet-rtf-tu-");
        try
        {
            var source = Path.Combine(work.FullName, "sample.rtf");
            File.WriteAllText(source, Write(Sample()).Rtf, Encoding.ASCII);
            using (var process = Process.Start(new ProcessStartInfo(textutil, ["-convert", "txt", "-output", Path.Combine(work.FullName, "sample.txt"), source])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!)
            {
                process.WaitForExit(60_000);
            }

            var text = File.ReadAllText(Path.Combine(work.FullName, "sample.txt"));
            Require(text.Contains("Report title", StringComparison.Ordinal) && text.Contains(Unicode, StringComparison.Ordinal), "TextEdit's text: " + text);
            Require(text.Contains("sub bullet", StringComparison.Ordinal) && text.Contains("Head A", StringComparison.Ordinal) && text.Contains("inner 2", StringComparison.Ordinal), "lists and tables as text");
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static string Text(IEnumerable<Inline> inlines) => string.Concat(inlines.Select(inline => inline switch
    {
        TextRun run => run.Text,
        Hyperlink link => Text(link.Inlines),
        _ => string.Empty,
    }));
}
