using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Reglet;

/// <summary>
/// Text on PDF pages as PNG (ADR-0053 phase 7b): hand-made TrueType, CFF, Type 1 and Type 3 fonts with glyphs whose
/// pixels are known, installed fonts standing in for ones not embedded, the text state and rendering modes, vertical
/// text, damaged and hostile fonts; with REGLET_PDFTOPPM set, the fonts compared with poppler.
/// </summary>
internal static partial class RasterChecks
{
    // Glyphs of the test fonts, in units of 1/1000 em: A a square (100,0)-(600,700); B a square (100,0)-(300,200)
    // drawn by a subroutine; C an accented character: A with B moved by (300, 800). At 50 points from (10, 20) on a
    // page of 100 × 100 at 72 dpi, A covers x 15 to 40 and, counted from the top, y 45 to 80.
    private const string ShowA = "BT /F 50 Tf 10 20 Td (A) Tj ET";

    private static void Text()
    {
        TrueTypeGlyphs();
        CffAndType1Glyphs();
        Type3Glyphs();
        StandInFonts();
        TextStateAndModes();
        VerticalText();
        DamagedAndHostileFonts();
        TextMatchesPoppler();
    }

    private static void TrueTypeGlyphs()
    {
        var simple = DrawText(ShowA, TrueTypeFontObjects());
        Require(simple.Is(27, 62, 0, 0, 0) && simple.Is(12, 62, 255, 255, 255) && simple.Is(27, 40, 255, 255, 255) && simple.Is(42, 62, 255, 255, 255), "a TrueType square");
        Require(simple.Image.Warnings.Count == 0, string.Join(" | ", simple.Image.Warnings.Select(warning => warning.Message)));

        // O: a contour of off-curve points only (a circle of radius 17.5 around 77.5, 62.5 when drawn after A).
        var round = DrawText("BT /F 50 Tf 10 20 Td (AO) Tj ET", TrueTypeFontObjects());
        Require(round.Is(77, 62, 0, 0, 0) && round.Is(62, 46, 255, 255, 255) && round.Is(93, 79, 255, 255, 255), "an all-off-curve contour");

        // C: a composite of two half-size squares, the second moved 600 units: x 12.5 to 25 and 42.5 to 55.
        var composite = DrawText("BT /F 50 Tf 10 20 Td (C) Tj ET", TrueTypeFontObjects());
        Require(composite.Is(18, 75, 0, 0, 0) && composite.Is(48, 75, 0, 0, 0) && composite.Is(34, 75, 255, 255, 255) && composite.Is(18, 58, 255, 255, 255), "a composite glyph");

        // The same font as a CIDFontType2 with Identity-H: two-byte codes are glyph ids.
        var cid = DrawText("BT /F 50 Tf 10 20 Td <00010002> Tj ET", CidFontObjects(vertical: false));
        Require(cid.Is(27, 62, 0, 0, 0) && cid.Is(77, 62, 0, 0, 0), "CID glyphs");
    }

    private static void CffAndType1Glyphs()
    {
        foreach (var (name, objects) in new[] { ("CFF", ProgramFontObjects("FontFile3", CffFont(), "/Subtype /Type1C")), ("Type 1", ProgramFontObjects("FontFile", Type1Font(), "/Length1 " + Type1ClearLength)) })
        {
            var a = DrawText(ShowA, objects);
            Require(a.Is(27, 62, 0, 0, 0) && a.Is(12, 62, 255, 255, 255) && a.Is(42, 62, 255, 255, 255) && a.Image.Warnings.Count == 0, $"{name}: a square ({string.Join(" | ", a.Image.Warnings.Select(warning => warning.Message))})");
            var b = DrawText("BT /F 50 Tf 10 20 Td (B) Tj ET", objects);
            Require(b.Is(20, 75, 0, 0, 0) && b.Is(27, 75, 255, 255, 255) && b.Is(20, 68, 255, 255, 255), $"{name}: a glyph from a subroutine");
            var c = DrawText("BT /F 50 Tf 10 20 Td (C) Tj ET", objects);
            Require(c.Is(27, 62, 0, 0, 0) && c.Is(35, 35, 0, 0, 0) && c.Is(27, 35, 255, 255, 255), $"{name}: an accented character");
        }
    }

    private static void Type3Glyphs()
    {
        var objects = new[]
        {
            "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> /Encoding << /Type /Encoding /Differences [97 /a] >> /FirstChar 97 /LastChar 97 /Widths [1000] >>",
            Stream("1000 0 0 0 500 700 d1 100 0 400 700 re f"),
        };
        var image = DrawText("BT /F 50 Tf 10 20 Td 1 0 0 rg (aa) Tj ET", objects);
        Require(image.Is(20, 62, 255, 0, 0) && image.Is(70, 62, 255, 0, 0) && image.Is(37, 62, 255, 255, 255), "Type 3 glyphs in the fill colour");
    }

    private static void StandInFonts()
    {
        // Not embedded: an installed font of the family stands in, stretched to the PDF's widths (500 for an advance of 1000).
        var font = "<< /Type /Font /Subtype /TrueType /BaseFont /RasterSans /FirstChar 65 /LastChar 65 /Widths [500] /Encoding /WinAnsiEncoding >>";
        var fonts = FontCollection.Empty.Add("Raster Sans", FontFace.Load(TestTrueType()));
        var standIn = DrawText(ShowA, [font], fonts);
        Require(standIn.Is(20, 62, 0, 0, 0) && standIn.Is(25, 62, 255, 255, 255) && standIn.Image.Warnings.Count == 0, "a stand-in stretched to the PDF's width");

        var none = DrawText(ShowA, [font], FontCollection.Empty);
        Require(none.Is(20, 62, 255, 255, 255)
            && none.Image.Warnings.Any(warning => warning.Message == "PDF raster: text in a font that is not embedded is left out; no installed font stands in."), "no stand-in");

        // Helvetica by its class: any sans family the collection holds.
        var helvetica = DrawText(ShowA, ["<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"], FontCollection.Empty.Add("Arimo", FontFace.Load(TestTrueType())));
        Require(helvetica.Is(20, 62, 0, 0, 0), "Helvetica drawn with a sans family");
    }

    private static void TextStateAndModes()
    {
        var objects = TrueTypeFontObjects();

        // TJ moves by thousandths of the size; Tc and Tw add space; Tz scales across; Ts raises; T* takes the leading.
        Require(DrawText("BT /F 50 Tf 10 20 Td [(A) 1000 (A)] TJ ET", objects).Is(27, 62, 0, 0, 0), "TJ: the first glyph");
        Require(DrawText("BT /F 25 Tf 10 20 Td [(A) -1000 (A)] TJ ET", objects).Is(68, 75, 0, 0, 0), "TJ: a negative adjustment moves right");
        Require(DrawText("BT /F 25 Tf 10 20 Td 25 Tc (AA) Tj ET", objects).Is(68, 75, 0, 0, 0), "character spacing");
        Require(DrawText("BT /F 25 Tf 10 20 Td 50 Tz (A) Tj ET", objects).Is(15, 75, 0, 0, 0) && DrawText("BT /F 25 Tf 10 20 Td 50 Tz (A) Tj ET", objects).Is(20, 75, 255, 255, 255), "horizontal scaling");
        Require(DrawText("BT /F 25 Tf 10 20 Td 30 Ts (A) Tj ET", objects).Is(17, 45, 0, 0, 0) && DrawText("BT /F 25 Tf 10 20 Td 30 Ts (A) Tj ET", objects).Is(17, 75, 255, 255, 255), "text rise");
        Require(DrawText("BT /F 25 Tf 30 TL 10 60 Td (A) Tj T* (A) Tj ET", objects).Is(17, 65, 0, 0, 0), "leading");

        // Rendering modes: stroked outline only, invisible, and clipping what follows.
        var stroked = DrawText("BT /F 50 Tf 10 20 Td 1 Tr 2 w (A) Tj ET", objects);
        Require(stroked.Is(15, 62, 0, 0, 0) && stroked.Is(27, 62, 255, 255, 255), "a stroked glyph");
        Require(DrawText("BT /F 50 Tf 10 20 Td 3 Tr (A) Tj ET", objects).Is(27, 62, 255, 255, 255), "invisible text");
        var clipped = DrawText("BT /F 50 Tf 10 20 Td 7 Tr (A) Tj ET 1 0 0 rg 0 0 100 100 re f", objects);
        Require(clipped.Is(27, 62, 255, 0, 0) && clipped.Is(50, 50, 255, 255, 255), "text as a clip");
        Require(DrawText("BT /F 50 Tf 7 Tr ET 1 0 0 rg 0 0 100 100 re f", objects).Is(50, 50, 255, 0, 0), "no clip without text shown");
    }

    private static void VerticalText()
    {
        // Identity-V: each glyph hangs from its vertical origin (half the width across, 880 up) and the next goes down.
        var image = DrawText("BT /F 20 Tf 50 80 Td <00010001> Tj ET", CidFontObjects(vertical: true));
        Require(image.Is(45, 31, 0, 0, 0) && image.Is(45, 51, 0, 0, 0) && image.Is(45, 40, 255, 255, 255) && image.Is(45, 22, 255, 255, 255), "vertical text");
    }

    private static void DamagedAndHostileFonts()
    {
        var damaged = DrawText(ShowA, ProgramFontObjects("FontFile2", [.. "true"u8, 0, 9, 0, 0], ""), FontCollection.Empty);
        Require(damaged.Image.Warnings.Any(warning => warning.Message == "PDF raster: text in an embedded font that cannot be read is left out; no installed font stands in."), "a damaged program");
        Require(DrawText("BT /G 50 Tf (A) Tj ET", TrueTypeFontObjects()).Image.Warnings.Any(warning => warning.Message.Contains("missing from the resources")), "an unknown font");

        // Glyphs that call themselves: a composite of itself, a CFF and a Type 1 subroutine that call themselves.
        Require(DrawText("BT /F 50 Tf 10 20 Td (S) Tj ET", TrueTypeFontObjects(selfComposite: true)).Is(27, 62, 255, 255, 255), "a composite of itself");
        Timed(Page("BT /F 1 Tf (" + new string('T', 10_000) + ") Tj ET", "/Resources << /Font << /F 5 0 R >> >>", TrueTypeFontObjects()), "composites of 65,025 components");

        // Audit cases: invisible and clipping text of a glyph of 60,000 points shown 32,000 times; a four-byte code
        // beyond any CID; a glyph name of a lone surrogate.
        Timed(Page("BT /F 1 Tf 7 Tr " + string.Concat(Enumerable.Repeat("(PPPPPPPPPPPPPPPP) Tj ", 2000)) + "ET", "/Resources << /Font << /F 5 0 R >> >>", TrueTypeFontObjects()), "a costly glyph as a clip");
        var cmap = Stream("/CIDInit /ProcSet findresource begin 12 dict begin begincmap 1 begincodespacerange <00000000> <FFFFFFFF> endcodespacerange endcmap CMapName currentdict /CMap defineresource pop end end", "/Type /CMap /CMapName /Wide");
        var wide = CidFontObjects(vertical: false);
        wide[0] = wide[0].Replace("/Encoding /Identity-H", "/Encoding 9 0 R");
        wide[3] = wide[3].Replace("/CIDToGIDMap /Identity", "/CIDToGIDMap 10 0 R");
        Require(DrawText("BT /F 50 Tf 10 20 Td <FFFFFFFF7FFFFFFF> Tj ET", [.. wide, cmap, Binary([0, 0, 0, 1])]).Is(27, 62, 255, 255, 255), "codes beyond any CID");
        var surrogate = TrueTypeFontObjects();
        surrogate[0] = surrogate[0].Replace("/Encoding /WinAnsiEncoding", "/Encoding << /Differences [65 /uniD800] >>");
        DrawText(ShowA, surrogate);
        DrawText(ShowA, ["<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding << /Differences [65 /uniD800] >> >>"], FontCollection.Empty.Add("Arimo", FontFace.Load(TestTrueType())));
        Require(DrawText("BT /F 50 Tf 10 20 Td (D) Tj ET", ProgramFontObjects("FontFile3", CffFont(), "/Subtype /Type1C")).Is(27, 62, 255, 255, 255), "a CFF subroutine calling itself");
        Require(DrawText("BT /F 50 Tf 10 20 Td (D) Tj ET", ProgramFontObjects("FontFile", Type1Font(), "/Length1 " + Type1ClearLength)).Is(27, 62, 255, 255, 255), "a Type 1 subroutine calling itself");

        // Hostile pages end in time: 300,000 glyphs in one TJ, a Type 3 glyph showing itself twice, many fonts.
        Timed(Page("BT /F 1 Tf [" + string.Concat(Enumerable.Repeat("(AOC) -100 ", 100_000)) + "] TJ ET", "/Resources << /Font << /F 5 0 R >> >>", TrueTypeFontObjects()), "300,000 glyphs");
        Timed(Page("BT /F 50 Tf (a) Tj ET", "/Resources << /Font << /F 5 0 R >> >>",
        [
            "<< /Type /Font /Subtype /Type3 /FontBBox [0 0 1000 1000] /FontMatrix [0.001 0 0 0.001 0 0] /CharProcs << /a 6 0 R >> /Encoding << /Differences [97 /a] >> /Resources << /Font << /F 5 0 R >> >> /FirstChar 97 /LastChar 97 /Widths [1000] >>",
            Stream("1000 0 d0 BT /F 1000 Tf (aa) Tj ET 0 0 10 10 re f"),
        ]), "a Type 3 glyph showing itself");
        // A CFF font of 65,535 costly glyphs (each subroutine calls the next four times, until the operator limit of a glyph).
        byte[] Op(int op) => [(byte)op];
        var bomb = Enumerable.Range(0, 10).Select(level => level == 9
            ? CharString(Op(11))
            : CharString(level + 1 - 107, Op(10), level + 1 - 107, Op(10), level + 1 - 107, Op(10), level + 1 - 107, Op(10), Op(11))).ToArray();
        var heavy = Cff(Enumerable.Repeat(CharString(0, 0, Op(21), -107, Op(10), Op(14)), 65_535).ToArray(), bomb, []);
        Timed(Page("BT /F 1 Tf <" + string.Concat(Enumerable.Range(1, 65_534).Select(index => index.ToString("X4"))) + "> Tj ET", "/Resources << /Font << /F 5 0 R >> >>",
        [
            "<< /Type /Font /Subtype /Type0 /BaseFont /Heavy /Encoding /Identity-H /DescendantFonts [8 0 R] >>",
            "<< /Type /FontDescriptor /FontName /Heavy /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile3 7 0 R >>",
            Binary(heavy, "/Subtype /CIDFontType0C"),
            "<< /Type /Font /Subtype /CIDFontType0 /BaseFont /Heavy /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 6 0 R >>",
        ]), "65,535 costly glyphs");

        var manyFonts = string.Concat(Enumerable.Range(0, 20_000).Select(index => $"/F{index} 5 0 R "));
        Timed(Page(string.Concat(Enumerable.Range(0, 20_000).Select(index => $"BT /F{index} 9 Tf (A) Tj ET ")), $"/Resources << /Font << {manyFonts} >> >>", TrueTypeFontObjects()), "20,000 font names");

        // Damaged copies of the fonts: an image or a validation error, never a crash.
        var random = new Random(72);
        foreach (var (key, program, extra) in new[] { ("FontFile2", TestTrueType(), ""), ("FontFile3", CffFont(), "/Subtype /Type1C"), ("FontFile", Type1Font(), "/Length1 " + Type1ClearLength) })
        {
            for (var index = 0; index < 500; index++)
            {
                var bytes = (byte[])program.Clone();
                for (var change = 0; change < 1 + random.Next(8); change++)
                {
                    bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                }

                try
                {
                    PdfRasterizer.RenderPage(new MemoryStream(Page("BT /F 50 Tf 10 20 Td (ABCDOS) Tj ET", "/Resources << /Font << /F 5 0 R >> >>", ProgramFontObjects(key, bytes, extra))), 1,
                        new PdfRasterOptions { Resolution = 72, FontCollection = FontCollection.Empty });
                }
                catch (DocumentValidationException)
                {
                }
            }
        }
    }

    /// <summary>The test fonts drawn by poppler at 72 dpi: nearly every pixel within a small difference.</summary>
    private static void TextMatchesPoppler()
    {
        var pdftoppm = Environment.GetEnvironmentVariable("REGLET_PDFTOPPM");
        if (string.IsNullOrEmpty(pdftoppm))
        {
            return;
        }

        var cases = new (string Name, string[] Objects)[]
        {
            ("TrueType", TrueTypeFontObjects()),
            ("CFF", ProgramFontObjects("FontFile3", CffFont(), "/Subtype /Type1C")),
            ("Type 1", ProgramFontObjects("FontFile", Type1Font(), "/Length1 " + Type1ClearLength)),
        };
        foreach (var (name, objects) in cases)
        {
            var content = "BT /F 30 Tf 5 60 Td (ABC) Tj 0 -40 Td 1 0 0 rg /F 20 Tf 2 Tr 0 0 1 RG (AOC) Tj ET";
            var pdf = Page(content, "/Resources << /Font << /F 5 0 R >> >>", objects);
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
                var ours = new Picture(PdfRasterizer.RenderPage(new MemoryStream(pdf), 1, new PdfRasterOptions { Resolution = 72, FontCollection = FontCollection.Empty }));
                var samples = poppler.ColorSpace == "DeviceGray" ? poppler.Samples.SelectMany(value => new[] { value, value, value }).ToArray() : poppler.Samples;
                var total = 0L;
                for (var index = 0; index < samples.Length; index++)
                {
                    total += Math.Abs(samples[index] - ours.Samples[index]);
                }

                var mean = (double)total / samples.Length;
                if (Environment.GetEnvironmentVariable("REGLET_RASTER_OUT") is { Length: > 0 } outDirectory)
                {
                    File.WriteAllBytes(Path.Combine(outDirectory, $"text-{name}.reglet.png"), ours.Image.Png);
                    File.Copy(Path.Combine(directory.FullName, "poppler.png"), Path.Combine(outDirectory, $"text-{name}.poppler.png"), overwrite: true);
                }

                Console.WriteLine($"Raster: {name} text against poppler, mean difference {mean:0.00}.");
                Require(mean < 3 || Environment.GetEnvironmentVariable("REGLET_RASTER_OUT") is { Length: > 0 }, $"{name} text close to poppler (mean {mean:0.00})");
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }

    private static Picture DrawText(string content, string[] objects, FontCollection? fonts = null)
        => new(PdfRasterizer.RenderPage(
            new MemoryStream(Page(content, "/Resources << /Font << /F 5 0 R >> >>", objects)),
            1,
            new PdfRasterOptions { Resolution = 72, FontCollection = fonts ?? FontCollection.Empty }));

    private static string Binary(byte[] bytes, string dictionary = "")
        => $"<< /Length {bytes.Length} {dictionary} >>\nstream\n{Encoding.Latin1.GetString(bytes)}\nendstream";

    private static string[] TrueTypeFontObjects(bool selfComposite = false) =>
    [
        "<< /Type /Font /Subtype /TrueType /BaseFont /RasterSans /FirstChar 65 /LastChar 84 /Widths [" + string.Concat(Enumerable.Repeat("1000 ", 20)) + "] /Encoding /WinAnsiEncoding /FontDescriptor 6 0 R >>",
        "<< /Type /FontDescriptor /FontName /RasterSans /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>",
        Binary(TestTrueType(selfComposite)),
    ];

    private static string[] CidFontObjects(bool vertical) =>
    [
        $"<< /Type /Font /Subtype /Type0 /BaseFont /RasterSans /Encoding /Identity-{(vertical ? 'V' : 'H')} /DescendantFonts [8 0 R] >>",
        "<< /Type /FontDescriptor /FontName /RasterSans /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 7 0 R >>",
        Binary(TestTrueType()),
        "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /RasterSans /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 6 0 R /DW 1000 /CIDToGIDMap /Identity >>",
    ];

    private static string[] ProgramFontObjects(string key, byte[] program, string streamDictionary) =>
    [
        "<< /Type /Font /Subtype /Type1 /BaseFont /RasterTest /FirstChar 65 /LastChar 83 /Widths [" + string.Concat(Enumerable.Repeat("1000 ", 19)) + "] /FontDescriptor 6 0 R >>",
        $"<< /Type /FontDescriptor /FontName /RasterTest /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /{key} 7 0 R >>",
        Binary(program, streamDictionary),
    ];

    /// <summary>
    /// A TrueType font: A a square; O a contour of off-curve points only; C a composite of two scaled copies of A;
    /// S (with <paramref name="selfComposite"/>) a composite of itself.
    /// </summary>
    private static byte[] TestTrueType(bool selfComposite = false)
    {
        byte[][] glyphs =
        [
            [],
            SimpleGlyph((100, 0, true), (600, 0, true), (600, 700, true), (100, 700, true)),
            SimpleGlyph((350, 0, false), (700, 350, false), (350, 700, false), (0, 350, false)),
            [.. SyntheticTrueTypeFont.I16(-1, 0, 0, 900, 350),
                .. SyntheticTrueTypeFont.U16(1 | 2 | 8 | 0x20, 1), .. SyntheticTrueTypeFont.I16(0, 0), .. SyntheticTrueTypeFont.U16(8192),
                .. SyntheticTrueTypeFont.U16(1 | 2 | 8, 1), .. SyntheticTrueTypeFont.I16(600, 0), .. SyntheticTrueTypeFont.U16(8192)],
            [.. SyntheticTrueTypeFont.I16(-1, 0, 0, 900, 350), .. SyntheticTrueTypeFont.U16(1 | 2, (ushort)(selfComposite ? 4 : 1)), .. SyntheticTrueTypeFont.I16(0, 0)],
            Components(6),
            Components(0),
            SimpleGlyph([.. Enumerable.Range(0, 60_000).Select(index => ((short)(index % 1000), (short)(index % 1000 < 500 ? 0 : 700), true))]),
        ];

        // T: 255 components of a glyph of 255 empty components.
        static byte[] Components(ushort glyph) =>
        [
            .. SyntheticTrueTypeFont.I16(-1, 0, 0, 0, 0),
            .. Enumerable.Range(0, 255).SelectMany(index => (byte[])[.. SyntheticTrueTypeFont.U16((ushort)(1 | 2 | (index < 254 ? 0x20 : 0)), glyph), .. SyntheticTrueTypeFont.I16(0, 0)]),
        ];

        var glyf = new List<byte>();
        var loca = new List<byte>();
        foreach (var glyph in glyphs)
        {
            loca.AddRange(U32(glyf.Count));
            glyf.AddRange(glyph);
            while (glyf.Count % 4 != 0)
            {
                glyf.Add(0);
            }
        }

        loca.AddRange(U32(glyf.Count));
        var head = SyntheticTrueTypeFont.Head(1000, 0, 0, 1000, 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50, 2), 1);
        var count = (ushort)glyphs.Length;
        return SyntheticTrueTypeFont.Build(
            ("cmap", SyntheticTrueTypeFont.Cmap12(('A', 1), ('O', 2), ('C', 3), ('S', 4), ('T', 5), ('P', 7))),
            ("glyf", [.. glyf]),
            ("head", head),
            ("hhea", SyntheticTrueTypeFont.Hhea(800, -200, 0, count)),
            ("hmtx", SyntheticTrueTypeFont.Hmtx(Enumerable.Repeat(((ushort)1000, (short)0), count).ToArray())),
            ("loca", [.. loca]),
            ("maxp", SyntheticTrueTypeFont.Maxp(count)),
            ("name", SyntheticTrueTypeFont.Name("RasterSans")));
    }

    private static byte[] U32(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    /// <summary>One contour with 16-bit coordinates.</summary>
    private static byte[] SimpleGlyph(params (short X, short Y, bool On)[] points)
    {
        var bytes = new List<byte>();
        bytes.AddRange(SyntheticTrueTypeFont.I16(1, 0, 0, 1000, 1000));
        bytes.AddRange(SyntheticTrueTypeFont.U16((ushort)(points.Length - 1), 0));
        bytes.AddRange(points.Select(point => (byte)(point.On ? 1 : 0)));
        short previous = 0;
        foreach (var point in points)
        {
            bytes.AddRange(SyntheticTrueTypeFont.I16((short)(point.X - previous)));
            previous = point.X;
        }

        previous = 0;
        foreach (var point in points)
        {
            bytes.AddRange(SyntheticTrueTypeFont.I16((short)(point.Y - previous)));
            previous = point.Y;
        }

        return [.. bytes];
    }

    /// <summary>A charstring number in the Type 1 and Type 2 encodings (between -1131 and 1131).</summary>
    private static byte[] Number(int value) => value switch
    {
        >= -107 and <= 107 => [(byte)(value + 139)],
        >= 108 and <= 1131 => [(byte)((value - 108) / 256 + 247), (byte)((value - 108) % 256)],
        >= -1131 and <= -108 => [(byte)((-value - 108) / 256 + 251), (byte)((-value - 108) % 256)],
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    private static byte[] CharString(params object[] parts)
        => [.. parts.SelectMany(part => part is int number ? Number(number) : (byte[])part)];

    /// <summary>
    /// A CFF font: .notdef, A, B (a local subroutine), C (endchar with seac arguments) and D (a subroutine calling
    /// itself); name-keyed with a charset of format 0 and the standard encoding.
    /// </summary>
    private static byte[] CffFont()
    {
        byte[] Op(int op) => [(byte)op];
        var charStrings = new[]
        {
            CharString(Op(14)),
            CharString(100, 0, Op(21), 500, 0, Op(5), 0, 700, Op(5), -500, 0, Op(5), Op(14)),
            CharString(100, 0, Op(21), -107, Op(10), Op(14)),
            CharString(300, 800, 65, 66, Op(14)),
            CharString(-106, Op(10), Op(14)),
        };
        var subrs = new[]
        {
            CharString(200, 0, Op(5), 0, 200, Op(5), -200, 0, Op(5), Op(11)),
            CharString(-106, Op(10), Op(11)),
        };

        return Cff(charStrings, subrs, [0, 0, 34, 0, 35, 0, 36, 0, 37]);
    }

    /// <summary>A CFF font of the given charstrings, local subroutines and charset (empty for the ISOAdobe set).</summary>
    private static byte[] Cff(byte[][] charStrings, byte[][] subrs, byte[] charset)
    {
        static byte[] Index(byte[][] items)
        {
            var bytes = new List<byte>();
            bytes.AddRange(SyntheticTrueTypeFont.U16((ushort)items.Length));
            if (items.Length == 0)
            {
                return [.. bytes];
            }

            bytes.Add(4);
            var offset = 1;
            bytes.AddRange(U32(offset));
            foreach (var item in items)
            {
                offset += item.Length;
                bytes.AddRange(U32(offset));
            }

            foreach (var item in items)
            {
                bytes.AddRange(item);
            }

            return [.. bytes];
        }

        static byte[] Int(int value) => [29, (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

        var header = new byte[] { 1, 0, 4, 1 };
        var name = Index([Encoding.ASCII.GetBytes("RasterTest")]);
        var empty = Index([]);
        var charStringsIndex = Index(charStrings);
        var localSubrs = Index(subrs);

        // The top DICT has a fixed size (five-byte numbers), so the offsets can be computed before it is written.
        const int TopSize = 5 + 1 + 5 + 1 + 5 + 5 + 1;
        var topIndexSize = 2 + 1 + 8 + TopSize;
        var charsetAt = charset.Length == 0 ? 0 : header.Length + name.Length + topIndexSize + empty.Length + empty.Length;
        var charStringsAt = header.Length + name.Length + topIndexSize + empty.Length + empty.Length + charset.Length;
        var privateAt = charStringsAt + charStringsIndex.Length;
        byte[] privateDict = [.. Int(6), 19];
        byte[] top = [.. Int(charsetAt), 15, .. Int(charStringsAt), 17, .. Int(privateDict.Length), .. Int(privateAt), 18];
        return [.. header, .. name, .. Index([top]), .. empty, .. empty, .. charset, .. charStringsIndex, .. privateDict, .. localSubrs];
    }

    private static int Type1ClearLength => Type1Clear.Length;

    private const string Type1Clear = "%!FontType1-1.0: RasterTest 001.000\n/FontName /RasterTest def\n/FontMatrix [0.001 0 0 0.001 0 0] readonly def\n/Encoding StandardEncoding def\ncurrentfile eexec\n";

    /// <summary>A Type 1 font with the same glyphs as <see cref="CffFont"/>: eexec-encrypted, charstrings encrypted with lenIV 4.</summary>
    private static byte[] Type1Font()
    {
        byte[] Op(int op) => [(byte)op];
        byte[] Escape(int op) => [12, (byte)op];
        byte[] Encrypt(byte[] plain, int key)
        {
            var r = key;
            var output = new byte[plain.Length + 4];
            var input = new byte[4].Concat(plain).ToArray();
            for (var index = 0; index < input.Length; index++)
            {
                var cipher = (byte)(input[index] ^ (r >> 8));
                r = ((cipher + r) * 52845 + 22719) & 0xFFFF;
                output[index] = cipher;
            }

            return output;
        }

        var glyphs = new (string Name, byte[] Code)[]
        {
            (".notdef", CharString(0, 1000, Op(13), Op(14))),
            ("A", CharString(100, 1000, Op(13), 0, 0, Op(21), 500, 0, Op(5), 0, 700, Op(5), -500, 0, Op(5), Op(9), Op(14))),
            ("B", CharString(100, 1000, Op(13), 0, 0, Op(21), 0, Op(10), Op(14))),
            ("C", CharString(0, 1000, Op(13), 0, 300, 800, 65, 66, Escape(6))),
            ("D", CharString(0, 1000, Op(13), 1, Op(10), Op(14))),
        };
        var subrs = new[]
        {
            CharString(200, 0, Op(5), 0, 200, Op(5), -200, 0, Op(5), Op(9), Op(11)),
            CharString(1, Op(10), Op(11)),
        };

        var plain = new List<byte>();
        void Text(string text) => plain.AddRange(Encoding.Latin1.GetBytes(text));
        Text("dup /Private 8 dict dup begin\n/RD{string currentfile exch readstring pop}executeonly def\n/ND{noaccess def}executeonly def\n/NP{noaccess put}executeonly def\n/lenIV 4 def\n");
        Text($"/Subrs {subrs.Length} array\n");
        for (var index = 0; index < subrs.Length; index++)
        {
            var encrypted = Encrypt(subrs[index], 4330);
            Text($"dup {index} {encrypted.Length} RD ");
            plain.AddRange(encrypted);
            Text(" NP\n");
        }

        Text($"ND\n2 index /CharStrings {glyphs.Length} dict dup begin\n");
        foreach (var (name, code) in glyphs)
        {
            var encrypted = Encrypt(code, 4330);
            Text($"/{name} {encrypted.Length} RD ");
            plain.AddRange(encrypted);
            Text(" ND\n");
        }

        Text("end\nend\nreadonly put\nnoaccess put\ndup /FontName get exch definefont pop\nmark currentfile closefile\n");
        return [.. Encoding.Latin1.GetBytes(Type1Clear), .. Encrypt([.. plain], 55665)];
    }
}
