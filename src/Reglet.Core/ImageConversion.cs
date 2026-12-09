using System.Buffers.Binary;
using System.IO.Compression;

namespace Reglet;

/// <summary>
/// Converts the raster formats Reglet does not embed as they are (BMP, GIF, TIFF) into PNG, which every writer takes
/// (ADR-0053 phase 3), and the metafiles EMF and WMF into SVG (phase 6). The readers of DOCX, ODT, RTF and HTML use
/// it for such pictures.
/// </summary>
public static class ImageConversion
{
    /// <summary>Whether the bytes start like an EMF or WMF picture (placeable or not).</summary>
    public static bool IsMetafile(ReadOnlySpan<byte> data) => Metafile.IsMetafile(data);

    /// <summary>
    /// Translates an EMF or WMF picture into SVG: lines, curves, shapes, text and bitmaps of its GDI records, with
    /// pens, brushes (solid and hatched), fonts, clipping and mappings. EMF+ records, gradient fills, pattern brushes,
    /// raster operations other than copy and region outlines are not translated.
    /// </summary>
    /// <param name="data">The metafile.</param>
    /// <param name="warnings">Receives what is not translated; null to ignore it.</param>
    /// <returns>The SVG, sized in points as the picture.</returns>
    /// <exception cref="ImageException">The bytes are not a metafile, it has no size, holds EMF+ records only or its
    /// translation exceeds <see cref="ResourceLimits.MaxImageBytes"/>.</exception>
    public static byte[] ToSvg(ReadOnlySpan<byte> data, ICollection<string>? warnings = null)
        => Metafile.ToSvg(data, message => warnings?.Add(message));

    /// <summary>Whether the bytes start like a BMP, GIF or TIFF file (by their signature, not their extension).</summary>
    public static bool CanConvert(ReadOnlySpan<byte> data) => Detect(data) is not RasterFormat.None;

    /// <summary>
    /// Decodes a BMP (1–32 bits, RLE, bit fields), GIF (the first frame, with transparency) or baseline TIFF (the first
    /// page; uncompressed, PackBits, LZW or Deflate, strips or tiles; grey, palette, RGB, CMYK, with alpha) and
    /// encodes it as PNG.
    /// </summary>
    /// <param name="data">The image file.</param>
    /// <returns>The PNG.</returns>
    /// <exception cref="ImageException">The format is not one of these, is damaged, uses a variant that is not
    /// decoded (such as TIFF with JPEG compression) or exceeds <see cref="ResourceLimits.MaxImagePixels"/>.</exception>
    public static byte[] ToPng(ReadOnlySpan<byte> data) => ToPng(data, out _);

    /// <summary>Decodes and encodes as PNG; <paramref name="moreFrames"/> tells that frames or pages after the first were left out.</summary>
    internal static byte[] ToPng(ReadOnlySpan<byte> data, out bool moreFrames, ReaderGuard.MediaBudget? media = null)
    {
        var raster = Decode(data, media);
        moreFrames = raster.MoreFrames;
        return PngEncoder.Encode(raster.Width, raster.Height, raster.Pixels, raster.HasAlpha);
    }

    /// <summary>
    /// For the readers: the picture and its type as the bytes show it, whatever the part name or MIME type said. BMP,
    /// GIF and TIFF become PNG (frames or pages after the first reported), EMF and WMF SVG; PNG and JPEG keep their bytes; an SVG declared
    /// as such stays SVG. Null, with a warning, for a picture that cannot be read: a writer would fail on it. The pixels
    /// decoded count against <paramref name="media"/>, the budget of the document being read.
    /// </summary>
    internal static (byte[] Data, ImageMediaType Type)? ForReading(byte[] data, ImageMediaType declared, string format, string name, Action<string> warn, ReaderGuard.MediaBudget media)
    {
        if (Metafile.IsMetafile(data))
        {
            try
            {
                return (Metafile.ToSvg(data, message => warn($"{format}: in the picture '{name}', {message}."), media), ImageMediaType.Svg);
            }
            catch (ImageException exception)
            {
                warn($"{format}: the image '{name}' cannot be read ({exception.Message}).");
                return null;
            }
        }

        if (CanConvert(data))
        {
            try
            {
                var png = ToPng(data, out var more, media);
                if (more)
                {
                    warn($"{format}: only the first frame or page of the image '{name}' is read.");
                }

                return (png, ImageMediaType.Png);
            }
            catch (ImageException exception)
            {
                warn($"{format}: the image '{name}' cannot be read ({exception.Message}).");
                return null;
            }
        }

        if (data.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return (data, ImageMediaType.Png);
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return (data, ImageMediaType.Jpeg);
        }

        if (declared == ImageMediaType.Svg)
        {
            return (data, declared);
        }

        warn($"{format}: the image '{name}' is not in a format that can be read.");
        return null;
    }

    /// <summary>The image as RGBA, 4 bytes a pixel, rows from the top.</summary>
    internal readonly record struct Raster(int Width, int Height, byte[] Pixels, bool HasAlpha, bool MoreFrames);

    private enum RasterFormat
    {
        None,
        Bmp,
        Gif,
        Tiff,
    }

    private static RasterFormat Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 14 && data[0] == 'B' && data[1] == 'M')
        {
            return RasterFormat.Bmp;
        }

        if (data.Length >= 6 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)))
        {
            return RasterFormat.Gif;
        }

        if (data.Length >= 8 && (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8)))
        {
            return RasterFormat.Tiff;
        }

        return RasterFormat.None;
    }

    internal static Raster Decode(ReadOnlySpan<byte> data, ReaderGuard.MediaBudget? media = null)
    {
        try
        {
            return Detect(data) switch
            {
                RasterFormat.Bmp => BmpDecoder.Decode(data, media),
                RasterFormat.Gif => GifDecoder.Decode(data, media),
                RasterFormat.Tiff => TiffDecoder.Decode(data, media),
                _ => throw new ImageException("The image is not a BMP, GIF or TIFF file."),
            };
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentOutOfRangeException or InvalidDataException or OverflowException or IOException)
        {
            throw new ImageException("The image is damaged: " + exception.Message, exception);
        }
    }

    /// <summary>Allocates the RGBA buffer after checking the size against the pixel limit and the document's budget.</summary>
    internal static byte[] Allocate(long width, long height, ReaderGuard.MediaBudget? media)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ImageException("The image has no size.");
        }

        if (width * height > ResourceLimits.Default.MaxImagePixels)
        {
            throw new ImageException($"The image has {width} × {height} pixels, more than the limit of {ResourceLimits.Default.MaxImagePixels}.");
        }

        media?.ChargePixels(width * height);
        return new byte[width * height * 4];
    }
}

/// <summary>Writes 8-bit PNG (greyscale, RGB, with or without alpha); shared by the image conversion and the PDF reader.</summary>
internal static class PngEncoder
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    /// <summary>RGBA pixels (4 bytes each) as PNG; without alpha the alpha bytes are dropped.</summary>
    internal static byte[] Encode(int width, int height, byte[] rgba, bool alpha)
    {
        // The rows are filtered straight from the RGBA buffer: no further copy of the pixels.
        var channels = alpha ? 4 : 3;
        var raw = new byte[height * (1 + (long)width * channels)];
        long o = 0, i = 0;
        for (var y = 0; y < height; y++)
        {
            raw[o++] = 0;
            for (var x = 0; x < width; x++, i += 4)
            {
                raw[o++] = rgba[i];
                raw[o++] = rgba[i + 1];
                raw[o++] = rgba[i + 2];
                if (alpha)
                {
                    raw[o++] = rgba[i + 3];
                }
            }
        }

        return Png(width, height, alpha ? 6 : 2, raw);
    }

    /// <summary>Samples of 1 (grey) or 3 (RGB) components a pixel and an optional alpha plane as PNG.</summary>
    internal static byte[] Encode(int width, int height, int components, byte[] samples, byte[]? alpha)
    {
        var channels = components + (alpha is null ? 0 : 1);
        var raw = new byte[height * (1 + (long)width * channels)];
        long o = 0;
        for (var y = 0; y < height; y++)
        {
            raw[o++] = 0;
            for (var x = 0; x < width; x++)
            {
                var pixel = (long)y * width + x;
                for (var c = 0; c < components; c++)
                {
                    raw[o++] = samples[pixel * components + c];
                }

                if (alpha is not null)
                {
                    raw[o++] = alpha[pixel];
                }
            }
        }

        return Png(width, height, components == 1 ? (alpha is null ? 0 : 4) : (alpha is null ? 2 : 6), raw);
    }

    /// <summary>The PNG of filtered rows (filter byte and samples) of 8 bits a sample in the given colour type.</summary>
    private static byte[] Png(int width, int height, int colorType, byte[] raw)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = 8;
        header[9] = (byte)colorType;
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", compressed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var b in typeBytes)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        BinaryPrimitives.WriteUInt32BigEndian(length, crc ^ 0xFFFFFFFFu);
        output.Write(length);
    }
}

/// <summary>Windows bitmaps: core and info headers up to V5, 1/4/8-bit palettes, 16/24/32 bits, bit fields, RLE4/RLE8.</summary>
internal static class BmpDecoder
{
    internal static ImageConversion.Raster Decode(ReadOnlySpan<byte> data, ReaderGuard.MediaBudget? media)
    {
        var pixelOffset = BinaryPrimitives.ReadUInt32LittleEndian(data[10..]);
        var headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[14..]);
        int width, height, bitCount;
        uint compression = 0, colorsUsed = 0;
        var paletteEntry = 4;
        uint red = 0, green = 0, blue = 0, alpha = 0;
        if (headerSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data[18..]);
            height = BinaryPrimitives.ReadInt16LittleEndian(data[20..]);
            bitCount = BinaryPrimitives.ReadUInt16LittleEndian(data[24..]);
            paletteEntry = 3;
        }
        else if (headerSize >= 40)
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(data[18..]);
            height = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
            bitCount = BinaryPrimitives.ReadUInt16LittleEndian(data[28..]);
            compression = BinaryPrimitives.ReadUInt32LittleEndian(data[30..]);
            colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(data[46..]);

            // Bit fields follow a 40-byte header (3 or, with BI_ALPHABITFIELDS, 4 masks) or are part of a V2+ header.
            if (compression is 3 or 6)
            {
                var masks = data[(14 + 40)..];
                red = BinaryPrimitives.ReadUInt32LittleEndian(masks);
                green = BinaryPrimitives.ReadUInt32LittleEndian(masks[4..]);
                blue = BinaryPrimitives.ReadUInt32LittleEndian(masks[8..]);
                alpha = compression == 6 || headerSize >= 56 ? BinaryPrimitives.ReadUInt32LittleEndian(masks[12..]) : 0;
            }
        }
        else
        {
            throw new ImageException($"BMP: a header of {headerSize} bytes is not known.");
        }

        if (width <= 0 || height == 0 || height == int.MinValue)
        {
            throw new ImageException("BMP: the image has no size.");
        }

        var topDown = height < 0;
        height = Math.Abs(height);
        var image = data[(int)Math.Min(pixelOffset, (uint)data.Length)..];
        var stride = ((long)width * bitCount + 31) / 32 * 4;

        // Before the buffer is made: a header alone must not cost a large image (run-length data may be short).
        if (compression is not (0 or 1 or 2 or 3 or 6))
        {
            throw new ImageException($"BMP: compression {compression} (embedded JPEG or PNG) is not decoded.");
        }

        if (compression is not (1 or 2) && stride * height > image.Length)
        {
            throw new ImageException("BMP: the pixel data is shorter than the image.");
        }

        var pixels = ImageConversion.Allocate(width, height, media);
        var paletteStart = 14 + headerSize + (headerSize == 40 && compression is 3 ? 12 : headerSize == 40 && compression is 6 ? 16 : 0);
        var palette = Array.Empty<byte>();
        if (bitCount <= 8)
        {
            var count = colorsUsed is > 0 and <= 256 ? (int)colorsUsed : 1 << bitCount;
            palette = data.Slice(paletteStart, Math.Min(count * paletteEntry, data.Length - paletteStart)).ToArray();
        }

        void SetIndex(int x, int y, int index)
        {
            var row = topDown ? y : height - 1 - y;
            var p = ((long)row * width + x) * 4;
            var entry = index * paletteEntry;
            if (entry + 2 < palette.Length)
            {
                pixels[p] = palette[entry + 2];
                pixels[p + 1] = palette[entry + 1];
                pixels[p + 2] = palette[entry];
            }

            pixels[p + 3] = 255;
        }

        if (compression is 1 or 2)
        {
            if (bitCount != (compression == 1 ? 8 : 4) || topDown)
            {
                throw new ImageException("BMP: run-length compression does not match the bit depth.");
            }

            // Pixels the runs skip stay index 0, as Windows shows them.
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    SetIndex(x, y, 0);
                }
            }

            DecodeRle(image, compression == 1, width, height, SetIndex);
            return new ImageConversion.Raster(width, height, pixels, false, false);
        }

        if (bitCount is 16 or 32 && compression == 0)
        {
            (red, green, blue, alpha) = bitCount == 16 ? (0x7C00u, 0x03E0u, 0x001Fu, 0u) : (0x00FF0000u, 0x0000FF00u, 0x000000FFu, 0u);
        }

        for (var y = 0; y < height; y++)
        {
            var line = image.Slice((int)(y * stride), (int)stride);
            var row = topDown ? y : height - 1 - y;
            for (var x = 0; x < width; x++)
            {
                switch (bitCount)
                {
                    case 1 or 2 or 4 or 8:
                        var bit = x * bitCount;
                        var index = (line[bit / 8] >> (8 - bitCount - bit % 8)) & ((1 << bitCount) - 1);
                        SetIndex(x, y, index);
                        break;
                    case 24:
                        var p24 = ((long)row * width + x) * 4;
                        pixels[p24] = line[x * 3 + 2];
                        pixels[p24 + 1] = line[x * 3 + 1];
                        pixels[p24 + 2] = line[x * 3];
                        pixels[p24 + 3] = 255;
                        break;
                    case 16 or 32:
                        var value = bitCount == 16 ? BinaryPrimitives.ReadUInt16LittleEndian(line[(x * 2)..]) : BinaryPrimitives.ReadUInt32LittleEndian(line[(x * 4)..]);
                        var p = ((long)row * width + x) * 4;
                        pixels[p] = Channel(value, red);
                        pixels[p + 1] = Channel(value, green);
                        pixels[p + 2] = Channel(value, blue);
                        pixels[p + 3] = alpha == 0 ? (byte)255 : Channel(value, alpha);
                        break;
                    default:
                        throw new ImageException($"BMP: {bitCount} bits a pixel are not known.");
                }
            }
        }

        return new ImageConversion.Raster(width, height, pixels, alpha != 0, false);
    }

    /// <summary>The value under a bit mask, scaled to 8 bits.</summary>
    private static byte Channel(uint value, uint mask)
    {
        if (mask == 0)
        {
            return 0;
        }

        var shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        var bits = System.Numerics.BitOperations.PopCount(mask);
        var v = (value & mask) >> shift;
        var max = (1u << Math.Min(bits, 31)) - 1;
        return (byte)(bits >= 8 ? v >> (bits - 8) : v * 255 / max);
    }

    private delegate void IndexSetter(int x, int y, int index);

    private static void DecodeRle(ReadOnlySpan<byte> data, bool rle8, int width, int height, IndexSetter set)
    {
        int x = 0, y = 0, i = 0;
        void Put(int index)
        {
            if (x < width && y < height)
            {
                set(x, y, index);
            }

            x++;
        }

        while (i + 1 < data.Length && y < height)
        {
            int count = data[i], value = data[i + 1];
            i += 2;
            if (count > 0)
            {
                for (var n = 0; n < count && x < width; n++)
                {
                    Put(rle8 ? value : n % 2 == 0 ? value >> 4 : value & 0x0F);
                }

                continue;
            }

            switch (value)
            {
                case 0:
                    x = 0;
                    y++;
                    break;
                case 1:
                    return;
                case 2:
                    if (i + 1 >= data.Length)
                    {
                        return;
                    }

                    x += data[i];
                    y += data[i + 1];
                    i += 2;
                    break;
                default:
                    var bytes = rle8 ? value : (value + 1) / 2;
                    for (var n = 0; n < value && i + (rle8 ? n : n / 2) < data.Length; n++)
                    {
                        var b = data[i + (rle8 ? n : n / 2)];
                        Put(rle8 ? b : n % 2 == 0 ? b >> 4 : b & 0x0F);
                    }

                    i += (bytes + 1) & ~1;
                    break;
            }
        }
    }
}

/// <summary>GIF87a/89a: the first frame on the logical screen, with its transparent color; LZW, interlacing.</summary>
internal static class GifDecoder
{
    internal static ImageConversion.Raster Decode(ReadOnlySpan<byte> data, ReaderGuard.MediaBudget? media)
    {
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]);
        var flags = data[10];
        var position = 13;
        var global = Array.Empty<byte>();
        if ((flags & 0x80) != 0)
        {
            var size = 3 * (1 << ((flags & 7) + 1));
            global = data.Slice(position, size).ToArray();
            position += size;
        }

        var transparent = -1;
        while (position < data.Length)
        {
            var block = data[position++];
            if (block == 0x3B)
            {
                break;
            }

            if (block == 0x21)
            {
                var label = data[position++];
                if (label == 0xF9 && data[position] >= 4)
                {
                    transparent = (data[position + 1] & 1) != 0 ? data[position + 4] : -1;
                }

                position = SkipSubBlocks(data, position);
                continue;
            }

            if (block != 0x2C)
            {
                throw new ImageException($"GIF: unknown block 0x{block:X2}.");
            }

            var left = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
            var top = BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 2)..]);
            var frameWidth = BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 4)..]);
            var frameHeight = BinaryPrimitives.ReadUInt16LittleEndian(data[(position + 6)..]);
            var frameFlags = data[position + 8];
            position += 9;
            // Without a colour table the indices are grey levels (as Pillow shows them).
            var palette = global.Length > 0 ? global : Enumerable.Range(0, 256).SelectMany(index => new[] { (byte)index, (byte)index, (byte)index }).ToArray();
            if ((frameFlags & 0x80) != 0)
            {
                var size = 3 * (1 << ((frameFlags & 7) + 1));
                palette = data.Slice(position, size).ToArray();
                position += size;
            }

            // A screen of 0 × 0 (some encoders) takes the frame's size.
            if (width == 0 || height == 0)
            {
                // Not wrapped to 16 bits: a frame far off a zero screen is refused by the pixel limit.
                (width, height) = (left + frameWidth, top + frameHeight);
            }

            var pixels = ImageConversion.Allocate(width, height, media);
            if ((long)frameWidth * frameHeight > ResourceLimits.Default.MaxImagePixels)
            {
                throw new ImageException("GIF: the frame exceeds the pixel limit.");
            }

            var minimum = data[position++];
            var end = SkipSubBlocks(data, position);
            // Rows below the screen are not needed (unless interlaced, where they come between visible ones).
            var interlaced = (frameFlags & 0x40) != 0;
            var neededRows = interlaced ? frameHeight : Math.Max(0, Math.Min(frameHeight, height - top));
            var indices = Lzw(data[position..end], minimum, (long)frameWidth * neededRows);
            var rows = interlaced ? InterlacedRows(frameHeight) : Enumerable.Range(0, frameHeight);
            var source = 0;
            foreach (var row in rows)
            {
                for (var x = 0; x < frameWidth; x++, source++)
                {
                    if (source >= indices.Length)
                    {
                        break;
                    }

                    int index = indices[source], px = left + x, py = top + row;
                    if (index == transparent || px >= width || py >= height || index * 3 + 2 >= palette.Length)
                    {
                        continue;
                    }

                    var p = ((long)py * width + px) * 4;
                    pixels[p] = palette[index * 3];
                    pixels[p + 1] = palette[index * 3 + 1];
                    pixels[p + 2] = palette[index * 3 + 2];
                    pixels[p + 3] = 255;
                }
            }

            // The screen outside the frame and the transparent color are see-through.
            var hasAlpha = transparent >= 0 || left > 0 || top > 0 || frameWidth < width || frameHeight < height;
            var more = HasAnotherFrame(data, end);
            return new ImageConversion.Raster(width, height, pixels, hasAlpha, more);
        }

        throw new ImageException("GIF: the file has no image.");
    }

    private static bool HasAnotherFrame(ReadOnlySpan<byte> data, int position)
    {
        while (position < data.Length)
        {
            var block = data[position++];
            if (block == 0x2C)
            {
                return true;
            }

            if (block != 0x21 || position >= data.Length)
            {
                return false;
            }

            position = SkipSubBlocks(data, position + 1);
        }

        return false;
    }

    private static int SkipSubBlocks(ReadOnlySpan<byte> data, int position)
    {
        while (position < data.Length && data[position] != 0)
        {
            position += data[position] + 1;
        }

        return Math.Min(position + 1, data.Length);
    }

    private static IEnumerable<int> InterlacedRows(int height)
    {
        foreach (var (start, step) in new[] { (0, 8), (4, 8), (2, 4), (1, 2) })
        {
            for (var row = start; row < height; row += step)
            {
                yield return row;
            }
        }
    }

    /// <summary>GIF LZW (codes least significant bit first, in sub-blocks) up to <paramref name="count"/> indices.</summary>
    private static byte[] Lzw(ReadOnlySpan<byte> blocks, int minimum, long count)
    {
        if (minimum is < 1 or > 11)
        {
            throw new ImageException("GIF: the LZW code size is not valid.");
        }

        // The sub-blocks joined: a length byte before each.
        var bytes = new List<byte>(blocks.Length);
        for (var i = 0; i < blocks.Length && blocks[i] != 0;)
        {
            var length = blocks[i];
            var take = Math.Min(length, blocks.Length - i - 1);
            for (var k = 0; k < take; k++)
            {
                bytes.Add(blocks[i + 1 + k]);
            }

            i += length + 1;
        }

        var output = new byte[count];
        long written = 0;
        int clear = 1 << minimum, end = clear + 1, size = minimum + 1, next = clear + 2, old = -1, first = 0;
        var prefix = new short[4096];
        var suffix = new byte[4096];
        var stack = new byte[4097];
        for (var c = 0; c < clear; c++)
        {
            suffix[c] = (byte)c;
        }

        int bitPosition = 0, totalBits = bytes.Count * 8;
        while (written < count && bitPosition + size <= totalBits)
        {
            var code = 0;
            for (var b = 0; b < size; b++, bitPosition++)
            {
                code |= ((bytes[bitPosition >> 3] >> (bitPosition & 7)) & 1) << b;
            }

            if (code == clear)
            {
                size = minimum + 1;
                next = clear + 2;
                old = -1;
                continue;
            }

            if (code == end)
            {
                break;
            }

            if (old == -1)
            {
                if (code >= clear)
                {
                    break;
                }

                output[written++] = (byte)code;
                old = first = code;
                continue;
            }

            var incoming = code;
            var top = 0;
            if (code >= next)
            {
                if (code > next)
                {
                    break;
                }

                stack[top++] = (byte)first;
                code = old;
            }

            while (code >= clear)
            {
                stack[top++] = suffix[code];
                code = prefix[code];
            }

            first = suffix[code];
            stack[top++] = (byte)first;
            while (top > 0 && written < count)
            {
                output[written++] = stack[--top];
            }

            if (next < 4096)
            {
                prefix[next] = (short)old;
                suffix[next] = (byte)first;
                next++;
                if (next == 1 << size && size < 12)
                {
                    size++;
                }
            }

            old = incoming;
        }

        return output;
    }
}

/// <summary>
/// Baseline TIFF and the common extensions: the first image, strips or tiles, no/PackBits/LZW/Deflate compression with
/// the horizontal predictor, white- or black-is-zero grey, palette, RGB, CMYK, 1–16 bits, extra alpha samples.
/// </summary>
internal static class TiffDecoder
{
    private sealed class Reader(byte[] data, bool little)
    {
        internal byte[] Data { get; } = data;

        internal ushort U16(long offset) => little ? BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(checked((int)offset))) : BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(checked((int)offset)));

        internal uint U32(long offset) => little ? BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(checked((int)offset))) : BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(checked((int)offset)));

        internal bool Little => little;
    }

    private static readonly HashSet<int> UsedTags = [256, 257, 258, 259, 262, 266, 273, 274, 277, 278, 279, 284, 317, 320, 322, 323, 324, 325, 338, 339];

    internal static ImageConversion.Raster Decode(ReadOnlySpan<byte> span, ReaderGuard.MediaBudget? media)
    {
        var reader = new Reader(span.ToArray(), span[0] == 'I');
        var ifd = reader.U32(4);
        var count = reader.U16(ifd);
        if (count > 4096)
        {
            throw new ImageException("TIFF: the directory has too many entries.");
        }

        // Only the tags the decoder uses, each once (the first, as libtiff): a directory of many large arrays must not
        // be read whole.
        var tags = new Dictionary<int, uint[]>();
        for (var i = 0; i < count; i++)
        {
            var entry = ifd + 2 + i * 12L;
            var tag = reader.U16(entry);
            if (!UsedTags.Contains(tag) || tags.ContainsKey(tag))
            {
                continue;
            }

            var type = reader.U16(entry + 2);
            var values = reader.U32(entry + 4);
            var size = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 => 4, _ => 0 };

            // Offsets and byte counts are 16 or 32 bits wide; of the other tags only as many values as they can mean
            // are kept (8 samples, a colour map of 3 × 65,536): twenty tags of bytes over the whole file took 80 times it.
            var blocks = tag is 273 or 279 or 324 or 325;
            if (size == 0 || values > reader.Data.Length / size || (blocks && size == 1))
            {
                continue;
            }

            var at = size * (long)values <= 4 ? entry + 8 : reader.U32(entry + 8);
            var array = new uint[blocks ? values : Math.Min(values, tag == 320 ? 3u << 16 : 8u)];
            for (var v = 0; v < array.Length; v++)
            {
                array[v] = size switch
                {
                    1 => reader.Data[checked((int)(at + v))],
                    2 => reader.U16(at + v * 2L),
                    _ => reader.U32(at + v * 4L),
                };
            }

            tags[tag] = array;
        }

        uint One(int tag, uint fallback) => tags.TryGetValue(tag, out var value) && value.Length > 0 ? value[0] : fallback;
        var more = reader.U32(ifd + 2 + count * 12L) != 0;
        var width = One(256, 0);
        var height = One(257, 0);
        var pixels = ImageConversion.Allocate(width, height, media);
        var compression = One(259, 1);
        var photometric = One(262, 1);
        var samples = (int)One(277, 1);
        var bits = tags.TryGetValue(258, out var bitArray) && bitArray.Length > 0 ? (int)bitArray[0] : 1;
        var predictor = One(317, 1);
        if (One(284, 1) != 1)
        {
            throw new ImageException("TIFF: separate planes are not decoded.");
        }

        if (One(339, 1) is not 1 and not 2 || bits is not (1 or 2 or 4 or 8 or 16) || samples is < 1 or > 8)
        {
            throw new ImageException($"TIFF: {bits}-bit samples of this format are not decoded.");
        }

        if (compression is not (1 or 5 or 8 or 32946 or 32773))
        {
            throw new ImageException($"TIFF: compression {compression} (such as JPEG or fax) is not decoded.");
        }

        if (photometric is not (0 or 1 or 2 or 3 or 5))
        {
            throw new ImageException($"TIFF: the colour model {photometric} is not decoded.");
        }

        var colorSamples = photometric switch { 2 => 3, 5 => 4, _ => 1 };
        if (samples < colorSamples)
        {
            throw new ImageException("TIFF: fewer samples than the colour model needs.");
        }

        var extra = tags.TryGetValue(338, out var extras) && extras.Length > 0 ? extras[0] : samples > colorSamples ? 2u : 0u;
        var hasAlpha = samples > colorSamples && extra is 1 or 2;
        var colorMap = tags.GetValueOrDefault(320);

        // Strips are tiles as wide as the image.
        uint blockWidth, blockHeight;
        uint[] offsets, counts;
        if (tags.ContainsKey(324))
        {
            blockWidth = One(322, 0);
            blockHeight = One(323, 0);
            offsets = tags[324];
            counts = tags.GetValueOrDefault(325) ?? [];
        }
        else
        {
            blockWidth = width;
            blockHeight = Math.Min(One(278, height), height);
            offsets = tags.GetValueOrDefault(273) ?? [];
            counts = tags.GetValueOrDefault(279) ?? [];
        }

        if (blockWidth == 0 || blockHeight == 0 || offsets.Length == 0)
        {
            throw new ImageException("TIFF: the image data is not described.");
        }

        // Without byte counts (as libtiff allows) a strip may run to the end of the file; it is decoded only as far as needed.
        if (counts.Length < offsets.Length)
        {
            // A strip ends where the next one begins, the last at the end of the file.
            var sorted = offsets.Distinct().Order().ToArray();
            counts = [.. offsets.Select(offset => Array.BinarySearch(sorted, offset) + 1 is var next && next < sorted.Length
                ? sorted[next] - offset
                : (uint)Math.Max(0, reader.Data.Length - (long)offset))];
        }

        // Tiles may reach past the image to a multiple of 16; far beyond is not an image.
        if (blockWidth > width + 4096 || blockHeight > height + 4096)
        {
            throw new ImageException("TIFF: the tiles are far larger than the image.");
        }

        // A tile is allocated whole: its size is bounded like the image's.
        if ((long)blockWidth * blockHeight > ResourceLimits.Default.MaxImagePixels)
        {
            throw new ImageException("TIFF: a strip or tile exceeds the pixel limit.");
        }

        Span<int> sampleValues = stackalloc int[8];
        var across = (width + blockWidth - 1) / blockWidth;
        var rowBytes = ((long)blockWidth * samples * bits + 7) / 8;
        var fillOrder = One(266, 1);
        long copied = 0;
        for (var block = 0; block < offsets.Length; block++)
        {
            var x0 = block % across * blockWidth;
            var y0 = block / across * blockHeight;
            if (y0 >= height)
            {
                break;
            }

            var start = offsets[block];
            var length = Math.Min(counts[block], (uint)Math.Max(0, reader.Data.Length - (long)start));
            if (start >= reader.Data.Length)
            {
                continue;
            }

            // Only the rows inside the image are decoded.
            var rows = Math.Min(blockHeight, height - y0);
            var source = reader.Data;
            var offset = (int)start;
            // Strips may share their bytes: what is copied or decompressed is bounded, or many strips over one long
            // run would be quadratic (packed and LZW data can be read to its end without giving a pixel).
            if (fillOrder == 2 || compression != 1)
            {
                copied += length;
                if (copied > 4L * reader.Data.Length + 65536)
                {
                    throw new ImageException("TIFF: the strips overlap too much.");
                }
            }

            if (fillOrder == 2)
            {
                // Bits from least to most significant in each byte.
                var reversed = reader.Data.AsSpan(offset, (int)length).ToArray();
                for (var b = 0; b < reversed.Length; b++)
                {
                    reversed[b] = (byte)((reversed[b] * 0x0202020202UL & 0x010884422010UL) % 1023);
                }

                (source, offset) = (reversed, 0);
            }

            var raw = Decompress(source, offset, (int)length, compression, rowBytes * rows);
            if (predictor == 2)
            {
                UndoPredictor(raw, rowBytes, (uint)rows, samples, bits, reader.Little);
            }

            for (var y = 0u; y < blockHeight && y0 + y < height; y++)
            {
                for (var x = 0u; x < blockWidth && x0 + x < width; x++)
                {
                    var p = ((long)(y0 + y) * width + x0 + x) * 4;
                    for (var s = 0; s < samples; s++)
                    {
                        sampleValues[s] = Sample(raw, y * rowBytes, (long)x * samples + s, bits, reader.Little);
                    }

                    // A palette is indexed by the stored value, not by one scaled to 8 bits.
                    if (photometric == 3)
                    {
                        sampleValues[0] = Index(raw, y * rowBytes, (long)x * samples, bits, reader.Little);
                    }

                    Color(sampleValues, photometric, bits, colorMap, pixels.AsSpan((int)p, 4));
                    if (hasAlpha)
                    {
                        var a = sampleValues[colorSamples];
                        pixels[p + 3] = (byte)a;

                        // Associated alpha: the colour was multiplied by it.
                        if (extra == 1 && a is > 0 and < 255)
                        {
                            for (var c = 0; c < 3; c++)
                            {
                                pixels[p + c] = (byte)Math.Min(255, pixels[p + c] * 255 / a);
                            }
                        }
                    }
                }
            }
        }

        var (oriented, orientedWidth, orientedHeight) = Orient(pixels, (int)width, (int)height, One(274, 1));
        return new ImageConversion.Raster(orientedWidth, orientedHeight, oriented, hasAlpha, more);
    }

    /// <summary>
    /// The pixels turned upright as the Orientation tag says (1: rows from the top, columns from the left; 2–8 the
    /// mirrored and rotated variants).
    /// </summary>
    private static (byte[] Pixels, int Width, int Height) Orient(byte[] pixels, int width, int height, uint orientation)
    {
        if (orientation is < 2 or > 8)
        {
            return (pixels, width, height);
        }

        var swap = orientation >= 5;
        var (outWidth, outHeight) = swap ? (height, width) : (width, height);
        var result = new byte[pixels.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // Stored row y, column x is shown at (tx, ty).
                var (tx, ty) = orientation switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (height - 1 - y, x),
                    7 => (height - 1 - y, width - 1 - x),
                    _ => (y, width - 1 - x),
                };
                Buffer.BlockCopy(pixels, (y * width + x) * 4, result, (ty * outWidth + tx) * 4, 4);
            }
        }

        return (result, outWidth, outHeight);
    }

    /// <summary>The stored value of sample <paramref name="index"/> of a row (a palette index).</summary>
    private static int Index(byte[] raw, long rowStart, long index, int bits, bool little)
    {
        var bit = index * bits;
        var at = rowStart + bit / 8;
        if (at >= raw.Length)
        {
            return 0;
        }

        return bits switch
        {
            8 => raw[at],
            16 => at + 1 < raw.Length ? (little ? raw[at] | raw[at + 1] << 8 : raw[at] << 8 | raw[at + 1]) : 0,
            _ => (raw[at] >> (int)(8 - bits - bit % 8)) & ((1 << bits) - 1),
        };
    }

    /// <summary>Sample <paramref name="index"/> of a row, scaled to 8 bits.</summary>
    private static int Sample(byte[] raw, long rowStart, long index, int bits, bool little)
    {
        var bit = index * bits;
        var at = rowStart + bit / 8;
        if (at >= raw.Length)
        {
            return 0;
        }

        return bits switch
        {
            8 => raw[at],
            16 => at + 1 < raw.Length ? raw[little ? at + 1 : at] : 0,
            _ => ((raw[at] >> (int)(8 - bits - bit % 8)) & ((1 << bits) - 1)) * 255 / ((1 << bits) - 1),
        };
    }

    /// <summary>A pixel from its samples (scaled to 8 bits; for a palette the stored index).</summary>
    private static void Color(Span<int> values, uint photometric, int bits, uint[]? colorMap, Span<byte> pixel)
    {
        switch (photometric)
        {
            case 0 or 1:
                var grey = photometric == 0 ? 255 - values[0] : values[0];
                pixel[0] = pixel[1] = pixel[2] = (byte)grey;
                break;
            case 2:
                pixel[0] = (byte)values[0];
                pixel[1] = (byte)values[1];
                pixel[2] = (byte)values[2];
                break;
            case 3:
                var index = values[0];
                var entries = 1 << bits;
                if (colorMap is not null && colorMap.Length >= 3 * entries && index < entries)
                {
                    pixel[0] = (byte)(colorMap[index] >> 8);
                    pixel[1] = (byte)(colorMap[entries + index] >> 8);
                    pixel[2] = (byte)(colorMap[2 * entries + index] >> 8);
                }

                break;
            case 5:
                int k = values[3];
                pixel[0] = (byte)((255 - values[0]) * (255 - k) / 255);
                pixel[1] = (byte)((255 - values[1]) * (255 - k) / 255);
                pixel[2] = (byte)((255 - values[2]) * (255 - k) / 255);
                break;
        }

        pixel[3] = 255;
    }

    private static void UndoPredictor(byte[] raw, long rowBytes, uint rows, int samples, int bits, bool little)
    {
        if (bits is not (8 or 16))
        {
            return;
        }

        for (long row = 0; row < rows && (row + 1) * rowBytes <= raw.Length; row++)
        {
            var start = row * rowBytes;
            if (bits == 8)
            {
                for (var i = start + samples; i < start + rowBytes; i++)
                {
                    raw[i] = (byte)(raw[i] + raw[i - samples]);
                }
            }
            else
            {
                for (var i = start + samples * 2; i + 1 < start + rowBytes; i += 2)
                {
                    var previous = little ? raw[i - samples * 2] | raw[i - samples * 2 + 1] << 8 : raw[i - samples * 2] << 8 | raw[i - samples * 2 + 1];
                    var current = little ? raw[i] | raw[i + 1] << 8 : raw[i] << 8 | raw[i + 1];
                    var sum = (previous + current) & 0xFFFF;
                    (raw[i], raw[i + 1]) = little ? ((byte)sum, (byte)(sum >> 8)) : ((byte)(sum >> 8), (byte)sum);
                }
            }
        }
    }

    /// <summary>One strip or tile, decompressed to at most <paramref name="expected"/> bytes.</summary>
    private static byte[] Decompress(byte[] source, int offset, int length, uint compression, long expected)
    {
        var data = source.AsSpan(offset, length);
        var output = new byte[expected];
        switch (compression)
        {
            case 1:
                data[..(int)Math.Min(data.Length, expected)].CopyTo(output);
                break;
            case 32773:
                PackBits(data, output);
                break;
            case 5:
                Lzw(data, output);
                break;
            default:
                // Read in place: strips that share their bytes must not copy them each time.
                using (var zlib = new ZLibStream(new MemoryStream(source, offset, length, writable: false), CompressionMode.Decompress))
                {
                    var read = 0;
                    int n;
                    while (read < output.Length && (n = zlib.Read(output, read, output.Length - read)) > 0)
                    {
                        read += n;
                    }
                }

                break;
        }

        return output;
    }

    private static void PackBits(ReadOnlySpan<byte> data, byte[] output)
    {
        int i = 0, o = 0;
        while (i < data.Length && o < output.Length)
        {
            var n = (sbyte)data[i++];
            if (n >= 0)
            {
                for (var k = 0; k <= n && i < data.Length && o < output.Length; k++)
                {
                    output[o++] = data[i++];
                }
            }
            else if (n != -128 && i < data.Length)
            {
                var value = data[i++];
                for (var k = 0; k < 1 - n && o < output.Length; k++)
                {
                    output[o++] = value;
                }
            }
        }
    }

    /// <summary>TIFF LZW: codes most significant bit first, 9 to 12 bits, one code early.</summary>
    private static void Lzw(ReadOnlySpan<byte> data, byte[] output)
    {
        if (data.Length >= 2 && data[0] == 0 && (data[1] & 1) != 0)
        {
            throw new ImageException("TIFF: the old LZW variant is not decoded.");
        }

        var prefix = new short[4096];
        var suffix = new byte[4096];
        var stack = new byte[4097];
        for (var c = 0; c < 256; c++)
        {
            suffix[c] = (byte)c;
        }

        int size = 9, next = 258, old = -1, first = 0, o = 0;
        long bit = 0, totalBits = data.Length * 8L;
        while (o < output.Length && bit + size <= totalBits)
        {
            var code = 0;
            for (var b = 0; b < size; b++, bit++)
            {
                code = (code << 1) | ((data[(int)(bit >> 3)] >> (7 - (int)(bit & 7))) & 1);
            }

            if (code == 256)
            {
                size = 9;
                next = 258;
                old = -1;
                continue;
            }

            if (code == 257)
            {
                break;
            }

            if (old == -1)
            {
                if (code > 255)
                {
                    break;
                }

                output[o++] = (byte)code;
                old = first = code;
                continue;
            }

            var incoming = code;
            var top = 0;
            if (code >= next)
            {
                if (code > next)
                {
                    break;
                }

                stack[top++] = (byte)first;
                code = old;
            }

            while (code > 257)
            {
                stack[top++] = suffix[code];
                code = prefix[code];
            }

            first = suffix[code];
            stack[top++] = (byte)first;
            while (top > 0 && o < output.Length)
            {
                output[o++] = stack[--top];
            }

            if (next < 4096)
            {
                prefix[next] = (short)old;
                suffix[next] = (byte)first;
                next++;
                if (next + 1 == 1 << size && size < 12)
                {
                    size++;
                }
            }

            old = incoming;
        }
    }
}
