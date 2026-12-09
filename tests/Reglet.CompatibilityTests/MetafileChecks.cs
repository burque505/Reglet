using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Reglet;

/// <summary>
/// EMF and WMF translated to SVG and drawn as vectors (ADR-0053 phase 6): the LibreOffice pictures of
/// fixtures/metafiles (made from shapes.svg with <c>soffice --convert-to emf|wmf</c>, LibreOffice 26.8), hand-built
/// records for each GDI feature, the readers of DOCX, ODT and RTF, the PDF writer, and damaged or hostile files.
/// </summary>
internal static class MetafileChecks
{
    internal static int Run()
    {
        try
        {
            TranslatesLibreOfficePictures();
            TranslatesEmfRecords();
            TranslatesWmfRecords();
            ReadersTranslateMetafiles();
            PdfDrawsMetafilesAsVectors();
            RejectsDamagedAndHostileFiles();
            Console.WriteLine("Metafiles: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Metafiles: " + exception);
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

    private static string Fixtures => Path.Combine(GoldenPaths.RepositoryRoot, "tests", "Reglet.CompatibilityTests", "fixtures", "metafiles");

    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    private static XElement Translate(byte[] metafile, List<string>? warnings = null)
        => XDocument.Parse(Encoding.UTF8.GetString(ImageConversion.ToSvg(metafile, warnings))).Root!;

    private static List<XElement> Drawn(XElement svg, string name) => svg.Descendants(Svg + name).Where(element => element.Ancestors(Svg + "defs").FirstOrDefault() is null).ToList();

    private static void TranslatesLibreOfficePictures()
    {
        foreach (var name in new[] { "shapes.emf", "shapes.wmf" })
        {
            var bytes = File.ReadAllBytes(Path.Combine(Fixtures, name));
            Require(ImageConversion.IsMetafile(bytes) && !ImageConversion.CanConvert(bytes), $"{name}: recognised as a metafile.");
            var warnings = new List<string>();
            var svg = Translate(bytes, warnings);
            Require(warnings.Count == 0, $"{name}: everything is translated ({string.Join(" | ", warnings)}).");

            // The picture is 400 × 300 px of shapes.svg, as LibreOffice sized it (about 98 × 72 mm).
            var width = double.Parse(((string)svg.Attribute("width")!).TrimEnd('p', 't'), System.Globalization.CultureInfo.InvariantCulture);
            Require(Math.Abs(width - 278.6) < 3, $"{name}: the width is {width} pt.");
            var fills = Drawn(svg, "path").Select(path => (string?)path.Attribute("fill")).ToHashSet();
            var strokes = Drawn(svg, "path").Select(path => (string?)path.Attribute("stroke")).ToHashSet();
            foreach (var colour in new[] { "#3366cc", "#ff9900", "#33aa33" })
            {
                Require(fills.Contains(colour), $"{name}: the fill {colour} is drawn.");
            }

            Require(strokes.Contains("#cc0000") || fills.Contains("#cc0000"), $"{name}: the red curve is drawn.");
            Require(strokes.Contains("#663399") || fills.Contains("#663399"), $"{name}: the polyline is drawn.");
            var text = string.Concat(Drawn(svg, "text").Select(element => element.Value)).Replace(" ", "", StringComparison.Ordinal);
            Require(text.Contains("MetafileTextÄrger", StringComparison.Ordinal), $"{name}: the text is kept ({text}).");
        }
    }

    // ---- EMF ----

    private static void TranslatesEmfRecords()
    {
        // A rectangle with a solid red brush and the null pen; MM_TEXT, so logical units are the device pixels.
        var svg = Translate(new Emf().Add(39, 1, 0, 0x0000FF, 0).Add(37, 1).Add(37, unchecked((int)0x80000008)).Add(43, 10, 20, 110, 70).Build());
        var rectangle = Drawn(svg, "path").Single();
        Require((string?)rectangle.Attribute("d") == "M10 20L110 20L110 70L10 70Z" && (string?)rectangle.Attribute("fill") == "#ff0000"
            && rectangle.Attribute("stroke") is null, "EMF: a filled rectangle without an outline.");
        Require((string?)svg.Attribute("viewBox") == "0 0 1000 1000" && ((string?)svg.Attribute("width"))!.StartsWith("283.46", StringComparison.Ordinal),
            "EMF: the frame of 100 mm is the picture's size.");

        // Anisotropic mapping: window 200 × 200 onto a viewport of 100 × -100 at (0, 500).
        svg = Translate(new Emf().Add(17, 8).Add(9, 200, 200).Add(11, 100, -100).Add(12, 0, 500).Add(27, 0, 0).Add(54, 100, 100).Build());
        Require((string?)Drawn(svg, "path").Single().Attribute("d") == "M0 500L50 450", "EMF: the window maps onto the viewport.");

        // MM_LOMETRIC: tenths of a millimetre with y upwards (10 device pixels a millimetre).
        svg = Translate(new Emf().Add(17, 2).Add(27, 100, -100).Add(54, 200, -200).Build());
        Require((string?)Drawn(svg, "path").Single().Attribute("d") == "M100 100L200 200", "EMF: a fixed map mode turns y round.");

        // A world transformation turning a quarter: (x, y) becomes (-y, x), then moved by (500, 0).
        svg = Translate(new Emf().AddFloats(35, 0, 1, -1, 0, 500, 0).Add(27, 0, 0).Add(54, 100, 0).Build());
        Require((string?)Drawn(svg, "path").Single().Attribute("d") == "M500 0L500 100", "EMF: the world transformation applies.");

        // An arc counterclockwise from the right to the top is a quarter; clockwise three quarters.
        svg = Translate(new Emf().Add(45, 0, 0, 100, 100, 100, 50, 50, 0).Add(57, 2).Add(45, 0, 0, 100, 100, 100, 50, 50, 0).Build());
        var arcs = Drawn(svg, "path").Select(path => (string)path.Attribute("d")!).ToList();
        Require(arcs[0].StartsWith("M100 50C", StringComparison.Ordinal) && arcs[0].EndsWith("50 0", StringComparison.Ordinal) && arcs[0].Count(c => c == 'C') == 1
            && arcs[0].Split('C')[1].Split(' ').Skip(1).Take(1).All(y => double.Parse(y, System.Globalization.CultureInfo.InvariantCulture) < 50),
            $"EMF: a counterclockwise arc ({arcs[0]}).");
        Require(arcs[1].Count(c => c == 'C') == 3 && arcs[1].EndsWith("50 0", StringComparison.Ordinal), $"EMF: a clockwise arc ({arcs[1]}).");

        // A pie starts at the centre and is closed and filled; a round rectangle has four corners.
        svg = Translate(new Emf().Add(47, 0, 0, 100, 100, 100, 50, 50, 0).Add(44, 0, 0, 100, 50, 20, 20).Build());
        var pie = Drawn(svg, "path")[0];
        Require(((string)pie.Attribute("d")!).StartsWith("M50 50L100 50C", StringComparison.Ordinal) && ((string)pie.Attribute("d")!).EndsWith('Z')
            && (string?)pie.Attribute("fill") == "#ffffff", "EMF: a pie.");
        Require(((string)Drawn(svg, "path")[1].Attribute("d")!).Count(c => c == 'C') == 4, "EMF: a round rectangle.");

        // A hatched brush becomes a pattern; a geometric dashed pen with flat ends keeps its width and dashes.
        svg = Translate(new Emf().Add(39, 1, 2, 0x00FF00, 4).Add(37, 1)
            .Add(95, 2, 0, 0, 0, 0, 0x10000 | 0x200 | 1, 4, 0, 0x000000, 0, 0).Add(37, 2).Add(43, 0, 0, 50, 50).Build());
        var hatched = Drawn(svg, "path").Single();
        Require(((string)hatched.Attribute("fill")!).StartsWith("url(#h", StringComparison.Ordinal) && svg.Descendants(Svg + "pattern").Count() == 1,
            "EMF: a hatched brush.");
        Require((string?)hatched.Attribute("stroke-width") == "4" && (string?)hatched.Attribute("stroke-dasharray") == "12 4"
            && (string?)hatched.Attribute("stroke-linecap") == "butt", "EMF: a geometric dashed pen.");

        // Clipping: a rectangle clips what follows until RestoreDC; an excluded one clips by the even-odd rule.
        svg = Translate(new Emf().Add(33).Add(30, 0, 0, 50, 50).Add(43, 0, 0, 100, 100).Add(34, -1).Add(43, 0, 0, 10, 10)
            .Add(29, 0, 0, 5, 5).Add(43, 0, 0, 20, 20).Build());
        var shapes = Drawn(svg, "path");
        Require(shapes[0].Parent!.Name == Svg + "g" && shapes[0].Parent!.Attribute("clip-path") is not null && shapes[1].Parent == svg
            && shapes[2].Parent!.Attribute("clip-path") is not null, "EMF: clipping follows SaveDC and RestoreDC.");
        Require(svg.Descendants(Svg + "clipPath").Last().Element(Svg + "path")!.Attribute("clip-rule")?.Value == "evenodd", "EMF: an excluded rectangle.");

        // A path bracket stroked and filled; a path selected as the clipping region.
        svg = Translate(new Emf().Add(59).Add(27, 0, 0).Add(54, 100, 0).Add(54, 100, 100).Add(61).Add(60).Add(63, 0, 0, 0, 0)
            .Add(59).Add(43, 0, 0, 10, 10).Add(60).Add(67, 5).Add(42, 0, 0, 20, 20).Build());
        shapes = Drawn(svg, "path");
        Require((string?)shapes[0].Attribute("d") == "M0 0L100 0L100 100Z" && shapes[0].Attribute("stroke") is not null && (string?)shapes[0].Attribute("fill") == "#ffffff",
            "EMF: StrokeAndFillPath.");
        Require(shapes[1].Parent!.Attribute("clip-path") is not null, "EMF: SelectClipPath.");

        // Text: a bold italic underlined font turned a quarter, centred on its baseline, stretched to its cell widths.
        var font = new byte[92];
        BinaryPrimitives.WriteInt32LittleEndian(font, -20);
        BinaryPrimitives.WriteInt32LittleEndian(font.AsSpan(8), 900);
        BinaryPrimitives.WriteInt32LittleEndian(font.AsSpan(16), 700);
        font[20] = 1;
        font[21] = 1;
        Encoding.Unicode.GetBytes("Arial").CopyTo(font, 28);
        svg = Translate(new Emf().Raw(82, [.. Int(3), .. font]).Add(37, 3).Add(22, 24 | 6).Add(24, 0x00FF0000)
            .Raw(84, ExtTextOut(200, 300, "Hi", [10, 12])).Build());
        var text = Drawn(svg, "text").Single();
        Require(text.Value == "Hi" && (string?)text.Attribute("textLength") == "22" && (string?)text.Attribute("text-anchor") == "middle"
            && (string?)text.Attribute("font-size") == "20" && (string?)text.Attribute("font-weight") == "bold" && (string?)text.Attribute("font-style") == "italic"
            && (string?)text.Attribute("fill") == "#0000ff" && (string?)text.Attribute("transform") == "matrix(0 -1 1 0 200 300)",
            $"EMF: ExtTextOutW ({text}).");
        Require(Drawn(svg, "rect").Count == 1, "EMF: the underline is drawn.");

        // Bitmaps: StretchDIBits of two pixels, the right one only; AlphaBlend keeps the alpha.
        var info = BitmapInfo(2, 1, 24);
        byte[] bits = [0, 0, 255, 255, 0, 0, 0, 0];
        svg = Translate(new Emf().Raw(81, StretchDiBits(0, 0, 1, 0, 1, 1, 0, 0, 20, 10, info, bits)).Build());
        var image = Drawn(svg, "image").Single();
        var png = Png(image);
        Require(BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == 1 && (string?)image.Parent!.Attribute("transform") == "matrix(20 0 0 10 0 0)",
            "EMF: StretchDIBits draws the source rectangle into the destination.");
        svg = Translate(new Emf().Raw(114, AlphaBlend(BitmapInfo(1, 1, 32), [0, 0, 128, 128])).Build());
        Require(Png(Drawn(svg, "image").Single())[25] == 6, "EMF: AlphaBlend keeps the alpha.");

        // BitBlt without a bitmap fills with the brush (PATCOPY).
        svg = Translate(new Emf().Add(39, 1, 0, 0x123456, 0).Add(37, 1).Raw(76, BitBltWithoutBitmap(5, 5, 10, 10, 0xF00021)).Build());
        Require((string?)Drawn(svg, "path").Single().Attribute("fill") == "#563412", "EMF: PatBlt through BitBlt.");

        // EMF+ only is refused; a dual picture is drawn from its GDI records.
        var refused = false;
        try
        {
            ImageConversion.ToSvg(new Emf().Raw(70, EmfPlusHeader(dual: false)).Build());
        }
        catch (ImageException)
        {
            refused = true;
        }

        Require(refused, "EMF: EMF+ only is not translated.");
        var warnings = new List<string>();
        svg = Translate(new Emf().Raw(70, EmfPlusHeader(dual: true)).Add(43, 0, 0, 10, 10).Build(), warnings);
        Require(Drawn(svg, "path").Count == 1 && warnings.Count == 0, "EMF: a dual picture.");

        // What is not translated is reported once.
        warnings.Clear();
        Translate(new Emf().Add(118, 0, 0, 0, 0, 0, 0, 0).Add(118, 0, 0, 0, 0, 0, 0, 0).Add(24, 0x01000005).Raw(84, ExtTextOut(0, 0, "x", null))
            .Add(3, 0, 0, 0, 0, 1_000_000).Build(), warnings);
        Require(warnings.Count(warning => warning.Contains("gradient", StringComparison.Ordinal)) == 1
            && warnings.Any(warning => warning.Contains("palette that is not selected", StringComparison.Ordinal))
            && warnings.Any(warning => warning.Contains("damaged", StringComparison.Ordinal)), $"EMF: reports ({string.Join(" | ", warnings)}).");
    }

    private static byte[] Int(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Ints(params int[] values) => values.SelectMany(Int).ToArray();

    private static byte[] Png(XElement image)
    {
        var href = (string)image.Attribute("href")!;
        var png = Convert.FromBase64String(href[(href.IndexOf(',') + 1)..]);
        Require(png.AsSpan(0, 4).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47 }), "A PNG.");
        return png;
    }

    private static byte[] BitmapInfo(int width, int height, int bitCount)
        => Ints(40, width, height, 1 | (bitCount << 16), 0, 0, 0, 0, 0, 0);

    /// <summary>EMRTEXT after bounds, graphics mode and scales; the string and the widths follow.</summary>
    private static byte[] ExtTextOut(int x, int y, string text, int[]? dx)
    {
        var stringOffset = 76;
        var characters = Encoding.Unicode.GetBytes(text);
        var padded = (characters.Length + 3) & ~3;
        var dxOffset = dx is null ? 0 : stringOffset + padded;
        return [.. Ints(0, 0, 0, 0, 1, 0, 0, x, y, text.Length, stringOffset, 0, 0, 0, 0, 0, dxOffset),
            .. characters, .. new byte[padded - characters.Length], .. dx is null ? [] : Ints(dx)];
    }

    private static byte[] StretchDiBits(int xDest, int yDest, int xSrc, int ySrc, int cxSrc, int cySrc, int usage, int rop, int cxDest, int cyDest, byte[] info, byte[] bits)
    {
        var infoOffset = 80;
        return [.. Ints(0, 0, 0, 0, xDest, yDest, xSrc, ySrc, cxSrc, cySrc, infoOffset, info.Length, infoOffset + info.Length, bits.Length, usage, rop == 0 ? 0xCC0020 : rop, cxDest, cyDest),
            .. info, .. bits];
    }

    private static byte[] AlphaBlend(byte[] info, byte[] bits)
    {
        var infoOffset = 108;
        return [.. Ints(0, 0, 0, 0, 0, 0, 10, 10), 0, 0, 255, 1, .. Ints(0, 0), .. new byte[24], .. Ints(0, 0, infoOffset, info.Length, infoOffset + info.Length, bits.Length, 1, 1),
            .. info, .. bits];
    }

    private static byte[] BitBltWithoutBitmap(int x, int y, int width, int height, int rop)
        => [.. Ints(0, 0, 0, 0, x, y, width, height, rop, 0, 0), .. new byte[24], .. Ints(0, 0, 0, 0, 0, 0)];

    private static byte[] EmfPlusHeader(bool dual)
    {
        var record = new byte[4 + 4 + 28];
        BinaryPrimitives.WriteInt32LittleEndian(record, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), 0x2B464D45);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(8), 0x4001);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(10), (ushort)(dual ? 1 : 0));
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(12), 28);
        return record;
    }

    /// <summary>An EMF of 100 × 100 mm on a device of 1000 × 1000 pixels (10 pixels a millimetre).</summary>
    private sealed class Emf
    {
        private readonly List<byte[]> _records = [];

        public Emf Add(uint type, params int[] values) => Raw(type, Ints(values));

        public Emf AddFloats(uint type, params float[] values)
        {
            var bytes = new byte[values.Length * 4];
            for (var index = 0; index < values.Length; index++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(index * 4), values[index]);
            }

            return Raw(type, bytes);
        }

        public Emf Raw(uint type, byte[] payload)
        {
            var record = new byte[8 + ((payload.Length + 3) & ~3)];
            BinaryPrimitives.WriteUInt32LittleEndian(record, type);
            BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(4), record.Length);
            payload.CopyTo(record, 8);
            _records.Add(record);
            return this;
        }

        public byte[] Build()
        {
            var header = new byte[88];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 1);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 88);
            Ints(0, 0, 999, 999, 0, 0, 10000, 10000).CopyTo(header, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), 0x464D4520);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(44), 0x10000);
            Ints(1000, 1000, 100, 100).CopyTo(header, 72);
            var end = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(end, 14);
            BinaryPrimitives.WriteInt32LittleEndian(end.AsSpan(4), 20);
            BinaryPrimitives.WriteInt32LittleEndian(end.AsSpan(12), 16);
            BinaryPrimitives.WriteInt32LittleEndian(end.AsSpan(16), 20);
            var all = new[] { header }.Concat(_records).Append(end).SelectMany(record => record).ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(all.AsSpan(48), all.Length);
            return all;
        }
    }

    // ---- WMF ----

    private static void TranslatesWmfRecords()
    {
        // Placeable bounds of 1000 × 500 units at 1000 a inch; the window of 2000 × 1000 is mapped onto them.
        var svg = Translate(new Wmf(1000, 500, 1000).Add(0x20B, 0, 0).Add(0x20C, 1000, 2000).Add(0x41B, 100, 200, 0, 0).Build());
        Require((string?)svg.Attribute("width") == "72pt" && (string?)svg.Attribute("height") == "36pt", "WMF: the placeable size.");
        Require((string?)Drawn(svg, "path").Single().Attribute("d") == "M0 0L100 0L100 50L0 50Z", "WMF: the window maps onto the bounds.");

        // Objects take the lowest free slot: a font created after deleting the pen in slot 0 is selected as slot 0.
        svg = Translate(new Wmf(1000, 1000, 1000).Add(0x2FA, 0, 1, 0, 0, 0).Add(0x2FC, 0, 0, 0, 0).Add(0x1F0, 0)
            .Raw(0x2FB, [.. Shorts(-100, 0, 0, 0, 400), 0, 0, 0, 204, 0, 0, 0, 0, .. "Arial\0"u8.ToArray()]).Add(0x12D, 0)
            .Raw(0x521, [.. Shorts(3), 0xCF, 0xF0, 0xE8, 0, .. Shorts(500, 100)]).Build());
        var text = Drawn(svg, "text").Single();
        Require(text.Value == "При" && ((string)text.Attribute("transform")!).EndsWith(" 100 500)", StringComparison.Ordinal),
            $"WMF: TextOut in a Cyrillic font from the reused slot ({text}).");

        // The Symbol font's letters are the Greek ones.
        svg = Translate(new Wmf(1000, 1000, 1000).Raw(0x2FB, [.. Shorts(-100, 0, 0, 0, 400), 0, 0, 0, 2, 0, 0, 0, 0, .. "Symbol\0"u8.ToArray()]).Add(0x12D, 0)
            .Raw(0x521, [.. Shorts(3), (byte)'a', (byte)'b', (byte)'p', 0, .. Shorts(0, 0)]).Build());
        Require(Drawn(svg, "text").Single().Value == "αβπ", "WMF: Symbol letters.");

        // StretchDIB of one pixel.
        svg = Translate(new Wmf(1000, 1000, 1000).Raw(0xF43, [.. Int(0xCC0020), .. Shorts(0, 1, 1, 0, 0, 50, 50, 10, 10), .. BitmapInfo(1, 1, 24), 0, 0, 255, 0]).Build());
        Require((string?)Drawn(svg, "image").Single().Parent!.Attribute("transform") == "matrix(50 0 0 50 10 10)", "WMF: StretchDIB.");

        // A palette selected names the colours of PALETTEINDEX values; SRCAND makes white clear.
        svg = Translate(new Wmf(1000, 1000, 1000).Raw(0xF7, [.. Shorts(0x300, 2), 0, 0, 0, 0, 0x11, 0x22, 0x33, 0]).Add(0x234, 0)
            .Raw(0x2FC, [.. Shorts(0), .. Int(0x01000001), .. Shorts(0)]).Add(0x12D, 1).Add(0x41B, 10, 10, 0, 0)
            .Raw(0xF43, [.. Int(0x8800C6), .. Shorts(0, 1, 2, 0, 0, 50, 50, 10, 10), .. BitmapInfo(2, 1, 24), 255, 255, 255, 0, 0, 0, 0, 0]).Build());
        Require((string?)Drawn(svg, "path").Single().Attribute("fill") == "#112233", "WMF: a palette colour.");
        Require(Png(Drawn(svg, "image").Single())[25] == 6, "WMF: SRCAND draws white clear.");

        // EMF: PolyDraw, SmallTextOut, a DIB pattern brush in its average colour.
        svg = Translate(new Emf().Raw(56, [.. Ints(0, 0, 0, 0, 3, 0, 0, 10, 0, 10, 10), 6, 2, 3, 0])
            .Raw(108, [.. Ints(5, 6, 2, 0x300, 1, 0, 0), (byte)'O', (byte)'K', 0, 0])
            .Raw(94, [.. Ints(4, 0, 32, 40, 72, 8), .. BitmapInfo(2, 1, 24), 0, 0, 0, 255, 255, 255, 0, 0]).Add(37, 4).Add(43, 0, 0, 5, 5).Build());
        Require((string?)Drawn(svg, "path")[0].Attribute("d") == "M0 0L10 0L10 10Z" && Drawn(svg, "path")[0].Attribute("fill")?.Value == "none", "EMF: PolyDraw.");
        Require(Drawn(svg, "text").Single().Value == "OK", "EMF: SmallTextOut.");
        Require((string?)Drawn(svg, "path")[1].Attribute("fill") == "#7f7f7f", "EMF: a pattern brush in its average colour.");

        // Without placeable bounds the first window is the picture, in screen pixels; without a window, what is drawn.
        svg = Translate(new Wmf().Add(0x20B, 0, 0).Add(0x20C, 48, 96).Add(0x41B, 48, 96, 0, 0).Build());
        Require((string?)svg.Attribute("width") == "72pt" && (string?)svg.Attribute("viewBox") == "0 0 96 48", "WMF: the window sizes a plain WMF.");
        svg = Translate(new Wmf().Add(0x41B, 30, 40, 10, 20).Build());
        Require((string?)svg.Attribute("viewBox") == "20 10 20 20", $"WMF: what is drawn sizes a plain WMF without a window ({svg.Attribute("viewBox")}).");
        var refused = false;
        try
        {
            ImageConversion.ToSvg(new Wmf().Add(0x102, 1).Build());
        }
        catch (ImageException)
        {
            refused = true;
        }

        Require(refused, "WMF: a plain WMF that draws nothing has no size.");
    }

    private static byte[] Shorts(params short[] values)
    {
        var bytes = new byte[values.Length * 2];
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(index * 2), values[index]);
        }

        return bytes;
    }

    /// <summary>A WMF, placeable with bounds (0, 0, width, height) when a size is given.</summary>
    private sealed class Wmf(short width = 0, short height = 0, short unitsPerInch = 0)
    {
        private readonly List<byte[]> _records = [];

        /// <summary>Parameters as the records store them (often in reverse order: y before x).</summary>
        public Wmf Add(int function, params short[] values) => Raw(function, Shorts(values));

        public Wmf Raw(int function, byte[] parameters)
        {
            var record = new byte[6 + ((parameters.Length + 1) & ~1)];
            BinaryPrimitives.WriteInt32LittleEndian(record, record.Length / 2);
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), (ushort)function);
            parameters.CopyTo(record, 6);
            _records.Add(record);
            return this;
        }

        public byte[] Build()
        {
            var output = new List<byte>();
            if (width > 0)
            {
                var placeable = new byte[22];
                BinaryPrimitives.WriteUInt32LittleEndian(placeable, 0x9AC6CDD7);
                BinaryPrimitives.WriteInt16LittleEndian(placeable.AsSpan(10), width);
                BinaryPrimitives.WriteInt16LittleEndian(placeable.AsSpan(12), height);
                BinaryPrimitives.WriteInt16LittleEndian(placeable.AsSpan(14), unitsPerInch);
                output.AddRange(placeable);
            }

            var body = _records.SelectMany(record => record).Concat(new byte[] { 3, 0, 0, 0, 0, 0 }).ToArray();
            var header = new byte[18];
            BinaryPrimitives.WriteUInt16LittleEndian(header, 1);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), 9);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 0x300);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(6), (18 + body.Length) / 2);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), 8);
            output.AddRange(header);
            output.AddRange(body);
            return output.ToArray();
        }
    }

    // ---- readers and the PDF ----

    private static readonly byte[] Png1x1 = ImageConversion.ToPng(new byte[] { (byte)'B', (byte)'M', 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0 }
        .Concat(BitmapInfo(1, 1, 24)).Concat(new byte[] { 0, 0, 255, 0 }).ToArray());

    private static PortableDocument Document(params Block[] blocks) => new(new DocumentMetadata(), new Section(blocks));

    /// <summary>A package written by Reglet with the bytes and name of one part swapped, and the references to its name changed.</summary>
    private static byte[] SwapPart(byte[] package, Func<string, bool> isPart, string newName, byte[] newBytes)
    {
        using var input = new ZipArchive(new MemoryStream(package));
        var oldName = input.Entries.Single(entry => isPart(entry.FullName)).FullName;
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in input.Entries)
            {
                using var source = entry.Open();
                using var buffer = new MemoryStream();
                source.CopyTo(buffer);
                var bytes = buffer.ToArray();
                if (entry.FullName == oldName)
                {
                    bytes = newBytes;
                }
                else if (entry.FullName.EndsWith(".xml", StringComparison.Ordinal) || entry.FullName.EndsWith(".rels", StringComparison.Ordinal))
                {
                    bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes)
                        .Replace(oldName, newName, StringComparison.Ordinal)
                        .Replace(Path.GetFileName(oldName), Path.GetFileName(newName), StringComparison.Ordinal));
                }

                var created = zip.CreateEntry(entry.FullName == oldName ? newName : entry.FullName);
                using var target = created.Open();
                target.Write(bytes);
            }
        }

        return output.ToArray();
    }

    private static byte[] Write(IDocumentWriter writer, PortableDocument document, List<string>? warnings = null)
    {
        using var buffer = new MemoryStream();
        var result = writer.WriteAsync(document, buffer).GetAwaiter().GetResult();
        warnings?.AddRange(result.Warnings.Select(warning => warning.Message));
        return buffer.ToArray();
    }

    private static void ReadersTranslateMetafiles()
    {
        var emf = File.ReadAllBytes(Path.Combine(Fixtures, "shapes.emf"));
        var wmf = File.ReadAllBytes(Path.Combine(Fixtures, "shapes.wmf"));

        // DOCX: a picture part named .emf; the preview of an embedded object as WMF.
        var docx = Write(new DocxDocumentWriter(), Document(new ImageBlock(Png1x1, ImageMediaType.Png) { Width = Length.FromPoints(100), Height = Length.FromPoints(75) }));
        docx = SwapPart(docx, name => name.StartsWith("word/media/", StringComparison.Ordinal), "word/media/picture.emf", emf);
        var read = new DocxDocumentReader().Read(new MemoryStream(docx));
        var picture = read.Document.Sections[0].Blocks.OfType<ImageBlock>().Single();
        Require(picture.MediaType == ImageMediaType.Svg && picture.Width == Length.FromPoints(100), "DOCX: an EMF picture is read as SVG at its size.");
        Require(read.Warnings.Count == 0, $"DOCX: no warnings ({string.Join(" | ", read.Warnings.Select(warning => warning.Message))}).");

        var ole = new EmbeddedObject(new byte[] { 1, 2, 3 }, EmbeddedObjectKind.OleStorage, Length.FromPoints(100), Length.FromPoints(75))
        {
            ProgId = "Excel.Sheet.12",
            Preview = new ImageBlock(Png1x1, ImageMediaType.Png),
        };
        docx = SwapPart(Write(new DocxDocumentWriter(), Document(ole)), name => name.StartsWith("word/media/object", StringComparison.Ordinal), "word/media/image1.wmf", wmf);
        var embedded = new DocxDocumentReader().Read(new MemoryStream(docx)).Document.Sections[0].Blocks.OfType<EmbeddedObject>().Single();
        Require(embedded.Preview?.MediaType == ImageMediaType.Svg, "DOCX: a WMF preview of an embedded object is read as SVG.");
        var warnings = new List<string>();
        Write(new DocxDocumentWriter(), Document(embedded), warnings);
        Require(warnings.Any(warning => warning.Contains("placeholder", StringComparison.Ordinal)), "DOCX: an SVG preview is written as a placeholder.");
        warnings.Clear();
        var odtWithPreview = Write(new OdtDocumentWriter(), Document(embedded), warnings);
        var reread = new OdtDocumentReader().Read(new MemoryStream(odtWithPreview)).Document.Sections[0].Blocks.OfType<EmbeddedObject>().Single();
        Require(reread.Preview?.MediaType == ImageMediaType.Svg, "ODT: an SVG preview is written and read back.");

        // ODT: a picture part named .wmf.
        var odt = Write(new OdtDocumentWriter(), Document(new ImageBlock(Png1x1, ImageMediaType.Png) { Width = Length.FromPoints(100), Height = Length.FromPoints(75) }));
        odt = SwapPart(odt, name => name.StartsWith("Pictures/", StringComparison.Ordinal), "Pictures/picture.wmf", wmf);
        Require(new OdtDocumentReader().Read(new MemoryStream(odt)).Document.Sections[0].Blocks.OfType<ImageBlock>().Single().MediaType == ImageMediaType.Svg,
            "ODT: a WMF picture is read as SVG.");

        // RTF: \emfblip and a plain \wmetafile8, sized by \picwgoal and \pichgoal.
        var plainWmf = new Wmf().Add(0x20B, 0, 0).Add(0x20C, 100, 200).Add(0x41B, 50, 100, 0, 0).Build();
        var rtf = "{\\rtf1\\ansi{\\pict\\emfblip\\picwgoal2000\\pichgoal1500 " + Convert.ToHexString(emf) + "}\\par{\\pict\\wmetafile8\\picwgoal1440\\pichgoal720 "
            + Convert.ToHexString(plainWmf) + "}\\par}";
        read = new RtfDocumentReader().Read(new MemoryStream(Encoding.ASCII.GetBytes(rtf)));
        var images = read.Document.Sections[0].Blocks.OfType<Paragraph>().SelectMany(paragraph => paragraph.Inlines).OfType<InlineImage>().ToList();
        Require(images.Count == 2 && images.All(image => image.Image.MediaType == ImageMediaType.Svg) && images[0].Image.Width == Length.FromPoints(100)
            && images[1].Image.Height == Length.FromPoints(36), "RTF: EMF and WMF pictures are read as SVG at their goal size.");
        Require(read.Warnings.Count == 0, $"RTF: no warnings ({string.Join(" | ", read.Warnings.Select(warning => warning.Message))}).");

        // A file that only claims to be a metafile is reported, not taken as SVG.
        docx = Write(new DocxDocumentWriter(), Document(new ImageBlock(Png1x1, ImageMediaType.Png)));
        docx = SwapPart(docx, name => name.StartsWith("word/media/", StringComparison.Ordinal), "word/media/broken.emf", "not a metafile"u8.ToArray());
        read = new DocxDocumentReader().Read(new MemoryStream(docx));
        Require(!read.Document.Sections[0].Blocks.OfType<ImageBlock>().Any() && read.Warnings.Any(), "DOCX: a part named .emf that is none is reported.");
    }

    private static void PdfDrawsMetafilesAsVectors()
    {
        var svg = ImageConversion.ToSvg(File.ReadAllBytes(Path.Combine(Fixtures, "shapes.emf")));
        var document = Document(
            new ImageBlock(svg, ImageMediaType.Svg),
            new Paragraph([new TextRun("Inline "), new InlineImage(svg, ImageMediaType.Svg, Length.FromPoints(60), Length.FromPoints(45)), new TextRun(" picture.")]));
        var warnings = new List<string>();
        var pdf = Write(new PdfDocumentWriter(), document, warnings);
        Require(warnings.Count == 0, $"PDF: no warnings ({string.Join(" | ", warnings)}).");
        var content = PdfStreams.Decompress(pdf);
        Require(!content.Contains("/Subtype /Image", StringComparison.Ordinal) && !content.Contains("/Subtype/Image", StringComparison.Ordinal),
            "PDF: the pictures are vectors, not images.");
        Require(content.Split(" c\n").Length > 20, "PDF: the curves are drawn.");
    }

    private static void RejectsDamagedAndHostileFiles()
    {
        // A record of more than a million points is left out: the size limit is only checked after a record.
        var auditWarnings = new List<string>();
        var tooMany = Translate(new Emf().Raw(87, [.. new byte[16], .. Int(1_000_001), .. new byte[4 * 1_000_001]]).Add(43, 0, 0, 10, 10).Build(), auditWarnings);
        Require(tooMany.ToString().Length < 10_000 && auditWarnings.Contains("damaged records are left out"), "A polyline of over a million points is left out: " + string.Join(" | ", auditWarnings));

        // Records of unknown types give one warning, without the type the file names.
        auditWarnings.Clear();
        Translate(new Emf().Raw(1000, []).Raw(1001, []).Add(43, 0, 0, 10, 10).Build(), auditWarnings);
        Require(auditWarnings.SequenceEqual(["EMF records of an unknown type are left out"]), "Unknown record types give one warning: " + string.Join(" | ", auditWarnings));

        // Damaged copies of the fixtures and of hand-built pictures: an SVG or an image error, nothing else.
        var random = new Random(53);
        var originals = Directory.GetFiles(Fixtures).Where(path => !path.EndsWith(".svg", StringComparison.Ordinal)).Select(File.ReadAllBytes).ToList();
        originals.Add(new Emf().Raw(81, StretchDiBits(0, 0, 0, 0, 2, 1, 0, 0, 20, 10, BitmapInfo(2, 1, 24), [0, 0, 255, 255, 0, 0, 0, 0])).Add(75, 48, 1, 32, 1, 1, 16, 0, 0, 5, 5, 0, 0, 5, 5).Build());
        originals.Add(new Wmf(100, 100, 100).Raw(0xF43, [.. Int(0xCC0020), .. Shorts(0, 1, 1, 0, 0, 50, 50, 10, 10), .. BitmapInfo(1, 1, 24), 0, 0, 255, 0]).Build());
        foreach (var original in originals)
        {
            for (var i = 0; i < 300; i++)
            {
                var bytes = (byte[])original.Clone();
                for (var change = 0; change < 1 + random.Next(8); change++)
                {
                    bytes[random.Next(Math.Min(bytes.Length - 1, 40), bytes.Length)] = (byte)random.Next(256);
                }

                if (random.Next(4) == 0)
                {
                    bytes = bytes[..random.Next(Math.Min(bytes.Length - 1, 60), bytes.Length)];
                }

                try
                {
                    XDocument.Parse(Encoding.UTF8.GetString(ImageConversion.ToSvg(bytes)));
                }
                catch (ImageException)
                {
                }
            }
        }

        // Hostile: a bitmap beyond the pixel limit, deep SaveDC, many clips, a huge point count; refused or bounded at once.
        var hostile = new List<byte[]>
        {
            new Emf().Raw(81, StretchDiBits(0, 0, 0, 0, 60_000, 60_000, 0, 0, 10, 10, BitmapInfo(60_000, 60_000, 24), [])).Build(),
            Enumerable.Range(0, 5000).Aggregate(new Emf(), (emf, _) => emf.Add(33)).Add(43, 0, 0, 1, 1).Build(),
            Enumerable.Range(0, 2000).Aggregate(new Emf(), (emf, index) => emf.Add(30, 0, 0, 1000 - index % 900, 1000)).Add(43, 0, 0, 1, 1).Build(),
            new Emf().Add(3, 0, 0, 0, 0, int.MaxValue).Add(8, 0, 0, 0, 0, int.MaxValue, int.MaxValue).Build(),
        };
        foreach (var bytes in hostile)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var warnings = new List<string>();
            try
            {
                var svg = ImageConversion.ToSvg(bytes, warnings);
                Require(svg.Length < 1_000_000, "A hostile picture stays small.");
            }
            catch (ImageException)
            {
            }

            Require(watch.Elapsed < TimeSpan.FromSeconds(2) && warnings.Count > 0, $"A hostile picture is bounded and reported ({string.Join(" | ", warnings)}).");
        }

        // Values that overflow or records too short are damage: reported, never another exception.
        var damaged = new[]
        {
            new Emf().Raw(108, Ints(5, 6, 0x40000000, 0x100, 1, 0, 0)).Add(43, 0, 0, 1, 1).Build(),
            new Emf().Raw(81, StretchDiBits(0, 0, 0, 0, 2, int.MinValue, 0, 0, 20, 10, BitmapInfo(2, 1, 24), [0, 0, 255, 255, 0, 0, 0, 0])).Add(43, 0, 0, 1, 1).Build(),
            new Wmf(100, 100, 100).Add(0x2FB, 10, 0, 0, 0, 400).Add(0x41B, 10, 10, 0, 0).Build(),
        };
        foreach (var bytes in damaged)
        {
            var warnings = new List<string>();
            ImageConversion.ToSvg(bytes, warnings);
            Require(warnings.Any(warning => warning.Contains("damaged", StringComparison.Ordinal)), $"Damaged values are reported ({string.Join(" | ", warnings)}).");
        }

        // Long text placed a character at a time, and a full WMF object table filled again and again, stay linear.
        const int characters = 30_000;
        var longText = Shorts(0, 0, characters, 0).Concat(Enumerable.Repeat((byte)'a', characters)).Concat(Shorts([.. Enumerable.Repeat((short)-1, characters)])).ToArray();
        var wmf = new Wmf(1000, 1000, 1000);
        for (var index = 0; index < 3; index++)
        {
            wmf.Raw(0xA32, longText);
        }

        var full = new Wmf(1000, 1000, 1000);
        for (var index = 0; index < ushort.MaxValue + 200_000; index++)
        {
            full.Add(0x2FC, 0, 0, 0, 0);
        }

        foreach (var bytes in new[] { wmf.Build(), full.Build() })
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                ImageConversion.ToSvg(bytes);
            }
            catch (ImageException)
            {
            }

            Require(watch.Elapsed < TimeSpan.FromSeconds(3), $"Long text and a full object table take linear time ({watch.Elapsed}).");
        }

        // An open path counts against the image size limit too.
        var path = new Emf().Add(59);
        for (var index = 0; index < 200_000; index++)
        {
            path.Add(42, 0, 0, 100_000 + index, 100_000);
        }

        var pathRefused = false;
        try
        {
            ImageConversion.ToSvg(path.Build());
        }
        catch (ImageException)
        {
            pathRefused = true;
        }

        Require(pathRefused, "An open path beyond the image size limit is refused.");

        // A picture whose translation outgrows the image size limit is refused.
        var many = new Emf();
        for (var index = 0; index < 400_000; index++)
        {
            many.Add(42, 0, 0, 100_000 + index, 100_000);
        }

        var tooLarge = false;
        try
        {
            ImageConversion.ToSvg(many.Build());
        }
        catch (ImageException)
        {
            tooLarge = true;
        }

        Require(tooLarge, "A translation beyond the image size limit is refused.");
    }
}
