using Reglet;

/// <summary>
/// Shadings and patterns on PDF pages as PNG (ADR-0053 phase 7c, second step): functions of all four types, the seven
/// shading types by sh and as patterns, tiling patterns coloured and uncoloured, spot colours through their tint
/// transforms; hostile functions and meshes; with REGLET_PDFTOPPM, pages of each compared with poppler.
/// </summary>
internal static partial class RasterChecks
{
    private static void Shadings()
    {
        FunctionsEvaluate();
        ShadingsPaint();
        PatternsPaint();
        SpotColours();
        HostileShadings();
        ShadingsMatchPoppler();
    }

    /// <summary>The function that is object 1 of a file of the given objects.</summary>
    private static PdfFunction? Function(params string[] objects)
        => PdfFunction.Read(PdfFile.Load(Pdf(objects)), new PdfReference(1), _ => { });

    private static double[] Evaluate(PdfFunction function, params double[] input)
    {
        var output = new double[function.Outputs];
        function.Evaluate(input, output);
        return output;
    }

    private static bool Near(double[] values, params double[] expected)
        => values.Length == expected.Length && values.Zip(expected).All(pair => Math.Abs(pair.First - pair.Second) < 1e-6);

    private static void FunctionsEvaluate()
    {
        // Type 2: C0 + x^N (C1 − C0), the input clipped to the domain.
        var exponential = Function("<< /FunctionType 2 /Domain [0 1] /C0 [0 1] /C1 [1 0] /N 2 >>")!;
        Require(Near(Evaluate(exponential, 0.5), 0.25, 0.75) && Near(Evaluate(exponential, 3), 1, 0), "an exponential function");

        // Type 0: 2 × 2 samples of 8 bits, bilinear between them.
        var sampled = Function(Stream("\x00\xFF\xFF\x00", "/FunctionType 0 /Domain [0 1 0 1] /Range [0 1] /Size [2 2] /BitsPerSample 8"))!;
        Require(Near(Evaluate(sampled, 0, 0), 0) && Near(Evaluate(sampled, 1, 0), 1) && Near(Evaluate(sampled, 0.5, 0.5), 0.5) && Near(Evaluate(sampled, 0.25, 0), 0.25), "a sampled function");

        // Type 3: two halves, the second mapped backwards.
        var stitched = Function("<< /FunctionType 3 /Domain [0 1] /Functions [2 0 R 2 0 R] /Bounds [0.5] /Encode [0 1 1 0] >>", "<< /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >>")!;
        Require(Near(Evaluate(stitched, 0.25), 0.5) && Near(Evaluate(stitched, 0.75), 0.5) && Near(Evaluate(stitched, 0.5), 1), "a stitching function");

        // Type 4: arithmetic, comparisons, if/ifelse, stack operators.
        var program = Function(Stream("{ dup 0.5 gt { 1 exch sub } { 2 mul } ifelse dup 0.1 add }", "/FunctionType 4 /Domain [0 1] /Range [0 2 0 2]"))!;
        Require(Near(Evaluate(program, 0.25), 0.5, 0.6) && Near(Evaluate(program, 0.75), 0.25, 0.35), "a PostScript calculator function");
        var stack = Function(Stream("{ pop 1 2 3 3 1 roll 4 5 exch 2 index 7 1 copy pop }", "/FunctionType 4 /Domain [0 1] /Range [0 9 0 9 0 9 0 9 0 9 0 9 0 9]"))!;
        Require(Near(Evaluate(stack, 0), 3, 1, 2, 5, 4, 2, 7), "calculator stack operators");
        var maths = Function(Stream("{ pop 2 sqrt 3 2 exp 7 2 idiv 7 2 mod 1 3 atan 90 sin -1.5 round 5 1 bitshift }", "/FunctionType 4 /Domain [0 1] /Range [0 100 0 100 0 100 0 100 0 400 0 1 -5 5 0 100]"))!;
        Require(Near(Evaluate(maths, 0), Math.Sqrt(2), 9, 3, 1, Math.Atan2(1, 3) * 180 / Math.PI, 1, -1, 10), "calculator operators");

        // Damaged functions are refused: no domain, an unknown operator, samples past the limit, stitching itself.
        Require(Function("<< /FunctionType 2 /C0 [0] /C1 [1] /N 1 >>") is null, "a function without a domain");
        Require(Function(Stream("{ 1 2 frobnicate }", "/FunctionType 4 /Domain [0 1] /Range [0 1]")) is null, "an unknown calculator operator");
        Require(Function(Stream("", "/FunctionType 0 /Domain [0 1 0 1 0 1] /Range [0 1] /Size [1000 1000 1000] /BitsPerSample 8")) is null, "a billion samples");
        Require(Function("<< /FunctionType 3 /Domain [0 1] /Functions [1 0 R] /Bounds [] /Encode [0 1] >>") is null, "a stitching function of itself");
    }

    /// <summary>An axial shading from red at x 20 to blue at x 80, a radial one, and the box and extension rules.</summary>
    private static void ShadingsPaint()
    {
        const string RedToBlue = "/Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >>";
        var axial = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [$"<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [20 0 80 0] {RedToBlue} >>"]);
        Require(axial.Is(20, 50, 255, 0, 0, 1) && axial.Is(50, 50, 128, 0, 127, 2) && axial.Is(80, 50, 0, 0, 255, 1), "an axial shading");
        Require(axial.Is(10, 50, 255, 255, 255, 0) && axial.Is(90, 50, 255, 255, 255, 0), "not extended");
        var extended = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [$"<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [20 0 80 0] {RedToBlue} /Extend [true true] /BBox [0 0 100 50] >>"]);
        Require(extended.Is(5, 80, 255, 0, 0, 0) && extended.Is(95, 80, 0, 0, 255, 0) && extended.Is(50, 20, 255, 255, 255, 0), "extended, within its box");

        // A radial shading from a point to a circle of 40 around (50, 50): red at the centre, blue at the rim.
        var radial = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [$"<< /ShadingType 3 /ColorSpace /DeviceRGB /Coords [50 50 0 50 50 40] {RedToBlue} >>"]);
        Require(radial.Is(50, 50, 255, 0, 0, 2) && radial.Is(70, 50, 128, 0, 127, 3) && radial.Is(50, 5, 255, 255, 255, 0), "a radial shading");

        // A function-based shading: grey rising across its domain, mapped onto 20 to 80.
        var function = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>",
            ["<< /ShadingType 1 /ColorSpace /DeviceGray /Domain [0 1 0 1] /Matrix [60 0 0 60 20 20] /Function 6 0 R >>", Stream("{ pop }", "/FunctionType 4 /Domain [0 1 0 1] /Range [0 1]")]);
        Require(function.Is(20, 50, 0, 0, 0, 1) && function.Is(50, 50, 128, 128, 128, 2) && function.Is(10, 50, 255, 255, 255, 0), "a function-based shading");

        // A triangle mesh: one triangle red, green, blue at its corners.
        var mesh = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [Binary(Mesh(4, [(0, 10, 10, [255, 0, 0]), (0, 90, 10, [0, 255, 0]), (0, 10, 90, [0, 0, 255])]),
            "/ShadingType 4 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 100 0 100 0 1 0 1 0 1]")]);
        // Pixel corners weighted between the triangle's: (30, 30) is half red, a quarter green and a quarter blue.
        Require(mesh.Is(30, 70, 128, 64, 64, 1) && mesh.Is(80, 86, 19, 223, 13, 8) && mesh.Is(12, 20, 26, 6, 223, 8) && mesh.Is(80, 20, 255, 255, 255, 0), "a triangle mesh");

        // A Coons patch on the square 10 to 90 with straight edges: corner colours bilinear across it.
        var patch = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [Binary(Patch(),
            "/ShadingType 6 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 100 0 100 0 1 0 1 0 1]")]);
        Require(patch.Is(11, 88, 255, 0, 0, 10) && patch.Is(11, 11, 0, 255, 0, 10) && patch.Is(88, 11, 0, 0, 255, 10) && patch.Is(88, 88, 0, 0, 0, 10) && patch.Is(50, 50, 64, 64, 64, 6), "a Coons patch");
    }

    /// <summary>A mesh's packed data: a flag, 16-bit coordinates and 8-bit components for each vertex.</summary>
    private static byte[] Mesh(int type, (int Flag, int X, int Y, int[] Color)[] vertices)
    {
        var bytes = new List<byte>();
        foreach (var (flag, x, y, color) in vertices)
        {
            if (type == 4)
            {
                bytes.Add((byte)flag);
            }

            var (dx, dy) = (x * 65535 / 100, y * 65535 / 100);
            bytes.AddRange([(byte)(dx >> 8), (byte)dx, (byte)(dy >> 8), (byte)dy]);
            bytes.AddRange(color.Select(value => (byte)value));
        }

        return [.. bytes];
    }

    /// <summary>A Coons patch over 10 to 90: red at (10, 10), green at (10, 90), blue at (90, 90), black at (90, 10).</summary>
    private static byte[] Patch()
    {
        (int X, int Y)[] points =
        [
            (10, 10), (10, 37), (10, 63), (10, 90), (37, 90), (63, 90), (90, 90), (90, 63), (90, 37), (90, 10), (63, 10), (37, 10),
        ];
        var bytes = new List<byte> { 0 };
        foreach (var (x, y) in points)
        {
            var (dx, dy) = (x * 65535 / 100, y * 65535 / 100);
            bytes.AddRange([(byte)(dx >> 8), (byte)dx, (byte)(dy >> 8), (byte)dy]);
        }

        bytes.AddRange([255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0]);
        return [.. bytes];
    }

    private static void PatternsPaint()
    {
        // A coloured tiling pattern: a red square in the lower left quarter of each 10 × 10 cell.
        var tiling = Stream("1 0 0 rg 0 0 5 5 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << >>");
        var tiled = Draw("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>", [tiling]);
        Require(tiled.Is(2, 97, 255, 0, 0, 0) && tiled.Is(7, 97, 255, 255, 255, 0) && tiled.Is(52, 47, 255, 0, 0, 0) && tiled.Is(52, 42, 255, 255, 255, 0), "a coloured tiling pattern");

        // An uncoloured one in the colour given with it, on text-sized shapes and a stroke.
        var uncoloured = Stream("0 0 5 5 re f", "/PatternType 1 /PaintType 2 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << >>");
        var blue = Draw("/PC cs 0 0 1 /P scn 0 0 100 50 re f /PC CS 0 1 0 /P SCN 10 w 0 75 m 100 75 l S",
            "/Resources << /Pattern << /P 5 0 R >> /ColorSpace << /PC [/Pattern /DeviceRGB] >> >>", [uncoloured]);
        Require(blue.Is(2, 97, 0, 0, 255, 0) && blue.Is(7, 97, 255, 255, 255, 0) && blue.Is(2, 27, 0, 255, 0, 0) && blue.Is(7, 27, 255, 255, 255, 0), "an uncoloured tiling pattern, filled and stroked");

        // A shading pattern: the axial shading in pattern space, here the page's, under a fill.
        var shaded = Draw("/Pattern cs /P scn 20 20 60 60 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            ["<< /PatternType 2 /Shading << /ShadingType 2 /ColorSpace /DeviceRGB /Coords [20 0 80 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >> >>"]);
        Require(shaded.Is(21, 50, 251, 0, 4, 2) && shaded.Is(79, 50, 4, 0, 251, 2) && shaded.Is(50, 10, 255, 255, 255, 0), "a shading pattern");

        // A form's patterns map into its space: the same tiling moved with the form by 5 units.
        var inForm = Draw("/F Do", "/Resources << /XObject << /F 5 0 R >> >>",
            [Stream("/Pattern cs /P scn 0 0 100 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Matrix [1 0 0 1 5 0] /Resources << /Pattern << /P 6 0 R >> >>"), tiling]);
        Require(inForm.Is(7, 97, 255, 0, 0, 0) && inForm.Is(12, 97, 255, 255, 255, 0), "a pattern in a form's space");

        // A stencil mask painted with a pattern.
        var stencil = Draw("/Pattern cs /P scn q 100 0 0 100 0 0 cm /Im Do Q", "/Resources << /Pattern << /P 5 0 R >> /XObject << /Im 6 0 R >> >>",
            [tiling, Binary([0x0F], "/Type /XObject /Subtype /Image /Width 8 /Height 1 /ImageMask true")]);
        Require(stencil.Is(2, 97, 255, 0, 0, 0) && stencil.Is(7, 97, 255, 255, 255, 0) && stencil.Is(52, 97, 255, 255, 255, 0), "a stencil mask painted with a pattern");

        // A pattern space set anew paints nothing until a pattern is named; a shading pattern's background fills where
        // the shading does not reach; a mesh pattern drawn under a small clip and then a large one is whole the second time.
        Require(Draw("/Pattern cs /P scn /Pattern cs 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>", [tiling]).Is(2, 97, 255, 255, 255, 0), "a pattern space set anew");
        var backed = Draw("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            ["<< /PatternType 2 /Shading << /ShadingType 2 /ColorSpace /DeviceRGB /Background [0 1 0] /Coords [20 0 80 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >> >>"]);
        Require(backed.Is(10, 50, 0, 255, 0, 0) && backed.Is(50, 50, 128, 0, 127, 2), "a shading pattern's background");
        var clipped = Draw("/Pattern cs /P scn q 0 0 10 10 re W n 0 0 100 100 re f Q 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            ["<< /PatternType 2 /Shading 6 0 R >>", Binary(Mesh(4, [(0, 0, 0, [255, 0, 0]), (0, 100, 0, [255, 0, 0]), (0, 0, 100, [255, 0, 0]), (1, 100, 100, [255, 0, 0])]),
                "/ShadingType 4 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 100 0 100 0 1 0 1 0 1]")]);
        Require(clipped.Is(50, 50, 255, 0, 0, 0) && clipped.Is(95, 5, 255, 0, 0, 0), "a mesh pattern under a small clip and then a large one");

        Require(Draw("/Pattern cs /Missing scn 0 0 100 100 re f").Image.Warnings.Any(warning => warning.Message.Contains("pattern that cannot be read")), "a missing pattern");
    }

    private static void SpotColours()
    {
        // A Separation whose tint transform gives CMY: full tint is red, half tint lighter.
        const string Spot = "[/Separation /Red /DeviceRGB << /FunctionType 2 /Domain [0 1] /C0 [1 1 1] /C1 [1 0 0] /N 1 >>]";
        var spot = Draw($"/S cs 1 scn 0 0 50 100 re f /S cs 0.5 scn 50 0 50 100 re f", $"/Resources << /ColorSpace << /S {Spot} >> >>");
        Require(spot.Is(25, 50, 255, 0, 0, 0) && spot.Is(75, 50, 255, 128, 128, 1) && spot.Image.Warnings.Count == 0, "a spot colour through its tint transform");
        var none = Draw("/S cs 1 scn 0 0 100 100 re f", "/Resources << /ColorSpace << /S [/Separation /None /DeviceGray << /FunctionType 2 /Domain [0 1] /C0 [1] /C1 [0] /N 1 >>] >> >>");
        Require(none.Is(50, 50, 255, 255, 255, 0), "the None separation paints nothing");
        var deviceN = Draw("/S cs 1 0 scn 0 0 100 100 re f", "/Resources << /ColorSpace << /S [/DeviceN [/A /B] /DeviceGray 5 0 R] >> >>",
            [Stream("{ add 1 exch sub }", "/FunctionType 4 /Domain [0 1 0 1] /Range [0 1]")]);
        Require(deviceN.Is(50, 50, 0, 0, 0, 0), "a DeviceN colour through a calculator function");
    }

    private static void HostileShadings()
    {
        // A calculator program of 10,000 steps per pixel, a mesh of a million triangles, patterns of patterns, a tiny
        // tile repeated over the page, a shading drawn 100,000 times: each ends in time.
        var steps = string.Concat(Enumerable.Repeat("1 add ", 4000));
        Timed(Page("/S sh", "/Resources << /Shading << /S 5 0 R >> >>",
            ["<< /ShadingType 1 /ColorSpace /DeviceGray /Matrix [100 0 0 100 0 0] /Function 6 0 R >>", Stream($"{{ pop {steps} pop }}", "/FunctionType 4 /Domain [0 1 0 1] /Range [0 1]")]), "a calculator function at every pixel");
        var triangles = Mesh(4, [.. Enumerable.Range(0, 300_000).Select(index => (index < 3 ? 0 : 1, index * 7 % 100, index * 13 % 100, new[] { index % 256, 0, 0 }))]);
        Timed(Page("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [Binary(triangles,
            "/ShadingType 4 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 100 0 100 0 1 0 1 0 1]")]), "300,000 triangles");
        Timed(Page("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("/Pattern cs /P scn 0 0 10 10 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << /Pattern << /P 5 0 R >> >>")]), "a pattern painting with itself");
        Timed(Page("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("0 0 0.001 0.001 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 1000 1000] /XStep 0.001 /YStep 0.001 /Resources << >>")]), "a tiny tile with a huge box");
        Timed(Page("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("0 0 0.005 0.005 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 0.01 0.01] /XStep 0.01 /YStep 0.01 /Resources << >>")]), "a tile repeated a hundred million times");
        Timed(Page("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("0 0 0.2 0.2 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 0.4 0.4] /XStep 0.25 /YStep 0.25 /Resources << >>")]), "160,000 cells drawn one by one");
        Timed(Page("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("0 0 10 10 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 20 20] /XStep 20 /YStep 20 /Matrix [100000 0 0 100000 0 0] /Resources << >>")]), "a tile a hundred thousand times enlarged");
        Timed(Page("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("0 0 1 1 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 1 1] /XStep 1 /YStep 1 /Matrix [2 0 0 -2 -10000000000000000000.0 0] /Resources << >>")]), "tiles laid out from 1e19 units away");
        Timed(Page(string.Concat(Enumerable.Repeat("/S sh ", 100_000)), "/Resources << /Shading << /S 5 0 R >> >>",
            ["<< /ShadingType 3 /ColorSpace /DeviceRGB /Coords [50 50 0 50 50 40] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >>"]), "a shading drawn 100,000 times");

        // Audit cases: a tile box of 1e300 (its copies once looped for ever), a stitching pyramid of 64 parts over 8
        // levels, a lattice row of two billion vertices, a tile whose box misses its period drawn 100,000 times, a
        // calculator program of 5 MB read for a shading moved 1,000 times, 10,000 rolls of 99 values at every pixel.
        Timed(Page("/Pattern cs /P scn 0 0 100 100 re f", "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("0 0 1 1 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 1000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000 1] /XStep 1 /YStep 1 /Resources << >>")]), "a tile box of 1e300");
        var pyramid = new List<string> { "<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 100 0] /Function 6 0 R >>" };
        for (var level = 8; level >= 1; level--)
        {
            var part = $"{7 + 8 - level} 0 R";
            pyramid.Add($"<< /FunctionType 3 /Domain [0 1] /Functions [{string.Join(' ', Enumerable.Repeat(part, 64))}] /Bounds [{string.Join(' ', Enumerable.Range(1, 63).Select(index => (index / 64.0).ToString(System.Globalization.CultureInfo.InvariantCulture)))}] /Encode [{string.Join(' ', Enumerable.Repeat("0 1", 64))}] >>");
        }

        pyramid.Add("<< /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >>");
        var pyramidPage = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [.. pyramid]);
        Require(pyramidPage.Image.Warnings.Count == 0 && pyramidPage.Is(50, 50, 127, 127, 127, 2), "a stitching pyramid of 64 parts over 8 levels, read once each");
        Timed(Page("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [Binary(new byte[64],
            "/ShadingType 5 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /VerticesPerRow 2000000000 /Decode [0 100 0 100 0 1 0 1 0 1]")]), "a lattice row of two billion vertices");
        Timed(Page("/Pattern cs /P scn " + string.Concat(Enumerable.Repeat("0 0 10 10 re f ", 100_000)), "/Resources << /Pattern << /P 5 0 R >> >>",
            [Stream("0 0 1 1 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [1000 1000 1001 1001] /XStep 2000 /YStep 2000 /Resources << >>")]), "a tile that paints nothing, filled 100,000 times");
        Timed(Page(string.Concat(Enumerable.Repeat("1 0 0 1 0.001 0 cm /S sh ", 1000)), "/Resources << /Shading << /S 5 0 R >> >>",
            ["<< /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 100 0] /Function 6 0 R >>", Stream("{ " + new string(' ', 5_000_000) + "}", "/FunctionType 4 /Domain [0 1] /Range [0 1]")]), "a 5 MB calculator program for a shading moved 1,000 times");
        Timed(Page("/S sh", "/Resources << /Shading << /S 5 0 R >> >>",
            ["<< /ShadingType 1 /ColorSpace /DeviceGray /Matrix [100 0 0 100 0 0] /Function 6 0 R >>",
             Stream("{ pop pop " + string.Concat(Enumerable.Repeat("0 ", 99)) + string.Concat(Enumerable.Repeat("99 1 roll ", 3000)) + string.Concat(Enumerable.Repeat("pop ", 98)) + "}", "/FunctionType 4 /Domain [0 1 0 1] /Range [0 1]")]), "rolls of 99 values at every pixel");

        // Damaged shadings: a warning, never an exception.
        foreach (var shading in new[]
        {
            "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0] /Function 1 >>",
            "<< /ShadingType 9 >>",
            "<< /ShadingType 3 /ColorSpace /Pattern /Coords [0 0 1 0 0 2] >>",
            "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 100 0] /Function << /FunctionType 7 >> >>",
        })
        {
            var warnings = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [shading]).Image.Warnings;
            Require(warnings.Any(warning => warning.Message.Contains("shading that cannot be read")), $"a damaged shading: {shading}");
        }

        foreach (var type in new[] { 4, 5, 6, 7 })
        {
            var warnings = Draw("/S sh", "/Resources << /Shading << /S 5 0 R >> >>", [Binary([1, 2, 3, 4, 5, 6, 7],
                $"/ShadingType {type} /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /VerticesPerRow 2 /Decode [0 100 0 100 0 1 0 1 0 1]")]).Image.Warnings;
            Require(warnings.Count == 0, $"a mesh of type {type} cut short draws what it has");
        }
    }

    /// <summary>With REGLET_PDFTOPPM set: each kind of shading and pattern close to what poppler draws.</summary>
    private static void ShadingsMatchPoppler()
    {
        var pdftoppm = Environment.GetEnvironmentVariable("REGLET_PDFTOPPM");
        if (string.IsNullOrEmpty(pdftoppm))
        {
            return;
        }

        const string Rainbow = "<< /FunctionType 3 /Domain [0 1] /Functions [<< /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 1 0] /N 1 >> << /FunctionType 2 /Domain [0 1] /C0 [0 1 0] /C1 [0 0 1] /N 1 >>] /Bounds [0.5] /Encode [0 1 0 1] >>";
        var lattice = Mesh(5, [(0, 10, 10, [255, 0, 0]), (0, 50, 10, [0, 255, 0]), (0, 90, 10, [0, 0, 255]),
            (0, 10, 50, [255, 255, 0]), (0, 50, 60, [0, 255, 255]), (0, 90, 50, [255, 0, 255]),
            (0, 10, 90, [0, 0, 0]), (0, 50, 90, [128, 128, 128]), (0, 90, 90, [255, 255, 255])]);
        var pages = new (string Name, string Content, string Resources, string[] Objects)[]
        {
            ("axial", "q 10 10 180 80 re W n /A sh Q q 10 110 180 80 re W n /B sh Q", "/Shading << /A 5 0 R /B 6 0 R >>",
                [$"<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [30 0 170 0] /Function {Rainbow} /Extend [true true] >>",
                 "<< /ShadingType 2 /ColorSpace /DeviceCMYK /Coords [20 110 150 190] /Function << /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [0.2 0.8 0 0.1] /N 2 >> /Extend [false true] >>"]),
            ("radial", "/A sh /B sh", "/Shading << /A 5 0 R /B 6 0 R >>",
                [$"<< /ShadingType 3 /ColorSpace /DeviceRGB /Coords [60 60 5 70 70 50] /Function {Rainbow} /Extend [true false] >>",
                 "<< /ShadingType 3 /ColorSpace /DeviceGray /Coords [150 150 30 130 140 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [0] /C1 [1] /N 1 >> /Extend [false true] /BBox [100 100 200 200] >>"]),
            ("function", "/A sh", "/Shading << /A 5 0 R >>",
                ["<< /ShadingType 1 /ColorSpace /DeviceRGB /Domain [0 1 0 1] /Matrix [180 0 0 180 10 10] /Function 6 0 R >>",
                 Stream("{ 2 copy mul 3 1 roll }", "/FunctionType 4 /Domain [0 1 0 1] /Range [0 1 0 1 0 1]")]),
            ("meshes", "/A sh q 1 0 0 1 100 0 cm /B sh Q q 1 0 0 1 0 100 cm /C sh Q", "/Shading << /A 5 0 R /B 6 0 R /C 7 0 R >>",
                [Binary(Mesh(4, [(0, 10, 10, [255, 0, 0]), (0, 90, 20, [0, 255, 0]), (0, 30, 90, [0, 0, 255]), (1, 95, 95, [255, 255, 0])]),
                    "/ShadingType 4 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 100 0 100 0 1 0 1 0 1]"),
                 Binary(lattice, "/ShadingType 5 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /VerticesPerRow 3 /Decode [0 100 0 100 0 1 0 1 0 1]"),
                 Binary(Patch(), "/ShadingType 6 /ColorSpace /DeviceRGB /BitsPerCoordinate 16 /BitsPerComponent 8 /BitsPerFlag 8 /Decode [0 100 0 100 0 1 0 1 0 1]")]),
            ("patterns", "/Pattern cs /T scn 10 10 85 85 re f /PC cs 0.2 0.4 0.9 /U scn 105 10 85 85 re f /Pattern cs /S scn 10 110 180 80 re f",
                "/Pattern << /T 5 0 R /U 6 0 R /S 7 0 R >> /ColorSpace << /PC [/Pattern /DeviceRGB] >>",
                [Stream("1 0 0 rg 0 0 6 6 re f 0 0 1 rg 6 6 6 6 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 12 12] /XStep 12 /YStep 12 /Resources << >>"),
                 Stream("3 3 m 9 3 l 6 9 l f", "/PatternType 1 /PaintType 2 /TilingType 1 /BBox [0 0 12 12] /XStep 12 /YStep 12 /Resources << >>"),
                 $"<< /PatternType 2 /Matrix [1 0 0 1 0 100] /Shading << /ShadingType 3 /ColorSpace /DeviceRGB /Coords [100 50 0 100 50 80] /Function {Rainbow} >> >>"]),
            ("spots", "/S cs 0.3 scn 10 10 80 180 re f /S cs 1 scn 100 10 40 180 re f /N cs 0.5 1 scn 150 10 40 180 re f", "/ColorSpace << /S 5 0 R /N 6 0 R >>",
                ["[/Separation /Gold /DeviceCMYK << /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [0 0.2 1 0.1] /N 1 >>]",
                 "[/DeviceN [/Cyan /Spot] /DeviceCMYK 7 0 R]", Stream("{ 0.5 mul exch 0 exch 0 }", "/FunctionType 4 /Domain [0 1 0 1] /Range [0 1 0 1 0 1 0 1]")]),
        };

        // Tiling patterns as poppler lays them out: turned, scaled down, uncoloured, on a turned page (where poppler's
        // rounding leaves the pattern's matrix a hair from upright), and with a step other than the box (cell by cell).
        string Tiles(string matrix, string box = "0 0 12 12", string step = "12", int paintType = 1, string content = "1 0 0 rg 0 0 6 6 re f 0 0 1 rg 6 6 6 6 re f")
            => Stream(content, $"/PatternType 1 /PaintType {paintType} /TilingType 1 /BBox [{box}] /XStep {step} /YStep {step} /Matrix [{matrix}] /Resources << >>");
        pages = [.. pages,
            ("turned", "/Pattern cs /T scn 10 10 180 180 re f", "/Pattern << /T 5 0 R >>", [Tiles("0.9 0.3 -0.3 0.9 0 0")]),
            ("turned45", "/Pattern cs /T scn 100 100 m 180 100 l 140 180 l h f /Pattern CS /T SCN 12 w 20 20 m 150 40 l S", "/Pattern << /T 5 0 R >>", [Tiles("0.7071 0.7071 -0.7071 0.7071 0 0")]),
            ("scaled", "/Pattern cs /T scn 10 10 180 180 re f", "/Pattern << /T 5 0 R >>", [Tiles("0.7 0 0 0.7 0 0")]),
            ("uncoloured", "/P cs 0.1 0.6 0.3 /T scn 10 10 180 180 re f", "/Pattern << /T 5 0 R >> /ColorSpace << /P [/Pattern /DeviceRGB] >>",
                [Tiles("0.9 0.3 -0.3 0.9 0 0", paintType: 2, content: "0 0 6 6 re f 6 6 6 6 re f")]),
            ("turnedpage", "q 0.866 0.5 -0.5 0.866 100 -20 cm /Pattern cs /T scn 10 10 180 180 re f Q", "/Pattern << /T 5 0 R >>", [Tiles("1 0 0 1 0 0")]),
            ("cells", "/Pattern cs /T scn 10 10 180 180 re f", "/Pattern << /T 5 0 R >>", [Tiles("1 0 0 1 0 0", "-2 -2 14 14", content: "1 0 0 rg -2 -2 8 8 re f 0 0 1 rg 6 6 8 8 re f")])];
        foreach (var (name, content, resources, objects) in pages)
        {
            var all = new List<string>
            {
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << {resources} >> >>",
                Stream(content),
            };
            all.AddRange(objects);
            var directory = Directory.CreateTempSubdirectory("reglet-shadings");
            var file = Path.Combine(directory.FullName, name + ".pdf");
            File.WriteAllBytes(file, Pdf([.. all]));
            var ours = PdfRasterizer.RenderPage(new MemoryStream(File.ReadAllBytes(file)), 1, new PdfRasterOptions { Resolution = 72 });
            var mean = AgainstPoppler(pdftoppm, file, 1, ours, 72);
            Console.WriteLine($"Raster: {name} shadings against poppler, mean difference {mean:0.000} ({string.Join(" | ", ours.Warnings.Select(warning => warning.Message))}).");
            // Tiles keep Splash's own edge smoothing (4 × 4 samples, a gamma of 1.5, no stroke adjustment), this renderer's is exact.
            var limit = name is "turned" or "turned45" or "scaled" or "uncoloured" or "turnedpage" or "cells" ? 4 : 1.5;
            Require(mean < limit, $"{name} close to poppler (mean {mean:0.000})");
            directory.Delete(recursive: true);
        }
    }
}
