using System.Text;
using System.Text.Json;
using Reglet;

/// <summary>Markdown and plain text (ADR-0053): the CommonMark spec examples, GFM extensions, reading, writing, round trip.</summary>
internal static class MarkdownChecks
{
    internal static int Run()
    {
        try
        {
            PassesCommonMarkSpec();
            ReadsGfmExtensions();
            ReadsIntoTheModel();
            IsSafe();
            WritesAndRoundTrips();
            EscapesText();
            KeepsAuditCases();
            KeepsSecondAuditCases();
            ReadsAndWritesPlainText();
            WorksThroughTheFacade();
            ConvertsToOtherFormats();
            StaysFastOnHostileInput();
            RejectsMalformedInputCleanly();
            Console.WriteLine("Markdown: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Markdown: " + exception);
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

    /// <summary>
    /// Example 25 names character references that only HTML5 knows (&amp;HilbertSpace;, &amp;ngE;…); .NET decodes the
    /// HTML 4 set, so they stay as written (a documented boundary of ADR-0053).
    /// </summary>
    private static readonly HashSet<int> KnownDifferences = [25];

    private static void PassesCommonMarkSpec()
    {
        var path = Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "commonmark", "spec-0.31.2.json");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var failures = new List<string>();
        var count = 0;
        foreach (var example in json.RootElement.EnumerateArray())
        {
            count++;
            var number = example.GetProperty("example").GetInt32();
            var markdown = example.GetProperty("markdown").GetString()!;
            var expected = example.GetProperty("html").GetString()!;
            string actual;
            try
            {
                actual = MarkdownDocumentReader.ToHtml(markdown);
            }
            catch (Exception exception)
            {
                actual = "EXCEPTION " + exception.GetType().Name + ": " + exception.Message;
            }

            if (actual != expected && !KnownDifferences.Contains(number))
            {
                failures.Add($"example {number} ({example.GetProperty("section").GetString()}):\n  markdown: {JsonSerializer.Serialize(markdown)}\n  expected: {JsonSerializer.Serialize(expected)}\n  actual:   {JsonSerializer.Serialize(actual)}");
            }
        }

        if (Environment.GetEnvironmentVariable("MARKDOWN_SPEC_REPORT") is { Length: > 0 } report)
        {
            File.WriteAllText(report, string.Join("\n", failures));
        }

        Require(failures.Count == 0, $"Markdown: {failures.Count} of {count} CommonMark examples differ:\n" + string.Join("\n", failures.Take(5)));
    }

    private const string Sample = """
        # Release *notes*

        Intro with **bold**, *italic*, ~~gone~~, `code`, a [link](https://example.com "T") and www.example.org.
        Second line with a hard break\
        after it, and 5 * 3 = 15.

        > A quote
        > over two lines.

        1. first
        2. second
           - nested a
           - nested b
        3. third

        - [ ] open task
        - [x] done task

        ```csharp
        var x = 1; // **not bold**
        ```

        | Left | Center | Right |
        |:-----|:------:|------:|
        | a \| b | `c` | **d** |

        ---

        After the page break.
        """;

    private static ReadResult Read(string markdown) => new MarkdownDocumentReader().Read(new MemoryStream(Encoding.UTF8.GetBytes(markdown)));

    private static IReadOnlyList<Block> Blocks(string markdown) => Read(markdown).Document.Sections[0].Blocks;

    private static string Text(IEnumerable<Inline> inlines) => string.Concat(inlines.Select(inline => inline switch
    {
        TextRun run => run.Text,
        Hyperlink link => Text(link.Inlines),
        _ => string.Empty,
    }));

    private static string Write(PortableDocument document, MarkdownWriteOptions? options = null)
    {
        using var output = new MemoryStream();
        new MarkdownDocumentWriter().WriteAsync(document, output, options).GetAwaiter().GetResult();
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static void ReadsGfmExtensions()
    {
        // Tables: alignment, an escaped pipe (also in code), missing and surplus cells; a table needs as many header cells as delimiters.
        var table = MarkdownDocumentReader.ToHtml("| a | b |\n|:-|-:|\n| `x\\|y` |\n| 1 | 2 | 3 |\n");
        Require(table.Contains("<th style=\"text-align:left\">a</th>", StringComparison.Ordinal) && table.Contains("<td style=\"text-align:left\"><code>x|y</code></td>\n<td style=\"text-align:right\"></td>", StringComparison.Ordinal)
            && !table.Contains("3", StringComparison.Ordinal), "GFM table: " + table);
        Require(!MarkdownDocumentReader.ToHtml("| a | b |\n| - |\n").Contains("<table>", StringComparison.Ordinal), "GFM: header and delimiter cells must match.");
        Require(MarkdownDocumentReader.ToHtml("Intro\n| a |\n| - |\n| 1 |\n> next\n").Contains("<p>Intro</p>\n<table>", StringComparison.Ordinal), "GFM: a table interrupts a paragraph and a quote ends it.");

        // Strikethrough with one or two tildes, not three.
        Require(MarkdownDocumentReader.ToHtml("~~a~~ ~b~ ~~~c~~~\n") == "<p><del>a</del> <del>b</del> ~~~c~~~</p>\n", "GFM strikethrough: " + MarkdownDocumentReader.ToHtml("~~a~~ ~b~ ~~~c~~~\n"));

        // Extended autolinks with their trailing punctuation rules.
        var links = Blocks("See www.commonmark.org/help, https://a.example/x_(y)). Mail foo.bar@example.com. Not http://x or a@b.\n")
            .OfType<Paragraph>().Single().Inlines.OfType<Hyperlink>().Select(link => link.Target).ToList();
        Require(links.SequenceEqual(["http://www.commonmark.org/help", "https://a.example/x_(y)", "mailto:foo.bar@example.com"]), "GFM autolinks: " + string.Join(", ", links));

        // Task list items.
        var tasks = Blocks("- [ ] open\n- [X] done\n- [x]not a task\n").OfType<ListBlock>().Single().Items
            .Select(item => Text(((Paragraph)item.Blocks[0]).Inlines)).ToList();
        Require(tasks.SequenceEqual(["☐ open", "☑ done", "[x]not a task"]), "GFM task lists: " + string.Join(" / ", tasks));
    }

    private static void ReadsIntoTheModel()
    {
        var read = Read(Sample);
        var blocks = read.Document.Sections[0].Blocks;
        var heading = (Heading)blocks[0];
        Require(heading.Level == HeadingLevel.Level1 && Text(heading.Inlines) == "Release notes" && heading.Style.StyleName == "Heading1", "Heading with its style name.");

        var intro = (Paragraph)blocks[1];
        var runs = intro.Inlines.OfType<TextRun>().ToList();
        Require(runs.Any(run => run.Text == "bold" && run.Bold == true) && runs.Any(run => run.Text == "italic" && run.Italic == true)
            && runs.Any(run => run.Text == "gone" && run.Strikethrough is { } strike && strike != TextStrikethrough.None)
            && runs.Any(run => run.Text == "code" && run.FontFamily == "Courier New"), "Emphasis, strikethrough and code.");
        Require(intro.Inlines.OfType<Hyperlink>().Select(link => link.Target).SequenceEqual(["https://example.com", "http://www.example.org"]), "Links and autolinks.");
        Require(Text(intro.Inlines).Contains("hard break\nafter it", StringComparison.Ordinal) && Text(intro.Inlines).Contains("www.example.org. Second line", StringComparison.Ordinal),
            "A hard break is a line break, a soft break a space: " + Text(intro.Inlines));

        var quote = (Paragraph)blocks[2];
        Require(Text(quote.Inlines) == "A quote over two lines." && quote.Style?.LeftIndent?.Points > 0, "A block quote is an indented paragraph.");

        var numbered = (ListBlock)blocks[3];
        Require(numbered.Items.Count == 3 && numbered.Items[1].Blocks[1] is ListBlock { Items.Count: 2 }, "A nested list stays in its item.");
        Require(read.Document.Numbering.Single(definition => definition.Name == numbered.NumberingName).Levels[0].Kind == ListKind.Number, "An ordered list is numbered.");

        var code = (Paragraph)blocks[5];
        Require(Text(code.Inlines) == "var x = 1; // **not bold**" && code.Inlines.OfType<TextRun>().All(run => run.FontFamily == "Courier New"), "A code block keeps its text in a monospaced font.");

        var table = (TableBlock)blocks[6];
        Require(table.Rows.Count == 2 && table.Rows[0].IsHeader && table.Rows[0].Cells[1].Alignment == TextAlignment.Center && table.Rows[1].Cells[2].Alignment == TextAlignment.Right
            && Text(((Paragraph)table.Rows[1].Cells[0].Blocks[0]).Inlines) == "a | b", "A table with header, alignment and an escaped pipe.");
        Require(blocks[7] is PageBreak && Text(((Paragraph)blocks[8]).Inlines) == "After the page break." && blocks.Count == 9, "A thematic break is a page break.");
        Require(read.Warnings.Count == 0, "The sample reads without warnings: " + string.Join("; ", read.Warnings.Select(warning => warning.Message)));
    }

    private static void IsSafe()
    {
        var read = Read("[x](javascript:alert(1)) <script>alert(2)</script> <a href=\"vbscript:x\">y</a>\n\n<script>\nalert(3)\n</script>\n\n![p](data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==)\n");
        var blocks = read.Document.Sections[0].Blocks;
        var all = string.Concat(blocks.OfType<Paragraph>().Select(paragraph => Text(paragraph.Inlines)));
        Require(!blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines).OfType<Hyperlink>().Any(), "Script links are not links.");
        Require(!all.Contains("alert(2)", StringComparison.Ordinal) && !all.Contains("alert(3)", StringComparison.Ordinal), "Scripts are dropped: " + all);
        Require(blocks.OfType<ImageBlock>().Count() == 1, "A data: image is read.");
    }

    private static void WritesAndRoundTrips()
    {
        // Markdown → model → Markdown is stable after the first pass, and the model survives the trip.
        var first = Read(Sample).Document;
        var markdown = Write(first);
        var second = Read(markdown);
        Require(second.Warnings.Count == 0, "The written Markdown reads cleanly: " + string.Join("; ", second.Warnings.Select(warning => warning.Message)));
        Require(Write(second.Document) == markdown, "Writing is stable:\n" + markdown + "\n----\n" + Write(second.Document));
        Require(Shape(first) == Shape(second.Document), "Round trip keeps the structure:\n" + Shape(first) + "\n----\n" + Shape(second.Document));
        Require(markdown.Contains("> A quote over two lines.", StringComparison.Ordinal) && markdown.Contains("- [x] done task", StringComparison.Ordinal)
            && markdown.Contains("| --- | :---: | ---: |", StringComparison.Ordinal) && markdown.Contains("```\nvar x = 1;", StringComparison.Ordinal)
            && markdown.Contains("\n---\n", StringComparison.Ordinal) && markdown.Contains("2. second\n   - nested a\n", StringComparison.Ordinal), "Writer output:\n" + markdown);

        // A document from the builder: notes, images and what Markdown cannot hold.
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==");
        var document = new PortableDocument(new DocumentMetadata(), new Section([
            new Paragraph([new TextRun("See"), new Footnote(new Paragraph(new TextRun("the note"))), new TextRun(" "), new TextRun("bold.") { Bold = true }, new TextRun("end")]),
            new ImageBlock(png, ImageMediaType.Png) { AltText = "dot" },
            new Paragraph(new TextRun("p") { Bold = true, Italic = true }),
        ]) { Header = new HeaderFooter(new Paragraph(new TextRun("head"))) });
        using var output = new MemoryStream();
        var result = new MarkdownDocumentWriter().WriteAsync(document, output).GetAwaiter().GetResult();
        var text = Encoding.UTF8.GetString(output.ToArray());
        Require(text.Contains("See[^1] <strong>bold.</strong>end", StringComparison.Ordinal) && text.Contains("[^1]: the note", StringComparison.Ordinal)
            && text.Contains("![dot](data:image/png;base64,", StringComparison.Ordinal) && text.Contains("***p***", StringComparison.Ordinal), "Builder document:\n" + text);
        Require(result.Warnings.Any(warning => warning.Message.Contains("headers and footers", StringComparison.Ordinal)), "Headers are reported.");
        var reread = Read(text).Document.Sections[0].Blocks;
        Require(reread.OfType<Paragraph>().Any(paragraph => paragraph.Inlines.OfType<TextRun>().Any(run => run.Text == "bold." && run.Bold == true)), "HTML emphasis reads back.");
        Require(Write(document, new MarkdownWriteOptions { EmbedImages = false }).Contains("data:", StringComparison.Ordinal) == false, "EmbedImages = false leaves images out.");
    }

    /// <summary>The block structure and texts of a document, for comparing round trips.</summary>
    private static string Shape(PortableDocument document)
    {
        var output = new StringBuilder();
        void Walk(IEnumerable<Block> blocks, string indent)
        {
            foreach (var block in blocks)
            {
                output.Append(indent).Append(block.GetType().Name);
                switch (block)
                {
                    case Paragraph paragraph:
                        output.Append(": ").Append(Text(paragraph.Inlines)).Append(string.Concat(paragraph.Inlines.OfType<TextRun>().Select(run => (run.Bold == true ? "B" : "") + (run.Italic == true ? "I" : "") + (run.FontFamily is null ? "" : "M"))));
                        break;
                    case Heading heading:
                        output.Append((int)heading.Level).Append(": ").Append(Text(heading.Inlines));
                        break;
                    case ListBlock list:
                        output.Append('\n');
                        foreach (var item in list.Items)
                        {
                            Walk(item.Blocks, indent + "  ");
                        }

                        break;
                    case TableBlock table:
                        output.Append('\n');
                        foreach (var row in table.Rows)
                        {
                            foreach (var cell in row.Cells)
                            {
                                Walk(cell.Blocks, indent + (row.IsHeader ? "  th " : "  td ") + cell.Alignment + " ");
                            }
                        }

                        break;
                }

                output.Append('\n');
            }
        }

        Walk(document.Sections[0].Blocks, string.Empty);
        return output.ToString();
    }

    private static void EscapesText()
    {
        // Text that looks like Markdown stays text through writing and reading.
        string[] lines =
        [
            "*not* _emphasis_ `code` [link](x) <b>tag</b> &copy; ~~no~~ \\ back",
            "# not a heading",
            "> not a quote",
            "- not a list",
            "1. not a list",
            "2) neither",
            "+ plus",
            "=== not a heading underline",
            "a|b",
            "    indented",
        ];
        foreach (var line in lines)
        {
            var markdown = Write(new PortableDocument(new DocumentMetadata(), new Section(new Paragraph(new TextRun(line)))));
            var read = Blocks(markdown);
            var back = read.Count == 1 && read[0] is Paragraph paragraph ? Text(paragraph.Inlines) : "(" + read.Count + " blocks: " + string.Join(",", read.Select(block => block.GetType().Name)) + ")";
            Require(back == line.TrimStart(), $"Escaping: '{line}' → {markdown.Trim()} → '{back}'");
        }

        var breaks = Write(new PortableDocument(new DocumentMetadata(), new Section(new Paragraph(new TextRun("one\n# two\nthree\n")))));
        Require(Text(((Paragraph)Blocks(breaks)[0]).Inlines) == "one\n# two\nthree", "Line breaks: " + breaks);
    }

    /// <summary>What the phase audit found: each case reads, writes and reads again to the same document.</summary>
    private static void KeepsAuditCases()
    {
        string[] cases =
        [
            "- a\n  - b\n  1. c\n",
            "- a\n  - b\n    - c\n    1. d\n",
            "- a\n- b\n+ c\n",
            "1. x\n2. y\n3) z\n",
            "Look\\![link](http://x.com)\n",
            "# Issue \\#\n",
            "a \\| b\\\n\\|-\\|-\\|\n",
            "| h |\n| - |\n| `a\\\\|b` |\n",
            "[x](http://x/?a=1&amp;amp;b=2)\n",
            "a `   ` b\n",
            "- \\[x\\] not a task\n",
            "| a<br>b |\n|---|\n| c |\n",
            "x<strong><del>a</del></strong>y\n",
            "see www.example.com and a.b@example.com now\n",
        ];
        foreach (var markdown in cases)
        {
            var first = Read(markdown).Document;
            var written = Write(first);
            var second = Read(written).Document;
            Require(Shape(first) == Shape(second), $"Audit case {JsonSerializer.Serialize(markdown)} → {JsonSerializer.Serialize(written)}:\n{Shape(first)}----\n{Shape(second)}");
        }

        Require(Text(((Paragraph)((ListBlock)Blocks("- \\[x\\] done\n")[0]).Items[0].Blocks[0]).Inlines) == "[x] done", "Escaped brackets are not a task.");
        var plain = new TextDocumentReader().Read(new MemoryStream("see www.example.com and a.b@example.com now"u8.ToArray())).Document;
        Require(!Blocks(Write(plain)).OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines).OfType<Hyperlink>().Any(), "Text that looks like a link stays text: " + Write(plain));
        Require(Blocks("Visit www.example.com.\n").OfType<Paragraph>().Single().Inlines.OfType<Hyperlink>().Any(), "A real autolink still links.");
        Require(Blocks("- a\n- b\n+ c\n").Count == 2 && Blocks(Write(Read("- a\n- b\n+ c\n").Document)).Count == 2, "Two adjacent lists stay two.");
        var link = Blocks(Write(Read("Look\\![link](http://x.com)\n").Document)).OfType<Paragraph>().Single();
        Require(link.Inlines.OfType<Hyperlink>().Single().Target == "http://x.com", "A ! before a link keeps the link.");
        var target = Read("[x](http://x/?a=1&amp;amp;b=2)\n").Document;
        Require(((Hyperlink)((Paragraph)Read(Write(target)).Document.Sections[0].Blocks[0]).Inlines[0]).Target == "http://x/?a=1&amp;b=2", "A character reference in a link target survives.");

        // A page break inside a list item (a thematic break in it) is written by every writer.
        var nested = Read("- a\n\n  ---\n\n  b\n").Document;
        Require(((ListBlock)nested.Sections[0].Blocks[0]).Items[0].Blocks.Any(block => block is PageBreak), "A thematic break in an item is a page break in it.");
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Odt, DocumentFormat.Pdf, DocumentFormat.Html, DocumentFormat.Markdown, DocumentFormat.Text })
        {
            using var output = new MemoryStream();
            DocumentWriter.WriteAsync(nested, output, format).GetAwaiter().GetResult();
            Require(output.Length > 0, $"{format} writes a page break in a list item.");
        }

        // A wide header over many short rows would be filled up cell by cell: the cell limit stops it.
        var wide = "|" + string.Concat(Enumerable.Repeat("a|", 5000)) + "\n|" + string.Concat(Enumerable.Repeat("-|", 5000)) + "\n" + string.Concat(Enumerable.Repeat("x\n", 100_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var limited = false;
        try
        {
            Read(wide);
        }
        catch (DocumentValidationException)
        {
            limited = true;
        }

        Require(limited && watch.Elapsed < TimeSpan.FromSeconds(5), $"A table of too many cells is rejected quickly ({watch.Elapsed.TotalSeconds:0.0} s).");

        // Plain text beyond the text limit is rejected before it is split into lines.
        var tooLong = false;
        try
        {
            new TextDocumentReader().Read(new MemoryStream(new byte[12_000_000]));
        }
        catch (DocumentValidationException)
        {
            tooLong = true;
        }

        Require(tooLong, "Plain text beyond the text limit is rejected.");
    }

    /// <summary>The cases of the audit of 2026-12-09: limits of the reader and text the writer changed in a round trip.</summary>
    private static void KeepsSecondAuditCases()
    {
        // The cell limit counted one table: many tables of an allowed size took gigabytes.
        var table = "|" + string.Concat(Enumerable.Repeat("a|", 1000)) + "\n|" + string.Concat(Enumerable.Repeat("-|", 1000)) + "\n" + string.Concat(Enumerable.Repeat("x\n", 98)) + "\n";
        var refusal = string.Empty;
        try
        {
            Read(string.Concat(Enumerable.Repeat(table, 12)));
        }
        catch (DocumentValidationException exception)
        {
            refusal = exception.Message;
        }

        Require(refusal.Contains("tables have too many cells", StringComparison.Ordinal), "Many wide tables are refused by the cell limit: " + refusal);

        // A long delimiter run closed one marker at a time copied the run for every match.
        var before = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            Read(new string('*', 60_000) + string.Concat(Enumerable.Repeat("a* ", 60_000)) + "\n");
        }
        catch (DocumentValidationException)
        {
            // Nested too deep: a clean answer, reached without the copies.
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocated < 500_000_000, $"A long delimiter run allocates {allocated / 1_000_000} MB.");
        var runs = ((Paragraph)Blocks("***a* b** *c")[0]).Inlines.OfType<TextRun>().Select(run => run.Text + (run.Bold == true ? "B" : "") + (run.Italic == true ? "I" : ""));
        Require(string.Join('|', runs) == "aBI| bB| *c", "Partly used delimiter runs keep the markers that are left: " + string.Join('|', runs));

        Require(Text(((Paragraph)Blocks("*a __b_ c*")[0]).Inlines) == "a _b c", "A partly used run inside another emphasis keeps one marker: " + Text(((Paragraph)Blocks("*a __b_ c*")[0]).Inlines));

        // A lone carriage return ends a line: the text after it became a heading and a list.
        static PortableDocument Document(params Block[] blocks) => new(new DocumentMetadata(), new Section(blocks));
        var breaks = Read(Write(Document(new Paragraph(new TextRun("a\r# b\r- c")), new Heading(HeadingLevel.Level2, new TextRun("d\r\re"))))).Document.Sections[0].Blocks;
        Require(breaks is [Paragraph, Heading] && Text(((Paragraph)breaks[0]).Inlines).Replace("\n", " ", StringComparison.Ordinal) == "a # b - c" && Text(((Heading)breaks[1]).Inlines).Replace("  ", " ", StringComparison.Ordinal) == "d e",
            "A carriage return starts no block:\n" + Write(Document(new Paragraph(new TextRun("a\r# b\r- c")), new Heading(HeadingLevel.Level2, new TextRun("d\r\re")))));
        var linked = Read(Write(Document(new Paragraph(new Hyperlink("http://x/a\rb", "t"))))).Document.Sections[0].Blocks;
        Require(linked is [Paragraph { Inlines: [Hyperlink { Target: "http://x/a%0Db" }] }], "A carriage return in a link target is percent-encoded.");

        // A table in a cell ended the outer row; the cells after it were lost.
        var inner = new TableBlock([new TableRow([new TableCell("i1"), new TableCell("i2")]), new TableRow([new TableCell("i3"), new TableCell("i4")])]);
        var outer = new TableBlock([
            new TableRow([new TableCell("h1"), new TableCell("h2")]) { IsHeader = true },
            new TableRow([new TableCell([new Paragraph(new TextRun("before|x")), inner, new Paragraph(new TextRun("after|y"))]), new TableCell("last")]),
        ]);
        var nested = Read(Write(Document(outer))).Document.Sections[0].Blocks;
        Require(nested is [TableBlock { Rows.Count: 2 }], "A nested table stays inside its row:\n" + Write(Document(outer)));
        var cells = ((TableBlock)nested[0]).Rows[1].Cells.Select(cell => string.Join(' ', cell.Blocks.OfType<Paragraph>().Select(paragraph => Text(paragraph.Inlines).Replace('\n', ' ')))).ToList();
        Require(cells is ["before|x i1 i2 i3 i4 after|y", "last"], "The cells around a nested table: " + string.Join(" / ", cells));

        // Code with a pipe in a cell is written as <code>, where Markdown still applies: a backslash escaped the tag.
        foreach (var code in new[] { "x|y\\", "a|*b*", "ls | grep \\.txt", "a|<b>&amp;" })
        {
            var cell = new TableBlock([new TableRow([new TableCell("h")]) { IsHeader = true }, new TableRow([new TableCell(new Paragraph(new TextRun(code) { FontFamily = "Courier New" }))])]);
            var read = Read(Write(Document(cell))).Document.Sections[0].Blocks;
            var back = read is [TableBlock { Rows: [_, { Cells: [{ Blocks: [Paragraph paragraph] }] }] }] ? paragraph.Inlines.OfType<TextRun>().ToList() : [];
            Require(back is [{ FontFamily: not null }] && back[0].Text == code, "Code with a pipe in a cell: " + code + " → " + Write(Document(cell)));
        }

        // Italic, bold and both side by side: the markers of neighbours merged into runs that read as something else.
        static string Formats(IEnumerable<Inline> inlines) => string.Concat(inlines.OfType<TextRun>().SelectMany(run => run.Text.Select(_ => (run.Bold == true ? 1 : 0) + (run.Italic == true ? 2 : 0))));
        var failures = new List<string>();
        for (var length = 2; length <= 4; length++)
        {
            for (var combination = 0; combination < 1 << (2 * length); combination++)
            {
                var formats = Enumerable.Range(0, length).Select(index => (combination >> (2 * index)) & 3).ToList();
                if (Enumerable.Range(1, length - 1).Any(index => formats[index] == formats[index - 1]))
                {
                    continue;
                }

                var paragraph = new Paragraph(formats.Select((format, index) => (Inline)new TextRun(((char)('a' + index)).ToString()) { Bold = (format & 1) != 0, Italic = (format & 2) != 0 }));
                var markdown = Write(Document(paragraph));
                var read = Read(markdown).Document.Sections[0].Blocks;
                if (read is not [Paragraph result] || Text(result.Inlines) != "abcd"[..length] || Formats(result.Inlines) != string.Concat(formats))
                {
                    failures.Add(string.Concat(formats) + " → " + markdown.Trim());
                }
            }
        }

        Require(failures.Count == 0, failures.Count + " combinations of adjacent emphasis change:\n" + string.Join('\n', failures));
    }

    private static void ReadsAndWritesPlainText()
    {
        var text = "first line\r\n\r\nthird\tline\fafter break\nlast";
        var read = new TextDocumentReader().Read(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        var blocks = read.Document.Sections[0].Blocks;
        Require(blocks.Count == 6 && blocks[1] is Paragraph empty && Text(empty.Inlines) == string.Empty && blocks[3] is PageBreak
            && Text(((Paragraph)blocks[2]).Inlines) == "third\tline" && Text(((Paragraph)blocks[5]).Inlines) == "last", "Plain text lines, empty lines and form feeds.");

        // Character sets: UTF-16 with a byte order mark, Windows-1252 without one (reported).
        var utf16 = new TextDocumentReader().Read(new MemoryStream([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Grüße")]));
        Require(Text(((Paragraph)utf16.Document.Sections[0].Blocks[0]).Inlines) == "Grüße" && utf16.Warnings.Count == 0, "UTF-16 text.");
        var ansi = new TextDocumentReader().Read(new MemoryStream([0x47, 0x72, 0xFC, 0xDF, 0x65, 0x20, 0x80]));
        Require(Text(((Paragraph)ansi.Document.Sections[0].Blocks[0]).Inlines) == "Grüße €" && ansi.Warnings.Count == 1, "Windows-1252 text.");

        // Writing: a line per paragraph, list markers, tab-separated cells, form feed.
        var document = PortableDocument.Create().Heading("Title").Paragraph("Body").BulletList("a", "b").NumberedList("one")
            .Table(table => { table.Header("H1", "H2"); table.Row("x", "y"); }).PageBreak().Paragraph("End").Build();
        using var output = new MemoryStream();
        new TextDocumentWriter().WriteAsync(document, output).GetAwaiter().GetResult();
        var written = Encoding.UTF8.GetString(output.ToArray());
        Require(written == "Title\nBody\n•\ta\n•\tb\n1.\tone\nH1\tH2\nx\ty\n\fEnd\n", "Plain text writer: " + JsonSerializer.Serialize(written));
        var back = new TextDocumentReader().Read(new MemoryStream(output.ToArray())).Document.Sections[0].Blocks;
        Require(back.Count(block => block is PageBreak) == 1 && back.OfType<Paragraph>().Last() is { } last && Text(last.Inlines) == "End", "Plain text round trip of a page break.");

        // A list number follows its level's format and start, a nested list its own level, and a later list of the same
        // definition continues (as Word saves plain text; found when RTF was compared with it in phase 4).
        NumberingDefinition steps = new("steps", [new NumberingLevel { Kind = ListKind.Number, Start = 5 }, new NumberingLevel { Kind = ListKind.Number, Format = ListNumberFormat.LowerLetter }]);
        NumberingDefinition roman = new("roman", [new NumberingLevel { Kind = ListKind.Number, Format = ListNumberFormat.UpperRoman }]);
        var lists = new PortableDocument(new DocumentMetadata(), new Section(
        [
            new ListBlock("steps", [new ListItem([new Paragraph(new TextRun("a")), new ListBlock("steps", [new ListItem(new Paragraph(new TextRun("sub")))])])]),
            new ListBlock("steps", [new ListItem(new Paragraph(new TextRun("b")))]),
            new ListBlock("roman", [new ListItem(new Paragraph(new TextRun("x"))), new ListItem(new Paragraph(new TextRun("y")))]),
        ])) { Numbering = [steps, roman] };
        using var listOutput = new MemoryStream();
        new TextDocumentWriter().WriteAsync(lists, listOutput).GetAwaiter().GetResult();
        var listText = Encoding.UTF8.GetString(listOutput.ToArray());
        Require(listText == "5.\ta\n\ta.\tsub\n6.\tb\nI.\tx\nII.\ty\n", "Plain text list numbers: " + JsonSerializer.Serialize(listText));
    }

    private static void WorksThroughTheFacade()
    {
        Require(DocumentReader.FormatFromPath("a.md") == DocumentFormat.Markdown && DocumentReader.FormatFromPath("b.MARKDOWN") == DocumentFormat.Markdown
            && DocumentWriter.FormatFromPath("c.txt") == DocumentFormat.Text, "Extensions .md, .markdown and .txt.");
        var document = Read(Sample).Document;
        foreach (var format in new[] { DocumentFormat.Markdown, DocumentFormat.Text })
        {
            using var output = new MemoryStream();
            DocumentWriter.WriteAsync(document, output, format).GetAwaiter().GetResult();
            var back = DocumentReader.Read(new MemoryStream(output.ToArray()), format);
            Require(back.Document.Sections[0].Blocks.Count > 5, $"{format} through the facade.");
        }

        var mismatch = false;
        try
        {
            DocumentWriter.WriteAsync(document, new MemoryStream(), DocumentFormat.Markdown, new TextWriteOptions()).GetAwaiter().GetResult();
        }
        catch (DocumentValidationException)
        {
            mismatch = true;
        }

        Require(mismatch, "Options of another format are rejected.");
    }

    private static void ConvertsToOtherFormats()
    {
        var document = Read(Sample).Document;
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Odt, DocumentFormat.Pdf, DocumentFormat.Html })
        {
            using var output = new MemoryStream();
            DocumentWriter.WriteAsync(document, output, format).GetAwaiter().GetResult();
            var back = DocumentReader.Read(new MemoryStream(output.ToArray()), format).Document.Sections[0].Blocks;
            Require(back.OfType<Heading>().Any(heading => Text(heading.Inlines) == "Release notes") || format == DocumentFormat.Pdf, $"{format} keeps the heading.");
            Require(back.Any(block => block is TableBlock) || format == DocumentFormat.Pdf, $"{format} keeps the table.");
        }

        // An HTML heading also stays a heading in DOCX (its style name was lost before ADR-0053).
        var html = DocumentReader.Read(new MemoryStream("<h2>Title</h2>"u8.ToArray()), DocumentFormat.Html).Document;
        using var docx = new MemoryStream();
        DocumentWriter.WriteAsync(html, docx, DocumentFormat.Docx).GetAwaiter().GetResult();
        Require(DocumentReader.Read(new MemoryStream(docx.ToArray()), DocumentFormat.Docx).Document.Sections[0].Blocks[0] is Heading { Level: HeadingLevel.Level2 }, "HTML heading → DOCX heading.");
    }

    private static void StaysFastOnHostileInput()
    {
        // Inputs that make naive Markdown parsers quadratic or deep (cmark's pathological tests), large enough that a
        // quadratic step takes far longer than the limit (merging texts with += took 20 s at this size).
        var cases = new Dictionary<string, string>
        {
            ["nested brackets"] = new string('[', 200_000) + "a" + new string(']', 200_000),
            ["unclosed brackets"] = string.Concat(Enumerable.Repeat("[a](", 180_000)),
            ["emphasis openers"] = string.Concat(Enumerable.Repeat("*a _b ", 180_000)),
            ["backtick runs"] = string.Concat(Enumerable.Range(1, 2_000).Select(n => new string('`', n % 300 + 1) + "x")),
            ["link reference chain"] = string.Concat(Enumerable.Repeat("[a]: /b\n", 80_000)) + string.Concat(Enumerable.Repeat("[a] ", 80_000)),
            ["nested quotes"] = new string('>', 200) + " deep",
            ["nested lists"] = string.Concat(Enumerable.Range(0, 200).Select(n => new string(' ', n * 2) + "- x\n")),
            ["html tags"] = string.Concat(Enumerable.Repeat("<a b=\"c\" ", 80_000)),
            ["tildes"] = string.Concat(Enumerable.Repeat("~a ~~b ", 180_000)),
            ["autolinks"] = string.Concat(Enumerable.Repeat("www.a.b_c( ", 80_000)),
            ["deep emphasis"] = string.Concat(Enumerable.Repeat("*a ", 180_000)) + string.Concat(Enumerable.Repeat("a* ", 180_000)),
            ["deep links"] = string.Concat(Enumerable.Repeat("[", 180_000)) + "a" + string.Concat(Enumerable.Repeat("](b)", 180_000)),
            ["autolinks with underscores"] = string.Concat(Enumerable.Repeat("www.a.com__________", 40_000)),
            ["autolink closing parentheses"] = "www.a.com/" + new string(')', 400_000),
            ["many [ before links"] = new string('[', 80_000) + string.Concat(Enumerable.Repeat("[a](b)", 80_000)),
            ["delimiter-like lines"] = "a\n" + string.Concat(Enumerable.Repeat(":-\n", 80_000)),
            ["unclosed declarations"] = "x" + string.Concat(Enumerable.Repeat("<!A ", 80_000)),
            ["unclosed comments"] = "x" + string.Concat(Enumerable.Repeat("<!-- ", 80_000)) + ">",
            ["tags before one >"] = string.Concat(Enumerable.Repeat("<a ", 80_000)) + ">",
            ["blank lines in an html block"] = "<!--\n" + new string('\n', 60_000) + "x\n",
            ["table rows"] = "| a | b |\n| - | - |\n" + string.Concat(Enumerable.Repeat("| 1 | 2 |\n", 80_000)),
        };
        foreach (var (name, markdown) in cases)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Read(markdown);
            }
            catch (DocumentValidationException)
            {
                // A limit is a clean answer too.
            }

            Require(watch.Elapsed < TimeSpan.FromSeconds(5), $"Markdown: '{name}' took {watch.Elapsed.TotalSeconds:0.0} s.");
            if (Environment.GetEnvironmentVariable("MARKDOWN_TIMES") is { Length: > 0 })
            {
                Console.WriteLine($"  {name}: {watch.Elapsed.TotalMilliseconds:0} ms");
            }
        }
    }

    private static void RejectsMalformedInputCleanly()
    {
        var random = new Random(53);
        var seed = Encoding.UTF8.GetBytes(Sample);
        for (var i = 0; i < 300; i++)
        {
            var bytes = (byte[])seed.Clone();
            for (var change = 0; change < 1 + random.Next(20); change++)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            foreach (var reader in new IDocumentReader[] { new MarkdownDocumentReader(), new TextDocumentReader() })
            {
                try
                {
                    var document = reader.Read(new MemoryStream(bytes)).Document;
                    Write(document);
                }
                catch (DocumentValidationException)
                {
                }
            }
        }
    }
}
