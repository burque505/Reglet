namespace Reglet;

/// <summary>
/// Images (ADR-0053 phase 7c): image XObjects and inline images in every colour space and bit depth, stencil masks,
/// colour-key, explicit and soft masks. They are scaled and placed as poppler's Splash does, so pages match what it
/// draws: hard pixel edges from the floor of each corner to one past the floor of the other, box averages where an
/// image shrinks, repeated samples where it grows four times or more, bilinear between, and a rotated image scaled to
/// its bounding box and then sampled at each pixel centre.
/// </summary>
internal sealed partial class PdfPagePainter
{
    /// <summary>The pixels one image may have (a page scanned at 600 dpi has 35 million).</summary>
    private const long MaxImageSamples = 50_000_000;

    /// <summary>The samples (pixels times components) a JPEG may have: its coefficients take two bytes each.</summary>
    private const long MaxJpegSamples = 128_000_000;

    /// <summary>The samples a JPEG 2000 image may have: it takes some 12 bytes each while it is decoded.</summary>
    private const long MaxJpxSamples = 64_000_000;

    /// <summary>The longest side of the box a rotated image is scaled to before it is sampled straight from its source.</summary>
    private const int MaxScaledSide = 65_536;

    /// <summary>The bytes of decoded images one page keeps for images it shows again.</summary>
    private const long MaxImageCacheBytes = 256L * 1024 * 1024;

    /// <summary>Above this a rotated image is not scaled first but sampled straight from the source.</summary>
    private const long MaxScaledSamples = 64L * 1024 * 1024;

    private readonly Dictionary<PdfDictionary, ImageSource?> _images = new(ReferenceEqualityComparer.Instance);
    private long _imageBytes;

    /// <summary>An image's samples as RGB (null for a stencil mask, which paints the fill colour) and alpha.</summary>
    private sealed record ImageSource(int Width, int Height, byte[]? Rgb, byte[]? Alpha, bool Smooth)
    {
        public long Bytes => (Rgb?.LongLength ?? 0) + (Alpha?.LongLength ?? 0);
    }

    private void DrawImageXObject(PdfStreamValue stream, PdfDictionary? resources)
        => DrawImage(stream.Dictionary, stream.Raw, resources, stream.Dictionary);

    /// <summary>BI … ID … EI: the dictionary with its abbreviations spelled out, the data up to EI.</summary>
    private void DrawInlineImage(byte[] content, PdfObjectParser parser, PdfDictionary? resources)
    {
        var dictionaryStart = parser.Position;
        var id = FindOperator(content, (byte)'I', (byte)'D', dictionaryStart);
        if (id < 0)
        {
            parser.ResetTo(content.Length);
            return;
        }

        var entries = new Dictionary<string, PdfValue>();
        var reader = new PdfObjectParser(new PdfLexer(content.AsSpan(dictionaryStart, id - dictionaryStart).ToArray()));
        while (entries.Count < 64 && reader.Peek(0).Kind == PdfTokenKind.Name)
        {
            var key = ((PdfName)reader.ParseValue()).Name;
            if (reader.Peek(0).Kind is PdfTokenKind.EndOfFile or PdfTokenKind.Keyword)
            {
                break;
            }

            entries[Abbreviated(key)] = reader.ParseValue();
        }

        var image = new PdfDictionary(entries);

        // One white-space byte follows ID. Unfiltered data has a known length; filtered data runs to EI.
        var start = Math.Min(id + 3, content.Length);
        var searchFrom = start;
        if (image.Get("Filter") is null && UnfilteredLength(image, resources) is { } length && length <= content.Length - start)
        {
            searchFrom = start + (int)length;
        }

        var end = FindOperator(content, (byte)'E', (byte)'I', searchFrom);
        var dataEnd = end < 0 ? content.Length : end;
        parser.ResetTo(end < 0 ? content.Length : end + 2);
        DrawImage(image, content.AsSpan(start, Math.Max(dataEnd - start, 0)).ToArray(), resources, cacheKey: null);
    }

    private static string Abbreviated(string key) => key switch
    {
        "BPC" => "BitsPerComponent",
        "CS" => "ColorSpace",
        "D" => "Decode",
        "DP" => "DecodeParms",
        "F" => "Filter",
        "H" => "Height",
        "IM" => "ImageMask",
        "I" => "Interpolate",
        "W" => "Width",
        "L" => "Length",
        _ => key,
    };

    private long? UnfilteredLength(PdfDictionary image, PdfDictionary? resources)
    {
        var width = _file.Integer(image.Get("Width")) ?? 0;
        var height = _file.Integer(image.Get("Height")) ?? 0;
        if (width < 1 || height < 1 || width > MaxImageSamples || height > MaxImageSamples)
        {
            return null;
        }

        var stencil = _file.Resolve(image.Get("ImageMask")) is PdfBoolean { Value: true };
        var bits = stencil ? 1 : _file.Integer(image.Get("BitsPerComponent")) ?? 8;
        var components = stencil ? 1 : ImageSpace(image.Get("ColorSpace"), resources) is { } space ? (space.Kind == "Indexed" ? 1 : space.Components) : 1;
        return height * ((width * components * Math.Clamp(bits, 1, 16) + 7) / 8);
    }

    /// <summary>A two-letter operator delimited by white space (or the content's end).</summary>
    private static int FindOperator(byte[] content, byte first, byte second, int start)
    {
        for (var index = Math.Max(start, 0); index + 1 < content.Length; index++)
        {
            if (content[index] == first && content[index + 1] == second
                && (index == 0 || IsWhite(content[index - 1]))
                && (index + 2 >= content.Length || IsWhite(content[index + 2])))
            {
                return index;
            }
        }

        return -1;

        static bool IsWhite(byte value) => value is 0 or 9 or 10 or 12 or 13 or 32;
    }

    private void DrawImage(PdfDictionary image, byte[] raw, PdfDictionary? resources, PdfDictionary? cacheKey)
    {
        if (!Invertible(_state.Ctm))
        {
            return;
        }

        ImageSource? source;
        if (cacheKey is not null && _images.TryGetValue(cacheKey, out var cached))
        {
            source = cached;
        }
        else
        {
            source = ReadImage(image, raw, resources, masks: true);
            if (cacheKey is not null && _imageBytes + (source?.Bytes ?? 0) <= MaxImageCacheBytes)
            {
                _images[cacheKey] = source;
                _imageBytes += source?.Bytes ?? 0;
            }
        }

        if (source is null || _stopped)
        {
            return;
        }

        // A stencil mask paints the fill colour, or the fill's pattern.
        (double R, double G, double B)? color = null;
        PixelSource? pattern = null;
        if (source.Rgb is null)
        {
            if (_state.FillSpace.NonMarking)
            {
                return;
            }

            if (_state.FillColor is { } fill)
            {
                color = fill;
            }
            else if (UnitSquare() is not { } square || (pattern = PatternSource(fill: true, square)) is null)
            {
                return;
            }
            else
            {
                color = (0, 0, 0);
            }
        }

        if (pattern is null && Native)
        {
            Spend(source.Width + source.Height);
            Flush();
            _vector!.Image(source.Width, source.Height, source.Rgb, source.Alpha, color, _state.Ctm, _state.FillAlpha, _state.VectorClip);
            return;
        }

        var interpolate = _file.Resolve(image.Get("Interpolate")) is PdfBoolean { Value: true };
        _stencilPattern = pattern;
        try
        {
            Place(source, color, interpolate);
        }
        finally
        {
            _stencilPattern = null;
        }
    }

    /// <summary>The image's unit square on the device, cut by the clip's box (poppler clips a stencil's pattern to it).</summary>
    private (double X0, double Y0, double X1, double Y1)? UnitSquare()
    {
        var ctm = _state.Ctm;
        (double X, double Y)[] corners = [ctm.Apply(0, 0), ctm.Apply(1, 0), ctm.Apply(0, 1), ctm.Apply(1, 1)];
        return ClipBounds((corners.Min(point => point.X), corners.Min(point => point.Y), corners.Max(point => point.X), corners.Max(point => point.Y)));
    }

    /// <summary>The pattern a stencil mask being drawn paints with, if its fill is one.</summary>
    private PixelSource? _stencilPattern;

    private ColorSpace? ImageSpace(PdfValue? value, PdfDictionary? resources)
        => value is null ? null : _file.Resolve(value) is PdfName name ? Space(name.Name, resources) : Space(value, resources, 0);

    /// <summary>An image's samples as RGB and alpha, or null (with a warning) when it cannot be drawn.</summary>
    private ImageSource? ReadImage(PdfDictionary image, byte[] raw, PdfDictionary? resources, bool masks)
    {
        var width = _file.Integer(image.Get("Width")) ?? 0;
        var height = _file.Integer(image.Get("Height")) ?? 0;
        if (width < 1 || height < 1)
        {
            return null;
        }

        // Each side on its own first: their product could overflow.
        if (width > MaxImageSamples || height > MaxImageSamples || width * height > MaxImageSamples)
        {
            _warn("PDF raster: images of more than 50 million pixels are left out.");
            return null;
        }

        var (w, h) = ((int)width, (int)height);
        Spend((long)w * h);
        var stencil = _file.Resolve(image.Get("ImageMask")) is PdfBoolean { Value: true };
        var space = stencil ? null : ImageSpace(image.Get("ColorSpace"), resources);
        if (space?.Kind == "Pattern")
        {
            space = ColorSpace.Gray;
        }

        // The filters up to the image filter; JPEG, JPEG 2000, JBIG2 and fax images are decoded here.
        byte[] data;
        byte[]? jpxAlpha = null;
        var bits = stencil ? 1 : (int)(_file.Integer(image.Get("BitsPerComponent")) ?? 8);
        try
        {
            var filters = PdfFile.BuildFilters(image);
            var imageFilter = filters.ToList().FindIndex(filter => filter.Name is "DCTDecode" or "DCT" or "JPXDecode" or "JBIG2Decode" or "CCITTFaxDecode" or "CCF");
            data = PdfStreamFilters.Decode(raw, imageFilter < 0 ? filters : filters.Take(imageFilter).ToList());
            Spend(data.Length);
            switch (imageFilter < 0 ? null : filters[imageFilter].Name)
            {
                case "JPXDecode":
                    // Decoded as OpenJPEG does it for poppler: the palette applied unless the colour space is Indexed.
                    var indexed = space?.Kind == "Indexed";
                    var jpx = JpxDecoder.Decode(data, !indexed, MaxJpxSamples, Math.Max(0, MaxWork - _root._work), out var jpxWork, out var jpxExceeded);
                    Spend(jpxWork);
                    var picture = jpx ?? throw new ImageException(jpxExceeded ? "JPEG 2000: the image exceeds a limit." : "JPEG 2000: the image is damaged.");
                    if ((long)picture.Components[0].Width * picture.Components[0].Height > MaxImageSamples)
                    {
                        _warn("PDF raster: images of more than 50 million pixels are left out.");
                        return null;
                    }

                    var withAlpha = (_file.Integer(image.Get("SMaskInData")) ?? 0) != 0;
                    (data, w, h, var count, jpxAlpha) = JpxSamples(picture, indexed, withAlpha);
                    Spend(2L * data.Length);
                    bits = 8;
                    if (!stencil && (space is null || (!indexed && space.Components != count)))
                    {
                        space = count switch { 1 => ColorSpace.Gray, 3 => ColorSpace.Rgb, _ => ColorSpace.Cmyk };
                    }

                    break;
                case "JBIG2Decode":
                    // Global segments shared by the images of a document come in their own stream.
                    var globals = _file.Resolve(filters[imageFilter].Params?.Get("JBIG2Globals")) is PdfStreamValue shared ? Decoded(shared) : null;
                    var jbig2 = Jbig2Decoder.Decode(data, globals, w, h, MaxImageSamples, Math.Max(0, MaxWork - _root._work), out var jbig2Work);
                    Spend(jbig2Work);
                    data = jbig2 ?? throw new ImageException("JBIG2: the image exceeds a limit.");
                    bits = 1;
                    break;
                case "CCITTFaxDecode" or "CCF":
                    var parameters = filters[imageFilter].Params;
                    int Parameter(string key, long fallback) => (int)Math.Clamp(_file.Integer(parameters?.Get(key)) ?? fallback, int.MinValue / 2, int.MaxValue / 2);
                    bool Flag(string key, bool fallback) => _file.Resolve(parameters?.Get(key)) is PdfBoolean flag ? flag.Value : fallback;
                    // Decoded at its own width (the rows run on from there) and cut or widened to the image's; rows the
                    // data does not reach stay white. Each pixel may take a few codes.
                    var columns = Parameter("Columns", 1728);
                    if (columns < 1 || (long)columns * h > 2 * MaxImageSamples)
                    {
                        throw new ImageException("CCITT: the row width is out of range.");
                    }

                    var blackIs1 = Flag("BlackIs1", false);
                    var fax = CcittDecoder.Decode(data, Parameter("K", 0), columns, h, Flag("EndOfLine", false), Flag("EncodedByteAlign", false), blackIs1);
                    Spend(fax.Length * 32L);
                    data = columns == w ? fax : Repacked(fax, columns, h, w, blackIs1);
                    bits = 1;
                    break;
                case "DCTDecode" or "DCT":
                    var transform = _file.Integer(filters[imageFilter].Params?.Get("ColorTransform"));
                    var jpeg = JpegDecoder.Decode(data, transform is { } value ? (int)value : null, MaxJpegSamples, MaxImageSamples);
                    Spend(2L * jpeg.Samples.Length);
                    data = jpeg.Samples;
                    bits = 8;
                    if (!stencil && (space is null || (space.Kind != "Indexed" && space.Components != jpeg.Components)))
                    {
                        space = jpeg.Components switch { 1 => ColorSpace.Gray, 3 => ColorSpace.Rgb, _ => ColorSpace.Cmyk };
                    }

                    // The JPEG's own size counts (the dictionary's may be wrong); the decoder kept it within the limit.
                    (w, h) = (jpeg.Width, jpeg.Height);

                    break;
            }
        }
        catch (Exception exception) when (exception is DocumentValidationException or UnsupportedFeatureException or ImageException)
        {
            _warn("PDF raster: an image that cannot be decoded is left out.");
            return null;
        }

        space ??= ColorSpace.Gray;
        if (bits is not (1 or 2 or 4 or 8 or 16))
        {
            _warn("PDF raster: an image that cannot be decoded is left out.");
            return null;
        }

        var components = stencil || space.Kind == "Indexed" ? 1 : space.Components;
        var samples = new ImageSamples(data, w, components, bits);
        var decode = Numbers(image.Get("Decode"), 2 * components);
        var pixels = w * h;

        if (stencil)
        {
            // Samples of 0 paint the fill colour, of 1 not (the other way round with Decode [1 0]).
            var inverted = decode is not null && decode[0] > decode[1];
            var stencilAlpha = new byte[pixels];
            for (var y = 0; y < h; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    stencilAlpha[y * w + x] = (samples.Get(x, y, 0) == 0) != inverted ? (byte)255 : (byte)0;
                }
            }

            return new ImageSource(w, h, null, stencilAlpha, Smooth: false);
        }

        var rgb = ToRgbSamples(samples, h, space, decode);
        byte[]? alpha = null;
        if (masks)
        {
            alpha = SoftMask(image, w, h, rgb, space, resources) ?? jpxAlpha ?? ExplicitMask(image, samples, w, h, components, resources);
        }

        return new ImageSource(w, h, rgb, alpha, Smooth: true);
    }

    /// <summary>
    /// A JPEG 2000 image as poppler reads it (JPXStream): 8 bits a component, more bits rounded down by their top bits
    /// (OpenJPEG's <c>adjustComp</c>), fewer shifted up, signed ones offset by half the first component's range, palette
    /// indices as they are. A fourth component of an sRGB or sYCC image, the second of two and the last of more than four
    /// is alpha, which poppler's Splash drops; with <c>/SMaskInData</c> it is the soft mask here. Unlike poppler,
    /// components of a smaller size are spread over the first's (poppler draws no image) and sYCC is converted to RGB.
    /// </summary>
    private static (byte[] Data, int Width, int Height, int Components, byte[]? Alpha) JpxSamples(JpxImage image, bool indexed, bool withAlpha)
    {
        var components = image.Components;
        var first = components[0];
        var hasAlpha = (image.ColorSpace is 16 or 18 && components.Length == 4) || components.Length == 2 || components.Length > 4;
        var count = hasAlpha ? components.Length switch { 2 => 1, 4 => 3, _ => 4 } : components.Length;
        if (count == 3 && image.ColorSpace == 18 && !indexed)
        {
            components = [.. Sycc(components), .. components[3..]];
        }

        var (width, height) = (first.Width, first.Height);
        int Sample(JpxComponent component, int x, int y)
        {
            // The component's sample over this pixel of the first, when it is smaller.
            var cx = component.Width == width ? x : Math.Min((int)((long)x * first.Dx / component.Dx), component.Width - 1);
            var cy = component.Height == height ? y : Math.Min((int)((long)y * first.Dy / component.Dy), component.Height - 1);
            var value = component.Data[cy * component.Width + cx];
            if (!indexed)
            {
                value += component.Signed ? 1 << (first.Precision - 1) : 0;
                if (component.Precision > 8)
                {
                    var adjust = component.Precision - 8;
                    value = (value >> adjust) + (value >> (adjust - 1)) % 2;
                }
                else if (component.Precision < 8)
                {
                    value <<= 8 - component.Precision;
                }
            }

            return Math.Min(value, 255);
        }

        var data = new byte[(long)width * height * count];
        var alpha = hasAlpha && withAlpha ? new byte[(long)width * height] : null;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = (long)y * width + x;
                for (var component = 0; component < count; component++)
                {
                    data[pixel * count + component] = unchecked((byte)Sample(components[component], x, y));
                }

                if (alpha is not null)
                {
                    alpha[pixel] = unchecked((byte)Sample(components[^1], x, y));
                }
            }
        }

        return (data, width, height, count, alpha);
    }

    /// <summary>sYCC converted to RGB as OpenJPEG's tools convert it (colour.c, without upsampling).</summary>
    private static JpxComponent[] Sycc(JpxComponent[] components)
    {
        var (luma, blue, red) = (components[0], components[1], components[2]);
        var offset = 1 << (luma.Precision - 1);
        var top = (1 << luma.Precision) - 1;
        var (r, g, b) = (new int[luma.Data.Length], new int[luma.Data.Length], new int[luma.Data.Length]);
        for (var y = 0; y < luma.Height; y++)
        {
            for (var x = 0; x < luma.Width; x++)
            {
                var index = y * luma.Width + x;
                var cb = blue.Data[Math.Min(y * luma.Dy / blue.Dy, blue.Height - 1) * blue.Width + Math.Min(x * luma.Dx / blue.Dx, blue.Width - 1)] - offset;
                var cr = red.Data[Math.Min(y * luma.Dy / red.Dy, red.Height - 1) * red.Width + Math.Min(x * luma.Dx / red.Dx, red.Width - 1)] - offset;
                var value = luma.Data[index];
                r[index] = Math.Clamp(value + (int)(1.402f * cr), 0, top);
                g[index] = Math.Clamp(value - (int)(0.344f * cb + 0.714f * cr), 0, top);
                b[index] = Math.Clamp(value + (int)(1.772f * cb), 0, top);
            }
        }

        return
        [
            new JpxComponent(luma.Width, luma.Height, luma.Dx, luma.Dy, luma.Precision, false, r),
            new JpxComponent(luma.Width, luma.Height, luma.Dx, luma.Dy, luma.Precision, false, g),
            new JpxComponent(luma.Width, luma.Height, luma.Dx, luma.Dy, luma.Precision, false, b),
        ];
    }

    /// <summary>The samples of an image's data: rows of whole bytes, components interleaved, 1 to 16 bits each.</summary>
    private readonly struct ImageSamples(byte[] data, int width, int components, int bits)
    {
        public readonly int Width = width;
        public readonly int Bits = bits;

        // 16-bit samples count by their high byte, as poppler reads them.
        public readonly int Max = bits == 16 ? 255 : (1 << bits) - 1;
        private readonly long _rowBytes = ((long)width * components * bits + 7) / 8;

        /// <summary>A sample; data cut short reads as 0.</summary>
        public int Get(int x, int y, int component)
        {
            var index = (long)x * components + component;
            var row = y * _rowBytes;
            switch (Bits)
            {
                case 8:
                    return At(row + index);
                case 16:
                    return At(row + 2 * index);
                default:
                    var bit = index * Bits;
                    return At(row + bit / 8) >> (int)(8 - Bits - bit % 8) & Max;
            }
        }

        private int At(long at) => at < data.LongLength ? data[at] : 0;
    }

    private byte[] ToRgbSamples(ImageSamples samples, int height, ColorSpace space, double[]? decode)
    {
        var components = space.Kind == "Indexed" ? 1 : space.Components;
        var w = samples.Width;
        var rgb = new byte[(long)w * height * 3];
        var max = samples.Max;
        double Decoded(int raw, int component)
        {
            if (decode is not null)
            {
                return decode[2 * component] + raw * (decode[2 * component + 1] - decode[2 * component]) / max;
            }

            return space.Kind switch
            {
                "Indexed" => raw,
                "Lab" => DefaultRange(space, component) is var (low, range) ? low + raw * range / max : 0,
                _ => raw / (double)max,
            };
        }

        // One component: a table of every sample value (Indexed, grey, spot colours), unless the image has fewer pixels.
        if (components == 1 && (long)w * height > max)
        {
            var table = new byte[(max + 1) * 3];
            var value = new double[1];
            for (var raw = 0; raw <= max; raw++)
            {
                value[0] = Decoded(raw, 0);
                var (r, g, b) = ToRgb(space, value, warn: raw == 0);
                (table[raw * 3], table[raw * 3 + 1], table[raw * 3 + 2]) = (Byte(r), Byte(g), Byte(b));
            }

            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var at = ((long)y * w + x) * 3;
                    var entry = samples.Get(x, y, 0) * 3;
                    (rgb[at], rgb[at + 1], rgb[at + 2]) = (table[entry], table[entry + 1], table[entry + 2]);
                }
            }

            return rgb;
        }

        if (space.Kind is "RGB" or "CMYK")
        {
            // Poppler's lookup of each component as a byte, then RGB copied or CMYK through the matrix and truncated.
            var lookup = new byte[components][];
            for (var component = 0; component < components; component++)
            {
                lookup[component] = new byte[max + 1];
                for (var raw = 0; raw <= max; raw++)
                {
                    var fixedPoint = (int)(Decoded(raw, component) * 65536);
                    lookup[component][raw] = (byte)Math.Clamp(((fixedPoint << 8) - fixedPoint + 0x8000) >> 16, 0, 255);
                }
            }

            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < w; x++)
                {
                    var at = ((long)y * w + x) * 3;
                    if (components == 3)
                    {
                        (rgb[at], rgb[at + 1], rgb[at + 2]) = (lookup[0][samples.Get(x, y, 0)], lookup[1][samples.Get(x, y, 1)], lookup[2][samples.Get(x, y, 2)]);
                        continue;
                    }

                    var (r, g, b) = CmykToRgb(
                        lookup[0][samples.Get(x, y, 0)] / 255.0, lookup[1][samples.Get(x, y, 1)] / 255.0,
                        lookup[2][samples.Get(x, y, 2)] / 255.0, lookup[3][samples.Get(x, y, 3)] / 255.0);
                    (rgb[at], rgb[at + 1], rgb[at + 2]) = ((byte)Math.Clamp(r * 255, 0, 255), (byte)Math.Clamp(g * 255, 0, 255), (byte)Math.Clamp(b * 255, 0, 255));
                }
            }

            return rgb;
        }

        // Each pixel converted on its own (Lab, spot colours of many components): a few units a component.
        Spend(8L * w * height * components);
        var values = new double[components];
        var warned = false;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < w; x++)
            {
                for (var component = 0; component < components; component++)
                {
                    values[component] = Decoded(samples.Get(x, y, component), component);
                }

                var at = ((long)y * w + x) * 3;
                var (r, g, b) = ToRgb(space, values, warn: !warned);
                warned = true;
                (rgb[at], rgb[at + 1], rgb[at + 2]) = (Byte(r), Byte(g), Byte(b));
            }
        }

        return rgb;
    }

    /// <summary>Rows of fax bits of another width laid into the image's rows: cut, or widened with white.</summary>
    private static byte[] Repacked(byte[] fax, int columns, int rows, int width, bool blackIs1)
    {
        var (from, to) = ((columns + 7) / 8, (width + 7) / 8);
        var output = new byte[(long)to * rows];
        Array.Fill(output, blackIs1 ? (byte)0 : (byte)0xFF);
        for (var row = 0; row < rows; row++)
        {
            Array.Copy(fax, (long)row * from, output, (long)row * to, Math.Min(from, to));
        }

        return output;
    }

    private static byte Byte(double value) => (byte)(Channel(value) + 0.5f);

    /// <summary>The soft mask (/SMask): a grey image whose samples are the alpha, brought to the image's size.</summary>
    private byte[]? SoftMask(PdfDictionary image, int width, int height, byte[] rgb, ColorSpace space, PdfDictionary? resources)
    {
        if (_file.GetStream(image.Get("SMask")) is not { } stream)
        {
            return null;
        }

        var mask = ReadImage(stream.Dictionary, stream.Raw, resources, masks: false);
        if (mask?.Rgb is not { } grey)
        {
            return null;
        }

        var alpha = Resampled(grey, 3, mask.Width, mask.Height, width, height);

        // /Matte: the colours were premultiplied with the matte colour; take it out again.
        if (Numbers(stream.Dictionary.Get("Matte"), space.Kind == "Indexed" ? 1 : space.Components) is { } matte)
        {
            var (mr, mg, mb) = ToRgb(space, matte, warn: false);
            var matteRgb = new[] { Channel(mr), Channel(mg), Channel(mb) };
            for (var pixel = 0; pixel < alpha.Length; pixel++)
            {
                if (alpha[pixel] is 0 or 255)
                {
                    continue;
                }

                for (var channel = 0; channel < 3; channel++)
                {
                    var at = pixel * 3L + channel;
                    var value = (rgb[at] - matteRgb[channel]) * 255f / alpha[pixel] + matteRgb[channel];
                    rgb[at] = (byte)Math.Clamp(value + 0.5f, 0, 255);
                }
            }
        }

        return alpha;
    }

    /// <summary>A stencil mask (/Mask as a stream) or a colour-key range (/Mask as an array) as alpha.</summary>
    private byte[]? ExplicitMask(PdfDictionary image, ImageSamples samples, int width, int height, int components, PdfDictionary? resources)
    {
        var value = image.Get("Mask");
        if (_file.GetStream(value) is { } stream)
        {
            var dictionary = new Dictionary<string, PdfValue>(stream.Dictionary.Entries) { ["ImageMask"] = new PdfBoolean(true) };
            var mask = ReadImage(new PdfDictionary(dictionary), stream.Raw, resources, masks: false);
            return mask?.Alpha is { } stencil ? Resampled(stencil, 1, mask.Width, mask.Height, width, height) : null;
        }

        if (_file.Array(value) is not { } ranges || ranges.Items.Count != 2 * components)
        {
            return null;
        }

        var shift = samples.Bits == 16 ? 8 : 0;
        var bounds = ranges.Items.Select(item => (int)Math.Clamp((_file.Integer(item) ?? 0) >> shift, 0, samples.Max)).ToArray();
        var alpha = new byte[(long)width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var inside = true;
                for (var component = 0; component < components && inside; component++)
                {
                    var sample = samples.Get(x, y, component);
                    inside = sample >= bounds[2 * component] && sample <= bounds[2 * component + 1];
                }

                alpha[(long)y * width + x] = inside ? (byte)0 : (byte)255;
            }
        }

        return alpha;
    }

    /// <summary>One channel of a plane brought to another size by the nearest sample.</summary>
    private static byte[] Resampled(byte[] plane, int stride, int width, int height, int toWidth, int toHeight)
    {
        var output = new byte[(long)toWidth * toHeight];
        for (var y = 0; y < toHeight; y++)
        {
            var row = (long)((long)y * height / toHeight) * width;
            for (var x = 0; x < toWidth; x++)
            {
                output[(long)y * toWidth + x] = plane[(row + (long)x * width / toWidth) * stride];
            }
        }

        return output;
    }

    /// <summary>How one axis of an image maps to its scaled size, for the output indices from 0 to a bound.</summary>
    private sealed class AxisMap
    {
        public int[] Start = [];
        public int[] End = [];
        public double[] Fraction = [];
        public bool Bilinear;

        /// <summary>
        /// Splash's scaling: shrinking takes the source samples a Bresenham step covers; growing repeats each sample
        /// for its step; bilinear accumulates the source position step by step, as Splash's expandRow does.
        /// </summary>
        /// <param name="source">The samples along the axis.</param>
        /// <param name="scaled">The pixels the image covers along it.</param>
        /// <param name="from">The first output (pixel) index the map holds: only the visible ones are mapped.</param>
        /// <param name="count">How many outputs it holds.</param>
        /// <param name="bilinear">Whether to interpolate.</param>
        public static AxisMap Create(int source, long scaled, long from, int count, bool bilinear)
        {
            var map = new AxisMap { Bilinear = bilinear, Start = new int[count], End = new int[count] };
            if (bilinear)
            {
                // Splash accumulates the position from 0; far into a huge image the product stands in.
                map.Fraction = new double[count];
                var step = (double)source / scaled;
                var position = 0.0;
                if (from <= 1 << 20)
                {
                    for (var skipped = 0L; skipped < from; skipped++)
                    {
                        position += step;
                    }
                }
                else
                {
                    position = from * step;
                }

                for (var index = 0; index < count; index++)
                {
                    var whole = Math.Floor(position);
                    map.Start[index] = (int)Math.Clamp(whole, 0, source - 1);
                    map.End[index] = Math.Min(map.Start[index] + 1, source - 1);
                    map.Fraction[index] = position - whole;
                    position += step;
                }

                return map;
            }

            if (scaled < source)
            {
                var (p, q) = (source / scaled, source % scaled);
                for (var index = 0; index < count; index++)
                {
                    var output = from + index;
                    map.Start[index] = (int)(output * p + output * q / scaled);
                    map.End[index] = (int)((output + 1) * p + (output + 1) * q / scaled);
                }

                return map;
            }

            // Growing: sample j fills the outputs from j·p + ⌊j·q/source⌋ on; the first visible one found by division.
            var (pp, qq) = (scaled / source, scaled % source);
            long First(long sample) => sample * pp + sample * qq / source;
            var current = Math.Clamp(from * source / scaled, 0, source - 1);
            while (current > 0 && First(current) > from)
            {
                current--;
            }

            for (var index = 0; index < count; index++)
            {
                while (current + 1 < source && First(current + 1) <= from + index)
                {
                    current++;
                }

                map.Start[index] = (int)current;
                map.End[index] = (int)current + 1;
            }

            return map;
        }
    }

    /// <summary>Places the image through the CTM the way Splash does (see the class summary).</summary>
    private void Place(ImageSource source, (double R, double G, double B)? color, bool interpolate)
    {
        // Splash's image matrix: the unit square, its first row at the top, in device pixels.
        var ctm = _state.Ctm;
        Place(source, color, interpolate, (ctm.A, ctm.B, -ctm.C, -ctm.D, ctm.C + ctm.E, ctm.D + ctm.F), tiling: false);
    }

    /// <summary>
    /// Places the image through Splash's image matrix as Splash::drawImage does; for a tiling pattern's image (its
    /// <paramref name="tiling"/> flag) upright placements are not interpolated and others are scaled to Splash's size
    /// for tiles.
    /// </summary>
    private void Place(ImageSource source, (double R, double G, double B)? color, bool interpolate, (double A, double B, double C, double D, double E, double F) mat, bool tiling)
    {
        var (vx0, vy0, vx1, vy1) = Visible();
        if (vx0 >= vx1 || vy0 >= vy1)
        {
            return;
        }

        if (mat.A > 0 && mat.B == 0 && mat.C == 0 && mat.D != 0)
        {
            // Scaling only, perhaps flipped upside down: a box of whole pixels.
            var x0 = Math.Floor(mat.E);
            var x1 = Math.Floor(mat.A + mat.E) + 1;
            var flip = mat.D < 0;
            var y0 = Math.Floor(flip ? mat.D + mat.F : mat.F);
            var y1 = Math.Floor(flip ? mat.F : mat.D + mat.F) + 1;
            if (x1 - x0 <= int.MaxValue / 2 && y1 - y0 <= int.MaxValue / 2)
            {
                var (pixelsWide, pixelsHigh) = ((long)(x1 - x0), (long)(y1 - y0));
                var (left, top) = ((int)Math.Max(x0, vx0), (int)Math.Max(y0, vy0));
                var (right, bottom) = ((int)Math.Min(x1, vx1), (int)Math.Min(y1, vy1));
                if (left >= right || top >= bottom)
                {
                    return;
                }

                // The maps hold the visible pixels only: an image may be zoomed far beyond the page.
                var bilinear = !tiling && Bilinear(source, pixelsWide, pixelsHigh, interpolate);
                var firstRow = flip ? (long)(y1 - bottom) : (long)(top - y0);
                var columns = AxisMap.Create(source.Width, pixelsWide, (long)(left - x0), right - left, bilinear);
                var rows = AxisMap.Create(source.Height, pixelsHigh, firstRow, bottom - top, bilinear);
                // A bilinear map steps from the image's edge to the first visible pixel (up to 2^20 steps an axis).
                Spend((right - left) + (bottom - top) + (bilinear ? Math.Min((long)(left - x0), 1 << 20) + Math.Min(firstRow, 1 << 20) : 0));
                Composite(source, color, left, top, right, bottom, (x, y) =>
                {
                    var row = flip ? (long)(y1 - 1 - y) : (long)(y - y0);
                    return (columns, x - left, rows, (int)(row - firstRow));
                });
                return;
            }
        }

        // Any other placement: the bounding box, the image scaled to it, each pixel centre mapped back.
        (double X, double Y)[] corners = [(mat.E, mat.F), (mat.A + mat.E, mat.B + mat.F), (mat.C + mat.E, mat.D + mat.F), (mat.A + mat.C + mat.E, mat.B + mat.D + mat.F)];
        var xMin = Math.Floor(corners.Min(point => point.X));
        var xMax = Math.Floor(corners.Max(point => point.X)) + 1;
        var yMin = Math.Floor(corners.Min(point => point.Y));
        var yMax = Math.Floor(corners.Max(point => point.Y)) + 1;
        var (boxLeft, boxTop) = ((int)Math.Max(xMin, vx0), (int)Math.Max(yMin, vy0));
        var (boxRight, boxBottom) = ((int)Math.Min(xMax, vx1), (int)Math.Min(yMax, vy1));
        if (boxLeft >= boxRight || boxTop >= boxBottom)
        {
            return;
        }

        var (boxWidth, boxHeight) = (xMax - xMin, yMax - yMin);
        var (width, height) = Math.Abs(mat.A) >= Math.Abs(mat.B) ? (boxWidth, boxHeight) : (boxHeight, boxWidth);
        if (width <= 1 || height <= 1 || tiling)
        {
            (width, height) = (Math.Max(1, TileScale(mat.A, mat.B, mat.C, mat.D, mat.E, mat.F)), Math.Max(1, TileScale(mat.C, mat.D, mat.A, mat.B, mat.E, mat.F, height: true)));
        }
        var direct = width * height > MaxScaledSamples || width > MaxScaledSide || height > MaxScaledSide;
        if (direct)
        {
            (width, height) = (source.Width, source.Height);
        }

        var (r00, r01, r10, r11) = (mat.A / width, mat.B / width, mat.C / height, mat.D / height);
        var determinant = r00 * r11 - r01 * r10;
        var (i00, i01, i10, i11) = (r11 / determinant, -r01 / determinant, -r10 / determinant, r00 / determinant);
        var scaledWidth = (long)width;
        var scaledHeight = (long)height;
        var smoothScale = !direct && Bilinear(source, scaledWidth, scaledHeight, interpolate);
        var columnMap = AxisMap.Create(source.Width, scaledWidth, 0, (int)scaledWidth, smoothScale);
        var rowMap = AxisMap.Create(source.Height, scaledHeight, 0, (int)scaledHeight, smoothScale);
        Spend(scaledWidth + scaledHeight + (boxBottom - boxTop));
        // Each row from the floor of the quadrilateral's left edge to one past the floor of its right edge, along the
        // row's middle (clamped to the corners, as Splash's sections paint a pixel where an edge only touches the row).
        var (minY, maxY) = (corners.Min(point => point.Y), corners.Max(point => point.Y));
        (double X, double Y)[] outline = [corners[0], corners[1], corners[3], corners[2]];
        var spans = new (int From, int To)[boxBottom - boxTop];
        for (var y = boxTop; y < boxBottom; y++)
        {
            var middle = Math.Clamp(y + 0.5, minY, maxY);
            var (left, right) = (double.PositiveInfinity, double.NegativeInfinity);
            for (var edge = 0; edge < 4; edge++)
            {
                var (a, b) = (outline[edge], outline[(edge + 1) % 4]);
                if (middle < Math.Min(a.Y, b.Y) || middle > Math.Max(a.Y, b.Y))
                {
                    continue;
                }

                var x = a.Y == b.Y ? Math.Min(a.X, b.X) : a.X + (middle - a.Y) * (b.X - a.X) / (b.Y - a.Y);
                var far = a.Y == b.Y ? Math.Max(a.X, b.X) : x;
                (left, right) = (Math.Min(left, x), Math.Max(right, far));
            }

            var from = double.IsFinite(left) ? Math.Floor(left) : 0;
            var to = double.IsFinite(right) ? Math.Floor(right) + 1 : 0;
            spans[y - boxTop] = ((int)Math.Clamp(from, boxLeft, boxRight), (int)Math.Clamp(to, boxLeft, boxRight));
        }

        Composite(source, color, boxLeft, boxTop, boxRight, boxBottom, (x, y) =>
        {
            var span = spans[y - boxTop];
            if (x < span.From || x >= span.To)
            {
                return (columnMap, -1, rowMap, -1);
            }

            // Mapped back to the scaled image and kept inside it, as Splash does against rounding.
            var (dx, dy) = (x + 0.5 - mat.E, y + 0.5 - mat.F);
            var u = Math.Clamp(Math.Floor(dx * i00 + dy * i10), 0, scaledWidth - 1);
            var v = Math.Clamp(Math.Floor(dx * i01 + dy * i11), 0, scaledHeight - 1);
            return (columnMap, (int)u, rowMap, (int)v);
        });

    }

    /// <summary>
    /// Splash's scaled width (or, with <paramref name="height"/>, height) of an image too thin to measure by its box, and
    /// of a tiling pattern's: the larger extent of its side along x and y, for the height at least the shear's.
    /// </summary>
    private static double TileScale(double a, double b, double c, double d, double e, double f, bool height = false)
    {
        static double Lower(double value) => Math.Floor(value);
        static double Upper(double value) => Math.Floor(value) + 1;
        var t0 = a >= 0 ? Upper(a + e) - Lower(e) : Upper(e) - Lower(a + e);
        var t1 = b >= 0 ? Upper(b + f) - Lower(f) : Upper(f) - Lower(b + f);
        if (height)
        {
            // Here (a, b) is the image's second column and (c, d) its first: Splash's th terms use mat[0..3] in order.
            var (m0, m1, m2, m3) = (c, d, a, b);
            if (Math.Abs(m1) >= 1)
            {
                t0 = Math.Max(t0, m2 >= 0 ? Upper(m2) - Lower(m0 * m3 / m1) : Upper(m0 * m3 / m1) - Lower(m2));
            }

            if (Math.Abs(m0) >= 1)
            {
                t1 = Math.Max(t1, m3 >= 0 ? Upper(m3) - Lower(m1 * m2 / m0) : Upper(m1 * m2 / m0) - Lower(m3));
            }
        }

        return Math.Max(t0, t1);
    }

    /// <summary>Whether Splash interpolates: both axes grow, by less than four times (integer quotients), or /Interpolate.</summary>
    private static bool Bilinear(ImageSource source, long scaledWidth, long scaledHeight, bool interpolate)
        => source.Smooth && scaledWidth >= source.Width && scaledHeight >= source.Height
            && (interpolate || (scaledWidth / source.Width < 4 && scaledHeight / source.Height < 4));

    /// <summary>The pixels the page and the clip box leave visible.</summary>
    private (int X0, int Y0, int X1, int Y1) Visible()
    {
        var (x0, y0, x1, y1) = (0, 0, _width, _height);
        if (_state.ClipBox is { } clip)
        {
            x0 = Math.Max(x0, (int)Math.Floor(Math.Clamp(clip.X0, 0, _width)));
            y0 = Math.Max(y0, (int)Math.Floor(Math.Clamp(clip.Y0, 0, _height)));
            x1 = Math.Min(x1, (int)Math.Ceiling(Math.Clamp(clip.X1, 0, _width)));
            y1 = Math.Min(y1, (int)Math.Ceiling(Math.Clamp(clip.Y1, 0, _height)));
        }

        return (x0, y0, x1, y1);
    }

    /// <summary>
    /// Paints the box's pixels with the image's values where <paramref name="locate"/> finds a scaled pixel: the
    /// average of the source samples it covers (Splash: the sum times ⌊2²³/n⌋, shifted back), or the bilinear value
    /// (truncated across, then down), over the page through the clip and the fill opacity.
    /// </summary>
    private void Composite(ImageSource source, (double R, double G, double B)? color, int left, int top, int right, int bottom,
        Func<int, int, (AxisMap Columns, int Column, AxisMap Rows, int Row)> locate)
    {
        // Splash's pipe: the fill opacity as a rounded byte, the sample's alpha and the clip as its shape.
        var opacity = (int)Math.Floor(Math.Clamp(_state.FillAlpha, 0, 1) * 255 + 0.5);
        if (opacity <= 0)
        {
            return;
        }

        // A clip box clips an image by whole rows, and across by quarter-pixel samples with Splash's gamma of 1.5.
        var box = _state.ClipBox;
        int[]? columnShape = null;
        if (box is { } clipBox)
        {
            var (first, last) = (Math.Floor(clipBox.X0 * 4), Math.Floor(clipBox.X1 * 4));
            columnShape = new int[right - left];
            for (var x = left; x < right; x++)
            {
                var kept = Math.Clamp(Math.Min(last, 4.0 * x + 3) - Math.Max(first, 4.0 * x) + 1, 0, 4);
                columnShape[x - left] = AaGamma[(int)kept * 4];
            }
        }

        var mask = _state.ClipMask;
        var (red, green, blue) = color is { } fill ? (Channel(fill.R), Channel(fill.G), Channel(fill.B)) : (0f, 0f, 0f);
        var rgb = source.Rgb;
        var alpha = source.Alpha;
        var width = source.Width;
        Span<float> value = stackalloc float[4];
        long work = 0;
        for (var y = top; y < bottom && !_stopped; y++)
        {
            for (var x = left; x < right; x++)
            {
                var (columns, column, rows, row) = locate(x, y);
                if (column < 0 || row < 0)
                {
                    continue;
                }

                var clipShape = columnShape?[x - left] ?? 255;
                if (mask is not null)
                {
                    clipShape = Div255(clipShape * mask.At(x, y));
                }

                if (clipShape <= 0)
                {
                    continue;
                }

                if (columns.Bilinear)
                {
                    work += 4;
                    Interpolate(source, columns, column, rows, row, value);
                }
                else
                {
                    var (c0, c1, r0, r1) = (columns.Start[column], columns.End[column], rows.Start[row], rows.End[row]);
                    var count = (c1 - c0) * (r1 - r0);
                    work += count;
                    long sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                    for (var sy = r0; sy < r1; sy++)
                    {
                        for (var sx = c0; sx < c1; sx++)
                        {
                            var at = (long)sy * width + sx;
                            if (rgb is not null)
                            {
                                sumR += rgb[at * 3];
                                sumG += rgb[at * 3 + 1];
                                sumB += rgb[at * 3 + 2];
                            }

                            sumA += alpha?[at] ?? 255;
                        }
                    }

                    var d = (1L << 23) / Math.Max(count, 1);
                    // Without an alpha channel there is nothing to average (the sum's truncation would make it 254). A
                    // stencil mask averages its 0s and 1s as Splash's scaleMask does, which keeps full coverage at 255.
                    var coverage = alpha is null ? 255 : rgb is null ? (sumA / 255 * ((255L << 23) / Math.Max(count, 1))) >> 23 : (sumA * d) >> 23;
                    (value[0], value[1], value[2], value[3]) = ((sumR * d) >> 23, (sumG * d) >> 23, (sumB * d) >> 23, coverage);
                }

                // The shape a knockout group knocks out by (there even a transparent pixel clears what is under it).
                var pixelShape = Div255((int)value[3] * clipShape);
                var a = Div255(opacity * pixelShape);
                var knockout = _knockout is not null;
                if (a <= 0 && (!knockout || pixelShape <= 0))
                {
                    continue;
                }

                int r, g, b;
                if (rgb is null && _stencilPattern is { } pattern)
                {
                    work += 4;
                    var tile = pattern.Get(x, y, out r, out g, out b);
                    (a, pixelShape) = tile >= 255 ? (a, pixelShape) : (Div255(a * tile), Div255(pixelShape * tile));
                    if (a <= 0 && (!knockout || pixelShape <= 0))
                    {
                        continue;
                    }
                }
                else
                {
                    (r, g, b) = rgb is null ? ((int)(red + 0.5f), (int)(green + 0.5f), (int)(blue + 0.5f)) : ((int)value[0], (int)value[1], (int)value[2]);
                }

                Put(x, y, a, r, g, b, pixelShape);
            }

            Spend(right - left + work);
            work = 0;
        }
    }

    /// <summary>Splash's anti-aliasing shapes: a share of the 16 samples of a pixel to the power 1.5, as a byte.</summary>
    private static readonly int[] AaGamma = Enumerable.Range(0, 17).Select(count => (int)Math.Floor(Math.Pow(count / 16.0, 1.5) * 255 + 0.5)).ToArray();

    private static int Div255(int value) => (value + (value >> 8) + 0x80) >> 8;

    /// <summary>Splash's bilinear value: each of the two source rows expanded across (truncated), then blended down (truncated).</summary>
    private static void Interpolate(ImageSource source, AxisMap columns, int column, AxisMap rows, int row, Span<float> value)
    {
        var (c0, c1, fx) = (columns.Start[column], columns.End[column], columns.Fraction[column]);
        var (r0, r1, fy) = (rows.Start[row], rows.End[row], rows.Fraction[row]);
        var width = source.Width;
        for (var channel = 0; channel < 4; channel++)
        {
            int At(int y, int x)
            {
                var at = (long)y * width + x;
                return channel < 3 ? source.Rgb?[at * 3 + channel] ?? 0 : source.Alpha?[at] ?? 255;
            }

            var upper = (int)(At(r0, c0) * (1.0 - fx) + At(r0, c1) * fx);
            var lower = (int)(At(r1, c0) * (1.0 - fx) + At(r1, c1) * fx);
            value[channel] = (int)(upper * (1.0 - fy) + lower * fy);
        }
    }
}
