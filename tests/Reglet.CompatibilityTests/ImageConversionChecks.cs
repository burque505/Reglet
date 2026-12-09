using System.IO.Compression;
using System.Text;
using Reglet;

/// <summary>
/// BMP, GIF and TIFF read as PNG (ADR-0053 phase 3): every fixture of tools/generate-image-fixtures.py decodes to the
/// pixels Pillow and libtiff see; the readers convert such pictures; damaged and hostile files fail cleanly.
/// </summary>
internal static class ImageConversionChecks
{
    internal static int Run()
    {
        try
        {
            DecodesLikeTheReferenceDecoders();
            EncodesPng();
            ReadersConvertPictures();
            RejectsDamagedAndHostileFiles();
            KeepsAuditCases();
            KeepsSecondAuditCases();
            KeepsThirdAuditCases();
            Console.WriteLine("Image conversion: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Image conversion: " + exception);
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

    private static string Fixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "images");

    private static void DecodesLikeTheReferenceDecoders()
    {
        var count = 0;
        foreach (var expectedPath in Directory.GetFiles(Fixtures, "*.rgba").Order())
        {
            var name = Path.GetFileNameWithoutExtension(expectedPath);
            var image = Directory.GetFiles(Fixtures).Single(path => Path.GetFileNameWithoutExtension(path) == name && !path.EndsWith(".rgba", StringComparison.Ordinal));
            var expected = File.ReadAllBytes(expectedPath);
            var raster = ImageConversion.Decode(File.ReadAllBytes(image));
            Require(raster.Pixels.Length == expected.Length, $"{name}: {raster.Width} × {raster.Height} pixels, expected {expected.Length / 4}.");

            // 16-bit samples and CMYK are rounded differently by Pillow: one step of difference is allowed there.
            var tolerance = name.Contains("16", StringComparison.Ordinal) || name.Contains("cmyk", StringComparison.Ordinal) ? 2 : 0;
            for (var i = 0; i < expected.Length; i++)
            {
                var alphaByte = i % 4 == 3;

                // Pillow leaves colour under full transparency as it is stored; only visible pixels are compared.
                if (!alphaByte && expected[i - i % 4 + 3] == 0 && raster.Pixels[i - i % 4 + 3] == 0)
                {
                    continue;
                }

                Require(Math.Abs(raster.Pixels[i] - expected[i]) <= tolerance,
                    $"{name}: pixel {i / 4} ({i / 4 % raster.Width}, {i / 4 / raster.Width}) channel {i % 4} is {raster.Pixels[i]}, Pillow/libtiff read {expected[i]}.");
            }

            Require(raster.HasAlpha || expected.Where((value, index) => index % 4 == 3).All(value => value == 255), $"{name}: transparency is kept.");
            Require(raster.MoreFrames == name.Contains("animated", StringComparison.Ordinal), $"{name}: further frames are noticed.");
            count++;
        }

        Require(count >= 33, $"All fixtures were decoded ({count}).");
    }

    private static void EncodesPng()
    {
        var png = ImageConversion.ToPng(File.ReadAllBytes(Path.Combine(Fixtures, "tiff-rgba-lzw.tif")));
        var info = new ImageBlock(png, ImageMediaType.Png);
        Require(info.Data.Length > 0 && png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }), "PNG signature.");
        Require(ImageConversion.CanConvert(File.ReadAllBytes(Path.Combine(Fixtures, "gif-plain.gif"))) && !ImageConversion.CanConvert(png), "Recognised by signature.");

        // The PNG is a valid image for every writer.
        var document = new PortableDocument(new DocumentMetadata(), new Section(new ImageBlock(png, ImageMediaType.Png)));
        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Odt, DocumentFormat.Pdf, DocumentFormat.Html })
        {
            using var output = new MemoryStream();
            DocumentWriter.WriteAsync(document, output, format).GetAwaiter().GetResult();
            Require(output.Length > 0, $"{format} writes the converted image.");
        }
    }

    private static void ReadersConvertPictures()
    {
        var gif = File.ReadAllBytes(Path.Combine(Fixtures, "gif-transparent.gif"));
        var bmp = File.ReadAllBytes(Path.Combine(Fixtures, "bmp-24bit.bmp"));

        // HTML and Markdown: data: URIs of GIF and BMP.
        var html = $"<p><img src=\"data:image/gif;base64,{Convert.ToBase64String(gif)}\" alt=\"g\"></p><p><img src=\"data:image/bmp;base64,{Convert.ToBase64String(bmp)}\"></p>";
        var fromHtml = DocumentReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(html)), DocumentFormat.Html);
        Require(fromHtml.Document.Sections[0].Blocks.OfType<ImageBlock>().Count(image => image.MediaType == ImageMediaType.Png) == 2 && fromHtml.Warnings.Count == 0,
            "HTML reads GIF and BMP as PNG: " + string.Join("; ", fromHtml.Warnings.Select(warning => warning.Message)));
        var markdown = $"![g](data:image/gif;base64,{Convert.ToBase64String(gif)})\n";
        Require(DocumentReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(markdown)), DocumentFormat.Markdown).Document.Sections[0].Blocks.OfType<ImageBlock>().Single().MediaType == ImageMediaType.Png,
            "Markdown reads a GIF as PNG.");

        // DOCX: a GIF media part (as Word stores a pasted GIF).
        var png = File.ReadAllBytes(Path.Combine(Fixtures, "gif-plain.gif"));
        var document = new PortableDocument(new DocumentMetadata(), new Section(new ImageBlock(ImageConversion.ToPng(png), ImageMediaType.Png)));
        using var docx = new MemoryStream();
        DocumentWriter.WriteAsync(document, docx, DocumentFormat.Docx).GetAwaiter().GetResult();
        var withGif = ReplaceMedia(docx.ToArray(), gif);
        var fromDocx = DocumentReader.Read(new MemoryStream(withGif), DocumentFormat.Docx);
        var image = fromDocx.Document.Sections[0].Blocks.OfType<ImageBlock>().Concat(fromDocx.Document.Sections[0].Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineImage>().Select(inline => inline.Image)).Single();
        Require(image.MediaType == ImageMediaType.Png && image.Data.Span.SequenceEqual(ImageConversion.ToPng(gif)), "DOCX reads a GIF part as PNG.");

        // A TIFF of several pages: the first is read and the rest reported.
        var animated = File.ReadAllBytes(Path.Combine(Fixtures, "gif-animated.gif"));
        var warned = DocumentReader.Read(new MemoryStream(Encoding.UTF8.GetBytes($"<img src=\"data:image/gif;base64,{Convert.ToBase64String(animated)}\">")), DocumentFormat.Html).Warnings;
        Require(warned.Any(warning => warning.Message.Contains("first frame", StringComparison.Ordinal)), "An animated GIF is reported.");
    }

    /// <summary>The DOCX with its PNG media part replaced by a GIF (renamed, content type added).</summary>
    private static byte[] ReplaceMedia(byte[] docx, byte[] gif)
    {
        using var input = new ZipArchive(new MemoryStream(docx), ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in input.Entries)
            {
                using var source = entry.Open();
                using var copy = new MemoryStream();
                source.CopyTo(copy);
                var data = copy.ToArray();
                var name = entry.FullName;
                if (name.StartsWith("word/media/", StringComparison.Ordinal) && name.EndsWith(".png", StringComparison.Ordinal))
                {
                    name = name[..^4] + ".gif";
                    data = gif;
                }
                else if (name.EndsWith(".rels", StringComparison.Ordinal) || name == "[Content_Types].xml")
                {
                    var text = Encoding.UTF8.GetString(data).Replace(".png\"", ".gif\"", StringComparison.Ordinal);
                    if (name == "[Content_Types].xml")
                    {
                        text = text.Replace("<Default Extension=\"xml\"", "<Default Extension=\"gif\" ContentType=\"image/gif\"/><Default Extension=\"xml\"", StringComparison.Ordinal);
                    }

                    data = Encoding.UTF8.GetBytes(text);
                }

                using var target = zip.CreateEntry(name).Open();
                target.Write(data);
            }
        }

        return output.ToArray();
    }

    private static void RejectsDamagedAndHostileFiles()
    {
        // Damaged copies of every fixture: an image error or a picture, nothing else.
        var random = new Random(71);
        foreach (var path in Directory.GetFiles(Fixtures).Where(path => !path.EndsWith(".rgba", StringComparison.Ordinal)))
        {
            var original = File.ReadAllBytes(path);
            for (var i = 0; i < 60; i++)
            {
                var bytes = (byte[])original.Clone();
                for (var change = 0; change < 1 + random.Next(6); change++)
                {
                    bytes[4 + random.Next(bytes.Length - 4)] = (byte)random.Next(256);
                }

                if (random.Next(4) == 0)
                {
                    bytes = bytes[..random.Next(8, bytes.Length)];
                }

                try
                {
                    ImageConversion.ToPng(bytes);
                }
                catch (ImageException)
                {
                }
            }
        }

        // Sizes beyond the pixel limit are refused before anything is allocated.
        var huge = new List<byte[]>
        {
            Bmp(60_000, 60_000),
            "GIF89a"u8.ToArray().Concat(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0x2C, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 2, 0 }).ToArray(),
            Tiff(70_000, 70_000),
        };
        foreach (var bytes in huge)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var refused = false;
            try
            {
                ImageConversion.ToPng(bytes);
            }
            catch (ImageException)
            {
                refused = true;
            }

            Require(refused && watch.Elapsed < TimeSpan.FromSeconds(1), "An oversized image is refused at once.");
        }

        var notImage = false;
        try
        {
            ImageConversion.ToPng("not an image"u8);
        }
        catch (ImageException)
        {
            notImage = true;
        }

        Require(notImage, "Other bytes are an image error.");
    }

    private static byte[] Bmp(int width, int height)
    {
        var data = new byte[54];
        "BM"u8.CopyTo(data);
        BitConverter.TryWriteBytes(data.AsSpan(10), 54);
        BitConverter.TryWriteBytes(data.AsSpan(14), 40);
        BitConverter.TryWriteBytes(data.AsSpan(18), width);
        BitConverter.TryWriteBytes(data.AsSpan(22), height);
        BitConverter.TryWriteBytes(data.AsSpan(26), (short)1);
        BitConverter.TryWriteBytes(data.AsSpan(28), (short)24);
        return data;
    }

    private static byte[] Tiff(int width, int height)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("II*\0"u8);
        writer.Write(8);
        writer.Write((short)3);
        void Entry(short tag, int value)
        {
            writer.Write(tag);
            writer.Write((short)4);
            writer.Write(1);
            writer.Write(value);
        }

        Entry(256, width);
        Entry(257, height);
        Entry(273, 100);
        writer.Write(0);
        return output.ToArray();
    }

    /// <summary>
    /// A little-endian TIFF with the given directory entries (tag, type, values) and data after them; a value of
    /// <see cref="DataAt"/> becomes the data's offset.
    /// </summary>
    private static byte[] TiffWith(IEnumerable<(ushort Tag, ushort Type, uint[] Values)> entries, byte[] data)
    {
        var list = entries.OrderBy(entry => entry.Tag).ToList();
        var dataOffset = 8 + 2 + list.Count * 12 + 4;
        var arrays = new List<byte>();
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("II*\0"u8);
        writer.Write(8);
        writer.Write((ushort)list.Count);
        var arraysStart = dataOffset + data.Length;
        foreach (var (tag, type, given) in list)
        {
            var values = given.Select(value => value == DataAt ? (uint)dataOffset : value).ToArray();
            var size = type == 3 ? 2 : type == 1 ? 1 : 4;
            writer.Write(tag);
            writer.Write(type);
            writer.Write(values.Length);
            var bytes = values.SelectMany(value => size == 1 ? [(byte)value] : size == 2 ? BitConverter.GetBytes((ushort)value) : BitConverter.GetBytes(value)).ToArray();
            if (bytes.Length <= 4)
            {
                writer.Write(bytes.Concat(new byte[4 - bytes.Length]).ToArray());
            }
            else
            {
                writer.Write(arraysStart + arrays.Count);
                arrays.AddRange(bytes);
            }
        }

        writer.Write(0);
        writer.Write(data);
        writer.Write(arrays.ToArray());
        return output.ToArray();
    }

    private const uint DataAt = uint.MaxValue;

    /// <summary>What the audit of the whole repository found.</summary>
    private static void KeepsThirdAuditCases()
    {
        // The pictures of one document share a pixel budget: a GIF of 29 bytes can claim a screen of 100 million pixels.
        var gif = File.ReadAllBytes(Path.Combine(Fixtures, "gif-plain.gif"));
        var warnings = new List<string>();
        var media = new ReaderGuard.MediaBudget();
        var size = ImageConversion.Decode(gif);
        media.ChargePixels(ReaderGuard.MaxConvertedPixelsPerDocument - size.Width * size.Height);
        Require(ImageConversion.ForReading(gif, ImageMediaType.Png, "HTML", "x", warnings.Add, media) is { Type: ImageMediaType.Png } && warnings.Count == 0, "A GIF within the budget is converted.");
        Require(ImageConversion.ForReading(gif, ImageMediaType.Png, "HTML", "x", warnings.Add, media) is null && warnings.Single().Contains("converted images of the document", StringComparison.Ordinal),
            "A GIF beyond the document's pixel budget is left out with a warning: " + string.Join(" | ", warnings));

        // A BMP header alone does not cost the image it claims.
        Require(Allocated(() => ImageConversion.Decode(Bmp(10_000, 10_000)), out var bmpRefused) < 1 << 20 && bmpRefused, "A BMP of a header only is refused before its pixels are allocated.");

        // Packed strips that overlap (no byte counts, every offset in a run of no-op bytes) are refused, not read whole each.
        var packed = new List<(ushort, ushort, uint[])> { (256, 3, [1]), (257, 4, [20_000]), (258, 3, [8]), (259, 3, [32773]), (262, 3, [1]), (277, 3, [1]), (278, 3, [1]) };
        var noOps = new byte[40_000];
        Array.Fill(noOps, (byte)0x80);
        var overlapping = TiffWith([.. packed, (273, 3, Enumerable.Repeat(0x8080u, 20_000).ToArray())], noOps);
        Require(Refused(overlapping, TimeSpan.FromSeconds(2)), "Overlapping packed strips are refused.");

        // Packed strips one after another without byte counts are still read: each ends where the next begins.
        var strips = Enumerable.Range(0, 2_000).SelectMany(row => new byte[] { 1, (byte)row, (byte)(row >> 8) }).ToArray();
        var first = 8 + 2 + 8 * 12 + 4;
        var sequential = TiffWith([(256, 3, [2]), (257, 4, [2_000]), (258, 3, [8]), (259, 3, [32773]), (262, 3, [1]), (277, 3, [1]), (278, 3, [1]),
            (273, 4, Enumerable.Range(0, 2_000).Select(row => (uint)(first + 3 * row)).ToArray())], strips);
        var raster = ImageConversion.Decode(sequential);
        Require(raster.Height == 2_000 && raster.Pixels[4 * (2 * 1_999)] == 1_999 % 256 && raster.Pixels[4 * (2 * 1_999 + 1)] == 1_999 >> 8, "Packed strips without byte counts are read.");

        // Twenty tags of bytes over the whole file are not read as twenty arrays of it.
        var tags = new byte[400_000];
        "II*\0"u8.CopyTo(tags);
        tags[4] = 8;
        ushort[] used = [256, 257, 258, 259, 262, 266, 273, 274, 277, 278, 279, 284, 317, 320, 322, 323, 324, 325, 338, 339];
        BitConverter.GetBytes((ushort)used.Length).CopyTo(tags, 8);
        for (var index = 0; index < used.Length; index++)
        {
            BitConverter.GetBytes(used[index]).CopyTo(tags, 10 + index * 12);
            tags[12 + index * 12] = 1;
            BitConverter.GetBytes(tags.Length).CopyTo(tags, 14 + index * 12);
        }

        Require(Allocated(() => ImageConversion.Decode(tags), out var tagsRefused) < 4 << 20 && tagsRefused, "Tags of bytes over the whole file are not read whole.");
    }

    /// <summary>The bytes the action allocates on this thread; <paramref name="refused"/> tells that it ended in an image error.</summary>
    private static long Allocated(Action action, out bool refused)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        refused = false;
        try
        {
            action();
        }
        catch (ImageException)
        {
            refused = true;
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static bool Refused(byte[] bytes, TimeSpan within)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ImageConversion.ToPng(bytes);
            return false;
        }
        catch (ImageException)
        {
            return watch.Elapsed < within;
        }
    }

    /// <summary>What the phase audit found.</summary>
    private static void KeepsAuditCases()
    {
        var oneByOne = new List<(ushort, ushort, uint[])> { (256, 3, [1]), (257, 3, [1]), (258, 3, [8]), (262, 3, [1]), (277, 3, [1]) };

        // A zlib stream that asks for a preset dictionary is an image error, not a ZLibException.
        var deflate = TiffWith([.. oneByOne, (259, 3, [8]), (273, 4, [DataAt]), (279, 4, [6])], [0x78, 0xBB, 0, 0, 0, 1]);
        Require(Refused(deflate, TimeSpan.FromSeconds(1)), "A zlib stream with a preset dictionary is an image error.");
        var html = $"<img src=\"data:image/tiff;base64,{Convert.ToBase64String(deflate)}\">";
        Require(DocumentReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(html)), DocumentFormat.Html).Warnings.Any(warning => warning.Message.Contains("cannot be read", StringComparison.Ordinal)),
            "A reader reports the picture instead of failing.");

        // Thousands of tags it does not use, with large arrays, are not read.
        var unused = Enumerable.Range(0, 4000).Select(index => ((ushort)(40000 + index), (ushort)1, new uint[50_000])).ToList();
        var manyTags = TiffWith([.. oneByOne, (273, 4, [DataAt]), (279, 4, [1]), .. unused], [0]);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            ImageConversion.ToPng(manyTags);
        }
        catch (ImageException)
        {
        }

        Require(watch.Elapsed < TimeSpan.FromSeconds(2), $"Unused tags cost nothing ({watch.Elapsed.TotalSeconds:0.0} s).");

        // Tiles far larger than the image are refused; a tile reaching a little past it is decoded.
        Require(Refused(TiffWith([.. oneByOne, (322, 3, [10_000]), (323, 3, [10_000]), (324, 4, [8]), (325, 4, [1])], [0]), TimeSpan.FromSeconds(1)), "Huge tiles are refused.");
        var tile = new byte[16 * 16];
        tile[0] = 200;
        var small = ImageConversion.Decode(TiffWith([.. oneByOne, (322, 3, [16]), (323, 3, [16]), (324, 4, [DataAt]), (325, 4, [256])], tile));
        Require(small.Width == 1 && small.Pixels[0] == 200, "A tile larger than a tiny image is decoded.");

        // Strips without byte counts run to the end of the file.
        var noCounts = ImageConversion.Decode(TiffWith([.. oneByOne, (273, 4, [DataAt])], [123]));
        Require(noCounts.Pixels[0] == 123, "A strip without its byte count is read.");

        // A GIF frame far larger than its screen costs only the rows on the screen.
        byte[] gif = [.. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255, 0x2C, 0, 0, 0, 0, 0x10, 0x27, 0x10, 0x27, 0, 2, 2, 0x4C, 0x01, 0, 0x3B];
        watch.Restart();
        var raster = ImageConversion.Decode(gif);
        Require(raster.Width == 1 && raster.Height == 1 && watch.Elapsed < TimeSpan.FromSeconds(1), "A huge GIF frame on a small screen is cheap.");

        // A JPEG under a GIF type is taken as the JPEG it is, and every writer takes it.
        var jpeg = Convert.FromBase64String("/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAAMCAgICAgMCAgIDAwMDBAYEBAQEBAgGBgUGCQgKCgkICQkKDA8MCgsOCwkJDRENDg8QEBEQCgwSExIQEw8QEBD/yQALCAABAAEBAREA/8wABgAQEAX/2gAIAQEAAD8A0s8g/9k=");
        var mislabelled = DocumentReader.Read(new MemoryStream(Encoding.UTF8.GetBytes($"<img src=\"data:image/gif;base64,{Convert.ToBase64String(jpeg)}\">")), DocumentFormat.Html).Document;
        Require(mislabelled.Sections[0].Blocks.OfType<ImageBlock>().Single().MediaType == ImageMediaType.Jpeg, "A JPEG labelled GIF is a JPEG.");
        var junk = DocumentReader.Read(new MemoryStream(Encoding.UTF8.GetBytes($"<img src=\"data:image/gif;base64,{Convert.ToBase64String("not a picture"u8.ToArray())}\">")), DocumentFormat.Html);
        Require(!junk.Document.Sections[0].Blocks.OfType<ImageBlock>().Any() && junk.Warnings.Count == 1, "Bytes of no picture are reported once: " + string.Join("; ", junk.Warnings.Select(warning => warning.Message)));
        using (var pdf = new MemoryStream())
        {
            DocumentWriter.WriteAsync(mislabelled, pdf, DocumentFormat.Pdf).GetAwaiter().GetResult();
        }

        // ODT reads a GIF picture; DOCX reads BMP and TIFF parts.
        var gifBytes = File.ReadAllBytes(Path.Combine(Fixtures, "gif-plain.gif"));
        var odtSource = new PortableDocument(new DocumentMetadata(), new Section(new ImageBlock(ImageConversion.ToPng(gifBytes), ImageMediaType.Png)));
        using var odt = new MemoryStream();
        DocumentWriter.WriteAsync(odtSource, odt, DocumentFormat.Odt).GetAwaiter().GetResult();
        var odtImages = DocumentReader.Read(new MemoryStream(Replace(odt.ToArray(), "Pictures/", gifBytes, "gif", "image/gif")), DocumentFormat.Odt).Document.Sections[0].Blocks;
        Require(odtImages.OfType<ImageBlock>().Concat(odtImages.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineImage>().Select(inline => inline.Image)).Single().Data.Span.SequenceEqual(ImageConversion.ToPng(gifBytes)),
            "ODT reads a GIF picture as PNG.");
        foreach (var (fixture, extension, type) in new[] { ("bmp-24bit.bmp", "bmp", "image/bmp"), ("tiff-rgb-lzw.tif", "tiff", "image/tiff") })
        {
            var bytes = File.ReadAllBytes(Path.Combine(Fixtures, fixture));
            using var docx = new MemoryStream();
            DocumentWriter.WriteAsync(odtSource, docx, DocumentFormat.Docx).GetAwaiter().GetResult();
            var blocks = DocumentReader.Read(new MemoryStream(Replace(docx.ToArray(), "word/media/", bytes, extension, type)), DocumentFormat.Docx).Document.Sections[0].Blocks;
            var picture = blocks.OfType<ImageBlock>().Concat(blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineImage>().Select(inline => inline.Image)).Single();
            Require(picture.MediaType == ImageMediaType.Png && picture.Data.Span.SequenceEqual(ImageConversion.ToPng(bytes)), $"DOCX reads a {extension} part as PNG.");
        }
    }

    /// <summary>What the audit of the Swift port found in both ports.</summary>
    private static void KeepsSecondAuditCases()
    {
        // Strips that all start at one offset and run to the end of the file (no byte counts): no copy per strip.
        var oneColumn = new List<(ushort, ushort, uint[])> { (256, 3, [1]), (257, 4, [500_000]), (258, 3, [8]), (262, 3, [1]), (277, 3, [1]), (278, 3, [1]) };
        var offsets = Enumerable.Repeat(DataAt, 500_000).ToArray();
        using var zeros = new MemoryStream();
        using (var zlib = new ZLibStream(zeros, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(new byte[1_000_000]);
        }

        var cases = new (string Name, byte[] File)[]
        {
            ("uncompressed", TiffWith([.. oneColumn, (273, 4, offsets)], new byte[2_000_000])),
            ("Deflate", TiffWith([.. oneColumn, (259, 3, [8]), (273, 4, offsets)], [.. zeros.ToArray(), .. new byte[2_000_000]])),
            ("fill order 2", TiffWith([.. oneColumn, (266, 3, [2]), (273, 4, offsets)], new byte[2_000_000])),
        };
        foreach (var (name, file) in cases)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ImageConversion.Decode(file);
            }
            catch (ImageException)
            {
            }

            Require(watch.Elapsed < TimeSpan.FromSeconds(5), $"Shared strips ({name}) are not quadratic ({watch.Elapsed.TotalSeconds:0.0} s).");
        }

        // A frame far off a zero screen is refused, not wrapped to a 1 × 1 picture.
        byte[] offScreen = [.. "GIF89a"u8, 0, 0, 0, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255, 0x2C, 0xFF, 0xFF, 0xFF, 0xFF, 2, 0, 2, 0, 0, 2, 2, 0x4C, 0x01, 0, 0x3B];
        Require(Refused(offScreen, TimeSpan.FromSeconds(1)), "A frame at 65535 on a zero screen is refused.");

        // An SVG's raster fallback named .gif is converted, not typed PNG over GIF bytes.
        var gif = File.ReadAllBytes(Path.Combine(Fixtures, "gif-plain.gif"));
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><rect width=\"10\" height=\"10\"/></svg>");
        var withFallback = new PortableDocument(new DocumentMetadata(), new Section(new ImageBlock(svg, ImageMediaType.Svg) { RasterFallback = new ImageBlock(ImageConversion.ToPng(gif), ImageMediaType.Png) }));
        using var docx = new MemoryStream();
        DocumentWriter.WriteAsync(withFallback, docx, DocumentFormat.Docx).GetAwaiter().GetResult();
        var read = DocumentReader.Read(new MemoryStream(Replace(docx.ToArray(), "word/media/", gif, "gif", "image/gif")), DocumentFormat.Docx).Document.Sections[0].Blocks;
        var svgImage = read.OfType<ImageBlock>().Concat(read.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineImage>().Select(inline => inline.Image)).Single();
        Require(svgImage.RasterFallback is { MediaType: ImageMediaType.Png } fallback && fallback.Data.Span.SequenceEqual(ImageConversion.ToPng(gif)), "An SVG's GIF fallback is converted.");
    }

    /// <summary>The package with its PNG picture under <paramref name="folder"/> replaced by other bytes, renamed and typed.</summary>
    private static byte[] Replace(byte[] package, string folder, byte[] bytes, string extension, string contentType)
    {
        using var input = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in input.Entries)
            {
                using var source = entry.Open();
                using var copy = new MemoryStream();
                source.CopyTo(copy);
                var data = copy.ToArray();
                var name = entry.FullName;
                if (name.StartsWith(folder, StringComparison.Ordinal) && name.EndsWith(".png", StringComparison.Ordinal))
                {
                    name = name[..^3] + extension;
                    data = bytes;
                }
                else if (name.EndsWith(".xml", StringComparison.Ordinal) || name.EndsWith(".rels", StringComparison.Ordinal))
                {
                    var text = Encoding.UTF8.GetString(data).Replace(".png\"", "." + extension + "\"", StringComparison.Ordinal);
                    text = name.EndsWith("manifest.xml", StringComparison.Ordinal) ? text.Replace("image/png", contentType, StringComparison.Ordinal) : text;
                    if (name == "[Content_Types].xml")
                    {
                        text = text.Replace("<Default Extension=\"xml\"", $"<Default Extension=\"{extension}\" ContentType=\"{contentType}\"/><Default Extension=\"xml\"", StringComparison.Ordinal);
                    }

                    data = Encoding.UTF8.GetBytes(text);
                }

                using var target = zip.CreateEntry(name).Open();
                target.Write(data);
            }
        }

        return output.ToArray();
    }
}
