using System.Buffers.Binary;
using System.Text;

namespace Reglet;

/// <summary>Plays the GDI records of an EMF picture onto a <see cref="MetafileCanvas"/> (ADR-0053 phase 6).</summary>
internal static class EmfPlayer
{
    public static byte[] Play(ReadOnlySpan<byte> data, Action<string> warn, ReaderGuard.MediaBudget? media = null)
    {
        var (deviceX, deviceY, mmX, mmY) = (I32(data, 72), I32(data, 76), I32(data, 80), I32(data, 84));
        var (pixelsPerMmX, pixelsPerMmY) = deviceX > 0 && deviceY > 0 && mmX > 0 && mmY > 0
            ? (deviceX / (double)mmX, deviceY / (double)mmY)
            : (96 / 25.4, 96 / 25.4);
        var (frameLeft, frameTop, frameRight, frameBottom) = (I32(data, 24), I32(data, 28), I32(data, 32), I32(data, 36));
        var (boundsLeft, boundsTop, boundsRight, boundsBottom) = (I32(data, 8), I32(data, 12), I32(data, 16), I32(data, 20));

        // The frame (hundredths of a millimetre) is the picture; the bounds (device pixels) stand in when it is empty.
        (double X, double Y, double Width, double Height) view;
        if (frameRight > frameLeft && frameBottom > frameTop)
        {
            view = (frameLeft / 100.0 * pixelsPerMmX, frameTop / 100.0 * pixelsPerMmY,
                (frameRight - (double)frameLeft) / 100 * pixelsPerMmX, (frameBottom - (double)frameTop) / 100 * pixelsPerMmY);
        }
        else if (boundsRight >= boundsLeft && boundsBottom >= boundsTop)
        {
            view = (boundsLeft, boundsTop, boundsRight - (double)boundsLeft + 1, boundsBottom - (double)boundsTop + 1);
        }
        else
        {
            throw new ImageException("The EMF picture has no size.");
        }

        var canvas = new MetafileCanvas(warn, view, view.Width / pixelsPerMmX / 25.4 * 72, view.Height / pixelsPerMmY / 25.4 * 72, 1)
        {
            PixelsPerMmX = pixelsPerMmX,
            PixelsPerMmY = pixelsPerMmY,
            Media = media,
        };
        var objects = new Dictionary<uint, object>();
        var emfPlus = false;
        var offset = 0;
        while (offset + 8 <= data.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
            if (size < 8 || size % 4 != 0 || size > data.Length - offset)
            {
                canvas.Report("damaged records at the end are left out");
                break;
            }

            var record = data.Slice(offset, (int)size);
            offset += (int)size;
            if (type == 14)
            {
                break;
            }

            try
            {
                Record(canvas, objects, type, record, ref emfPlus);
            }
            catch (Exception exception) when (Metafile.IsDamage(exception))
            {
                canvas.Report("damaged records are left out");
            }

            canvas.CheckSize();
        }

        // A dual picture is drawn from its GDI records; when they draw nothing, the picture is in the EMF+ records.
        if (emfPlus && canvas.Elements == 0)
        {
            throw new ImageException("The picture is drawn by EMF+ records, which are not translated.");
        }

        return canvas.Finish();
    }

    private static void Record(MetafileCanvas canvas, Dictionary<uint, object> objects, uint type, ReadOnlySpan<byte> r, ref bool emfPlus)
    {
        var state = canvas.State;
        switch (type)
        {
            case 2 or 85: canvas.Poly([Points(r, type == 85)], closed: false, bezier: true); break;
            case 3 or 86: canvas.Poly([Points(r, type == 86)], closed: true); break;
            case 4 or 87: canvas.Poly([Points(r, type == 87)], closed: false); break;
            case 5 or 88: canvas.PolyTo(Points(r, type == 88), bezier: true); break;
            case 6 or 89: canvas.PolyTo(Points(r, type == 89), bezier: false); break;
            case 7 or 90: canvas.Poly(PolyPoints(r, type == 90), closed: false); break;
            case 8 or 91: canvas.Poly(PolyPoints(r, type == 91), closed: true); break;
            case 9 when I32(r, 8) != 0 && I32(r, 12) != 0: (state.WindowWidth, state.WindowHeight) = (I32(r, 8), I32(r, 12)); break;
            case 10: (state.WindowX, state.WindowY) = (I32(r, 8), I32(r, 12)); break;
            case 11 when I32(r, 8) != 0 && I32(r, 12) != 0: (state.ViewportWidth, state.ViewportHeight) = (I32(r, 8), I32(r, 12)); break;
            case 12: (state.ViewportX, state.ViewportY) = (I32(r, 8), I32(r, 12)); break;
            case 15: canvas.Pixel(I32(r, 8), I32(r, 12), U32(r, 16)); break;
            case 17: state.MapMode = I32(r, 8); break;
            case 18: state.Opaque = I32(r, 8) == 2; break;
            case 19: state.EvenOdd = I32(r, 8) != 2; break;
            case 22: state.TextAlign = I32(r, 8); break;
            case 24: state.TextColor = U32(r, 8); break;
            case 25: state.BackColor = U32(r, 8); break;
            case 27: canvas.MoveTo(I32(r, 8), I32(r, 12)); break;
            case 29: canvas.ExcludeClip(I32(r, 8), I32(r, 12), I32(r, 16), I32(r, 20)); break;
            case 30: canvas.IntersectClip(I32(r, 8), I32(r, 12), I32(r, 16), I32(r, 20)); break;
            case 31 when I32(r, 12) != 0 && I32(r, 20) != 0 && I32(r, 8) != 0 && I32(r, 16) != 0:
                state.ViewportWidth = state.ViewportWidth * I32(r, 8) / I32(r, 12);
                state.ViewportHeight = state.ViewportHeight * I32(r, 16) / I32(r, 20);
                break;
            case 32 when I32(r, 12) != 0 && I32(r, 20) != 0 && I32(r, 8) != 0 && I32(r, 16) != 0:
                state.WindowWidth = state.WindowWidth * I32(r, 8) / I32(r, 12);
                state.WindowHeight = state.WindowHeight * I32(r, 16) / I32(r, 20);
                break;
            case 33: canvas.Save(); break;
            case 34: canvas.Restore(I32(r, 8)); break;
            case 35: state.World = Transform(r, 8); break;
            case 36:
                state.World = I32(r, 32) switch
                {
                    1 => Affine.Identity,
                    2 => state.World.After(Transform(r, 8)),
                    3 => Transform(r, 8).After(state.World),
                    4 => Transform(r, 8),
                    _ => state.World,
                };
                break;
            case 37: Select(canvas, objects, U32(r, 8)); break;
            case 38: objects[U32(r, 8)] = new MetafilePen(I32(r, 12), I32(r, 16), U32(r, 24), I32(r, 16) == 0); break;
            case 39: objects[U32(r, 8)] = Brush(I32(r, 12), U32(r, 16), I32(r, 20)); break;
            case 40: objects.Remove(U32(r, 8)); break;
            case 41: canvas.AngleArc(I32(r, 8), I32(r, 12), U32(r, 16), F32(r, 20), F32(r, 24)); break;
            case 42: canvas.Ellipse(I32(r, 8), I32(r, 12), I32(r, 16), I32(r, 20)); break;
            case 43: canvas.Rectangle(I32(r, 8), I32(r, 12), I32(r, 16), I32(r, 20)); break;
            case 44: canvas.RoundRectangle(I32(r, 8), I32(r, 12), I32(r, 16), I32(r, 20), I32(r, 24), I32(r, 28)); break;
            case 45 or 46 or 47 or 55:
                var kind = type switch { 45 => MetafileCanvas.ArcKind.Arc, 46 => MetafileCanvas.ArcKind.Chord, 47 => MetafileCanvas.ArcKind.Pie, _ => MetafileCanvas.ArcKind.ArcTo };
                canvas.Arc(kind, I32(r, 8), I32(r, 12), I32(r, 16), I32(r, 20), I32(r, 24), I32(r, 28), I32(r, 32), I32(r, 36));
                break;
            case 48: canvas.State.Palette = (objects.GetValueOrDefault(U32(r, 8)) as MetafilePalette)?.Colors; break;
            case 49: objects[U32(r, 8)] = WmfPlayer.Palette(r, 16, BinaryPrimitives.ReadUInt16LittleEndian(r[14..])); break;
            case 56 or 92:
                var drawn = Points(r, type == 92);
                var types = r.Slice(28 + drawn.Count * (type == 92 ? 4 : 8), drawn.Count);
                canvas.PolyDraw(drawn, types);
                break;
            case 108: SmallText(canvas, r); break;
            case 54: canvas.LineTo(I32(r, 8), I32(r, 12)); break;
            case 57: state.Clockwise = I32(r, 8) == 2; break;
            case 58: state.MiterLimit = U32(r, 8); break;
            case 59: canvas.BeginPath(); break;
            case 60: break;
            case 61: canvas.CloseFigure(); break;
            case 62 or 63 or 64:
                if (canvas.TakePath() is { } path)
                {
                    canvas.DrawPath(path, fill: type != 64, stroke: type != 62);
                }

                break;
            case 67:
                if (canvas.TakePath() is { } clip)
                {
                    canvas.Clip(clip, I32(r, 8), canvas.State.EvenOdd);
                }

                break;
            case 68: canvas.AbortPath(); break;
            case 70: emfPlus |= EmfPlus(r); break;
            case 71 or 74:
                var brush = type == 71 ? (objects.GetValueOrDefault(U32(r, 28)) ?? Stock(U32(r, 28))) as MetafileBrush : state.Brush;
                if (brush is not null && Region(r, type == 71 ? 32 : 28, I32(r, 24)) is { Count: > 0 } fills)
                {
                    canvas.FillArea(string.Concat(fills.Select(box => canvas.RectanglePath(box.Left, box.Top, box.Right, box.Bottom))), brush);
                }

                break;
            case 75:
                var size = I32(r, 8);
                var mode = I32(r, 12);
                if (size == 0)
                {
                    if (mode == 5)
                    {
                        canvas.ResetClip();
                    }
                }
                else if (Region(r, 16, size) is { } region)
                {
                    // A clipping region is in device units, which are the output's.
                    canvas.Clip(region.Count == 0 ? "M0 0Z" : MetafileCanvas.RegionPath(region), mode, evenOdd: false);
                }

                break;
            case 76 or 77 or 114: Blit(canvas, r, type); break;
            case 80:
                // SetDIBitsToDevice: the source rectangle drawn at its own size.
                Picture(canvas, r, 48, 56, I32(r, 32), I32(r, 36), I32(r, 40), I32(r, 44), I32(r, 24), I32(r, 28), I32(r, 40), I32(r, 44), U32(r, 64));
                break;
            case 81:
                if (MetafileCanvas.BitmapKey(U32(r, 68)) is not { } key)
                {
                    canvas.Report("bitmaps drawn with a raster operation other than copy are left out");
                    break;
                }

                Picture(canvas, r, 48, 56, I32(r, 32), I32(r, 36), I32(r, 40), I32(r, 44), I32(r, 24), I32(r, 28), I32(r, 72), I32(r, 76), U32(r, 64), key: key);
                break;
            case 82: objects[U32(r, 8)] = Font(r); break;
            case 83 or 84: Text(canvas, r, wide: type == 84); break;
            case 93 or 94:
                // CreateMonoBrush and CreateDIBPatternBrushPt: the bitmap's average colour.
                objects[U32(r, 8)] = U32(r, 12) != 0 && type == 94
                    ? new MetafileBrush(3, 0, 0)
                    : canvas.PatternBrush(r.Slice(I32(r, 16), I32(r, 20)), r.Slice(I32(r, 24), I32(r, 28)));
                break;
            case 95: objects[U32(r, 8)] = ExtendedPen(r); break;

            // Without effect on the drawing: brush origin, mapper flags, mixing modes, colour adjustment, the meta region,
            // palettes, flattening, colour management, layout and justification, end of path.
            case 1 or 13 or 16 or 20 or 21 or 23 or 28 or 48 or 50 or 51 or 52 or 65 or 98 or 99 or 100 or 101 or 104
                or 109 or 111 or 112 or 113 or 115 or 119 or 120 or 121 or 122:
                break;
            default:
                canvas.Report(type switch
                {
                    26 => "moved clipping regions are left out",
                    53 => "flood fills are left out",
                    66 => "widened paths are left out",
                    72 or 73 => "framed and inverted regions are left out",
                    78 or 79 or 116 => "masked, parallelogram and transparent bitmap transfers are left out",
                    96 or 97 => "PolyTextOut records are left out",
                    118 => "gradient fills are left out",
                    _ => "EMF records of an unknown type are left out",
                });
                break;
        }
    }

    private static void Select(MetafileCanvas canvas, Dictionary<uint, object> objects, uint handle)
    {
        var selected = (handle & 0x80000000) != 0 ? Stock(handle) : objects.GetValueOrDefault(handle);
        switch (selected)
        {
            case MetafilePen pen: canvas.State.Pen = pen; break;
            case MetafileBrush brush: canvas.State.Brush = brush; break;
            case MetafileFont font: canvas.State.Font = font; break;
        }
    }

    private static object? Stock(uint handle) => (handle & 0x7FFFFFFF) switch
    {
        0 => MetafileBrush.White,
        1 => new MetafileBrush(0, 0xC0C0C0, 0),
        2 => new MetafileBrush(0, 0x808080, 0),
        3 => new MetafileBrush(0, 0x404040, 0),
        4 => new MetafileBrush(0, 0, 0),
        5 => new MetafileBrush(1, 0, 0),
        6 => new MetafilePen(0, 0, 0xFFFFFF, true),
        7 => MetafilePen.Black,
        8 => new MetafilePen(5, 0, 0, true),
        >= 10 and <= 17 => MetafileFont.Default,
        18 => MetafileBrush.White,
        19 => MetafilePen.Black,
        _ => null,
    };

    /// <summary>A brush of LOGBRUSH: solid, null, hatched; other styles are kept as pattern brushes (reported when used).</summary>
    internal static MetafileBrush Brush(int style, uint color, int hatch) => style switch
    {
        0 or 1 or 2 => new MetafileBrush(style, color, hatch),
        _ => new MetafileBrush(3, color, 0),
    };

    private static MetafilePen ExtendedPen(ReadOnlySpan<byte> r)
    {
        var style = I32(r, 28);
        var geometric = (style & 0xF0000) == 0x10000;
        var width = U32(r, 32);
        var brushStyle = I32(r, 36);
        var count = U32(r, 48);
        double[]? dashes = null;
        if ((style & 0xF) == 7 && count is > 0 and <= 16)
        {
            dashes = new double[count];
            for (var index = 0; index < count; index++)
            {
                dashes[index] = U32(r, 52 + index * 4);
            }
        }

        // A pen of the null brush draws nothing; hatched and pattern pens are drawn in their colour.
        return new MetafilePen(brushStyle == 1 ? 5 : style, width, U32(r, 40), !geometric || width == 0, dashes);
    }

    private static MetafileFont Font(ReadOnlySpan<byte> r)
    {
        var face = Encoding.Unicode.GetString(r.Slice(40, Math.Min(64, r.Length - 40)));
        var end = face.IndexOf('\0');
        return new MetafileFont(I32(r, 12), I32(r, 20), I32(r, 28), r[32] != 0, r[33] != 0, r[34] != 0, r[35], end >= 0 ? face[..end] : face);
    }

    private static void Text(MetafileCanvas canvas, ReadOnlySpan<byte> r, bool wide)
    {
        var count = Math.Max(0, I32(r, 44));
        var options = I32(r, 52);
        (double, double, double, double)? box = I32(r, 64) > I32(r, 56) && I32(r, 68) > I32(r, 60) ? (I32(r, 56), I32(r, 60), I32(r, 64), I32(r, 68)) : null;
        if ((options & 0x10) != 0)
        {
            canvas.Report("text given as glyph numbers is left out");
            count = 0;
        }

        var stringOffset = I32(r, 48);
        var text = count == 0 ? ""
            : wide ? Encoding.Unicode.GetString(r.Slice(stringOffset, checked(count * 2)))
            : canvas.TextEncoding(canvas.State.Font.Charset).GetString(r.Slice(stringOffset, count));
        double[]? advances = null, rises = null;
        var dxOffset = I32(r, 72);
        var pairs = (options & 0x2000) != 0;
        if (count > 0 && dxOffset > 0 && dxOffset + (long)count * (pairs ? 8 : 4) <= r.Length)
        {
            advances = new double[count];
            rises = pairs ? new double[count] : null;
            for (var index = 0; index < count; index++)
            {
                advances[index] = I32(r, dxOffset + index * (pairs ? 8 : 4));
                if (rises is not null)
                {
                    rises[index] = I32(r, dxOffset + index * 8 + 4);
                }
            }
        }

        canvas.Text(I32(r, 36), I32(r, 40), text, advances, rises, (options & 0x2) != 0 ? box : null, (options & 0x4) != 0 ? box : null);
    }

    /// <summary>EMR_SMALLTEXTOUT: a reference point, the options, an optional rectangle, 8- or 16-bit characters.</summary>
    private static void SmallText(MetafileCanvas canvas, ReadOnlySpan<byte> r)
    {
        var count = Math.Max(0, I32(r, 16));
        var options = I32(r, 20);
        var hasBox = (options & 0x100) == 0;
        (double, double, double, double)? box = hasBox ? (I32(r, 36), I32(r, 40), I32(r, 44), I32(r, 48)) : null;
        var at = hasBox ? 52 : 36;
        var text = (options & 0x200) != 0
            ? canvas.TextEncoding(canvas.State.Font.Charset).GetString(r.Slice(at, count))
            : Encoding.Unicode.GetString(r.Slice(at, checked(count * 2)));
        canvas.Text(I32(r, 8), I32(r, 12), text, null, null, (options & 0x2) != 0 ? box : null, (options & 0x4) != 0 ? box : null);
    }

    private static void Blit(MetafileCanvas canvas, ReadOnlySpan<byte> r, uint type)
    {
        var (x, y, width, height) = (I32(r, 24), I32(r, 28), I32(r, 32), I32(r, 36));
        var operation = U32(r, 40);
        var infoSize = I32(r, 88);
        if (type == 114)
        {
            // AlphaBlend: the constant alpha, and the bitmap's own when AC_SRC_ALPHA is set.
            var constant = r[42] / 255.0;
            Picture(canvas, r, 84, 92, I32(r, 44), I32(r, 48), I32(r, 100), I32(r, 104), x, y, width, height, U32(r, 80), alpha: r[43] == 1, opacity: constant);
            return;
        }

        if (infoSize == 0)
        {
            canvas.Fill(operation, x, y, width, height);
            return;
        }

        if (MetafileCanvas.BitmapKey(operation) is not { } key)
        {
            canvas.Report("bitmaps drawn with a raster operation other than copy are left out");
            return;
        }

        var (sourceWidth, sourceHeight) = type == 77 ? (I32(r, 100), I32(r, 104)) : (width, height);
        Picture(canvas, r, 84, 92, I32(r, 44), I32(r, 48), sourceWidth, sourceHeight, x, y, width, height, U32(r, 80), key: key);
    }

    /// <summary>A bitmap whose BITMAPINFO offset and size are at <paramref name="infoAt"/>, its bits' at <paramref name="bitsAt"/>.</summary>
    private static void Picture(MetafileCanvas canvas, ReadOnlySpan<byte> r, int infoAt, int bitsAt, int sourceX, int sourceY, int sourceWidth, int sourceHeight,
        double x, double y, double width, double height, uint usage, bool alpha = false, double opacity = 1, MetafileCanvas.ColorKey key = MetafileCanvas.ColorKey.None)
    {
        if (I32(r, infoAt + 4) == 0)
        {
            return;
        }

        if (usage != 0)
        {
            canvas.Report("bitmaps with palette indices are left out");
            return;
        }

        var info = r.Slice(I32(r, infoAt), I32(r, infoAt + 4));
        var bits = r.Slice(I32(r, bitsAt), I32(r, bitsAt + 4));

        // The source's y counts from the bottom row of a bottom-up bitmap.
        var bitmapHeight = info.Length >= 12 && BinaryPrimitives.ReadInt32LittleEndian(info) != 12 ? I32(info, 8) : 0;
        var top = bitmapHeight > 0 ? bitmapHeight - sourceY - Math.Abs(sourceHeight) : sourceY;
        canvas.Picture(info, bits, (sourceX, top, sourceWidth, sourceHeight), x, y, width, height, alpha, opacity, key);
    }

    /// <summary>An EMR_COMMENT with EMF+ records.</summary>
    private static bool EmfPlus(ReadOnlySpan<byte> r) => r.Length >= 16 && U32(r, 12) == 0x2B464D45;

    /// <summary>
    /// Points or rectangles one record may hold: the size limit of the picture is checked after a record, and a point
    /// of four bytes becomes up to thirty characters, copied several times on the way.
    /// </summary>
    private const int MaxRecordItems = 1_000_000;

    /// <summary>The rectangles of RGNDATA at <paramref name="at"/>; null for a damaged one.</summary>
    private static List<(double Left, double Top, double Right, double Bottom)>? Region(ReadOnlySpan<byte> r, int at, int size)
    {
        if (size < 32 || at + (long)size > r.Length)
        {
            return null;
        }

        var count = I32(r, at + 8);
        if (count is < 0 or > MaxRecordItems || 32 + (long)count * 16 > size)
        {
            return null;
        }

        var rectangles = new List<(double, double, double, double)>(count);
        for (var index = 0; index < count; index++)
        {
            var at16 = at + 32 + index * 16;
            rectangles.Add((I32(r, at16), I32(r, at16 + 4), I32(r, at16 + 8), I32(r, at16 + 12)));
        }

        return rectangles;
    }

    /// <summary>The points of a Poly… record: bounds, count, points (32- or 16-bit).</summary>
    private static List<(double X, double Y)> Points(ReadOnlySpan<byte> r, bool small) => ReadPoints(r, 28, I32(r, 24), small);

    private static List<IReadOnlyList<(double X, double Y)>> PolyPoints(ReadOnlySpan<byte> r, bool small)
    {
        var polygons = I32(r, 24);
        var total = I32(r, 28);
        if (polygons < 0 || 32 + (long)polygons * 4 > r.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(r));
        }

        var at = 32 + polygons * 4;
        var all = ReadPoints(r, at, total, small);
        var result = new List<IReadOnlyList<(double X, double Y)>>(polygons);
        var start = 0;
        for (var index = 0; index < polygons; index++)
        {
            var count = I32(r, 32 + index * 4);
            if (count < 0 || start + (long)count > all.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(r));
            }

            result.Add(all.GetRange(start, count));
            start += count;
        }

        return result;
    }

    internal static List<(double X, double Y)> ReadPoints(ReadOnlySpan<byte> r, int at, int count, bool small)
    {
        var size = small ? 4 : 8;
        if (count is < 0 or > MaxRecordItems || at + (long)count * size > r.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(r));
        }

        var points = new List<(double X, double Y)>(count);
        for (var index = 0; index < count; index++)
        {
            var point = at + index * size;
            points.Add(small
                ? (BinaryPrimitives.ReadInt16LittleEndian(r[point..]), BinaryPrimitives.ReadInt16LittleEndian(r[(point + 2)..]))
                : (I32(r, point), I32(r, point + 4)));
        }

        return points;
    }

    private static Affine Transform(ReadOnlySpan<byte> r, int at)
    {
        var transform = new Affine(F32(r, at), F32(r, at + 4), F32(r, at + 8), F32(r, at + 12), F32(r, at + 16), F32(r, at + 20));
        return double.IsFinite(transform.A + transform.B + transform.C + transform.D + transform.E + transform.F) ? transform : Affine.Identity;
    }

    private static int I32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data[at..]);

    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private static float F32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadSingleLittleEndian(data[at..]);
}
