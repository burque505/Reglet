using System.Diagnostics;
using System.Text;
using Reglet;

/// <summary>RTF read (ADR-0053 phase 5): Reglet's own files, the constructs Word, WordPad and LibreOffice write, damaged input.</summary>
internal static class RtfReadChecks
{
    internal static int Run()
    {
        try
        {
            ReadsItsOwnSample();
            ReadsTextInEveryEncoding();
            ReadsParagraphFormatting();
            ReadsWordTables();
            ReadsOlderLists();
            ReadsFields();
            ReadsCommentsAtAPoint();
            ReadsSectionsAndBands();
            ReadsPictures();
            RefusesWhatIsNotRtf();
            SurvivesDamagedFiles();
            ReadsLibreOfficeRtf();
            ReadsTextEditRtf();
            ReadsLargeDocuments();
            KeepsAuditCases();
            Console.WriteLine("RTF read: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("RTF read: " + exception);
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

    private static ReadResult Read(string rtf) => Read(Encoding.Latin1.GetBytes(rtf));

    private static ReadResult Read(byte[] rtf) => new RtfDocumentReader().Read(new MemoryStream(rtf));

    private static IReadOnlyList<Block> Blocks(string rtf) => Read(rtf).Document.Sections[0].Blocks;

    private static byte[] Write(PortableDocument document)
    {
        using var stream = new MemoryStream();
        new RtfDocumentWriter().WriteAsync(document, stream).GetAwaiter().GetResult();
        return stream.ToArray();
    }

    private static string Text(IEnumerable<Inline> inlines) => string.Concat(inlines.Select(inline => inline switch
    {
        TextRun run => run.Text,
        Hyperlink link => Text(link.Inlines),
        _ => string.Empty,
    }));

    private static string Text(Block block) => block switch
    {
        Paragraph paragraph => Text(paragraph.Inlines),
        Heading heading => Text(heading.Inlines),
        _ => string.Empty,
    };

    private static void ReadsItsOwnSample()
    {
        var read = Read(Write(RtfChecks.Sample()));
        RtfChecks.CheckSample(read.Document, "Reglet");
        Require(read.Warnings.Count == 0, "no warnings: " + string.Join(" | ", read.Warnings.Select(warning => warning.Message)));
        Require(read.Document.Defaults.FontSize.Points == 11 && read.Document.Defaults.FontFamily == "Calibri", "the default font from \\defchp and \\deff");
        var plain = (Paragraph)read.Document.Sections[0].Blocks[1];
        Require(plain.Inlines.OfType<TextRun>().First().FontSize is null, "a run in the default size states no size");
        var review = read.Document.Sections[0].Blocks.OfType<Paragraph>().First(paragraph => Text(paragraph.Inlines).StartsWith("Reviewed", StringComparison.Ordinal));
        Require(review.Inlines.OfType<TrackedChange>().First().Date == new DateTimeOffset(2026, 12, 6, 10, 30, 0, TimeSpan.Zero), "the date of the insertion");
        Require(review.Inlines.OfType<CommentEnd>().Any(), "the end of the comment's range");
        var paragraph = read.Document.Sections[0].Blocks.OfType<Paragraph>().First(each => each.Inlines.OfType<PageRefField>().Any());
        Require(paragraph.Inlines.OfType<BookmarkEnd>().Any(end => end.Name == "target"), "a bookmark range");
    }

    private static void ReadsTextInEveryEncoding()
    {
        var text = Text(Blocks(@"{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0 Arial;}{\f1\fcharset204 Arial Cyr;}{\f2\fcharset128 MS Mincho;}}\f0 Gr\'fc\'dfe {\f1 \'cf\'f0\'e8} {\f2 \'93\'fa}\par}")[0]);
        Require(text == "Grüße При 日", "Windows-1252, -1251 and Shift-JIS by the font's character set: " + text);
        text = Text(Blocks(@"{\rtf1\uc1 a\u252?b\uc0\u8364 c{\uc2\u955 xy}d{\uc1\u-10179?\u-8704?}\par}")[0]);
        Require(text == "aüb€cλd😀", "\\u with its fallback skipped by \\uc, a surrogate pair: " + text);
        text = Text(Blocks(@"{\rtf1 a\~b\-c\_d\emdash e\tab f\line g\{\}\\\par}")[0]);
        Require(text == "a\u00A0b\u00ADc\u2011d\u2014e\tf\ng{}\\", "special characters: " + text);
        text = Text(Blocks(@"{\rtf1{\upr{ansi}{\*\ud{\u955?}}} {\v hidden}\par}")[0]);
        Require(text == "λ hidden", "\\upr takes the Unicode part: " + text);
        var hidden = ((Paragraph)Blocks(@"{\rtf1{\v hidden}\par}")[0]).Inlines.OfType<TextRun>().Single();
        Require(hidden.Hidden == true, "hidden text");
        var mac = Text(Blocks(@"{\rtf1\mac \'8a\par}")[0]);
        Require(mac == "ä", "the Mac character set: " + mac);
    }

    private static void ReadsParagraphFormatting()
    {
        var blocks = Blocks(@"{\rtf1{\colortbl;\red0\green0\blue255;\red255\green255\blue0;}\pard\qc\li720\ri360\fi-360\sb120\sa240\sl360\slmult1\keepn\tqr\tldot\tx5000\brdrb\brdrs\brdrw15\brdrcf1\cbpat2 centred\par\pard\sl-300\slmult0 exact\par}");
        var style = ((Paragraph)blocks[0]).Style;
        Require(style.Alignment == TextAlignment.Center && style.LeftIndent?.Points == 36 && style.RightIndent?.Points == 18 && style.FirstLineIndent?.Points == -18, "alignment and indents");
        Require(style.SpaceBefore?.Points == 6 && style.SpaceAfter?.Points == 12 && style.KeepWithNext == true, "spacing and keep with next");
        Require(style.LineSpacing is { Rule: LineSpacingRule.Multiple, Factor: 1.5 }, "1.5 lines");
        Require(style.TabStops is [{ Alignment: TabStopAlignment.Right, Leader: TabStopLeader.Dot } tab] && tab.Position.Points == 250, "a right tab with dots");
        Require(style.Borders?.Bottom is { Style: BorderStyle.Single } bottom && bottom.Color == Color.FromHex("#0000FF") && Math.Abs(bottom.Width.Points - 0.75) < 0.01, "the bottom border");
        Require(style.Background == Color.FromHex("#FFFF00"), "the shading");
        Require(((Paragraph)blocks[1]).Style.LineSpacing is { Rule: LineSpacingRule.Exactly } exact && exact.Height.Points == 15, "exact line spacing");
        var heading = Blocks(@"{\rtf1{\stylesheet{\s0 Normal;}{\s2 heading 2;}}\pard\s2 Named\par}")[0];
        Require(heading is Heading { Level: HeadingLevel.Level2 }, "a heading by its style name: " + heading);
    }

    private static void ReadsWordTables()
    {
        // Word's layout: the row's definition before its cells, the first edge left of the margin by the gap.
        const string Row = @"\trowd\trgaph108\trleft-108\trhdr\clbrdrt\brdrs\brdrw4\clbrdrl\brdrs\brdrw4\clbrdrb\brdrs\brdrw4\clbrdrr\brdrs\brdrw4\cellx3000\clbrdrt\brdrs\brdrw4\clbrdrl\brdrs\brdrw4\clbrdrb\brdrs\brdrw4\clbrdrr\brdrs\brdrw4\cellx6000";
        const string Merged = @"\trowd\trgaph108\trleft-108\clmgf\clbrdrt\brdrs\brdrw4\clbrdrl\brdrs\brdrw4\clbrdrb\brdrs\brdrw4\clbrdrr\brdrs\brdrw4\cellx3000\clmrg\clbrdrt\brdrs\brdrw4\clbrdrl\brdrs\brdrw4\clbrdrb\brdrs\brdrw4\clbrdrr\brdrs\brdrw4\cellx6000";
        var blocks = Blocks(@"{\rtf1 " + Row + @"\pard\intbl A\cell B\cell\row" + Merged + @"\pard\intbl AB\cell\cell\row\pard after\par}");
        Require(blocks is [TableBlock, Paragraph], "a table and the paragraph after it: " + blocks.Count);
        var table = (TableBlock)blocks[0];
        Require(table.Rows.Count == 2 && table.Rows[0].IsHeader && table.Rows[0].Cells.Count == 2, "two rows, the first a header");
        Require(table.Rows[1].Cells is [{ ColumnSpan: 2 }], "a horizontal merge");
        Require(table.LeftIndent is null, "Word's default position is no indent");
        Require(table.Border is { Style: BorderStyle.Single } && table.Rows[0].Cells[0].Borders is null, "one border for the table");
        Require(table.ColumnWidths is [var first, _] && Math.Abs(first.Points - 155.4) < 0.1, "column widths from the edges: " + table.ColumnWidths?[0]);
        var bare = (TableBlock)Blocks(@"{\rtf1\trowd\cellx2000\pard\intbl x\cell\row}")[0];
        Require(bare.Border is { Style: BorderStyle.None }, "a table without borders keeps none");
    }

    private static void ReadsOlderLists()
    {
        // WordPad's lists: \pn in the first item, the marker text in \pntext.
        var blocks = Blocks(@"{\rtf1{\fonttbl{\f0 Arial;}{\f1\fcharset2 Symbol;}}\pard{\pntext\f1\'b7\tab}{\*\pn\pnlvlblt\pnf1\pnindent0{\pntxtb\'b7}}\fi-360\li720 one\par{\pntext\f1\'b7\tab}two\par\pard{\pntext 1.\tab}{\*\pn\pnlvlbody\pndec\pnstart1\pnindent0{\pntxta.}}\fi-360\li720 first\par\pard plain\par}");
        Require(blocks is [ListBlock { Items.Count: 2 }, ListBlock { Items.Count: 1 }, Paragraph], "two lists and a paragraph: " + string.Join(", ", blocks));
        var document = Read(@"{\rtf1{\*\listtable{\list{\listlevel\levelnfc0\levelstartat3{\leveltext\'02\'00.;}{\levelnumbers\'01;}}\listid7}}{\*\listoverridetable{\listoverride\listid7\ls1}}\pard\ls1\li720\fi-360 item\par\pard\li720 more\par\pard after\par}").Document;
        var list = (ListBlock)document.Sections[0].Blocks[0];
        Require(document.Numbering.Single(definition => definition.Name == list.NumberingName).Levels[0] is { Kind: ListKind.Number, Start: 3 }, "the level's format and start");
        Require(list.Items[0].Blocks.Count == 2 && document.Sections[0].Blocks[1] is Paragraph, "a further paragraph of the item lines up with its text");
    }

    private static void ReadsFields()
    {
        var read = Read(@"{\rtf1 {\field{\*\fldinst PAGE}{\fldrslt 3}} {\field{\*\fldinst NUMPAGES}{\fldrslt 9}} {\field{\*\fldinst HYPERLINK \\l ""intro""}{\fldrslt go}} {\field{\*\fldinst {\b DATE \\@ ""d.M.yyyy""}}{\fldrslt 1.2.2026}} {\field{\*\fldinst HYPERLINK ""javascript:alert(1)""}{\fldrslt bad}}\par}");
        var inlines = ((Paragraph)read.Document.Sections[0].Blocks[0]).Inlines;
        Require(inlines.OfType<PageNumberField>().Any() && inlines.OfType<PageCountField>().Any(), "page fields");
        Require(inlines.OfType<Hyperlink>().Single() is { Target: "#intro" } link && Text(link.Inlines) == "go", "an internal link");
        Require(inlines.OfType<Field>().Single() is { Instruction: "DATE \\@ \"d.M.yyyy\"", Result: "1.2.2026" }, "another field with its result");
        Require(Read(@"{\rtf1{\field{\*\fldinst DATE}{\fldrslt 1.2.2026}} {\field{\*\fldinst SEQ x}{\fldrslt {\revised\revauth1 2}}} y\par}").Document.Sections[0].Blocks[0] is Paragraph { Inlines: [DateField, TextRun, Field, TrackedChange, TrackedChangeEnd, TextRun] }, "a plain date; a change in a result ends after the field");
        Require(Text(inlines).EndsWith("bad", StringComparison.Ordinal) && read.Warnings.Any(warning => warning.Message.Contains("disallowed", StringComparison.Ordinal)), "a script link is its text");
        var contents = Read(@"{\rtf1\pard{\field{\*\fldinst TOC \\o ""1-2"" \\h}{\fldrslt }}\par}").Document.Sections[0].Blocks[0];
        Require(contents is TableOfContents { MaxLevel: 2 }, "an empty table of contents: " + contents);
        var entries = Read(@"{\rtf1\pard{\field{\*\fldinst TOC \\o ""1-3""}{\fldrslt entry one\par entry two}}\par}");
        Require(entries.Document.Sections[0].Blocks is [TableOfContents { MaxLevel: 3, Entries: [var one, var two] }]
            && Text(one.Inlines).Trim() == "entry one" && Text(two.Inlines).Trim() == "entry two"
            && !entries.Warnings.Any(warning => warning.Message.Contains("table of contents", StringComparison.Ordinal)),
            "a table of contents holds its entries: " + string.Join(", ", entries.Document.Sections[0].Blocks));
    }

    private static void ReadsCommentsAtAPoint()
    {
        var inlines = ((Paragraph)Blocks(@"{\rtf1 here{\*\atnid AE}{\*\atnauthor Ann Example}\chatn{\*\annotation\pard first\par second}after\par}")[0]).Inlines;
        Require(inlines.OfType<Comment>().Single() is { Author: "Ann Example", Initials: "AE", Paragraphs: ["first", "second"] }, "a comment without a range");
        Require(Text(inlines) == "hereafter", "the text around it");
    }

    private static void ReadsSectionsAndBands()
    {
        var sections = Read(@"{\rtf1\sectd\titlepg{\header Main\par}{\headerf First\par}\pard one\par\sect\sectd\pard two\par\sect\sectd\lndscpsxn\pgwsxn16838\pghsxn11906{\header \par}\pard three\par}").Document.Sections;
        Require(sections.Count == 3, "three sections: " + sections.Count);
        Require(Text(sections[0].Header!.Blocks[0]) == "Main" && Text(sections[0].FirstHeader!.Blocks[0]) == "First", "the first section's header and first-page header");
        Require(Text(sections[1].Header!.Blocks[0]) == "Main" && sections[1].FirstHeader is null, "a section without a header has the previous one; no title page, no first header");
        Require(sections[2].Header is null && sections[2].Orientation == PageOrientation.Landscape && Math.Abs(sections[2].PageSize.Width.Points - 595.3) < 0.1, "an empty header ends it; landscape A4");
    }

    private static void ReadsPictures()
    {
        var png = TestImages.RgbPng(2, 2, 10, 20, 30);
        var hex = Convert.ToHexString(png);
        var image = ((Paragraph)Blocks(@"{\rtf1{\*\shppict{\pict\pngblip\picw2\pich2\picwgoal400\pichgoal200\picscalex50 " + hex + @"}}{\nonshppict{\pict\wmetafile8 0102}}\par}")[0]).Inlines.OfType<InlineImage>().Single();
        Require(image.Image.MediaType == ImageMediaType.Png && image.Image.RawData.ToArray().SequenceEqual(png), "the PNG from \\shppict, the fallback skipped");
        Require(image.Image.Width?.Points == 10 && image.Image.Height?.Points == 10, "the size from the goal and the scale");
        var binary = Read(Encoding.Latin1.GetBytes(@"{\rtf1{\pict\pngblip\bin" + png.Length + " ").Concat(png).Concat(Encoding.Latin1.GetBytes(@"}\par}")).ToArray());
        Require(((Paragraph)binary.Document.Sections[0].Blocks[0]).Inlines.OfType<InlineImage>().Any(), "a picture in \\bin");
        var metafile = Read(@"{\rtf1{\pict\wmetafile8 0102}\par}");
        Require(metafile.Warnings.Any(warning => warning.Message.Contains("damaged picture", StringComparison.Ordinal)), "a damaged metafile is reported");
    }

    private static void RefusesWhatIsNotRtf()
    {
        foreach (var bad in new[] { "hello", "", "{\\rt", new string('{', 2) })
        {
            var refused = false;
            try
            {
                Read(bad);
            }
            catch (DocumentValidationException)
            {
                refused = true;
            }

            Require(refused, "not RTF: " + bad);
        }

        var deep = false;
        try
        {
            Read("{\\rtf1" + new string('{', 5000));
        }
        catch (DocumentValidationException)
        {
            deep = true;
        }

        Require(deep, "groups nested too deeply");
        Require(Read(@"{\rtf1}").Document.Sections[0].Blocks.Count == 1, "an empty document has one empty paragraph");
        Require(Text(Blocks(@"{\rtf1 cut off")[0]) == "cut off", "a file cut off keeps its text");
    }

    /// <summary>Damaged copies of a real file: read, or refused with a <see cref="DocumentValidationException"/>.</summary>
    private static void SurvivesDamagedFiles()
    {
        var source = Write(RtfChecks.Sample());
        var pieces = new[] { "{", "}", "\\", "\\bin999999 ", "\\u-1", "\\'", "\\par", "\\cell", "\\row", "\\nestrow", "\\itap9 ", "\\sect", "{\\*\\", "\\field", "\\pict", "{\\footnote ", "\\ls99 ", "\\trowd", "\\cellx-5" };
        for (var seed = 0; seed < 1500; seed++)
        {
            var random = new Random(seed);
            var bytes = new List<byte>(source);
            for (var change = random.Next(1, 8); change > 0; change--)
            {
                var at = random.Next(bytes.Count);
                switch (random.Next(4))
                {
                    case 0:
                        bytes[at] = (byte)random.Next(256);
                        break;
                    case 1:
                        bytes.RemoveRange(at, Math.Min(random.Next(1, 200), bytes.Count - at));
                        break;
                    case 2:
                        bytes.InsertRange(at, Encoding.ASCII.GetBytes(pieces[random.Next(pieces.Length)]));
                        break;
                    default:
                        bytes.RemoveRange(at, bytes.Count - at);
                        break;
                }

                if (bytes.Count == 0)
                {
                    break;
                }
            }

            var watch = Stopwatch.StartNew();
            try
            {
                Read(bytes.ToArray());
            }
            catch (DocumentValidationException)
            {
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"damaged file, seed {seed}: {exception}");
            }

            Require(watch.ElapsedMilliseconds < 2000, $"damaged file, seed {seed}: {watch.ElapsedMilliseconds} ms");
        }
    }

    private static void ReadsLibreOfficeRtf()
    {
        if (!File.Exists(RtfChecks.Soffice))
        {
            Console.WriteLine("RTF read: LibreOffice is not installed; its RTF is not checked.");
            return;
        }

        var work = Directory.CreateTempSubdirectory("reglet-rtf-read-");
        try
        {
            var source = Path.Combine(work.FullName, "sample.docx");
            DocumentWriter.WriteAsync(RtfChecks.Sample(), source).GetAwaiter().GetResult();
            using (var process = Process.Start(new ProcessStartInfo(RtfChecks.Soffice, ["--headless", $"-env:UserInstallation=file://{work.FullName}/profile", "--convert-to", "rtf", "--outdir", work.FullName, source])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!)
            {
                process.WaitForExit(120_000);
            }

            // LibreOffice's RTF export leaves out \trhdr (its DOCX keeps the header row).
            RtfChecks.CheckSample(DocumentReader.Read(Path.Combine(work.FullName, "sample.rtf")).Document, "LibreOffice's RTF", headerRow: false);
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static void ReadsTextEditRtf()
    {
        const string textutil = "/usr/bin/textutil";
        if (!File.Exists(textutil))
        {
            Console.WriteLine("RTF read: textutil is not available; macOS's RTF is not checked.");
            return;
        }

        var work = Directory.CreateTempSubdirectory("reglet-rtf-mac-");
        try
        {
            var source = Path.Combine(work.FullName, "sample.docx");
            DocumentWriter.WriteAsync(RtfChecks.Sample(), source).GetAwaiter().GetResult();
            var target = Path.Combine(work.FullName, "sample.rtf");
            using (var process = Process.Start(new ProcessStartInfo(textutil, ["-convert", "rtf", "-output", target, source]) { RedirectStandardError = true })!)
            {
                process.WaitForExit(60_000);
            }

            var document = DocumentReader.Read(target).Document;
            var blocks = document.Sections.SelectMany(section => section.Blocks).ToList();
            Require(blocks.Any(block => Text(block) == "Report title"), "macOS: the heading's text");
            var runs = blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines).OfType<TextRun>().ToList();
            Require(runs.Any(run => run.Text == "bold" && run.Bold == true) && runs.Any(run => run.Text.Contains(RtfChecks.Unicode, StringComparison.Ordinal)), "macOS: bold and Unicode");
            Require(blocks.OfType<TableBlock>().Any(table => table.Rows.Count >= 3), "macOS: the table");
            Require(blocks.OfType<ListBlock>().Any(), "macOS: the list");
        }
        finally
        {
            work.Delete(recursive: true);
        }
    }

    private static void ReadsLargeDocuments()
    {
        var paragraphs = Enumerable.Range(0, 200_000).Select(index => (Block)new Paragraph(new TextRun("Paragraph " + index))).ToList();
        var rows = Enumerable.Range(0, 20_000).Select(index => new TableRow(new TableCell("a" + index), new TableCell("b" + index))).ToList();
        foreach (var (name, document) in new[]
        {
            ("200,000 paragraphs", new PortableDocument(new DocumentMetadata(), new Section(paragraphs))),
            ("20,000 rows", new PortableDocument(new DocumentMetadata(), new Section(new TableBlock(rows)))),
        })
        {
            var bytes = Write(document);
            var watch = Stopwatch.StartNew();
            var read = Read(bytes).Document;
            Console.WriteLine($"RTF read: {name} in {watch.ElapsedMilliseconds} ms.");
            Require(watch.Elapsed < TimeSpan.FromSeconds(20), name + " read in time");
            Require(read.Sections[0].Blocks.Count == (name.StartsWith("200", StringComparison.Ordinal) ? 200_000 : 1), name + ": every block");
        }
    }

    /// <summary>The findings of the phase audit, each with its case.</summary>
    private static void KeepsAuditCases()
    {
        static void Refused(string rtf, string what)
        {
            var watch = Stopwatch.StartNew();
            var refused = false;
            try
            {
                Read(rtf);
            }
            catch (DocumentValidationException)
            {
                refused = true;
            }

            Require(refused && watch.Elapsed < TimeSpan.FromSeconds(10), what + ": refused in " + watch.ElapsedMilliseconds + " ms");
        }

        // Row definitions with thousands of edges made every row that wide, unbounded by the cell limit.
        Refused(@"{\rtf1\trowd" + string.Concat(Enumerable.Repeat(@"\cellx1", 8000)) + string.Concat(Enumerable.Repeat(@"\pard\intbl a\cell\row", 1100)) + "}", "wide row definitions");
        Refused(@"{\rtf1" + string.Concat(Enumerable.Repeat(@"\pard\intbl\itap64 a\nestcell\nestrow\pard\par", 20000)) + "}", "deep nested cells");
        Refused(@"{\rtf1" + string.Concat(Enumerable.Repeat(@"\page", 1_100_000)) + "}", "page breaks beyond the block limit");

        // Every \tx copied the tab stops before it.
        var watch = Stopwatch.StartNew();
        var tabs = ((Paragraph)Blocks(@"{\rtf1\pard" + string.Concat(Enumerable.Repeat(@"\tx1", 40000)) + @" x\par}")[0]).Style.TabStops;
        Require(tabs?.Count == 64 && watch.Elapsed < TimeSpan.FromSeconds(2), "tab stops: " + tabs?.Count + " in " + watch.ElapsedMilliseconds + " ms");

        // A group inside a style or font entry (Word's \keycode, \panose) started a new entry.
        var styled = Blocks(@"{\rtf1{\stylesheet{\ql Normal;}{\s1\outlinelevel0\sbasedon0{\*\keycode \shift\ctrl 1}heading 1;}}\pard\plain\ql Normal body text\par\pard\s1 Title\par}");
        Require(styled is [Paragraph, Heading { Level: HeadingLevel.Level1 }], "a style with a keyboard shortcut: " + string.Join(", ", styled));
        var font = Read(@"{\rtf1{\fonttbl{\f0 Arial;}{\f35\fnil\fcharset128{\*\panose 02020609040205080304}\'82\'6c\'82\'72 \'96\'be\'92\'a9;}}\pard\f35 \'82\'a0\par}").Document;
        var run = ((Paragraph)font.Sections[0].Blocks[0]).Inlines.OfType<TextRun>().Single();
        Require(run.Text == "あ" && run.FontFamily == "ＭＳ 明朝", "a font entry with a panose group: " + run.Text + " " + run.FontFamily);

        // One value the model refuses rejected the whole document.
        var odd = Read(@"{\rtf1\sectd\cols16 {\xe {\v :sub}}{\xe a\tab b}\pard\sb-120 x\par}").Document;
        Require(odd.Sections[0].TextColumns == 12 && ((Paragraph)odd.Sections[0].Blocks[0]).Style.SpaceBefore is null, "16 columns, negative space before, odd index entries");

        // A picture in a field result (INCLUDEPICTURE) was replaced by the field's text.
        var hex = Convert.ToHexString(TestImages.RgbPng(2, 2, 1, 2, 3));
        var included = ((Paragraph)Blocks(@"{\rtf1{\field{\*\fldinst INCLUDEPICTURE ""x.png"" \\* MERGEFORMAT}{\fldrslt {\pict\pngblip " + hex + @"}}}\par}")[0]).Inlines;
        Require(included.OfType<InlineImage>().Any(), "the picture of INCLUDEPICTURE");
    }
}
