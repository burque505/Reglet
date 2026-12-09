using System.Buffers.Binary;

namespace Reglet;

/// <summary>
/// Plays the records of a WMF picture onto a <see cref="MetafileCanvas"/> (ADR-0053 phase 6). The window of the file
/// is mapped onto the placeable bounds (or, without a placeable header, onto the first window the file sets, or else
/// onto what its records draw), as applications play a WMF into a rectangle.
/// </summary>
internal static class WmfPlayer
{
    /// <summary>Units an inch of a WMF without a placeable header: screen pixels.</summary>
    private const int PixelsPerInch = 96;

    public static byte[] Play(ReadOnlySpan<byte> data, Action<string> warn, ReaderGuard.MediaBudget? media = null)
    {
        var start = 0;
        (double Left, double Top, double Right, double Bottom)? box = null;
        double unitsPerInch = PixelsPerInch;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) == 0x9AC6CDD7)
        {
            box = (I16(data, 6), I16(data, 8), I16(data, 10), I16(data, 12));
            unitsPerInch = U16(data, 14) is var inch and > 0 ? inch : PixelsPerInch;
            start = 22;
        }

        if (data.Length < start + 18 || U16(data, start + 2) != 9)
        {
            throw new ImageException("The WMF picture has no valid header.");
        }

        var first = start + 18;
        if (box is not { } bounds || bounds.Right == bounds.Left || bounds.Bottom == bounds.Top)
        {
            box = FirstWindow(data, first) ?? Run(data, first, (0, 0, 1, 1), unitsPerInch, _ => { }).Extent
                ?? throw new ImageException("The WMF picture has no size.");
        }

        return Run(data, first, box.Value, unitsPerInch, warn, media).Finish();
    }

    private static MetafileCanvas Run(ReadOnlySpan<byte> data, int first, (double Left, double Top, double Right, double Bottom) box, double unitsPerInch, Action<string> warn, ReaderGuard.MediaBudget? media = null)
    {
        var (left, top, right, bottom) = box;
        var view = (Math.Min(left, right), Math.Min(top, bottom), Math.Abs(right - left), Math.Abs(bottom - top));
        var canvas = new MetafileCanvas(warn, view, view.Item3 / unitsPerInch * 72, view.Item4 / unitsPerInch * 72, unitsPerInch / PixelsPerInch) { Media = media };
        var state = canvas.State;
        state.MapMode = 8;
        (state.WindowX, state.WindowY, state.WindowWidth, state.WindowHeight) = (left, top, right - left, bottom - top);
        // The picture is played into the upright box: a window with a negative extent turns its axis round.
        (state.ViewportX, state.ViewportY, state.ViewportWidth, state.ViewportHeight) = view;

        var objects = new ObjectTable();
        var offset = first;
        while (offset + 6 <= data.Length)
        {
            var size = (long)BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) * 2;
            if (size < 6 || size > data.Length - offset)
            {
                canvas.Report("damaged records at the end are left out");
                break;
            }

            var function = U16(data, offset + 4);
            var parameters = data.Slice(offset + 6, (int)size - 6);
            offset += (int)size;
            if (function == 0)
            {
                break;
            }

            try
            {
                Record(canvas, objects, function, parameters);
            }
            catch (Exception exception) when (Metafile.IsDamage(exception))
            {
                canvas.Report("damaged records are left out");
            }

            canvas.CheckSize();
        }

        return canvas;
    }

    /// <summary>The first SetWindowOrg and SetWindowExt of the file, as bounds.</summary>
    private static (double, double, double, double)? FirstWindow(ReadOnlySpan<byte> data, int offset)
    {
        double? x = null, y = null, width = null, height = null;
        while (offset + 6 <= data.Length && (width is null || x is null))
        {
            var size = (long)BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) * 2;
            if (size < 6 || size > data.Length - offset)
            {
                break;
            }

            var function = U16(data, offset + 4);
            if (size >= 10 && function == 0x20B && x is null)
            {
                (y, x) = (I16(data, offset + 6), I16(data, offset + 8));
            }
            else if (size >= 10 && function == 0x20C && I16(data, offset + 6) != 0 && I16(data, offset + 8) != 0)
            {
                (height, width) = (I16(data, offset + 6), I16(data, offset + 8));
            }

            offset += (int)size;
        }

        return width is { } w && height is { } h ? (x ?? 0, y ?? 0, (x ?? 0) + w, (y ?? 0) + h) : null;
    }

    private static void Record(MetafileCanvas canvas, ObjectTable objects, int function, ReadOnlySpan<byte> p)
    {
        var state = canvas.State;
        switch (function)
        {
            case 0x20B: (state.WindowY, state.WindowX) = (I16(p, 0), I16(p, 2)); break;
            case 0x20C when I16(p, 0) != 0 && I16(p, 2) != 0: (state.WindowHeight, state.WindowWidth) = (I16(p, 0), I16(p, 2)); break;
            case 0x20F: (state.WindowY, state.WindowX) = (state.WindowY + I16(p, 0), state.WindowX + I16(p, 2)); break;
            case 0x410 when I16(p, 0) != 0 && I16(p, 2) != 0 && I16(p, 4) != 0 && I16(p, 6) != 0:
                state.WindowHeight = state.WindowHeight * I16(p, 2) / I16(p, 0);
                state.WindowWidth = state.WindowWidth * I16(p, 6) / I16(p, 4);
                break;
            case 0x102: state.Opaque = U16(p, 0) == 2; break;
            case 0x106: state.EvenOdd = U16(p, 0) != 2; break;
            case 0x12E: state.TextAlign = U16(p, 0); break;
            case 0x209: state.TextColor = U32(p, 0); break;
            case 0x201: state.BackColor = U32(p, 0); break;
            case 0x1E: canvas.Save(); break;
            case 0x127: canvas.Restore(I16(p, 0)); break;
            case 0x2FA: Create(canvas, objects, new MetafilePen(U16(p, 0), I16(p, 2), U32(p, 6), I16(p, 2) == 0)); break;
            case 0x2FC: Create(canvas, objects, EmfPlayer.Brush(U16(p, 0), U32(p, 2), U16(p, 6))); break;
            case 0x2FB: Create(canvas, objects, Font(p)); break;
            case 0xF7: Create(canvas, objects, Palette(p, 4, U16(p, 2))); break;
            case 0x234:
                if (U16(p, 0) is var paletteSlot && paletteSlot < objects.Count && objects[paletteSlot] is MetafilePalette palette)
                {
                    state.Palette = palette.Colors;
                }

                break;
            case 0x142 when U16(p, 0) is 5 or 6 && U16(p, 2) == 0 && Split(p[4..]) is var (info, _):
                // DIBCreatePatternBrush: the bitmap's average colour.
                Create(canvas, objects, canvas.PatternBrush(p.Slice(4, info), p[(4 + info)..]));
                break;
            case 0x1F9 or 0x142: Create(canvas, objects, new MetafileBrush(3, 0, 0)); break;
            case 0x6FF: Create(canvas, objects, new MetafileOther("region")); break;
            case 0x12D:
                switch (U16(p, 0) is var index && index < objects.Count ? objects[index] : null)
                {
                    case MetafilePen pen: state.Pen = pen; break;
                    case MetafileBrush brush: state.Brush = brush; break;
                    case MetafileFont font: state.Font = font; break;
                    case MetafileOther { What: "region" }: canvas.Report("clipping regions are left out"); break;
                }

                break;
            case 0x1F0:
                if (U16(p, 0) is var slot && slot < objects.Count && objects[slot] is not null)
                {
                    objects[slot] = null;
                    objects.Free.Add(slot);
                }

                break;
            case 0x214: canvas.MoveTo(I16(p, 2), I16(p, 0)); break;
            case 0x213: canvas.LineTo(I16(p, 2), I16(p, 0)); break;
            case 0x325: canvas.Poly([Points(p, 2, I16(p, 0))], closed: false); break;
            case 0x324: canvas.Poly([Points(p, 2, I16(p, 0))], closed: true); break;
            case 0x538:
                var count = U16(p, 0);
                var figures = new List<IReadOnlyList<(double X, double Y)>>(count);
                var at = 2 + count * 2;
                for (var figure = 0; figure < count; figure++)
                {
                    var points = U16(p, 2 + figure * 2);
                    figures.Add(Points(p, at, points));
                    at += points * 4;
                }

                canvas.Poly(figures, closed: true);
                break;
            case 0x41B: canvas.Rectangle(I16(p, 6), I16(p, 4), I16(p, 2), I16(p, 0)); break;
            case 0x418: canvas.Ellipse(I16(p, 6), I16(p, 4), I16(p, 2), I16(p, 0)); break;
            case 0x61C: canvas.RoundRectangle(I16(p, 10), I16(p, 8), I16(p, 6), I16(p, 4), I16(p, 2), I16(p, 0)); break;
            case 0x817 or 0x81A or 0x830:
                var kind = function switch { 0x817 => MetafileCanvas.ArcKind.Arc, 0x81A => MetafileCanvas.ArcKind.Pie, _ => MetafileCanvas.ArcKind.Chord };
                canvas.Arc(kind, I16(p, 14), I16(p, 12), I16(p, 10), I16(p, 8), I16(p, 6), I16(p, 4), I16(p, 2), I16(p, 0));
                break;
            case 0x41F: canvas.Pixel(I16(p, 6), I16(p, 4), U32(p, 0)); break;
            case 0x416: canvas.IntersectClip(I16(p, 6), I16(p, 4), I16(p, 2), I16(p, 0)); break;
            case 0x415: canvas.ExcludeClip(I16(p, 6), I16(p, 4), I16(p, 2), I16(p, 0)); break;
            case 0x521:
                var length = Math.Max((short)0, I16(p, 0));
                var after = 2 + ((length + 1) & ~1);
                canvas.Text(I16(p, after + 2), I16(p, after), canvas.TextEncoding(state.Font.Charset).GetString(p.Slice(2, length)), null);
                break;
            case 0xA32: Text(canvas, p); break;
            case 0x61D: canvas.Fill(U32(p, 0), I16(p, 10), I16(p, 8), I16(p, 6), I16(p, 4)); break;
            case 0xF43:
                Picture(canvas, U32(p, 0), p[22..], U16(p, 4), I16(p, 12), I16(p, 10), I16(p, 8), I16(p, 6), I16(p, 20), I16(p, 18), I16(p, 16), I16(p, 14));
                break;

            // DIBStretchBlt and DIBBitBlt carry a bitmap when the record is longer than their parameters.
            case 0xB41 when p.Length > 22:
                Picture(canvas, U32(p, 0), p[20..], 0, I16(p, 10), I16(p, 8), I16(p, 6), I16(p, 4), I16(p, 18), I16(p, 16), I16(p, 14), I16(p, 12));
                break;
            case 0xB41: canvas.Fill(U32(p, 0), I16(p, 20), I16(p, 18), I16(p, 16), I16(p, 14)); break;
            case 0x940 when p.Length > 18:
                Picture(canvas, U32(p, 0), p[16..], 0, I16(p, 6), I16(p, 4), I16(p, 10), I16(p, 8), I16(p, 14), I16(p, 12), I16(p, 10), I16(p, 8));
                break;
            case 0x940: canvas.Fill(U32(p, 0), I16(p, 16), I16(p, 14), I16(p, 12), I16(p, 10)); break;

            // Without effect on the drawing: map mode (the window decides), mixing modes, mapper flags, character
            // spacing and justification, palettes, escapes (comments, embedded EMF copies), the viewport, layout.
            case 0x103 or 0x104 or 0x105 or 0x107 or 0x108 or 0x20A or 0x231 or 0x35 or 0x37 or 0x436 or 0x139
                or 0x626 or 0x20D or 0x20E or 0x211 or 0x412 or 0x149:
                break;
            default:
                canvas.Report(function switch
                {
                    0x419 or 0x548 => "flood fills are left out",
                    0x228 or 0x429 or 0x12A or 0x12B => "filled, framed and inverted regions are left out",
                    0x12C or 0x220 => "clipping regions are left out",
                    0x922 or 0xB23 or 0xD33 => "device-dependent bitmaps are left out",
                    _ => $"WMF records of function 0x{function:X3} are left out",
                });
                break;
        }
    }

    /// <summary>LOGPALETTE entries (red, green, blue, flags) as colours.</summary>
    internal static MetafilePalette Palette(ReadOnlySpan<byte> p, int at, int count)
    {
        var colors = new uint[Math.Min(count, (p.Length - at) / 4)];
        for (var index = 0; index < colors.Length; index++)
        {
            var entry = at + index * 4;
            colors[index] = p[entry] | (uint)p[entry + 1] << 8 | (uint)p[entry + 2] << 16;
        }

        return new MetafilePalette(colors);
    }

    /// <summary>The object table with its free slots, so that a full table is not searched for each new object.</summary>
    private sealed class ObjectTable : List<object?>
    {
        public SortedSet<int> Free { get; } = [];
    }

    /// <summary>A new object takes the lowest free slot of the object table.</summary>
    private static void Create(MetafileCanvas canvas, ObjectTable objects, object created)
    {
        if (objects.Free.Count > 0)
        {
            objects[objects.Free.Min] = created;
            objects.Free.Remove(objects.Free.Min);
        }
        else if (objects.Count < ushort.MaxValue)
        {
            objects.Add(created);
        }
        else
        {
            canvas.Report("objects beyond the object table are left out");
        }
    }

    private static MetafileFont Font(ReadOnlySpan<byte> p)
    {
        var faceBytes = p.Length > 18 ? p.Slice(18, Math.Min(32, p.Length - 18)) : [];
        var end = faceBytes.IndexOf((byte)0);
        var face = System.Text.Encoding.Latin1.GetString(end >= 0 ? faceBytes[..end] : faceBytes);
        return new MetafileFont(I16(p, 0), I16(p, 4), I16(p, 8), p[10] != 0, p[11] != 0, p[12] != 0, p[13], face);
    }

    private static void Text(MetafileCanvas canvas, ReadOnlySpan<byte> p)
    {
        var (y, x, count, options) = (I16(p, 0), I16(p, 2), Math.Max((short)0, I16(p, 4)), U16(p, 6));
        var at = 8;
        (double, double, double, double)? box = null;
        if ((options & 0x6) != 0)
        {
            box = (I16(p, 8), I16(p, 10), I16(p, 12), I16(p, 14));
            at += 8;
        }

        var text = canvas.TextEncoding(canvas.State.Font.Charset).GetString(p.Slice(at, count));
        var dx = at + ((count + 1) & ~1);
        var pairs = (options & 0x2000) != 0;
        double[]? advances = null, rises = null;
        if (count > 0 && dx + count * (pairs ? 4 : 2) <= p.Length)
        {
            advances = new double[count];
            rises = pairs ? new double[count] : null;
            for (var index = 0; index < count; index++)
            {
                advances[index] = I16(p, dx + index * (pairs ? 4 : 2));
                if (rises is not null)
                {
                    rises[index] = I16(p, dx + index * 4 + 2);
                }
            }
        }

        canvas.Text(x, y, text, advances, rises, (options & 0x2) != 0 ? box : null, (options & 0x4) != 0 ? box : null);
    }

    /// <summary>A DIB (BITMAPINFO and bits together) into a logical rectangle.</summary>
    private static void Picture(MetafileCanvas canvas, uint operation, ReadOnlySpan<byte> dib, int usage, int sourceX, int sourceY, int sourceWidth, int sourceHeight,
        double x, double y, double width, double height)
    {
        if (MetafileCanvas.BitmapKey(operation) is not { } key)
        {
            canvas.Report("bitmaps drawn with a raster operation other than copy are left out");
            return;
        }

        if (usage != 0)
        {
            canvas.Report("bitmaps with palette indices are left out");
            return;
        }

        if (Split(dib) is not var (info, bitmapHeight))
        {
            canvas.Report("a damaged bitmap is left out");
            return;
        }

        var top = bitmapHeight > 0 ? bitmapHeight - sourceY - Math.Abs(sourceHeight) : sourceY;
        canvas.Picture(dib[..info], dib[info..], (sourceX, top, sourceWidth, sourceHeight), x, y, width, height, key: key);
    }

    /// <summary>The length of a DIB's BITMAPINFO (header, masks and colours) and its height; null for an unknown header.</summary>
    private static (int Info, int Height)? Split(ReadOnlySpan<byte> dib)
    {
        var headerSize = I32(dib, 0);
        if (headerSize == 12)
        {
            var bits = U16(dib, 10);
            return (12 + (bits <= 8 ? (1 << bits) * 3 : 0), I16(dib, 6));
        }

        if (headerSize >= 40)
        {
            var bits = U16(dib, 14);
            var compression = I32(dib, 16);
            var used = I32(dib, 32);
            var colors = used is > 0 and <= 256 ? used : bits <= 8 ? 1 << bits : 0;
            var masks = headerSize == 40 && compression == 3 ? 12 : headerSize == 40 && compression == 6 ? 16 : 0;
            return (headerSize + colors * 4 + masks, I32(dib, 8));
        }

        return null;
    }

    private static List<(double X, double Y)> Points(ReadOnlySpan<byte> p, int at, int count) => EmfPlayer.ReadPoints(p, at, count, small: true);

    private static short I16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt16LittleEndian(data[at..]);

    private static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);

    private static int I32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data[at..]);

    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
}
