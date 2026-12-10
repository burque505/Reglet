using System.Diagnostics;
using System.Text;
using Reglet;

/// <summary>
/// PDF pages as PNG (ADR-0053 phase 7a): fills, rules, strokes, dashes, clipping, forms, annotations, colours and
/// opacity on hand-made pages; limits and damaged files; with REGLET_PDFTOPPM set, a page compared with poppler.
/// </summary>
internal static partial class RasterChecks
{
    internal static int Run()
    {
        try
        {
            FillsAndRules();
            StrokesCapsJoinsAndDashes();
            ClipsAndForms();
            PagesAndOptions();
            ReportsWhatIsNotDrawn();
            RejectsDamagedAndHostileFiles();
            BoundsFontTables();
            BoundsMemoryByTheWorkLimit();
            KeepsDamagedPages();
            MatchesPoppler();
            Text();
            Images();
            Shadings();
            Transparency();
            Documents();
            Xps();
            Corpus();
            Console.WriteLine("Raster: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Raster: " + exception);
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

    /// <summary>A page 100 × 100 units drawn at 72 dpi: one pixel a unit, y counted from the top.</summary>
    private sealed class Picture(PdfPageImage image)
    {
        private readonly byte[] _samples = PdfPngDecoder.Decode(image.Png).Samples;

        public PdfPageImage Image { get; } = image;

        public (int R, int G, int B) this[int x, int y]
        {
            get
            {
                var at = (y * Image.Width + x) * 3;
                return (_samples[at], _samples[at + 1], _samples[at + 2]);
            }
        }

        public bool Is(int x, int y, int r, int g, int b, int tolerance = 2)
        {
            var (pr, pg, pb) = this[x, y];
            return Math.Abs(pr - r) <= tolerance && Math.Abs(pg - g) <= tolerance && Math.Abs(pb - b) <= tolerance;
        }

        public byte[] Samples => _samples;
    }

    private static Picture Draw(string content, string pageExtra = "", string[]? extra = null, double resolution = 72)
        => new(PdfRasterizer.RenderPage(new MemoryStream(Page(content, pageExtra, extra)), 1, new PdfRasterOptions { Resolution = resolution }));

    /// <summary>One page 100 × 100 with the content as object 4; further objects from 5 on.</summary>
    private static byte[] Page(string content, string pageExtra = "", string[]? extra = null)
        => Pdf([
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R {pageExtra} >>",
            Stream(content),
            .. extra ?? []]);

    private static string Stream(string content, string dictionary = "") => $"<< /Length {Encoding.Latin1.GetByteCount(content)} {dictionary} >>\nstream\n{content}\nendstream";

    private static byte[] Pdf(params string[] objects)
    {
        var builder = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(builder.Length);
            builder.Append($"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }

        var xref = builder.Length;
        builder.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            builder.Append($"{offset:D10} 00000 n \n");
        }

        builder.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(builder.ToString());
    }

    private static void FillsAndRules()
    {
        // PDF y counts up: the square 10..60 is the pixels 10..59 across and 40..89 down.
        var square = Draw("1 0 0 rg 10 10 50 50 re f");
        Require(square.Is(30, 60, 255, 0, 0) && square.Is(5, 60, 255, 255, 255) && square.Is(30, 30, 255, 255, 255), "a filled square");
        Require(square.Image.Width == 100 && square.Image.Height == 100, "one pixel a unit at 72 dpi");

        // Half a pixel covered is half the colour; a filled rectangle's edges are rounded to the pixels instead (poppler's
        // stroke adjustment on the page: 10.5 to 11, 90.7 to 91).
        var half = Draw("0 g 10.5 10 m 60 10 l 60 60 l 10.5 60 l 10.5 30 l h f");
        Require(half.Is(10, 60, 128, 128, 128, 3) && half.Is(11, 60, 0, 0, 0), $"anti-aliased edge {half[10, 60]}");
        var snapped = Draw("0 g 10.5 10 50 50 re f 70.3 10 20.4 50.6 re f");
        Require(snapped.Is(10, 60, 255, 255, 255) && snapped.Is(11, 60, 0, 0, 0) && snapped.Is(69, 60, 255, 255, 255) && snapped.Is(70, 60, 0, 0, 0)
            && snapped.Is(90, 60, 0, 0, 0) && snapped.Is(91, 60, 255, 255, 255) && snapped.Is(80, 38, 255, 255, 255) && snapped.Is(80, 39, 0, 0, 0), "a filled rectangle on whole pixels");

        // Two squares turning the same way: non-zero fills the inner one, even-odd leaves it out.
        const string rings = "10 10 80 80 re 30 30 40 40 re";
        Require(Draw($"0 0 1 rg {rings} f").Is(50, 50, 0, 0, 255), "non-zero");
        Require(Draw($"0 0 1 rg {rings} f*").Is(50, 50, 255, 255, 255) && Draw($"0 0 1 rg {rings} f*").Is(20, 50, 0, 0, 255), "even-odd");

        // Curves: a circle of radius 40 by four Béziers.
        var circle = Draw("0 g 90 50 m 90 72.09 72.09 90 50 90 c 27.91 90 10 72.09 10 50 c 10 27.91 27.91 10 50 10 c 72.09 10 90 27.91 90 50 c f");
        Require(circle.Is(50, 50, 0, 0, 0) && circle.Is(15, 15, 255, 255, 255) && circle.Is(12, 50, 0, 0, 0), "a circle");

        // Colours: CMYK black (the press black poppler shows), grey, an indexed space, constant opacity.
        Require(Draw("0 0 0 1 k 0 0 100 100 re f").Is(50, 50, 35, 31, 32, 1), "CMYK black");
        Require(Draw("1 0 0 0 k 0 0 100 100 re f").Is(50, 50, 0, 173, 239, 1), "CMYK cyan");
        Require(Draw("0.5 g 0 0 100 100 re f").Is(50, 50, 128, 128, 128, 1), "grey");
        Require(
            Draw("/I cs 1 scn 0 0 100 100 re f", "/Resources << /ColorSpace << /I [/Indexed /DeviceRGB 1 <FF000000FF00>] >> >>").Is(50, 50, 0, 255, 0),
            "indexed");
        Require(
            Draw("/A gs 1 0 0 rg 0 0 100 100 re f", "/Resources << /ExtGState << /A << /ca 0.5 >> >> >>").Is(50, 50, 255, 128, 128, 1),
            "opacity");
    }

    private static void StrokesCapsJoinsAndDashes()
    {
        // A line 4 wide along y = 50: rows 48 and 49 above, 50 and 51 below.
        var line = Draw("0 0 1 RG 4 w 20 50 m 80 50 l S");
        Require(line.Is(50, 49, 0, 0, 255) && line.Is(50, 51, 0, 0, 255) && line.Is(50, 46, 255, 255, 255) && line.Is(50, 53, 255, 255, 255), "line width");
        Require(line.Is(18, 50, 255, 255, 255), "a butt cap ends at the point");
        Require(Draw("0 0 1 RG 4 w 1 J 20 50 m 80 50 l S").Is(19, 50, 0, 0, 255), "a round cap");
        Require(Draw("0 0 1 RG 4 w 2 J 20 50 m 80 50 l S").Is(18, 49, 0, 0, 255), "a square cap");

        // Joins at a right angle: the miter fills the outer corner, the bevel cuts it.
        var miter = Draw("0 G 10 w 0 j 20 20 m 20 80 l 80 80 l S");
        var bevel = Draw("0 G 10 w 2 j 20 20 m 20 80 l 80 80 l S");
        var round = Draw("0 G 10 w 1 j 20 20 m 20 80 l 80 80 l S");
        Require(miter.Is(16, 16, 0, 0, 0) && bevel.Is(16, 16, 255, 255, 255) && round.Is(15, 15, 255, 255, 255) && round.Is(18, 18, 0, 0, 0), $"joins {miter[16, 16]} {bevel[16, 16]} {round[15, 15]} {round[18, 18]}");

        // A miter beyond the limit is beveled.
        Require(Draw("0 G 10 w 1.2 M 20 20 m 20 80 l 80 80 l S").Is(16, 16, 255, 255, 255), "miter limit");

        // Dashes 10 on, 10 off from x = 0.
        var dashed = Draw("0 G 2 w [10 10] 0 d 0 50 m 100 50 l S");
        Require(dashed.Is(5, 50, 0, 0, 0) && dashed.Is(15, 50, 255, 255, 255) && dashed.Is(25, 50, 0, 0, 0), "dashes");
        var shifted = Draw("0 G 2 w [10 10] 5 d 0 50 m 100 50 l S");
        Require(shifted.Is(2, 50, 0, 0, 0) && shifted.Is(8, 50, 255, 255, 255), "a dash phase");

        // A stroke in a stretched space is stretched too: 2 units wide, scaled 5 times across y.
        var stretched = Draw("0 G 1 0 0 5 0 0 cm 2 w 10 10 m 90 10 l S");
        Require(stretched.Is(50, 46, 0, 0, 0) && stretched.Is(50, 53, 0, 0, 0) && stretched.Is(50, 43, 255, 255, 255) && stretched.Is(50, 57, 255, 255, 255), "a stretched stroke");

        // A width of 0 is one pixel.
        var hairline = Draw("0 G 0 w 0 50.5 m 100 50.5 l S");
        Require(hairline.Is(50, 49, 0, 0, 0, 3), $"a hairline {hairline[50, 49]}");
    }

    private static void ClipsAndForms()
    {
        var clipped = Draw("0 0 50 100 re W n 1 0 0 rg 0 0 100 100 re f");
        Require(clipped.Is(25, 50, 255, 0, 0) && clipped.Is(75, 50, 255, 255, 255), "a rectangle clip");

        var triangle = Draw("0 0 m 100 0 l 0 100 l h W n 1 0 0 rg 0 0 100 100 re f");
        Require(triangle.Is(10, 80, 255, 0, 0) && triangle.Is(80, 10, 255, 255, 255), "a triangle clip");

        // Q ends the clip.
        Require(Draw("q 0 0 50 100 re W n Q 1 0 0 rg 0 0 100 100 re f").Is(75, 50, 255, 0, 0), "Q restores the clip");

        // A form: its matrix scales, its box clips.
        var form = Draw(
            "/F Do",
            "/Resources << /XObject << /F 5 0 R >> >>",
            [Stream("0 1 0 rg 0 0 100 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 50 50] /Matrix [0.5 0 0 0.5 0 0]")]);
        Require(form.Is(10, 90, 0, 255, 0) && form.Is(20, 70, 255, 255, 255) && form.Is(50, 50, 255, 255, 255), "a form with matrix and box");

        // A form that draws itself stops at the depth limit.
        Draw("/F Do", "/Resources << /XObject << /F 5 0 R >> >>", [Stream("/F Do", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Resources << /XObject << /F 5 0 R >> >>")]);

        // An annotation's appearance is fitted into its rectangle; a hidden one is not drawn.
        var annotation = Draw(
            string.Empty,
            "/Annots [5 0 R 7 0 R]",
            [
                "<< /Type /Annot /Subtype /Widget /Rect [50 50 90 90] /AP << /N 6 0 R >> >>",
                Stream("0 0 1 rg 0 0 20 20 re f", "/Type /XObject /Subtype /Form /BBox [0 0 20 20]"),
                "<< /Type /Annot /Subtype /Square /F 2 /Rect [0 0 40 40] /AP << /N 6 0 R >> >>",
            ]);
        Require(annotation.Is(70, 30, 0, 0, 255) && annotation.Is(20, 80, 255, 255, 255), "annotation appearances");
    }

    private static void PagesAndOptions()
    {
        // Rotated 90° clockwise: a page 200 wide and 100 high becomes 100 × 200; its lower left corner moves to the top left.
        var rotated = new Picture(PdfRasterizer.RenderPage(new MemoryStream(Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 /Rotate 90 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /Contents 4 0 R >>",
            Stream("1 0 0 rg 0 0 20 20 re f"))), 1, new PdfRasterOptions { Resolution = 72 }));
        Require(rotated.Image.Width == 100 && rotated.Image.Height == 200 && rotated.Is(5, 5, 255, 0, 0) && rotated.Is(95, 195, 255, 255, 255), "a rotated page");

        // The crop box is the page; the resolution scales.
        var cropped = Draw("1 0 0 rg 50 50 50 50 re f", "/CropBox [50 50 100 100]");
        Require(cropped.Image.Width == 50 && cropped.Is(25, 25, 255, 0, 0), "the crop box");
        Require(Draw("0 g 0 0 10 10 re f", resolution: 144).Image.Width == 200, "the resolution");

        var pdf = Pdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>",
            Stream("0 g 0 0 100 100 re f"),
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 50 50] /Contents 4 0 R >>");
        Require(PdfRasterizer.CountPages(new MemoryStream(pdf)) == 2, "page count");
        var pages = PdfRasterizer.RenderPages(new MemoryStream(pdf));
        Require(pages.Count == 2 && pages[0].Width == 134 && pages[1].Width == 67, "all pages at 96 dpi");
        Require(Throws<ArgumentOutOfRangeException>(() => PdfRasterizer.RenderPage(new MemoryStream(pdf), 3)), "a page beyond the last");
        Require(Throws<ArgumentOutOfRangeException>(() => PdfRasterizer.RenderPage(new MemoryStream(pdf), 1, new PdfRasterOptions { Resolution = 0 })), "a resolution of 0");
    }

    private static void ReportsWhatIsNotDrawn()
    {
        var image = PdfRasterizer.RenderPage(
            new MemoryStream(Page("BT /F 12 Tf (Hi) Tj ET /Im Do /P cs /X scn 0 0 10 10 re f /S sh BI /W 1 /H 1 /CS /G /BPC 8 ID \x00EI EMC", "/Resources << /XObject << /Im 5 0 R >> >>", [Stream("\x00", "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /JPXDecode")])),
            1);
        var messages = string.Join(" | ", image.Warnings.Select(warning => warning.Message));
        Require(messages.Contains("text in a font missing from the resources is left out") && messages.Contains("an image that cannot be decoded is left out") && messages.Contains("a pattern that cannot be read is left out") && messages.Contains("a shading that cannot be read is left out"), messages);
    }

    private static void RejectsDamagedAndHostileFiles()
    {
        Require(Throws<DocumentValidationException>(() => PdfRasterizer.RenderPage(new MemoryStream("not a pdf"u8.ToArray()), 1)), "not a PDF");

        // A page too large for the pixel limit.
        Require(Throws<ImageException>(() => PdfRasterizer.RenderPage(new MemoryStream(Page("", "/MediaBox [0 0 14400 14400]")), 1, new PdfRasterOptions { Resolution = 2400 })), "too many pixels");

        // Hostile pages end in time: many full-page fills, deep q, a huge path, many clips.
        var hostile = new[]
        {
            string.Concat(Enumerable.Repeat("0 0 100 100 re f ", 200_000)),
            string.Concat(Enumerable.Repeat("q ", 100_000)) + "0 0 1 1 re f",
            "0 0 m " + string.Concat(Enumerable.Range(0, 1_100_000).Select(index => $"{index % 100} {index % 97} l ")) + "f",
            string.Concat(Enumerable.Repeat("q 0 0 m 100 0 l 0 100 l W n 0 0 100 100 re f Q ", 3000)),
        };
        foreach (var content in hostile)
        {
            Timed(Page(content), content[..20]);
        }

        // Audit cases: forms that draw themselves a hundred times each, 1,024 nested shaped clips without Q, a dashed
        // stroke of 500,000 subpaths, a page of a million annotations.
        Timed(
            Page("/F Do", "/Resources << /XObject << /F 5 0 R >> >>", [Stream(string.Concat(Enumerable.Repeat("/F Do ", 100)), "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Resources << /XObject << /F 5 0 R >> >>")]),
            "forms drawing themselves");
        Timed(Page(string.Concat(Enumerable.Repeat("q 0 0 m 100 0 l 0 100 l W n ", 1024)) + "0 g 0 0 100 100 re f", "/MediaBox [0 0 2000 2000]"), "nested clips");
        Timed(Page("[1 1] 0 d " + string.Concat(Enumerable.Repeat("0 0 m 1000 0 l ", 500_000)) + "S"), "a dashed stroke of many subpaths");
        Timed(Page(string.Empty, "/Annots [" + string.Concat(Enumerable.Repeat("5 0 R ", 1_000_000)) + "]", ["<< /Type /Annot /Subtype /Square /Rect [0 0 100 100] /AP << /N 6 0 R >> >>", Stream("0 g 0 0 100 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100]")]), "a million annotations");

        // A stroke stretched 100 times across is no hairline; a zero-area shape of straight sides clips everything;
        // coordinates beyond reason are left out; a crop box beyond the media box is cut to it.
        Require(Draw("100 0 0 0.01 0 0 cm 1 w 0.25 0 m 0.25 5000 l S").Is(25, 80, 0, 0, 0), "a stretched line is wide");
        Require(Draw("0 0 m 10 0 l 0 0 l 0 10 l h W n 0 g 0 0 100 100 re f").Is(5, 95, 255, 255, 255), "a degenerate clip clips everything");
        Require(Draw("0 g -100000000000000000000 -100000000000000000000 m 100000000000000000000 100000000000000000000 l 0 100000000000000000000 l f 1 0 0 rg 0 0 10 10 re f").Is(5, 95, 255, 0, 0), "huge coordinates");
        Require(Draw(string.Empty, "/CropBox [50 50 300 300]").Image.Width == 50, "the crop box within the media box");

        // Damaged copies of a page: an image or a validation error.
        const string Alphabet = " 0123456789.-qQmlcrefSnW[]/<>()dgGkKjJwM";
        var random = new Random(71);
        var original = Page("q 1 0 0 rg 0.5 0 0 0.5 10 10 cm 0 0 m 100 0 l 50 80 l h f Q 0 0 1 RG 3 w 1 J [4 2] 0 d 10 90 m 90 10 l S 0 0 50 50 re W n 0 g 0 0 100 100 re f*");
        for (var index = 0; index < 1500; index++)
        {
            var bytes = (byte[])original.Clone();
            for (var change = 0; change < 1 + random.Next(6); change++)
            {
                bytes[random.Next(bytes.Length)] = (byte)Alphabet[random.Next(Alphabet.Length)];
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

    private const long MB = 1024 * 1024;

    /// <summary>What drawing a page allocates, and its warnings.</summary>
    private static (long Bytes, string Warnings) Cost(byte[] pdf)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var image = PdfRasterizer.RenderPage(new MemoryStream(pdf), 1, new PdfRasterOptions { FontCollection = FontCollection.Empty });
        return (GC.GetAllocatedBytesForCurrentThread() - before, string.Join(" | ", image.Warnings.Select(warning => warning.Message)));
    }

    /// <summary>Audit: font tables sized by values from the file.</summary>
    private static void BoundsFontTables()
    {
        // CID widths from a negative first CID; a ToUnicode range of 65,536 codes with a long target.
        var widths = Cost(Page("BT /F1 12 Tf 10 10 Td <0041> Tj ET", "/Resources << /Font << /F1 5 0 R >> >>",
            ["<< /Type /Font /Subtype /Type0 /BaseFont /X /Encoding /Identity-H /DescendantFonts [ << /Type /Font /Subtype /CIDFontType2 /BaseFont /X /W [ -2000000 0 500 -5 [600 700 800 900 1000 1100] ] >> ] >>"]));
        Require(widths.Bytes < 20 * MB, $"CID widths from a negative CID allocate {widths.Bytes / MB} MB.");
        var mapBefore = GC.GetAllocatedBytesForCurrentThread();
        var map = PdfToUnicodeMap.Parse($"2 beginbfrange\n<0041> <0043> <00660061>\n<0100> <FFFF> <{string.Concat(Enumerable.Repeat("0041", 2000))}>\nendbfrange");
        var mapBytes = GC.GetAllocatedBytesForCurrentThread() - mapBefore;
        Require(mapBytes < 50 * MB, $"A ToUnicode range with a long target allocates {mapBytes / MB} MB.");
        Require(map.TryGet(0x42, out var ligature) && ligature == "fb", "a range of ligatures still maps");
    }

    /// <summary>Audit: memory and loops sized by values from the file, outside the work limit.</summary>
    private static void BoundsMemoryByTheWorkLimit()
    {
        const string WorkLimit = "more than the work limit allows";

        // One subpath of many round joins; one figure of many curves; a lattice row as long as its data; a tile enlarged
        // by a form's matrix; sampled functions of four million one-bit samples; an interpolated image far off the page.
        var joins = Cost(Page("1 j 100000 w 0 0 m " + string.Concat(Enumerable.Range(1, 30_000).Select(index => $"{index} {index % 2} l ")) + "S"));
        Require(joins.Bytes < 600 * MB && joins.Warnings.Contains("cut short"), $"round joins allocate {joins.Bytes / MB} MB ({joins.Warnings}).");
        var curves = Cost(Page("0 0 m " + string.Concat(Enumerable.Range(1, 100_000).Select(index => $"0 90000 90000 0 {index % 7} 0 c ")) + "f"));
        Require(curves.Bytes < 500 * MB && curves.Warnings.Contains("four million points"), $"curves allocate {curves.Bytes / MB} MB ({curves.Warnings}).");
        var lattice = Cost(Page("/S1 sh", "/Resources << /Shading << /S1 5 0 R >> >>",
            [Stream(new string('\0', 1_000_000), "/ShadingType 5 /ColorSpace /DeviceGray /BitsPerCoordinate 1 /BitsPerComponent 1 /VerticesPerRow 1000000 /Decode [0 1 0 1 0 1]")]));
        Require(lattice.Bytes < 20 * MB && lattice.Warnings.Contains("a shading that cannot be read"), $"a lattice row allocates {lattice.Bytes / MB} MB ({lattice.Warnings}).");
        var tile = Cost(Page("/F1 Do", "/MediaBox [0 0 12288 75] /Resources << /XObject << /F1 5 0 R >> >>",
            [
                Stream("/Pattern cs /P1 scn 0 0 1000 1000 re f", "/Type /XObject /Subtype /Form /BBox [0 0 1000 1000] /Matrix [120 0 0 120 0 0] /Resources << /Pattern << /P1 6 0 R >> >>"),
                Stream("0 0 50 50 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 100 100] /XStep 100 /YStep 100 /Matrix [1 0 0 -1 0.05 0.003] /Resources << >>"),
            ]));
        Require(tile.Bytes < 300 * MB, $"a tile enlarged by a form allocates {tile.Bytes / MB} MB ({tile.Warnings}).");
        var functions = Enumerable.Range(0, 12).ToArray();
        var sampled = Cost(Page(
            string.Concat(functions.Select(index => $"/S{index} sh ")),
            "/Resources << /Shading << " + string.Concat(functions.Select(index => $"/S{index} {5 + 2 * index} 0 R ")) + ">> >>",
            [.. functions.SelectMany(index => new[]
            {
                $"<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 100 0] /Function {6 + 2 * index} 0 R >>",
                Stream(string.Empty, "/FunctionType 0 /Domain [0 1] /Range [0 1] /Size [4000000] /BitsPerSample 1"),
            })]));
        Require(sampled.Warnings.Contains(WorkLimit), $"sampled functions are not paid for ({sampled.Bytes / MB} MB, {sampled.Warnings}).");
        var zoomed = Cost(Page("0 0 1 1 re W n 1500000 0 0 1500000 -750000 -750000 cm " + string.Concat(Enumerable.Repeat("/I Do ", 2000)), "/Resources << /XObject << /I 5 0 R >> >>",
            [Stream("\x80", "/Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8 /Interpolate true")]));
        Require(zoomed.Warnings.Contains(WorkLimit), $"an interpolated image far off the page is not paid for ({zoomed.Warnings}).");
    }

    /// <summary>Audit: damage in the content keeps what the page drew before it.</summary>
    private static void KeepsDamagedPages()
    {
        // Damage keeps the page: a stray "]", operands cut short, a function with a reversed range.
        var stray = Draw("0 g 0 0 10 10 re f ] 20 20 10 10 re f");
        Require(stray.Is(5, 95, 0, 0, 0) && stray.Is(25, 75, 0, 0, 0) && stray.Image.Warnings.Any(warning => warning.Message.Contains("damaged content is skipped")), "a stray ] is skipped");
        var cut = Draw("0 g 0 0 10 10 re f BT [ (abc) 12");
        Require(cut.Is(5, 95, 0, 0, 0) && cut.Image.Warnings.Any(warning => warning.Message.Contains("cannot be read")), "operands cut short keep what was drawn");
        var reversed = Draw("0 g 0 0 10 10 re f /S1 sh", "/Resources << /Shading << /S1 5 0 R >> >>",
            ["<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 100 0] /Function << /FunctionType 2 /Domain [0 1] /Range [1 0] /N 1 >> >>"]);
        Require(reversed.Is(5, 95, 0, 0, 0) && reversed.Image.Warnings.Any(warning => warning.Message.Contains("a shading that cannot be read")), "a reversed range leaves the shading out");
    }

    /// <summary>The same page from poppler at 72 dpi: nearly every pixel within a small difference.</summary>
    private static void MatchesPoppler()
    {
        var pdftoppm = Environment.GetEnvironmentVariable("REGLET_PDFTOPPM");
        if (string.IsNullOrEmpty(pdftoppm))
        {
            Console.WriteLine("Raster: comparison with poppler skipped (REGLET_PDFTOPPM not set).");
            return;
        }

        var content = string.Join('\n',
            "1 0 0 rg 50 50 m 90 50 90 90 50 90 c 10 90 10 50 50 50 c f",
            "0 0 1 RG 3 w 1 j 1 J 10 10 m 40 30 l 70 10 l S",
            "0 0.5 0 rg 60 20 30 30 re 65 25 20 20 re f*",
            "0 G 0.5 w [3 2] 0 d 5 95 m 95 95 l S",
            "q 0 0 50 50 re W n 0 0 0.5 rg 20 20 50 50 re f Q",
            "q 0.7 0.7 -0.7 0.7 50 50 cm 0 0 0 RG 2 w 0 j -10 -10 20 20 re S Q");
        var pdf = Page(content);
        var directory = Directory.CreateTempSubdirectory("reglet-raster");
        try
        {
            var input = Path.Combine(directory.FullName, "page.pdf");
            File.WriteAllBytes(input, pdf);
            using (var process = Process.Start(new ProcessStartInfo(pdftoppm, ["-r", "72", "-singlefile", "-png", input, Path.Combine(directory.FullName, "poppler")]) { RedirectStandardError = true })!)
            {
                process.WaitForExit();
            }

            var poppler = PdfPngDecoder.Decode(File.ReadAllBytes(Path.Combine(directory.FullName, "poppler.png")));
            var ours = Draw(content);
            Require(poppler.Width == ours.Image.Width && poppler.Height == ours.Image.Height, "the same size as poppler");
            var samples = poppler.ColorSpace == "DeviceGray" ? poppler.Samples.SelectMany(value => new[] { value, value, value }).ToArray() : poppler.Samples;
            var total = 0L;
            var far = 0;
            for (var index = 0; index < samples.Length; index++)
            {
                var difference = Math.Abs(samples[index] - ours.Samples[index]);
                total += difference;
                far += difference > 64 ? 1 : 0;
            }

            var mean = (double)total / samples.Length;
            Console.WriteLine($"Raster: against poppler, mean difference {mean:0.00}, {far} samples off by more than 64.");
            Require(mean < 2 && far < samples.Length / 200, $"close to poppler (mean {mean:0.00}, {far} far)");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>
    /// With REGLET_RASTER_CORPUS set to a directory, every page of its PDFs at 50 dpi (REGLET_RASTER_DPI for another): compared with poppler when
    /// REGLET_PDFTOPPM is set too, and written as <c>file.raster-n.png</c> with the warnings in <c>.txt</c> (the
    /// reference the Swift port is compared with) when REGLET_RASTER_WRITE=1.
    /// </summary>
    private static void Corpus()
    {
        var corpus = Environment.GetEnvironmentVariable("REGLET_RASTER_CORPUS");
        if (string.IsNullOrEmpty(corpus))
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        var installed = FontCollection.FromSystem();
        Console.WriteLine($"Raster corpus: {installed.Count} installed fonts read in {watch.ElapsedMilliseconds} ms.");
        var pdftoppm = Environment.GetEnvironmentVariable("REGLET_PDFTOPPM");
        var write = Environment.GetEnvironmentVariable("REGLET_RASTER_WRITE") == "1";
        var dpi = int.TryParse(Environment.GetEnvironmentVariable("REGLET_RASTER_DPI"), out var chosen) ? chosen : 50;
        var options = new PdfRasterOptions { Resolution = dpi };
        var worst = 0.0;
        foreach (var file in Directory.GetFiles(corpus, "*.pdf").Order(StringComparer.Ordinal))
        {
            var bytes = File.ReadAllBytes(file);
            IReadOnlyList<PdfPageImage> pages;
            var timer = Stopwatch.StartNew();
            try
            {
                pages = PdfRasterizer.RenderPages(new MemoryStream(bytes), options);
                Console.WriteLine($"Raster corpus: {Path.GetFileName(file)}: {pages.Count} pages in {timer.ElapsedMilliseconds} ms.");
            }
            catch (DocumentValidationException exception)
            {
                Console.WriteLine($"Raster corpus: {Path.GetFileName(file)}: {exception.Message}");
                continue;
            }

            for (var index = 0; index < pages.Count; index++)
            {
                var page = pages[index];
                if (write)
                {
                    File.WriteAllBytes($"{file}.raster-{index + 1}.png", page.Png);
                    File.WriteAllText($"{file}.raster-{index + 1}.txt", string.Join('\n', page.Warnings.Select(warning => warning.Message)));
                }

                if (string.IsNullOrEmpty(pdftoppm))
                {
                    continue;
                }

                var mean = AgainstPoppler(pdftoppm, file, index + 1, page, dpi);
                worst = Math.Max(worst, mean);
                Console.WriteLine($"Raster corpus: {Path.GetFileName(file)} page {index + 1}: mean difference {mean:0.00} ({string.Join(" | ", page.Warnings.Select(warning => warning.Message))})");
            }
        }

        Console.WriteLine($"Raster corpus: largest mean difference from poppler {worst:0.00}.");
    }

    private static double AgainstPoppler(string pdftoppm, string file, int page, PdfPageImage ours, int dpi = 50)
    {
        var directory = Directory.CreateTempSubdirectory("reglet-raster");
        try
        {
            var output = Path.Combine(directory.FullName, "poppler");
            using (var process = Process.Start(new ProcessStartInfo(pdftoppm, ["-r", $"{dpi}", "-f", $"{page}", "-l", $"{page}", "-singlefile", "-png", file, output]) { RedirectStandardError = true })!)
            {
                process.WaitForExit();
            }

            var poppler = PdfPngDecoder.Decode(File.ReadAllBytes(output + ".png"));
            var samples = poppler.ColorSpace == "DeviceGray" ? poppler.Samples.SelectMany(value => new[] { value, value, value }).ToArray() : poppler.Samples;
            var mine = PdfPngDecoder.Decode(ours.Png).Samples;
            if (poppler.Width != ours.Width || poppler.Height != ours.Height)
            {
                return 255;
            }

            var total = 0L;
            for (var index = 0; index < samples.Length; index++)
            {
                total += Math.Abs(samples[index] - mine[index]);
            }

            if (Environment.GetEnvironmentVariable("REGLET_RASTER_OUT") is { Length: > 0 } outDirectory)
            {
                var name = Path.GetFileNameWithoutExtension(file);
                File.WriteAllBytes(Path.Combine(outDirectory, $"{name}-{page}.reglet.png"), ours.Png);
                File.Copy(output + ".png", Path.Combine(outDirectory, $"{name}-{page}.poppler.png"), overwrite: true);
                File.Copy(file, Path.Combine(outDirectory, Path.GetFileName(file)), overwrite: true);
            }

            return (double)total / samples.Length;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void Timed(byte[] pdf, string what)
    {
        var watch = Stopwatch.StartNew();
        var image = PdfRasterizer.RenderPage(new MemoryStream(pdf), 1);
        // Generous for slow CI runners (a Raspberry Pi takes four times a desktop): without the work limit such a page runs
        // for minutes to hours.
        Require(watch.Elapsed < TimeSpan.FromSeconds(60), $"a hostile page in {watch.Elapsed} ({what}).");
        Console.WriteLine($"Raster: {what}: {watch.ElapsedMilliseconds} ms ({string.Join(" | ", image.Warnings.Select(warning => warning.Message))})");
    }

    private static bool Throws<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }
}
