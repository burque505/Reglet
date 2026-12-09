using System.Diagnostics;
using Reglet;

/// <summary>
/// Images on PDF pages as PNG (ADR-0053 phases 7c and 7d): the JPEG and CCITT decoders against libjpeg-turbo and
/// libtiff, the JBIG2 decoder against the image the SerenityOS test files encode, image XObjects and inline images placed,
/// scaled and masked as poppler does, damaged and hostile images.
/// </summary>
internal static partial class RasterChecks
{
    private static string JpegFixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "jpeg");

    private static string CcittFixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "ccitt");

    private static string Jbig2Fixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "jbig2");

    private static void Images()
    {
        JpegMatchesLibjpeg();
        CcittMatchesLibtiff();
        Jbig2MatchesReference();
        JpxMatchesOpenJpeg();
        PlacesAndScalesImages();
        ColoursAndMasks();
        DecodedImagesOnPages();
        ReportsImagesNotDrawn();
        DamagedAndHostileImages();
        ImagesMatchPoppler();
        CieColoursMatchPoppler();
    }

    /// <summary>
    /// With REGLET_PDFTOPPM set: CIE-based colours as poppler converts them without a colour profile (Bradford to D65,
    /// its sRGB matrix and curve): Lab fills of two white points and a narrow range, CalRGB and CalGray fills, a Lab axial
    /// shading, and Lab (with its range), CalRGB, CalGray and Indexed-over-Lab images.
    /// </summary>
    private static void CieColoursMatchPoppler()
    {
        var pdftoppm = Environment.GetEnvironmentVariable("REGLET_PDFTOPPM");
        if (string.IsNullOrEmpty(pdftoppm))
        {
            return;
        }

        (double L, double A, double B)[] labs = [(50, 0, 0), (75, 40, -30), (30, -60, 50), (90, 10, 80), (20, 70, -90), (60, -100, -100), (100, 0, 0), (5, 20, 20)];
        var content = new System.Text.StringBuilder();
        for (var index = 0; index < labs.Length; index++)
        {
            var (l, a, b) = labs[index];
            var (x, y) = (5 + index % 4 * 24, 175 - index / 4 * 24);
            content.Append(FormattableString.Invariant($"/L1 cs {l} {a} {b} sc {x} {y} 20 20 re f /L2 cs {l} {a} {b} sc {x + 100} {y} 20 20 re f /L3 cs {l} {a} {b} sc {x} {y - 50} 20 20 re f\n"));
        }

        content.Append("/C1 cs 0.2 0.5 0.8 sc 105 125 20 20 re f 0.9 0.1 0.3 sc 129 125 20 20 re f /G1 cs 0.2 sc 153 125 20 20 re f 0.8 sc 177 125 20 20 re f\n");
        content.Append("/L1 CS 60 -40 70 SC 4 w 105 110 m 195 110 l S q 100 60 95 40 re W n /Sh sh Q\n");
        content.Append("q 45 0 0 45 5 5 cm /Im0 Do Q q 45 0 0 45 52 5 cm /Im1 Do Q q 45 0 0 45 100 5 cm /Im2 Do Q q 45 0 0 45 148 5 cm /Im3 Do Q");
        const string lab1 = "[/Lab << /WhitePoint [0.9505 1 1.089] >>]";
        const string lab2 = "[/Lab << /WhitePoint [0.9642 1 0.8249] /BlackPoint [0 0 0] >>]";
        const string lab3 = "[/Lab << /WhitePoint [0.9505 1 1.089] /Range [-50 50 -40 60] >>]";
        const string cal = "[/CalRGB << /WhitePoint [0.9505 1 1.089] /Gamma [2.2 1.8 2.4] /Matrix [0.4124 0.2126 0.0193 0.3576 0.7152 0.1192 0.1805 0.0722 0.9505] >>]";
        const string calGray = "[/CalGray << /WhitePoint [0.9642 1 0.8249] /Gamma 1.8 >>]";
        var ramp = Enumerable.Range(0, 16 * 16).SelectMany(index => new[] { (byte)(index % 16 * 17), (byte)(index / 16 * 17), (byte)((index * 7) % 256) }).ToArray();
        var lookup = string.Concat(Enumerable.Range(0, 8).Select(index => $"{index * 32:X2}{255 - index * 30:X2}{index * 20 + 40:X2}"));
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /ColorSpace << /L1 {lab1} /L2 {lab2} /L3 {lab3} /C1 {cal} /G1 {calGray} >> "
                + $"/Shading << /Sh << /ShadingType 2 /ColorSpace {lab2} /Coords [100 0 195 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [20 -50 -50] /C1 [90 60 60] /N 1 >> >> >> "
                + "/XObject << /Im0 5 0 R /Im1 6 0 R /Im2 7 0 R /Im3 8 0 R >> >> >>",
            Stream(content.ToString()),
            Binary(ramp, $"/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace {lab3} /BitsPerComponent 8"),
            Binary(ramp, $"/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace {cal} /BitsPerComponent 8"),
            Binary([.. ramp.Where((_, index) => index % 3 == 0)], $"/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace {calGray} /BitsPerComponent 8"),
            Binary([.. ramp.Where((_, index) => index % 3 == 0).Select(value => (byte)(value % 8))], $"/Type /XObject /Subtype /Image /Width 16 /Height 16 /ColorSpace [/Indexed {lab1} 7 <{lookup}>] /BitsPerComponent 8"),
        };
        var directory = Directory.CreateTempSubdirectory("reglet-cie");
        var file = Path.Combine(directory.FullName, "cie.pdf");
        File.WriteAllBytes(file, Pdf([.. objects]));
        var ours = PdfRasterizer.RenderPage(new MemoryStream(File.ReadAllBytes(file)), 1, new PdfRasterOptions { Resolution = 72 });
        var mean = AgainstPoppler(pdftoppm, file, 1, ours, 72);
        Console.WriteLine($"Raster: CIE-based colours against poppler, mean difference {mean:0.000}.");
        Require(ours.Warnings.Count == 0 && mean < 0.02, $"CIE-based colours as poppler draws them (mean {mean:0.000}, {string.Join(" | ", ours.Warnings.Select(warning => warning.Message))})");
        directory.Delete(recursive: true);
    }

    /// <summary>
    /// Each fixture decoded as libjpeg-turbo 3.2 decodes it (PIL or djpeg wrote the <c>.raw</c> beside it: baseline and
    /// progressive, 4:4:4, 4:2:2, 4:2:0, 1×2, 4×2 and mixed sampling, restarts, grey, RGB without transform, CMYK and
    /// YCCK as stored): every sample the same.
    /// </summary>
    private static void JpegMatchesLibjpeg()
    {
        var files = Directory.GetFiles(JpegFixtures, "*.jpg").Order(StringComparer.Ordinal).ToArray();
        Require(files.Length >= 15, "the JPEG fixtures are there");
        foreach (var file in files)
        {
            var image = JpegDecoder.Decode(File.ReadAllBytes(file), null, 100_000_000);
            var expected = File.ReadAllBytes(Path.ChangeExtension(file, ".raw"));
            var name = Path.GetFileName(file);
            Require(image.Samples.Length == expected.Length, $"{name}: {image.Samples.Length} samples, libjpeg {expected.Length}");
            var differ = image.Samples.Zip(expected).Count(pair => pair.First != pair.Second);
            Require(differ == 0, $"{name}: {differ} samples differ from libjpeg");
        }
    }

    /// <summary>
    /// Group 4, Group 3 with EOLs, Modified Huffman byte-aligned, Group 3 two-dimensional (with and without fill bits),
    /// as libtiff encoded one page (it codes the image's white as black runs, so BlackIs1 gives the image back).
    /// </summary>
    private static void CcittMatchesLibtiff()
    {
        var reference = File.ReadAllBytes(Path.Combine(CcittFixtures, "reference.raw"));
        var (columns, rows) = (203, 77);
        foreach (var line in File.ReadAllLines(Path.Combine(CcittFixtures, "cases.txt")).Where(line => !line.StartsWith('#')))
        {
            var parts = line.Split(' ');
            var data = File.ReadAllBytes(Path.Combine(CcittFixtures, parts[0] + ".bin"));
            var bits = CcittDecoder.Decode(data, int.Parse(parts[1]), columns, rows, parts[2] == "true", parts[3] == "true", blackIs1: true);
            var differ = 0;
            for (var y = 0; y < rows; y++)
            {
                for (var x = 0; x < columns; x++)
                {
                    var bit = (bits[y * ((columns + 7) / 8) + x / 8] >> (7 - x % 8)) & 1;
                    differ += bit == reference[y * columns + x] ? 0 : 1;
                }
            }

            Require(differ == 0, $"CCITT {parts[0]}: {differ} pixels differ from libtiff");
        }
    }

    /// <summary>A JBIG2 fixture: the embedded stream and its global segments, if it has any.</summary>
    private static (byte[] Data, byte[]? Globals) Jbig2(string name)
    {
        var globals = Path.Combine(Jbig2Fixtures, name + ".globals.jb2");
        return (File.ReadAllBytes(Path.Combine(Jbig2Fixtures, name + ".jb2")), File.Exists(globals) ? File.ReadAllBytes(globals) : null);
    }

    /// <summary>
    /// The SerenityOS JBIG2 test files (BSD-2-Clause): every one of the <c>bitmap-*</c> files encodes the same 399 × 400
    /// image (<c>bitmap.raw</c>, from their <c>bitmap.bmp</c>) another way: generic regions with all templates, adaptive
    /// pixels and typical prediction, MMR, stripes, refinement, symbols and text with arithmetic and Huffman coding,
    /// standard and custom tables, aggregation, context reuse, halftones and every combination operator. T.88's annex H
    /// example decodes as poppler decodes it. Every pixel the same.
    /// </summary>
    private static void Jbig2MatchesReference()
    {
        var names = Directory.GetFiles(Jbig2Fixtures, "*.jb2").Select(Path.GetFileName).Where(name => !name!.EndsWith(".globals.jb2", StringComparison.Ordinal))
            .Select(name => name![..^4]).Order(StringComparer.Ordinal).ToArray();
        Require(names.Length >= 110, "the JBIG2 fixtures are there");
        foreach (var name in names)
        {
            var (data, globals) = Jbig2(name);
            var (width, height, reference) = name == "annex-h" ? (64, 56, "annex-h.raw") : (399, 400, "bitmap.raw");
            var bits = Jbig2Decoder.Decode(data, globals, width, height, 50_000_000, 1_000_000_000, out _)!;
            var expected = File.ReadAllBytes(Path.Combine(Jbig2Fixtures, reference));
            var rowBytes = (width + 7) / 8;
            var differ = 0;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var at = y * rowBytes + x / 8;
                    differ += ((bits[at] ^ expected[at]) & (0x80 >> (x % 8))) != 0 ? 1 : 0;
                }
            }

            Require(bits.Length == expected.Length && differ == 0, $"JBIG2 {name}: {differ} pixels differ from the reference");
        }
    }

    /// <summary>
    /// A JPEG 2000 codestream: SIZ (8-bit components), COD (5/3, 4 × 4 code-blocks, given precinct sizes), QCD, then
    /// the tiles' tile-parts (the first with the body, the others empty) and EOC.
    /// </summary>
    private static byte[] J2k(long width, long height, int components, long tile, int levels, int layers, byte[] precincts, int tiles, byte[]? body = null,
        byte[]? main = null, byte[]? part = null, long x0 = 0, byte dx = 1)
    {
        static byte[] Be(long value, int bytes) => [.. Enumerable.Range(0, bytes).Select(index => (byte)(value >> (8 * (bytes - 1 - index))))];
        var bytes = new List<byte> { 0xFF, 0x4F, 0xFF, 0x51 };
        bytes.AddRange(Be(38 + 3 * components, 2));
        bytes.AddRange([0, 0, .. Be(width, 4), .. Be(height, 4), .. Be(x0, 4), .. Be(0, 4), .. Be(tile, 4), .. Be(tile, 4), .. Be(0, 4), .. Be(0, 4), .. Be(components, 2)]);
        for (var component = 0; component < components; component++)
        {
            bytes.AddRange([7, component == 0 ? (byte)1 : dx, 1]);
        }

        bytes.AddRange([0xFF, 0x52, .. Be(12 + precincts.Length, 2), (byte)(precincts.Length > 0 ? 1 : 0), 0, .. Be(layers, 2), 0, (byte)levels, 2, 2, 0, 1, .. precincts]);
        bytes.AddRange([0xFF, 0x5C, .. Be(4 + 3 * levels, 2), 0x40, .. Enumerable.Repeat((byte)(9 << 3), 1 + 3 * levels), .. main ?? []]);
        for (var index = 0; index < tiles; index++)
        {
            var data = index == 0 ? body ?? [] : [];
            var header = part ?? [];
            bytes.AddRange([0xFF, 0x90, 0, 10, .. Be(index, 2), .. Be(14 + header.Length + data.Length, 4), 0, 1, .. header, 0xFF, 0x93, .. data]);
        }

        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    private static byte[] Jpx(string name) => File.ReadAllBytes(Path.Combine(JpxFixtures, name));

    private static string JpxFixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "jpx");

    /// <summary>
    /// The JPEG 2000 decoder against OpenJPEG 2.5.4 (opj_decompress, which poppler decodes with): 42 files made with
    /// opj_compress (both wavelets, layers, every progression order and a progression change, precincts, tiles and
    /// tile-parts, image and tile offsets, every code-block style, SOP/EPH, PLT/TLM, regions of interest, 1 to 7
    /// levels, 8 to 16 bits, signed samples, subsampled components, alpha, four components) and two JP2 files with a palette and channel
    /// definitions. Every sample the same.
    /// </summary>
    private static void JpxMatchesOpenJpeg()
    {
        var names = Directory.GetFiles(JpxFixtures).Where(path => path.EndsWith(".j2k", StringComparison.Ordinal) || path.EndsWith(".jp2", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        Require(names.Length >= 44, "the JPEG 2000 fixtures are there");
        var failures = new List<string>();
        foreach (var path in names)
        {
            var image = JpxDecoder.Decode(File.ReadAllBytes(path), true, 50_000_000, 1_000_000_000, out _, out _);
            var expected = File.ReadAllBytes(path[..^4] + ".raw");
            if (image is null)
            {
                failures.Add($"{Path.GetFileName(path)}: not decoded");
                continue;
            }

            var actual = JpxRaw(image);
            var differ = 0;
            var largest = 0;
            for (var index = 0; index < Math.Min(actual.Length, expected.Length); index++)
            {
                if (actual[index] != expected[index])
                {
                    differ++;
                    largest = Math.Max(largest, Math.Abs(actual[index] - expected[index]));
                }
            }

            if (differ > 0 || actual.Length != expected.Length)
            {
                failures.Add($"{Path.GetFileName(path)}: {differ} bytes differ (largest {largest}), {actual.Length} against {expected.Length} bytes"
                    );
            }
        }

        Require(failures.Count == 0, "JPEG 2000 against OpenJPEG: " + string.Join("; ", failures));
    }

    /// <summary>A decoded image as opj_decompress writes it raw: each component in turn, one or two bytes a sample (signed ones cut to their precision), little-endian.</summary>
    private static byte[] JpxRaw(JpxImage image)
    {
        var bytes = new List<byte>();
        foreach (var component in image.Components)
        {
            foreach (var sample in component.Data)
            {
                // Signed samples in two's complement of the precision.
                var value = sample & (int)((1L << component.Precision) - 1);
                if (component.Precision <= 8)
                {
                    bytes.Add(unchecked((byte)value));
                }
                else
                {
                    bytes.Add(unchecked((byte)value));
                    bytes.Add(unchecked((byte)(value >> 8)));
                }
            }
        }

        return [.. bytes];
    }

    /// <summary>An image XObject as object 5 of a page drawing it.</summary>
    private static Picture DrawImage(string content, byte[] samples, string dictionary, string[]? more = null)
        => Draw(content, "/Resources << /XObject << /Im 5 0 R >> /ExtGState << /G << /ca 0.5 >> >> >>",
            [Binary(samples, "/Type /XObject /Subtype /Image " + dictionary), .. more ?? []]);

    private static readonly byte[] FourColours = [255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255];

    private static byte[] Gradient => [.. Enumerable.Range(0, 16).SelectMany(index => new[] { (byte)(index % 4 * 60), (byte)(index / 4 * 60), (byte)0 })];

    /// <summary>
    /// The pixel rules poppler's Splash follows (measured with pdftoppm): from the floor of each corner to one past the
    /// floor of the other, no anti-aliased edges; growing four times or more repeats samples in Bresenham steps,
    /// growing less interpolates (truncated), shrinking averages; a rotated image is scaled to its box.
    /// </summary>
    private static void PlacesAndScalesImages()
    {
        // 40 units from x 10.3 are the pixels 10 to 50: 41, the first sample 20 wide and the second 21.
        var placed = DrawImage("q 40 0 0 40 10.3 10.6 cm /Im Do Q", FourColours, "/Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8");
        Require(placed.Is(10, 49, 255, 0, 0, 0) && placed.Is(29, 60, 255, 0, 0, 0) && placed.Is(30, 60, 0, 255, 0, 0) && placed.Is(50, 60, 0, 255, 0, 0), "an image's columns");
        Require(placed.Is(9, 60, 255, 255, 255, 0) && placed.Is(51, 60, 255, 255, 255, 0) && placed.Is(20, 48, 255, 255, 255, 0), "hard edges at the floor");
        Require(placed.Is(20, 68, 255, 0, 0, 0) && placed.Is(20, 69, 0, 0, 255, 0) && placed.Is(20, 89, 0, 0, 255, 0) && placed.Is(20, 90, 255, 255, 255, 0), "an image's rows");

        // Three times larger: bilinear, the source position accumulated from 0 and each blend truncated.
        var grown = DrawImage("q 12 0 0 12 10 10 cm /Im Do Q", Gradient, "/Width 4 /Height 4 /ColorSpace /DeviceRGB /BitsPerComponent 8");
        Require(grown[11, 84].R == 18 && grown[14, 84].R == 73 && grown[19, 84].R == 166 && grown[22, 84].R == 180 && grown[23, 84].R == 255, "bilinear growth");

        // Fifteen times larger: samples repeated.
        var repeated = DrawImage("q 60 0 0 60 30 30 cm /Im Do Q", Gradient, "/Width 4 /Height 4 /ColorSpace /DeviceRGB /BitsPerComponent 8");
        Require(repeated[44, 50].R == 0 && repeated[45, 50].R == 60 && repeated[52, 50].R == 60, "repeated samples");

        // A checkerboard of 8 × 8 in 5 × 5 pixels: Bresenham boxes of 1 and 2 samples, averaged.
        var checker = Enumerable.Range(0, 64).Select(index => (index % 8 + index / 8) % 2 == 0 ? (byte)0 : (byte)255).ToArray();
        var shrunk = DrawImage("q 4 0 0 4 10 10 cm /Im Do Q", checker, "/Width 8 /Height 8 /ColorSpace /DeviceGray /BitsPerComponent 8");
        Require(shrunk[10, 86].R == 0 && shrunk[11, 86].R == 127 && shrunk[12, 86].R == 255 && shrunk[10, 87].R == 127, "box averages");

        // Turned 45 degrees: the first row's samples at the top left, the second's at the bottom right.
        var turned = DrawImage("q 28.28 28.28 -28.28 28.28 50 10 cm /Im Do Q", FourColours, "/Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8");
        Require(turned.Is(50, 40, 0, 255, 0, 0) && turned.Is(50, 80, 0, 0, 255, 0) && turned.Is(30, 60, 255, 0, 0, 0) && turned.Is(25, 70, 255, 255, 255, 0), "a turned image");

        // Upside down (a negative height) and mirrored.
        var flipped = DrawImage("q 40 0 0 -40 10 90 cm /Im Do Q", FourColours, "/Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8");
        Require(flipped.Is(20, 15, 0, 0, 255, 0) && flipped.Is(20, 45, 255, 0, 0, 0), "an image upside down");
        var mirrored = DrawImage("q -40 0 0 40 50 10 cm /Im Do Q", FourColours, "/Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8");
        Require(mirrored.Is(20, 60, 0, 255, 0, 0) && mirrored.Is(40, 60, 255, 0, 0, 0), "a mirrored image");

        // A clip box clips whole rows; across, quarter pixels with Splash's gamma (half a pixel: 90 of 255).
        var clipped = DrawImage("q 10.5 10.5 50 50.2 re W n 100 0 0 100 0 0 cm /Im Do Q", [0], "/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8");
        Require(clipped.Is(10, 60, 165, 165, 165, 0) && clipped.Is(11, 60, 0, 0, 0, 0) && clipped.Is(30, 39, 0, 0, 0, 0) && clipped.Is(30, 38, 255, 255, 255, 0), "a clipped image");
    }

    private static void ColoursAndMasks()
    {
        // Grey with Decode [1 0], 4-bit indexed, 1-bit, 16-bit (its high byte).
        Require(DrawImage("q 50 0 0 50 0 0 cm /Im Do Q", [64], "/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Decode [1 0]").Is(25, 75, 191, 191, 191, 1), "a Decode array");
        var indexed = DrawImage("q 80 0 0 10 10 10 cm /Im Do Q", [0x1F], "/Width 2 /Height 1 /ColorSpace [/Indexed /DeviceRGB 15 <FF000000FF00" + new string('0', 78) + "0000FF>] /BitsPerComponent 4");
        Require(indexed.Is(20, 85, 0, 255, 0, 0) && indexed.Is(70, 85, 0, 0, 255, 0), "an indexed image of 4 bits");
        var bits = DrawImage("q 80 0 0 10 10 10 cm /Im Do Q", [0x55], "/Width 8 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 1");
        Require(bits.Is(15, 85, 0, 0, 0, 0) && bits.Is(25, 85, 255, 255, 255, 0), "an image of 1 bit");
        Require(DrawImage("q 50 0 0 50 0 0 cm /Im Do Q", [0x80, 0xFF, 0x00, 0x01, 0xFF, 0xFF], "/Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 16").Is(25, 75, 128, 0, 255, 0), "an image of 16 bits");
        Require(DrawImage("q 50 0 0 50 0 0 cm /Im Do Q", [255, 0, 0, 0], "/Width 1 /Height 1 /ColorSpace /DeviceCMYK /BitsPerComponent 8").Is(25, 75, 0, 172, 239, 1), "a CMYK image");

        // A stencil mask paints the fill colour where its samples are 0 (1 with Decode [1 0]).
        var stencil = DrawImage("1 0 0 rg q 80 0 0 10 10 10 cm /Im Do Q", [0x0F], "/Width 8 /Height 1 /ImageMask true");
        Require(stencil.Is(15, 85, 255, 0, 0, 0) && stencil.Is(75, 85, 255, 255, 255, 0), "a stencil mask");
        var inverted = DrawImage("0 0 1 rg q 80 0 0 10 10 10 cm /Im Do Q", [0x0F], "/Width 8 /Height 1 /ImageMask true /Decode [1 0]");
        Require(inverted.Is(15, 85, 255, 255, 255, 0) && inverted.Is(75, 85, 0, 0, 255, 0), "a stencil mask with Decode [1 0]");

        // A soft mask of 128 over white: the page's alpha laid on paper, rounded.
        var soft = DrawImage("q 50 0 0 50 0 0 cm /Im Do Q", [255, 0, 0], "/Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /SMask 6 0 R",
            [Binary([128], "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8")]);
        Require(soft.Is(25, 75, 255, 127, 127, 0), "a soft mask");

        // A colour key leaves the blue out; an explicit mask the second half; the fill opacity halves the rest.
        var keyed = DrawImage("q 80 0 0 10 10 10 cm /Im Do Q", [255, 0, 0, 0, 0, 255], "/Width 2 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Mask [0 10 0 10 240 255]");
        Require(keyed.Is(20, 85, 255, 0, 0, 0) && keyed.Is(70, 85, 255, 255, 255, 0), "a colour key mask");
        var masked = DrawImage("q 80 0 0 10 10 10 cm /Im Do Q", [255, 0, 0, 0, 0, 255], "/Width 2 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Mask 6 0 R",
            [Binary([0x40], "/Type /XObject /Subtype /Image /Width 2 /Height 1 /ImageMask true")]);
        Require(masked.Is(20, 85, 255, 0, 0, 0) && masked.Is(70, 85, 255, 255, 255, 0), "an explicit mask");
        Require(DrawImage("/G gs q 50 0 0 50 0 0 cm /Im Do Q", [0], "/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8").Is(25, 75, 127, 127, 127, 1), "fill opacity");

        // Inline images with abbreviations, a hex filter, and a colour space from the resources.
        var inline = Draw("q 40 0 0 40 10 50 cm BI /W 2 /H 1 /CS /RGB /BPC 8 ID \xFF\x00\x00\x00\x00\xFF EI Q q 40 0 0 40 10 0 cm BI /W 1 /H 1 /CS /G /BPC 8 /F /AHx ID 80> EI Q");
        Require(inline.Is(20, 30, 255, 0, 0, 0) && inline.Is(40, 30, 0, 0, 255, 0) && inline.Is(20, 80, 128, 128, 128, 0), "inline images");
        var named = Draw("q 40 0 0 40 10 10 cm BI /W 1 /H 1 /CS /P /BPC 8 ID \x01 EI Q", "/Resources << /ColorSpace << /P [/Indexed /DeviceRGB 1 <FFFFFF00FF00>] >> >>");
        Require(named.Is(20, 70, 0, 255, 0, 0), "an inline image in a named colour space");
    }

    /// <summary>A JPEG and a fax image at one pixel a sample: the page shows exactly what the decoders give.</summary>
    private static void DecodedImagesOnPages()
    {
        var jpeg = File.ReadAllBytes(Path.Combine(JpegFixtures, "rgb-420-progressive.jpg"));
        var expected = File.ReadAllBytes(Path.Combine(JpegFixtures, "rgb-420-progressive.raw"));

        // 60.5 × 44.5 units from (0, 0.5) are 61 × 45 pixels (the floor of one corner to one past the other's).
        var page = DrawImage("q 60.5 0 0 44.5 0 0.5 cm /Im Do Q", jpeg, "/Width 61 /Height 45 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode");
        var differ = 0;
        for (var y = 0; y < 45; y++)
        {
            for (var x = 0; x < 61; x++)
            {
                var at = (y * 61 + x) * 3;
                differ += page.Is(x, 55 + y, expected[at], expected[at + 1], expected[at + 2], 0) ? 0 : 1;
            }
        }

        Require(differ == 0, $"a JPEG at its size: {differ} pixels differ from libjpeg");

        // Group 4 as a stencil mask on a page of 203 × 77: libtiff coded the image's white as black runs, which decode
        // as 0 and so are painted (black).
        var fax = File.ReadAllBytes(Path.Combine(CcittFixtures, "g4.bin"));
        var reference = File.ReadAllBytes(Path.Combine(CcittFixtures, "reference.raw"));
        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 203 77] /Contents 4 0 R /Resources << /XObject << /Im 5 0 R >> >> >>",
            Stream("q 202.5 0 0 76.5 0 0.5 cm /Im Do Q"),
            Binary(fax, "/Type /XObject /Subtype /Image /Width 203 /Height 77 /ImageMask true /Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 203 /Rows 77 >>"));
        var faxPage = new Picture(PdfRasterizer.RenderPage(new MemoryStream(pdf), 1, new PdfRasterOptions { Resolution = 72 }));
        differ = 0;
        for (var y = 0; y < 77; y++)
        {
            for (var x = 0; x < 203; x++)
            {
                var shade = reference[y * 203 + x] == 1 ? 0 : 255;
                differ += faxPage.Is(x, y, shade, shade, shade, 0) ? 0 : 1;
            }
        }

        Require(differ == 0, $"a Group 4 image at its size: {differ} pixels differ from libtiff");

        // A JBIG2 image with global segments as a stencil mask: the black pixels are painted.
        var (symbols, globals) = Jbig2("bitmap-symbol-global");
        var bitmap = File.ReadAllBytes(Path.Combine(Jbig2Fixtures, "bitmap.raw"));
        pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 399 400] /Contents 4 0 R /Resources << /XObject << /Im 5 0 R >> >> >>",
            Stream("q 1 0 0 rg 398.5 0 0 399.5 0 0.5 cm /Im Do Q"),
            Binary(symbols, "/Type /XObject /Subtype /Image /Width 399 /Height 400 /ImageMask true /Filter /JBIG2Decode /DecodeParms << /JBIG2Globals 6 0 R >>"),
            Binary(globals!));
        var jbig2Page = new Picture(PdfRasterizer.RenderPage(new MemoryStream(pdf), 1, new PdfRasterOptions { Resolution = 72 }));
        differ = 0;
        for (var y = 0; y < 400; y++)
        {
            for (var x = 0; x < 399; x++)
            {
                var black = (bitmap[y * 50 + x / 8] & (0x80 >> (x % 8))) == 0;
                differ += jbig2Page.Is(x, y, 255, black ? 0 : 255, black ? 0 : 255, 0) ? 0 : 1;
            }
        }

        Require(jbig2Page.Image.Warnings.Count == 0 && differ == 0, $"a JBIG2 image with globals at its size: {differ} pixels differ");
    }

    private static void ReportsImagesNotDrawn()
    {
        string Warnings(string dictionary, byte[] data)
            => string.Join(" | ", DrawImage("q 50 0 0 50 0 0 cm /Im Do Q", data, dictionary).Image.Warnings.Select(warning => warning.Message));

        Require(Warnings("/Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode", [0, 0, 0]).Contains("an image that cannot be decoded is left out"), "damaged JPEG 2000");
        Require(Warnings("/Width 10000 /Height 10000 /ColorSpace /DeviceGray /BitsPerComponent 1", [0]).Contains("images of more than 50 million pixels are left out"), "a huge image");
        Require(Warnings("/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /DCTDecode", [0xFF, 0xD8, 0xFF, 0xD9]).Contains("an image that cannot be decoded is left out"), "a JPEG without a frame");
        Require(Warnings("/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 3", [0]).Contains("an image that cannot be decoded is left out"), "3 bits a sample");

        // JBIG2 page information of 2^31 × 2^31 pixels.
        Require(Warnings("/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode", Jbig2Segment(1, 48, [.. Be(0x7FFFFFFF), .. Be(0x7FFFFFFF), .. new byte[11]])).Contains("an image that cannot be decoded is left out"), "a huge JBIG2 page");
    }

    private static void DamagedAndHostileImages()
    {
        // Damaged copies of the JPEGs and fax data: an image or an ImageException, never anything else.
        var random = new Random(73);
        foreach (var name in new[] { "rgb-420.jpg", "rgb-420-progressive.jpg", "cmyk-progressive.jpg", "rgb-mixed.jpg", "rgb-420-restart.jpg" })
        {
            var original = File.ReadAllBytes(Path.Combine(JpegFixtures, name));
            for (var copy = 0; copy < 300; copy++)
            {
                var bytes = (byte[])original.Clone();
                for (var change = random.Next(1, 8); change > 0; change--)
                {
                    bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                }

                if (copy % 3 == 0)
                {
                    Array.Resize(ref bytes, random.Next(2, bytes.Length));
                }

                try
                {
                    JpegDecoder.Decode(bytes, null, 100_000_000);
                }
                catch (ImageException)
                {
                }
            }
        }

        foreach (var line in File.ReadAllLines(Path.Combine(CcittFixtures, "cases.txt")).Where(line => !line.StartsWith('#')))
        {
            var parts = line.Split(' ');
            var original = File.ReadAllBytes(Path.Combine(CcittFixtures, parts[0] + ".bin"));
            for (var copy = 0; copy < 200; copy++)
            {
                var bytes = (byte[])original.Clone();
                for (var change = random.Next(1, 8); change > 0; change--)
                {
                    bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                }

                var output = CcittDecoder.Decode(bytes, int.Parse(parts[1]), 203, 77, parts[2] == "true", parts[3] == "true", false);
                Require(output.Length == 26 * 77, "damaged fax data still gives the image's size");
            }
        }

        // Damaged copies of the JBIG2 fixtures: an image of the asked size, or none when a limit is exceeded.
        foreach (var name in new[] { "bitmap", "bitmap-mmr", "bitmap-refine-tpgron", "bitmap-symbol-symhuffrefine-textrefine", "bitmap-symbol-texthuffrefinecustomposdims", "bitmap-symbol-context-reuse-refagg", "bitmap-halftone-10bpp-mmr", "bitmap-halftone-skip-grid", "bitmap-symbol-texthuff-runcodes32-34", "bitmap-stripe-initially-unknown-height" })
        {
            var (original, globals) = Jbig2(name);
            for (var copy = 0; copy < 150; copy++)
            {
                var bytes = (byte[])original.Clone();
                for (var change = random.Next(1, 6); change > 0; change--)
                {
                    bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                }

                if (copy % 3 == 0)
                {
                    Array.Resize(ref bytes, random.Next(1, bytes.Length));
                }

                var output = Jbig2Decoder.Decode(bytes, globals, 399, 400, 50_000_000, 200_000_000, out _);
                Require(output is null || output.Length == 50 * 400, "damaged JBIG2 data gives the image's size or exceeds a limit");
            }
        }

        // Damaged copies of the JPEG 2000 fixtures: an image or none, never an exception.
        foreach (var name in new[] { "rgb-97-layers.jp2", "big-rpcl.j2k", "big-tiles.j2k", "rgb-all-modes.j2k", "rgb-sop-eph.j2k", "rgb-roi.j2k", "big-poc.j2k", "palette.jp2", "subsampled.j2k", "big-tiny-precincts.j2k" })
        {
            var original = Jpx(name);
            for (var copy = 0; copy < 150; copy++)
            {
                var bytes = (byte[])original.Clone();
                for (var change = random.Next(1, 6); change > 0; change--)
                {
                    bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                }

                if (copy % 3 == 0)
                {
                    Array.Resize(ref bytes, random.Next(1, bytes.Length));
                }

                var image = JpxDecoder.Decode(bytes, true, 50_000_000, 200_000_000, out _, out _);
                Require(image is null || image.Components.All(component => component.Data.Length == (long)component.Width * component.Height),
                    "damaged JPEG 2000 data gives whole components or none");
            }
        }

        // A JPEG claiming 65,535 × 65,535 is refused before anything is allocated.
        var huge = File.ReadAllBytes(Path.Combine(JpegFixtures, "gray.jpg"));
        var frame = IndexOf(huge, [0xFF, 0xC0]);
        huge[frame + 5] = huge[frame + 6] = huge[frame + 7] = huge[frame + 8] = 0xFF;
        Require(Throws<ImageException>(() => JpegDecoder.Decode(huge, null, 128_000_000)), "a JPEG of 65,535 × 65,535");

        // A progressive JPEG whose last scan repeats 50,000 times: refused by the scan budget, quickly.
        var progressive = File.ReadAllBytes(Path.Combine(JpegFixtures, "gray-progressive.jpg"));
        var lastScan = LastIndexOf(progressive, [0xFF, 0xDA]);
        var scan = progressive[lastScan..^2];
        var bomb = new List<byte>(progressive[..^2]);
        for (var copy = 0; copy < 50_000; copy++)
        {
            bomb.AddRange(scan);
        }

        bomb.AddRange([0xFF, 0xD9]);
        var watch = Stopwatch.StartNew();
        Require(Throws<ImageException>(() => JpegDecoder.Decode([.. bomb], null, 128_000_000)) && watch.ElapsedMilliseconds < 2000, $"50,000 scans refused in {watch.ElapsedMilliseconds} ms");

        // Hostile pages end in time: an image drawn 200,000 times, a large image shrunk on each of 2,000 draws, an
        // image turned and enlarged ten million times, an inline image without EI, a soft mask that is its own mask.
        var gray = Binary(new byte[1000 * 1000], "/Type /XObject /Subtype /Image /Width 1000 /Height 1000 /ColorSpace /DeviceGray /BitsPerComponent 8");
        Timed(Page(string.Concat(Enumerable.Repeat("q 1 0 0 1 10 10 cm /Im Do Q ", 200_000)), "/Resources << /XObject << /Im 5 0 R >> >>", [gray]), "an image drawn 200,000 times");
        Timed(Page(string.Concat(Enumerable.Repeat("q 100 0 0 100 0 0 cm /Im Do Q ", 2000)), "/Resources << /XObject << /Im 5 0 R >> >>", [gray]), "a million pixels shrunk 2,000 times");
        Timed(Page("q 7071067 7071067 -7071067 7071067 50 -100000 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>", [gray]), "an image turned and enlarged ten million times");
        Timed(Page("BI /W 100 /H 100 /CS /G /BPC 8 /F /AHx ID 00", ""), "an inline image without EI");
        Timed(Page("q 50 0 0 50 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary([0], "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /SMask 5 0 R")]), "a soft mask that is its own image");

        // JPEG 2000 that costs too much: an image of 2^32 × 2^32; 49 million precincts of one sample; 65,535 layers;
        // 4,096 tiles of 10,000 components each.
        byte[] Jpx2(byte[] codestream, int width, int height, string space = "/DeviceGray") => Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary(codestream, $"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace {space} /Filter /JPXDecode")]);
        Timed(Jpx2(J2k(-1, -1, 1, 1, 0, 1, [], 0), 1, 1), "a JPEG 2000 image of 2^32 × 2^32");
        Timed(Jpx2(J2k(7000, 7000, 1, 7000, 0, 1, [0], 1), 7000, 7000), "a JPEG 2000 image of 49 million precincts");
        Timed(Jpx2(J2k(64, 64, 1, 64, 2, 65535, [], 1, new byte[2000]), 64, 64), "a JPEG 2000 image of 65,535 layers");
        Timed(Jpx2(J2k(64, 64, 10_000, 1, 1, 1, [], 4096), 64, 64), "a JPEG 2000 image of 4,096 tiles of 10,000 components");

        // Audit cases: 31 progression changes of no components over a precinct grid of a million positions; 4,096 tiles
        // of 200 components, each tile-part with COC, QCC and RGN; a component of no samples (dx 255 over 1 pixel).
        byte[] changes = [0xFF, 0x5F, .. BitConverter.GetBytes((ushort)(2 + 7 * 31)).Reverse(), .. Enumerable.Repeat<byte[]>([0, 1, 0, 1, 1, 1, 2], 31).SelectMany(entry => entry)];
        Timed(Jpx2(J2k(2000, 2000, 2, 2000, 0, 1, [1], 1, main: changes), 2000, 2000), "a JPEG 2000 image of 31 progression changes of no components");
        byte[] overrides = [0xFF, 0x53, 0, 9, 1, 0, 0, 2, 2, 0, 1, 0xFF, 0x5D, 0, 5, 1, 0x40, 9 << 3, 0xFF, 0x5E, 0, 5, 1, 0, 3];
        Timed(Jpx2(J2k(64, 64, 200, 1, 0, 1, [], 4096, part: overrides), 64, 64), "a JPEG 2000 image of 4,096 tile-parts with COC, QCC and RGN");
        var noSamples = DrawImage("q 50 0 0 50 0 0 cm /Im Do Q", J2k(2, 1, 3, 1, 0, 1, [], 1, x0: 1, dx: 255), "/Width 1 /Height 1 /ColorSpace /DeviceRGB /Filter /JPXDecode");
        Require(noSamples.Image.Warnings.Any(warning => warning.Message.Contains("an image that cannot be decoded is left out")), "a JPEG 2000 component of no samples");

        // Audit cases: sides whose product overflows; an image zoomed a billion times, drawn 10,000 times; a fax of
        // 40,000 vertical codes a row; 130,000 JPEG scans of no components; a fax narrower and wider than its image.
        Timed(Page("q 50 0 0 50 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary([0], "/Type /XObject /Subtype /Image /Width 4294967296 /Height 4294967296 /ColorSpace /DeviceGray /BitsPerComponent 8")]), "an image of 2^32 × 2^32");
        Timed(Page(string.Concat(Enumerable.Repeat("q 1000000000 0 0 1000000000 -999999990 -999999990 cm /Im Do Q ", 10_000)), "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary(FourColours, "/Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Interpolate true")]), "an image zoomed a billion times");
        var vertical = new byte[40_000 * 3 / 8 * 40];
        for (var bit = 0; bit < vertical.Length * 8; bit += 3)
        {
            // VL1 is 010.
            vertical[(bit + 1) / 8] |= (byte)(0x80 >> ((bit + 1) % 8));
        }

        Timed(Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary(vertical, "/Type /XObject /Subtype /Image /Width 10000 /Height 40 /ImageMask true /Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 10000 >>")]), "a fax of 40,000 vertical codes a row");
        var empty = new List<byte>(File.ReadAllBytes(Path.Combine(JpegFixtures, "gray.jpg"))[..^2]);
        for (var copy = 0; copy < 130_000; copy++)
        {
            empty.AddRange([0xFF, 0xDA, 0x00, 0x06, 0x00, 0x00, 0x3F, 0x00]);
        }

        Require(Throws<ImageException>(() => JpegDecoder.Decode([.. empty, 0xFF, 0xD9], null, 128_000_000)), "scans without components");
        var g4 = File.ReadAllBytes(Path.Combine(CcittFixtures, "g4.bin"));
        foreach (var width in new[] { 150, 260 })
        {
            var faxImage = Draw("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
                [Binary(g4, $"/Type /XObject /Subtype /Image /Width {width} /Height 100 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 203 /BlackIs1 true >>")]);
            Require(faxImage.Image.Warnings.Count == 0 && faxImage.Is(50, 95, 0, 0, 0, 0), $"a fax of 203 columns in an image {width} wide, rows beyond the data black with BlackIs1");
        }

        // JBIG2 that costs too much: generic regions of 7,000 × 7,000 random pixels 30 times, a halftone of a million
        // cells of the largest pattern.
        var page = Jbig2Segment(1, 48, [.. Be(7000), .. Be(7000), .. new byte[11]]);
        var region = Jbig2Segment(2, 38, [.. Be(7000), .. Be(7000), .. Be(0), .. Be(0), 0, 0, 3, unchecked((byte)-1), unchecked((byte)-3), unchecked((byte)-1), 2, unchecked((byte)-2), unchecked((byte)-2), unchecked((byte)-2), .. Noise(5000)]);
        Timed(Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary([.. page, .. Enumerable.Repeat(region, 30).SelectMany(bytes => bytes)], "/Type /XObject /Subtype /Image /Width 7000 /Height 7000 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")]), "JBIG2 regions of 49 million pixels 30 times");
        var patterns = Jbig2Segment(2, 16, [0, 255, 255, .. Be(1), .. Noise(3000)]);
        var halftone = Jbig2Segment(3, 22, [.. Be(7000), .. Be(7000), .. Be(0), .. Be(0), 0, 0, .. Be(1000), .. Be(1000), .. Be(0), .. Be(0), 1, 0, 0, 0, .. Noise(3000)], referred: 2);
        Timed(Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary([.. page, .. patterns, .. halftone], "/Type /XObject /Subtype /Image /Width 7000 /Height 7000 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode")]), "a JBIG2 halftone of a million cells");

        // Audit cases: ten such images on one page share its work limit; a region of no width and 2^31 rows with typical
        // prediction; a region of 2^32 × 2^32 pixels; a halftone grid of 2^32 × 2^31 cells; a symbol dictionary of 2^32 symbols.
        var costly = Binary([.. page, .. Enumerable.Repeat(region, 30).SelectMany(bytes => bytes)], "/Type /XObject /Subtype /Image /Width 7000 /Height 7000 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode");
        Timed(Page(string.Concat(Enumerable.Range(0, 10).Select(index => $"q 100 0 0 100 0 0 cm /Im{index} Do Q ")), "/Resources << /XObject << " + string.Concat(Enumerable.Range(0, 10).Select(index => $"/Im{index} {5 + index} 0 R ")) + ">> >>",
            [.. Enumerable.Repeat(costly, 10)]), "ten costly JBIG2 images");
        string Hostile(params byte[][] segments) => Binary([.. page, .. segments.SelectMany(bytes => bytes)], "/Type /XObject /Subtype /Image /Width 7000 /Height 7000 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode");
        Timed(Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Hostile(Jbig2Segment(2, 38, [.. Be(0), .. Be(int.MaxValue), .. Be(0), .. Be(0), 0, 8, 3, 255, 253, 255, 2, 254, 254, 254, .. Noise(100)]))]), "a JBIG2 region of no width and 2^31 rows");
        Timed(Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Hostile(Jbig2Segment(2, 38, [.. Be(-1), .. Be(-1), .. Be(0), .. Be(0), 0, 0, 3, 255, 253, 255, 2, 254, 254, 254, .. Noise(100)]))]), "a JBIG2 region of 2^32 × 2^32 pixels");
        Timed(Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Hostile(patterns, Jbig2Segment(3, 22, [.. Be(7000), .. Be(7000), .. Be(0), .. Be(0), 0, 0, .. Be(-1), .. Be(int.MinValue + 1), .. Be(0), .. Be(0), 1, 0, 0, 0, .. Noise(100)], referred: 2))]), "a JBIG2 halftone grid of 2^32 × 2^31 cells");
        Timed(Page("q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Hostile(Jbig2Segment(2, 0, [0, 0, 3, 255, 253, 255, 2, 254, 254, 254, .. Be(1), .. Be(-1), .. Noise(100)]))]), "a JBIG2 dictionary of 2^32 symbols");

        // A text region naming one dictionary of 64 symbols many times: the references are paid for before the list is
        // built, and more than four million are refused. A pattern dictionary of 500,000 patterns of one pixel pays for
        // each bitmap, not only for its pixel.
        static byte[] Bits(string bits) => [.. Enumerable.Range(0, (bits.Length + 7) / 8).Select(index => Convert.ToByte(bits.PadRight((bits.Length + 7) / 8 * 8, '0').Substring(index * 8, 8), 2))];
        byte[] dictionary = Jbig2Segment(0, 0, [0, 1, .. Be(64), .. Be(64), .. Bits("010" + new string('0', 63) + "11111100000"), .. new byte[8], .. Bits("0000010" + "00110000")]);
        byte[] Naming(int times) => [.. dictionary, .. Be(1), 6, .. Be(unchecked((int)0xE0000000) | times), .. new byte[(times + 8) / 8], .. new byte[times], 1, .. Be(27),
            .. Be(1), .. Be(1), .. Be(0), .. Be(0), 0, 0, 0, .. Be(0), 0, 0, 0, 0];
        Jbig2Decoder.Decode(Naming(1_000), null, 8, 8, 50_000_000, 1_000_000_000, out var named);
        Jbig2Decoder.Decode(Naming(100_000), null, 8, 8, 50_000_000, 1_000_000_000, out var refused);
        Require(named >= 8 * 64_000 && refused < 1_000_000, $"JBIG2 symbols named again and again: {named} and {refused} units");
        Require(Jbig2Decoder.Decode(Jbig2Segment(0, 16, [0, 1, 1, .. Be(499_999)]), null, 8, 8, 50_000_000, 100_000_000, out _) is null, "500,000 JBIG2 patterns of one pixel exceed a work limit of 100 million");

        // A marker in the last bytes of a JPEG, its length cut off: the image before it stays.
        var cutJpeg = File.ReadAllBytes(Path.Combine(JpegFixtures, "gray.jpg"))[..^2];
        var whole = JpegDecoder.Decode(cutJpeg, null, 128_000_000).Samples;
        Require(new byte[][] { [0xFF, 0xE1], [0xFF, 0xE1, 0x40] }.All(tail => JpegDecoder.Decode([.. cutJpeg, .. tail], null, 128_000_000).Samples.SequenceEqual(whole)), "a JPEG ending inside a marker's length");

        // JPEG 2000: a palette whose 255 channels all map to the large second component (the first is one sample) is
        // refused by the sample limit; 8,191 channel definitions that each swap are paid for.
        static byte[] Box(string type, byte[] content) => [.. Be(content.Length + 8), .. System.Text.Encoding.ASCII.GetBytes(type), .. content];
        static byte[] Jp2(byte[] header, byte[] codestream) => [0, 0, 0, 12, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A, .. Box("jp2h", header), .. Box("jp2c", codestream)];
        static byte[] Header(int width, int height, (byte Dx, byte Dy)[] components) => [0xFF, 0x4F, 0xFF, 0x51, 0, (byte)(38 + 3 * components.Length), 0, 0, .. Be(width), .. Be(height), .. Be(0), .. Be(0), .. Be(width), .. Be(height), .. Be(0), .. Be(0),
            0, (byte)components.Length, .. components.SelectMany(component => new byte[] { 7, component.Dx, component.Dy }), 0xFF, 0x52, 0, 12, 0, 0, 0, 1, 0, 0, 4, 4, 0, 1, 0xFF, 0x5C, 0, 4, 0, 8 << 3, 0xFF, 0x90, 0, 0];
        byte[] mapped = Jp2([.. Box("pclr", [0, 1, 255, .. Enumerable.Repeat((byte)7, 255), .. new byte[255]]), .. Box("cmap", [.. Enumerable.Range(0, 255).SelectMany(channel => new byte[] { 0, 1, 1, (byte)channel })])],
            Header(255, 255, [(255, 255), (1, 1)]));
        Require(JpxDecoder.Decode(mapped, true, 100_000, 1_000_000_000, out _, out var tooLarge) is null && tooLarge, "a JPEG 2000 palette of 255 channels on the large component");
        byte[] swaps = Jp2(Box("cdef", [0x1F, 0xFF, .. Enumerable.Range(0, 8191).SelectMany(index => new byte[] { 0, 0, 0, 0, 0, (byte)(2 + index % 2) })]), Header(1, 1, [(1, 1), (1, 1), (1, 1)]));
        JpxDecoder.Decode(swaps, true, 100_000, 1_000_000_000, out var swapped, out _);
        Require(swapped > 30_000_000, $"8,191 JPEG 2000 channel definitions that swap cost {swapped} units");

        // The wavelet is paid for by the samples each level transforms, not by the whole image at every level.
        var levels = JpxDecoder.Decode(Jpx("big-seven-levels.j2k"), true, 50_000_000, 1_000_000_000, out var sevenLevels, out _)!;
        var area = levels.Components.Sum(component => (long)component.Width * component.Height);
        Require(sevenLevels < 16 * area, $"seven JPEG 2000 levels of {area} samples cost {sevenLevels} units");

        // Damaged pages with images: an image or a DocumentValidationException.
        var jpegPage = Page("q 61 0 0 45 0 0 cm /Im Do Q BI /W 4 /H 4 /CS /RGB /BPC 8 ID 0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF EI",
            "/Resources << /XObject << /Im 5 0 R >> >>",
            [Binary(File.ReadAllBytes(Path.Combine(JpegFixtures, "rgb-420.jpg")), "/Type /XObject /Subtype /Image /Width 61 /Height 45 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode")]);
        for (var copy = 0; copy < 300; copy++)
        {
            var bytes = (byte[])jpegPage.Clone();
            for (var change = random.Next(1, 6); change > 0; change--)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            try
            {
                PdfRasterizer.RenderPage(new MemoryStream(bytes), 1);
            }
            catch (DocumentValidationException)
            {
            }
        }
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (var index = 0; index + pattern.Length <= data.Length; index++)
        {
            if (data.AsSpan(index, pattern.Length).SequenceEqual(pattern))
            {
                return index;
            }
        }

        return -1;
    }

    private static int LastIndexOf(byte[] data, byte[] pattern)
    {
        for (var index = data.Length - pattern.Length; index >= 0; index--)
        {
            if (data.AsSpan(index, pattern.Length).SequenceEqual(pattern))
            {
                return index;
            }
        }

        return -1;
    }

    private static byte[] Be(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    /// <summary>A JBIG2 segment of page 1: header (referring to at most one segment) and data.</summary>
    private static byte[] Jbig2Segment(int number, int type, byte[] data, int referred = 0)
        => [.. Be(number), (byte)type, (byte)(referred > 0 ? 0x20 : 0), .. referred > 0 ? new[] { (byte)referred } : [], 1, .. Be(data.Length), .. data];

    private static byte[] Noise(int length)
    {
        var random = new Random(length);
        return [.. Enumerable.Range(0, length).Select(_ => (byte)random.Next(256))];
    }

    /// <summary>With REGLET_PDFTOPPM set: pages of every kind of image drawn as poppler draws them, nearly to the sample.</summary>
    private static void ImagesMatchPoppler()
    {
        var pdftoppm = Environment.GetEnvironmentVariable("REGLET_PDFTOPPM");
        if (string.IsNullOrEmpty(pdftoppm))
        {
            return;
        }

        byte[] Jpeg(string name) => File.ReadAllBytes(Path.Combine(JpegFixtures, name));
        var random = new Random(9);
        byte[] Noise(int length) => [.. Enumerable.Range(0, length).Select(_ => (byte)random.Next(256))];
        byte[] Ramp() => [.. Enumerable.Range(0, 400).Select(index => (byte)(index % 20 * 13))];
        var pages = new (string Name, string Content, string[] Images)[]
        {
            ("placement", "q 40 0 0 40 10.3 10.6 cm /Im0 Do Q q 12 0 0 12 60 10 cm /Im1 Do Q q 28.28 28.28 -28.28 28.28 150 60 cm /Im0 Do Q q 4 0 0 4 10 160 cm /Im2 Do Q q 30 0 0 -36 110 190 cm /Im1 Do Q",
                [Binary(FourColours, "/Width 2 /Height 2 /ColorSpace /DeviceRGB /BitsPerComponent 8"), Binary(Gradient, "/Width 4 /Height 4 /ColorSpace /DeviceRGB /BitsPerComponent 8"),
                 Binary([.. Enumerable.Range(0, 64).Select(index => (index % 8 + index / 8) % 2 == 0 ? (byte)0 : (byte)255)], "/Width 8 /Height 8 /ColorSpace /DeviceGray /BitsPerComponent 8")]),
            ("jpeg", "q 40 0 0 30 5 160 cm /Im0 Do Q q 122 0 0 90 50 100 cm /Im1 Do Q q 61 0 0 45 5 40 cm /Im2 Do Q q 100 0 0 80 90 5 cm /Im3 Do Q",
                [Binary(Jpeg("rgb-420.jpg"), "/Width 61 /Height 45 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode"),
                 Binary(Jpeg("rgb-420-progressive.jpg"), "/Width 61 /Height 45 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode"),
                 Binary(Jpeg("cmyk.jpg"), "/Width 61 /Height 45 /ColorSpace /DeviceCMYK /BitsPerComponent 8 /Filter /DCTDecode /Decode [1 0 1 0 1 0 1 0]"),
                 Binary(Jpeg("gray.jpg"), "/Width 61 /Height 45 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /DCTDecode")]),
            ("masks", "0.8 0.1 0.1 rg 0 0 200 200 re f 0 0 1 rg q 90 0 0 90 5 105 cm /Im0 Do Q q 20 0 0 20 100 170 cm /Im0 Do Q q 0 0.5 0 rg 60 0 0 60 130 100 cm /Im0 Do Q q 80 0 0 80 10 10 cm /Im1 Do Q q 50 0 0 50 100 10 cm /Im2 Do Q",
                [Binary(Noise(120), "/Width 30 /Height 30 /ImageMask true /BitsPerComponent 1 /Decode [1 0]"),
                 Binary(Noise(1200), "/Width 20 /Height 20 /ColorSpace /DeviceRGB /BitsPerComponent 8 /SMask 8 0 R"),
                 Binary([.. Enumerable.Range(0, 64).SelectMany(index => index % 3 == 0 ? new byte[] { 0, 0, 255 } : [200, 50, 0])], "/Width 8 /Height 8 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Mask [0 10 0 10 240 255]"),
                 Binary(Ramp(), "/Width 20 /Height 20 /ColorSpace /DeviceGray /BitsPerComponent 8")]),
            ("fax", "q 150 0 0 57 5 130 cm /Im0 Do Q 0 0.5 0 rg q 120 0 0 45 10 60 cm /Im1 Do Q q 1 0 0 rg 300 0 0 100 0 -60 cm /Im1 Do Q",
                [Binary(File.ReadAllBytes(Path.Combine(CcittFixtures, "g4.bin")), "/Width 203 /Height 77 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 203 /Rows 77 /BlackIs1 true >>"),
                 Binary(File.ReadAllBytes(Path.Combine(CcittFixtures, "g3-2d-fill.bin")), "/Width 203 /Height 77 /ImageMask true /Filter /CCITTFaxDecode /DecodeParms << /K 1 /Columns 203 /EndOfLine true /EncodedByteAlign true >>")]),
            ("jbig2", "q 120 0 0 120 5 75 cm /Im0 Do Q 0 0 0.6 rg q 70 0 0 70 125 120 cm /Im1 Do Q q 1 0 0 rg 200 0 0 70 0 0 cm /Im2 Do Q",
                [Binary(Jbig2("bitmap-halftone-grid").Data, "/Width 399 /Height 400 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode"),
                 Binary(Jbig2("bitmap-symbol-texthuffrefine").Data, "/Width 399 /Height 400 /ImageMask true /Filter /JBIG2Decode"),
                 Binary(Jbig2("bitmap-mmr").Data, "/Width 399 /Height 400 /ImageMask true /Decode [1 0] /Filter /JBIG2Decode")]),
            ("jpx", string.Concat(Enumerable.Range(0, 8).Select(index => $"q 45 0 0 60 {3 + index % 4 * 49} {120 - index / 4 * 100} cm /Im{index} Do Q ")),
                [Binary(Jpx("rgb-97-layers.jp2"), "/Width 61 /Height 47 /Filter /JPXDecode"),
                 Binary(Jpx("gray16-53.j2k"), "/Width 40 /Height 30 /ColorSpace /DeviceGray /Filter /JPXDecode"),
                 Binary(Jpx("signed12.j2k"), "/Width 32 /Height 24 /Filter /JPXDecode"),
                 Binary(Jpx("palette.jp2"), "/Width 37 /Height 29 /Filter /JPXDecode"),
                 Binary(Jpx("palette.jp2"), "/Width 37 /Height 29 /ColorSpace [/Indexed /DeviceRGB 15 <" + string.Concat(Enumerable.Range(0, 16).Select(index => $"{index * 16:X2}{255 - index * 16:X2}{index * 40 % 256:X2}")) + ">] /Filter /JPXDecode"),
                 Binary(Jpx("rgba.jp2"), "/Width 50 /Height 40 /Filter /JPXDecode"),
                 Binary(Jpx("cmyk.j2k"), "/Width 40 /Height 30 /Filter /JPXDecode"),
                 Binary(Jpx("big-tiles-97.jp2"), "/Width 129 /Height 97 /ColorSpace /DeviceRGB /Decode [1 0 1 0 1 0] /Filter /JPXDecode")]),
        };

        foreach (var (name, content, images) in pages)
        {
            var names = string.Join(' ', images.Select((_, index) => $"/Im{index} {5 + index} 0 R"));
            var objects = new List<string>
            {
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /XObject << {names} >> >> >>",
                Stream(content),
            };
            objects.AddRange(images.Select(image => image.Replace("<< /Length", "<< /Type /XObject /Subtype /Image /Length")));
            var directory = Directory.CreateTempSubdirectory("reglet-images");
            var file = Path.Combine(directory.FullName, name + ".pdf");
            File.WriteAllBytes(file, Pdf([.. objects]));
            var ours = PdfRasterizer.RenderPage(new MemoryStream(File.ReadAllBytes(file)), 1, new PdfRasterOptions { Resolution = 72 });
            var mean = AgainstPoppler(pdftoppm, file, 1, ours, 72);
            Console.WriteLine($"Raster: {name} images against poppler, mean difference {mean:0.000}.");
            Require(mean < 0.02, $"{name} images as poppler draws them (mean {mean:0.000})");
            directory.Delete(recursive: true);
        }
    }
}
