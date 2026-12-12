using System.Diagnostics;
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
