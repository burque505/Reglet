using System.Diagnostics;
using System.Text;
using Reglet;

/// <summary>
/// DOC read (ADR-0053 phase 9): the RTF phase's sample saved as Word 97–2003 by LibreOffice (fixtures/doc, made with
/// <c>soffice --convert-to doc</c> from the sample DOCX), refused files, damaged copies and the facade.
/// </summary>
internal static class DocChecks
{
    internal static int Run()
    {
        try
        {
            ReadsTheSample();
            RefusesWhatItCannotRead();
            SurvivesDamagedFiles();
            SurvivesANoteThatHoldsItsReference();
            DecodesAPictureOnce();
            BoundsPictureBytes();
            ScansTableRowsOnce();
            FindsSectionEndsQuickly();
            ReadsRowPropertiesFromTheDataStream();
            KeepsAPiecePropertyOfZero();
            ShowsASymbolInItsFont();
            GivesTheLastRowTheBottomBorder();
            ClosesAFieldWithItsNote();
            ReadsOnlyTheRootsStreams();
            WorksThroughTheFacade();
            Console.WriteLine("DOC read: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("DOC read: " + exception);
            return 1;
        }
    }

    private static string Fixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "doc");

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static ReadResult Read(byte[] bytes) => new DocDocumentReader().Read(new MemoryStream(bytes));

    private static void ReadsTheSample()
    {
        var files = Directory.GetFiles(Fixtures, "*.doc");
        Require(files.Length > 0, "no DOC fixtures");
        foreach (var file in files)
        {
            var read = Read(File.ReadAllBytes(file));
            RtfChecks.CheckSample(read.Document, Path.GetFileName(file));
            Require(!read.Warnings.Any(), Path.GetFileName(file) + ": " + string.Join("; ", read.Warnings.Select(warning => warning.Message)));
            var sections = read.Document.Sections;
            Require(sections.Count == 2 && sections[1].Header is null && sections[0].Header?.Blocks.Count == 1, Path.GetFileName(file) + ": headers");
            // LibreOffice writes the picture inline and the break as "page break before", so only the count is shared.
            Require(sections[0].Blocks.Count == RtfChecks.Sample().Sections[0].Blocks.Count, Path.GetFileName(file) + ": " + sections[0].Blocks.Count + " blocks");
        }
    }

    // The WordDocument stream starts on a sector of its own; its FIB begins with wIdent 0xA5EC.
    private static int Fib(byte[] bytes)
    {
        for (var offset = 512; offset + 12 < bytes.Length; offset += 512)
        {
            if (bytes[offset] == 0xEC && bytes[offset + 1] == 0xA5)
            {
                return offset;
            }
        }

        throw new InvalidOperationException("no FIB");
    }

    private static void Refused(byte[] bytes, string expected)
    {
        try
        {
            Read(bytes);
        }
        catch (DocumentValidationException exception)
        {
            Require(exception.Message.Contains(expected, StringComparison.Ordinal), "refusal: " + exception.Message);
            return;
        }

        throw new InvalidOperationException("not refused: " + expected);
    }

    private static void RefusesWhatItCannotRead()
    {
        var source = File.ReadAllBytes(Path.Combine(Fixtures, "sample-libreoffice.doc"));
        var fib = Fib(source);
        var encrypted = (byte[])source.Clone();
        encrypted[fib + 11] |= 0x01;
        Refused(encrypted, "encrypted");
        var word95 = (byte[])source.Clone();
        (word95[fib + 2], word95[fib + 3]) = (0x65, 0x00);
        Refused(word95, "Word 6");
        Refused("{\\rtf1 not a doc}"u8.ToArray(), "compound file");
        var version4 = (byte[])source.Clone();
        version4[30] = 12;
        Refused(version4, "version 4");
    }

    private static void SurvivesDamagedFiles()
    {
        var sources = Directory.GetFiles(Fixtures, "*.doc").Select(File.ReadAllBytes).ToArray();
        var readable = 0;
        for (var seed = 0; seed < 1500; seed++)
        {
            var random = new Random(seed);
            var source = sources[seed % sources.Length];
            var bytes = (byte[])source.Clone();
            for (var change = random.Next(1, 8); change > 0; change--)
            {
                var at = random.Next(512, bytes.Length);
                switch (random.Next(3))
                {
                    case 0:
                        bytes[at] = (byte)random.Next(256);
                        break;
                    case 1:
                        bytes[at] ^= (byte)(1 << random.Next(8));
                        break;
                    default:
                        Array.Fill(bytes, (byte)0xFF, at, Math.Min(random.Next(1, 64), bytes.Length - at));
                        break;
                }
            }

            var watch = Stopwatch.StartNew();
            try
            {
                Read(random.Next(10) == 0 ? bytes[..random.Next(512, bytes.Length)] : bytes);
                readable++;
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

        // Most damage lands in the text, the properties and the pictures, so most copies must still be read.
        Console.WriteLine($"DOC read: {readable} of 1500 damaged copies read.");
        Require(readable > 500, $"only {readable} damaged copies read");
    }

    private static int U16(byte[] data, int at) => BitConverter.ToUInt16(data, at);

    // A note's text range that starts at CP 0 holds the main text and its own reference: without a guard the note would
    // be written inside itself until the stack runs out, which no catch survives.
    private static void SurvivesANoteThatHoldsItsReference()
    {
        var source = File.ReadAllBytes(Path.Combine(Fixtures, "sample-libreoffice.doc"));
        var word = CompoundFile.Read(source, "WordDocument")!;
        var table = CompoundFile.Read(source, "1Table")!;
        var csw = U16(word, 32);
        var counts = 34 + (csw * 2);
        var ccpText = BitConverter.ToInt32(word, counts + 2 + (3 * 4));
        var pairs = counts + 2 + (U16(word, counts) * 4) + 2;
        var noteTexts = BitConverter.ToInt32(word, pairs + (3 * 8));
        BitConverter.TryWriteBytes(table.AsSpan(noteTexts), -ccpText);
        var streams = new List<(string, byte[])> { ("WordDocument", word), ("1Table", table) };
        foreach (var name in new[] { "Data", "\u0005SummaryInformation" })
        {
            if (CompoundFile.Read(source, name) is { } stream)
            {
                streams.Add((name, stream));
            }
        }

        using var output = new MemoryStream();
        CompoundFile.Write(streams, output);
        var read = Read(output.ToArray());
        Require(read.Document.Sections.Count > 0, "a note holding its reference");
    }

    /// <summary>
    /// A minimal DOC built for a check: compressed text pieces, character and paragraph properties on one FKP page each,
    /// FIB table entries and a Data stream.
    /// </summary>
    private sealed class TestDoc
    {
        public List<(string Text, int Prm)> Pieces { get; } = [];
        public List<byte[]> Prcs { get; } = [];
        public List<(int Cp, byte[] Grpprl)> Chpx { get; } = [];
        public List<(int Mark, byte[] Grpprl)> Papx { get; } = [];
        public Dictionary<int, byte[]> Tables { get; } = [];
        public byte[]? Data { get; set; }
        public int Footnotes { get; set; }

        public byte[] Build()
        {
            var text = Encoding.Latin1.GetBytes(string.Concat(Pieces.Select(piece => piece.Text)));
            var word = new byte[1024 + text.Length + 512 + 1024];
            text.CopyTo(word, 1024);
            Put16(word, 0, 0xA5EC);
            Put16(word, 2, 0xC1);
            Put16(word, 10, 0x0200);
            Put16(word, 32, 14);
            Put16(word, 62, 22);
            Put32(word, 76, text.Length - Footnotes);
            Put32(word, 80, Footnotes);
            Put16(word, 152, 93);
            var pages = (1024 + text.Length + 511) / 512;
            var table = new MemoryStream();
            foreach (var prc in Prcs)
            {
                table.WriteByte(1);
                table.Write(BitConverter.GetBytes((short)prc.Length));
                table.Write(prc);
            }

            table.WriteByte(2);
            table.Write(BitConverter.GetBytes((4 * (Pieces.Count + 1)) + (8 * Pieces.Count)));
            var cp = 0;
            foreach (var piece in Pieces)
            {
                table.Write(BitConverter.GetBytes(cp));
                cp += piece.Text.Length;
            }

            table.Write(BitConverter.GetBytes(cp));
            cp = 0;
            foreach (var piece in Pieces)
            {
                table.Write(new byte[2]);
                table.Write(BitConverter.GetBytes(((1024 + cp) * 2) | 0x40000000));
                table.Write(BitConverter.GetBytes((short)piece.Prm));
                cp += piece.Text.Length;
            }

            Put32(word, 154 + (33 * 8), 0);
            Put32(word, 158 + (33 * 8), (int)table.Length);
            if (Chpx.Count > 0)
            {
                var page = word.AsSpan(pages * 512, 512);
                var at = Even((4 * (Chpx.Count + 1)) + Chpx.Count);
                for (var index = 0; index < Chpx.Count; index++)
                {
                    Put32(page, index * 4, 1024 + Chpx[index].Cp);
                    page[(4 * (Chpx.Count + 1)) + index] = (byte)(at / 2);
                    page[at] = (byte)Chpx[index].Grpprl.Length;
                    Chpx[index].Grpprl.CopyTo(page[(at + 1)..]);
                    at = Even(at + 1 + Chpx[index].Grpprl.Length);
                }

                Put32(page, Chpx.Count * 4, 1024 + text.Length);
                page[511] = (byte)Chpx.Count;
                Tables[12] = [.. BitConverter.GetBytes(1024 + Chpx[0].Cp), .. BitConverter.GetBytes(1024 + text.Length), .. BitConverter.GetBytes(pages)];
            }

            if (Papx.Count > 0)
            {
                // Every paragraph needs its entry: a run reaches from the previous mark to its own.
                var page = word.AsSpan((pages + 1) * 512, 512);
                var at = Even((4 * (Papx.Count + 1)) + (13 * Papx.Count));
                Put32(page, 0, 1024);
                for (var index = 0; index < Papx.Count; index++)
                {
                    Put32(page, (index + 1) * 4, 1024 + Papx[index].Mark + 1);
                    page[(4 * (Papx.Count + 1)) + (13 * index)] = (byte)(at / 2);
                    var grpprl = Papx[index].Grpprl;
                    page[at + 1] = (byte)((2 + grpprl.Length + 1) / 2);
                    grpprl.CopyTo(page[(at + 4)..]);
                    at = Even(at + 4 + grpprl.Length);
                }

                page[511] = (byte)Papx.Count;
                Tables[13] = [.. BitConverter.GetBytes(1024), .. BitConverter.GetBytes(1024 + text.Length), .. BitConverter.GetBytes(pages + 1)];
            }

            foreach (var (entry, bytes) in Tables)
            {
                Put32(word, 154 + (entry * 8), (int)table.Length);
                Put32(word, 158 + (entry * 8), bytes.Length);
                table.Write(bytes);
            }

            var streams = new List<(string, byte[])> { ("WordDocument", word), ("1Table", table.ToArray()) };
            if (Data is not null)
            {
                streams.Add(("Data", Data));
            }

            using var output = new MemoryStream();
            CompoundFile.Write(streams, output);
            return output.ToArray();
        }

        private static int Even(int value) => (value + 1) & ~1;
    }

    private static void Put16(Span<byte> data, int at, int value) => BitConverter.TryWriteBytes(data[at..], (ushort)value);

    private static void Put32(Span<byte> data, int at, int value) => BitConverter.TryWriteBytes(data[at..], value);

    private static ReadResult? ReadWithin(byte[] bytes, int seconds, string what)
    {
        var watch = Stopwatch.StartNew();
        ReadResult? read = null;
        try
        {
            read = Read(bytes);
        }
        catch (DocumentValidationException)
        {
        }

        Require(watch.Elapsed.TotalSeconds < seconds, $"{what}: {watch.ElapsedMilliseconds} ms");
        return read;
    }

    /// <summary>A PICF (68 bytes) and a compressed EMF BLIP that claims <paramref name="size"/> bytes once inflated.</summary>
    private static byte[] Picture(int size)
    {
        var zipped = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(zipped, System.IO.Compression.CompressionLevel.Fastest, true))
        {
            zlib.Write(new byte[100]);
        }

        var compressed = zipped.ToArray();
        var blip = new byte[8 + 16 + 34 + compressed.Length];
        Put16(blip, 0, 0x3D4 << 4);
        Put16(blip, 2, 0xF01A);
        Put32(blip, 4, blip.Length - 8);
        Put32(blip, 24, size);
        Put32(blip, 24 + 28, compressed.Length);
        compressed.CopyTo(blip, 58);
        var picf = new byte[68];
        Put32(picf, 0, 68 + blip.Length);
        Put16(picf, 4, 68);
        Put16(picf, 6, 0x64);
        return [.. picf, .. blip];
    }

    // A picture shown a thousand times is decoded once: it claims 200 MB and would otherwise be inflated each time.
    private static void DecodesAPictureOnce()
    {
        var doc = new TestDoc { Data = Picture(200 << 20) };
        doc.Prcs.Add([0x55, 0x08, 1, 0x03, 0x6A, 0, 0, 0, 0]);
        doc.Pieces.Add((new string('\x01', 1000) + "\r", 1));
        Require(ReadWithin(doc.Build(), 10, "a picture shown 1000 times") is not null, "a picture shown 1000 times is read");
    }

    private static void BoundsPictureBytes()
    {
        var picture = Picture(200 << 20);
        var doc = new TestDoc { Data = [.. picture, .. picture] };
        doc.Prcs.Add([0x55, 0x08, 1, 0x03, 0x6A, 0, 0, 0, 0]);
        doc.Prcs.Add([0x55, 0x08, 1, 0x03, 0x6A, .. BitConverter.GetBytes(picture.Length)]);
        doc.Pieces.Add(("\x01", 1));
        doc.Pieces.Add(("\x01\r", 3));
        Refused(doc.Build(), "decoded-size limit");
    }

    private static void ScansTableRowsOnce()
    {
        var doc = new TestDoc();
        for (var index = 0; index < 100_000; index++)
        {
            doc.Pieces.Add(("a\r", 0x130));
            doc.Pieces.Add(("b\r", 0));
        }

        ReadWithin(doc.Build(), 10, "table paragraphs without a row end");
    }

    private static void FindsSectionEndsQuickly()
    {
        var doc = new TestDoc();
        doc.Pieces.Add((new string('\x0C', 2_000_000) + "\r", 0));
        var sections = 200_000;
        var plc = new List<byte>(BitConverter.GetBytes(0));
        for (var index = 0; index < sections; index++)
        {
            plc.AddRange(BitConverter.GetBytes(index == sections - 1 ? 2_000_001 : (index + 1) * 10));
        }

        for (var index = 0; index < sections; index++)
        {
            plc.AddRange([0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0]);
        }

        doc.Tables[6] = [.. plc];
        ReadWithin(doc.Build(), 10, "two million page breaks and 200,000 sections");
    }

    /// <summary>The row end of a two-cell row: in a table, a row end, and its cell edges (sprmTDefTable).</summary>
    private static byte[] RowEnd(int cells, params byte[] more)
    {
        var definition = new List<byte> { (byte)cells };
        for (var edge = 0; edge <= cells; edge++)
        {
            definition.AddRange(BitConverter.GetBytes((short)(edge * 500)));
        }

        definition.AddRange(new byte[20 * cells]);
        return [0x16, 0x24, 1, 0x17, 0x24, 1, 0x08, 0xD6, .. BitConverter.GetBytes((short)(definition.Count + 1)), .. definition, .. more];
    }

    // A row end whose properties did not fit its page: the PAPX holds only sprmPHugePapx and the grpprl is in Data.
    private static void ReadsRowPropertiesFromTheDataStream()
    {
        var row = RowEnd(12);
        var doc = new TestDoc { Data = [.. BitConverter.GetBytes((ushort)row.Length), .. row] };
        var text = new StringBuilder();
        for (var cell = 0; cell < 12; cell++)
        {
            doc.Papx.Add((text.Length + 1, [0x16, 0x24, 1]));
            text.Append("x\x07");
        }

        doc.Papx.Add((text.Length, [0x46, 0x66, 0, 0, 0, 0]));
        text.Append("\x07");
        doc.Papx.Add((text.Length + 5, []));
        text.Append("after\r");
        doc.Pieces.Add((text.ToString(), 0));
        var table = Read(doc.Build()).Document.Sections[0].Blocks.OfType<TableBlock>().Single();
        // The edges are 500 twips apart: 25 points a column. Without the row's definition the reader guesses the widths.
        Require(table.Rows[0].Cells.Count == 12 && table.ColumnWidths is { Count: 12 } widths && widths.All(width => Math.Abs(width.Points - 25) < 0.1),
            "the cell edges of a row whose properties are in the Data stream: " + string.Join(", ", table.ColumnWidths?.Select(width => width.Points) ?? []));
    }

    // A piece that turns bold off (Prm0 sprmCFBold, operand 0) over bold run properties.
    private static void KeepsAPiecePropertyOfZero()
    {
        var doc = new TestDoc();
        doc.Pieces.Add(("plain\r", 0x55 << 1));
        doc.Chpx.Add((0, [0x35, 0x08, 1]));
        var paragraph = (Paragraph)Read(doc.Build()).Document.Sections[0].Blocks[0];
        Require(paragraph.Inlines.OfType<TextRun>().All(run => run.Bold != true), "a piece property of 0 turns bold off");
    }

    /// <summary>A font table (SttbfFfn) of the given names.</summary>
    private static byte[] Fonts(params string[] names)
    {
        var table = new List<byte>(BitConverter.GetBytes((ushort)names.Length)) { 0, 0 };
        foreach (var name in names)
        {
            var ffn = new byte[39].Concat(Encoding.Unicode.GetBytes(name + "\0")).ToArray();
            table.Add((byte)ffn.Length);
            table.AddRange(ffn);
        }

        return [.. table];
    }

    private static void ShowsASymbolInItsFont()
    {
        var doc = new TestDoc();
        doc.Tables[15] = Fonts("Times New Roman", "Wingdings");
        doc.Pieces.Add(("a(\r", 0));
        doc.Chpx.Add((0, []));
        doc.Chpx.Add((1, [0x55, 0x08, 1, 0x09, 0x6A, 1, 0, 0x4A, 0xF0]));
        doc.Chpx.Add((2, []));
        var paragraph = (Paragraph)Read(doc.Build()).Document.Sections[0].Blocks[0];
        Require(paragraph.Inlines.OfType<TextRun>().Any(run => run.FontFamily == "Wingdings" && run.Text == "\uF04A"), "the symbol in its font: " + string.Join(", ", paragraph.Inlines.OfType<TextRun>().Select(run => run.FontFamily + ":" + run.Text)));
    }

    // Table borders (sprmTTableBorders80): top, left, bottom, right 12 eighths, inside 4.
    private static void GivesTheLastRowTheBottomBorder()
    {
        byte[] Brc(int eighths) => [(byte)eighths, 1, 0, 0];
        byte[] borders = [0x05, 0xD6, 24, .. Brc(12), .. Brc(12), .. Brc(12), .. Brc(12), .. Brc(4), .. Brc(4)];
        var doc = new TestDoc();
        var text = new StringBuilder();
        for (var row = 0; row < 2; row++)
        {
            doc.Papx.Add((text.Length + 1, [0x16, 0x24, 1]));
            text.Append("x\x07");
            doc.Papx.Add((text.Length, RowEnd(1, borders)));
            text.Append("\x07");
        }

        doc.Papx.Add((text.Length + 5, []));
        text.Append("after\r");
        doc.Pieces.Add((text.ToString(), 0));
        var table = Read(doc.Build()).Document.Sections[0].Blocks.OfType<TableBlock>().Single();
        var (first, last) = (table.Rows[0].Cells[0].Borders?.Bottom?.Width.Points, table.Rows[1].Cells[0].Borders?.Bottom?.Width.Points);
        Require(first is < 1 && last is > 1, $"the bottom borders: inside {first}, last row {last}");
    }

    // A note with a field that never ends: the field ends with the note, and the main text after it stays text.
    private static void ClosesAFieldWithItsNote()
    {
        var doc = new TestDoc { Footnotes = 6 };
        doc.Pieces.Add(("A\x02 after\r", 0));
        doc.Pieces.Add(("\x02 \x13X\r\r", 0));
        doc.Tables[2] = [.. BitConverter.GetBytes(1), .. BitConverter.GetBytes(10), 1, 0];
        doc.Tables[3] = [.. BitConverter.GetBytes(0), .. BitConverter.GetBytes(5), .. BitConverter.GetBytes(6)];
        var blocks = Read(doc.Build()).Document.Sections[0].Blocks;
        var text = string.Concat(blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines).OfType<TextRun>().Select(run => run.Text));
        Require(text.Contains("after", StringComparison.Ordinal), "the text after a note with an open field: " + text);
    }

    // A compound file whose first "WordDocument" entry is not among the root's children (as in an embedded object).
    private static void ReadsOnlyTheRootsStreams()
    {
        using var output = new MemoryStream();
        CompoundFile.Write([("WordDocument", [1, 2, 3]), ("Real", [4, 5, 6])], output);
        var file = output.ToArray();
        var directory = (BitConverter.ToInt32(file, 48) + 1) * 512;
        Put32(file, directory + 76, 2);
        var name = Encoding.Unicode.GetBytes("WordDocument\0");
        name.CopyTo(file, directory + (2 * 128));
        Put16(file, directory + (2 * 128) + 64, name.Length);
        Require(CompoundFile.Read(file, "WordDocument") is [4, 5, 6], "the stream among the root's children");
    }

    private static void WorksThroughTheFacade()
    {
        var path = Path.Combine(Fixtures, "sample-libreoffice.doc");
        Require(DocumentReader.FormatFromPath(path) == DocumentFormat.Doc, "the .doc extension");
        RtfChecks.CheckSample(DocumentReader.Read(path).Document, "facade");
        try
        {
            DocumentWriter.WriteAsync(RtfChecks.Sample(), new MemoryStream(), DocumentFormat.Doc).GetAwaiter().GetResult();
            throw new InvalidOperationException("DOC was written");
        }
        catch (UnsupportedFeatureException)
        {
        }
    }
}
