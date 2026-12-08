using System.Diagnostics;
using Reglet;

/// <summary>
/// Images on PDF pages as PNG (ADR-0053 phase 7c): the JPEG and CCITT decoders against libjpeg-turbo and libtiff,
/// image XObjects and inline images placed, scaled and masked as poppler does, damaged and hostile images.
/// </summary>
internal static partial class RasterChecks
{
    private static string JpegFixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "jpeg");

    private static string CcittFixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "ccitt");

    private static void Images()
    {
        JpegMatchesLibjpeg();
        CcittMatchesLibtiff();
        PlacesAndScalesImages();
        ColoursAndMasks();
        DecodedImagesOnPages();
        ReportsImagesNotDrawn();
        DamagedAndHostileImages();
        ImagesMatchPoppler();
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
    }

    private static void ReportsImagesNotDrawn()
    {
        string Warnings(string dictionary, byte[] data)
            => string.Join(" | ", DrawImage("q 50 0 0 50 0 0 cm /Im Do Q", data, dictionary).Image.Warnings.Select(warning => warning.Message));

        Require(Warnings("/Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode", [0, 0, 0]).Contains("JPEG 2000 images are not drawn"), "JPEG 2000");
        Require(Warnings("/Width 10000 /Height 10000 /ColorSpace /DeviceGray /BitsPerComponent 1", [0]).Contains("images of more than 50 million pixels are left out"), "a huge image");
        Require(Warnings("/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /DCTDecode", [0xFF, 0xD8, 0xFF, 0xD9]).Contains("an image that cannot be decoded is left out"), "a JPEG without a frame");
        Require(Warnings("/Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 3", [0]).Contains("an image that cannot be decoded is left out"), "3 bits a sample");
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
