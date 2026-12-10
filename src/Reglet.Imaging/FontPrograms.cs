using System.Text;

namespace Reglet;

/// <summary>A font file that does not hold what its tables promise; the glyph or font is left out.</summary>
internal sealed class FontDamageException : Exception
{
    public FontDamageException() : base("The font program is damaged.")
    {
    }
}

/// <summary>
/// An embedded font program as far as the rasterizer draws it: glyph outlines by glyph index, and the ways a PDF font
/// finds a glyph (by name, by built-in code, by CID). Outlines are in glyph units; <see cref="Matrix"/> maps them to
/// text space (1 unit = the font size).
/// </summary>
internal abstract class FontProgram
{
    /// <summary>The most glyphs a font program may hold; the formats count them in 16 bits.</summary>
    public const int MaxGlyphs = 65_536;

    /// <summary>The points one glyph outline may have, composites and accents included.</summary>
    public const int MaxGlyphPoints = 65_536;

    /// <summary>The most composite components one TrueType glyph may place, nested ones included.</summary>
    public const int MaxComponents = 1024;

    private readonly Dictionary<int, RasterPath?> _outlines = [];

    /// <summary>The operators, points and components read so far: the page's work counts them.</summary>
    internal long Effort;

    public Affine Matrix { get; protected set; } = new(0.001, 0, 0, 0.001, 0, 0);

    public abstract int GlyphCount { get; }

    /// <summary>The outline of a glyph, read once; null when the glyph is missing or damaged.</summary>
    public RasterPath? Outline(int glyph)
    {
        if (glyph < 0 || glyph >= GlyphCount)
        {
            return null;
        }

        if (!_outlines.TryGetValue(glyph, out var outline))
        {
            try
            {
                outline = Read(glyph);
            }
            catch (Exception exception) when (exception is FontDamageException or IndexOutOfRangeException or ArgumentException or OverflowException or InvalidOperationException)
            {
                outline = null;
            }

            _outlines[glyph] = outline;
        }

        return outline;
    }

    protected abstract RasterPath? Read(int glyph);

    public virtual int? GlyphOfName(string name) => null;

    /// <summary>The glyph the font's own encoding gives a code (Type 1 and CFF fonts have one).</summary>
    public virtual int? GlyphOfCode(int code) => null;

    /// <summary>The glyph of a CID in a CID-keyed CFF font; other fonts take the CID as the glyph.</summary>
    public virtual int GlyphOfCid(int cid) => cid;

    /// <summary>The matrix of one glyph (a CID-keyed CFF font may give each font dict its own).</summary>
    public virtual Affine MatrixOf(int glyph) => Matrix;

    /// <summary>Loads an sfnt (TrueType or OpenType), a bare CFF or a Type 1 program by its first bytes.</summary>
    public static FontProgram? Open(byte[] data, int length1 = 0)
    {
        if (data.Length < 4)
        {
            return null;
        }

        try
        {
            var tag = Bytes.U32(data, 0);
            if (tag is 0x00010000 or 0x74727565 or 0x4F54544F or 0x74746366)
            {
                return TrueTypeProgram.Load(data);
            }

            if (data[0] == 1 && data[1] == 0)
            {
                return CffProgram.Load(data, 0, data.Length);
            }

            if (data[0] == 0x80 || data[0] == '%')
            {
                return Type1Program.Load(data, length1);
            }
        }
        catch (Exception exception) when (exception is FontDamageException or IndexOutOfRangeException or ArgumentException or OverflowException)
        {
        }

        return null;
    }
}

/// <summary>Big-endian reads that fail as <see cref="FontDamageException"/>.</summary>
internal static class Bytes
{
    public static int U8(byte[] data, int at) => (uint)at < (uint)data.Length ? data[at] : throw new FontDamageException();

    public static int U16(byte[] data, int at) => (U8(data, at) << 8) | U8(data, at + 1);

    public static int S16(byte[] data, int at) => (short)U16(data, at);

    public static uint U32(byte[] data, int at) => ((uint)U16(data, at) << 16) | (uint)U16(data, at + 2);

    public static int Offset(byte[] data, int at, int size)
    {
        var value = 0L;
        for (var index = 0; index < size; index++)
        {
            value = (value << 8) | (uint)U8(data, at + index);
        }

        return value > int.MaxValue ? throw new FontDamageException() : (int)value;
    }
}

/// <summary>An sfnt font: TrueType outlines from <c>glyf</c>, or the CFF of an OpenType font.</summary>
internal sealed class TrueTypeProgram : FontProgram
{
    /// <summary>How deep composite glyphs may nest.</summary>
    private const int MaxDepth = 8;

    private readonly byte[] _data;
    private readonly int _glyf;
    private readonly int _glyfLength;
    private readonly int[] _loca;
    private readonly List<(int Platform, int Encoding, int Offset, int End)> _cmaps = [];
    private readonly (int Offset, int Length)? _post;
    private Dictionary<string, int>? _names;

    private TrueTypeProgram(byte[] data, int glyf, int glyfLength, int[] loca, int unitsPerEm, (int, int)? post)
    {
        _data = data;
        _glyf = glyf;
        _glyfLength = glyfLength;
        _loca = loca;
        _post = post;
        Matrix = new Affine(1.0 / unitsPerEm, 0, 0, 1.0 / unitsPerEm, 0, 0);
    }

    public override int GlyphCount => _loca.Length - 1;

    /// <summary>The font file the program was read from.</summary>
    public byte[] Data => _data;

    public static FontProgram? Load(byte[] data)
    {
        var start = 0;
        if (Bytes.U32(data, 0) == 0x74746366)
        {
            // A collection: the first font.
            start = (int)Math.Min(Bytes.U32(data, 12), int.MaxValue);
        }

        var tables = new Dictionary<string, (int Offset, int Length)>();
        var count = Bytes.U16(data, start + 4);
        for (var index = 0; index < count; index++)
        {
            var record = start + 12 + index * 16;
            var tag = Encoding.ASCII.GetString(data, record, 4);
            var offset = Bytes.U32(data, record + 8);
            var length = Bytes.U32(data, record + 12);
            if (offset < (uint)data.Length)
            {
                // A table cut short by the file keeps what is there.
                tables[tag] = ((int)offset, (int)Math.Min(length, (uint)data.Length - offset));
            }
        }

        if (!tables.ContainsKey("glyf") && tables.TryGetValue("CFF ", out var cff))
        {
            return CffProgram.Load(data, cff.Offset, cff.Offset + cff.Length);
        }

        if (!tables.TryGetValue("glyf", out var glyf) || !tables.TryGetValue("loca", out var loca))
        {
            return null;
        }

        var unitsPerEm = 1000;
        var longOffsets = false;
        if (tables.TryGetValue("head", out var head) && head.Length >= 54)
        {
            unitsPerEm = Bytes.U16(data, head.Offset + 18) is >= 16 and <= 16384 and var units ? units : 1000;
            longOffsets = Bytes.S16(data, head.Offset + 50) == 1;
        }
        else
        {
            longOffsets = false;
        }

        // The glyph count is what maxp says and loca can hold (PDF subsets often lack maxp).
        var entrySize = longOffsets ? 4 : 2;
        var fit = loca.Length / entrySize - 1;
        var glyphs = tables.TryGetValue("maxp", out var maxp) && maxp.Length >= 6 ? Math.Min(Bytes.U16(data, maxp.Offset + 4), fit) : fit;
        glyphs = Math.Clamp(glyphs, 0, MaxGlyphs);
        var offsets = new int[glyphs + 1];
        for (var index = 0; index <= glyphs; index++)
        {
            var value = longOffsets ? Bytes.U32(data, loca.Offset + index * 4) : (uint)Bytes.U16(data, loca.Offset + index * 2) * 2;
            offsets[index] = (int)Math.Min(value, (uint)glyf.Length);
        }

        var program = new TrueTypeProgram(data, glyf.Offset, glyf.Length, offsets, unitsPerEm, tables.TryGetValue("post", out var post) ? post : null);
        if (tables.TryGetValue("cmap", out var cmap) && cmap.Length >= 4)
        {
            var subtables = Bytes.U16(data, cmap.Offset + 2);
            for (var index = 0; index < subtables && index < 64; index++)
            {
                var record = cmap.Offset + 4 + index * 8;
                if (record + 8 > cmap.Offset + cmap.Length)
                {
                    break;
                }

                var offset = Bytes.U32(data, record + 4);
                if (offset < (uint)cmap.Length)
                {
                    program._cmaps.Add((Bytes.U16(data, record), Bytes.U16(data, record + 2), cmap.Offset + (int)offset, cmap.Offset + cmap.Length));
                }
            }
        }

        return program;
    }

    public bool HasCmap(int platform, int encoding) => _cmaps.Exists(cmap => cmap.Platform == platform && cmap.Encoding == encoding);

    /// <summary>The glyph of a code in the cmap subtable of a platform and encoding, or null.</summary>
    public int? Lookup(int platform, int encoding, int code)
    {
        foreach (var cmap in _cmaps)
        {
            if (cmap.Platform == platform && cmap.Encoding == encoding)
            {
                try
                {
                    if (LookupIn(cmap.Offset, cmap.End, code) is { } glyph and > 0)
                    {
                        return glyph;
                    }
                }
                catch (FontDamageException)
                {
                }
            }
        }

        return null;
    }

    private int? LookupIn(int table, int end, int code)
    {
        var data = _data;
        switch (Bytes.U16(data, table))
        {
            case 0:
                return code is >= 0 and < 256 && table + 6 + code < end ? Bytes.U8(data, table + 6 + code) : null;
            case 4:
                var segments = Bytes.U16(data, table + 6) / 2;
                var ends = table + 14;
                var starts = ends + segments * 2 + 2;
                var deltas = starts + segments * 2;
                var ranges = deltas + segments * 2;
                if (ranges + segments * 2 > end || code is < 0 or > 0xFFFF)
                {
                    return null;
                }

                // The segments are sorted by their end codes: the first that ends at or after the code.
                var (low, high) = (0, segments);
                while (low < high)
                {
                    var middle = (low + high) / 2;
                    if (Bytes.U16(data, ends + middle * 2) < code)
                    {
                        low = middle + 1;
                    }
                    else
                    {
                        high = middle;
                    }
                }

                if (low >= segments || code < Bytes.U16(data, starts + low * 2))
                {
                    return null;
                }

                var first = Bytes.U16(data, starts + low * 2);
                var delta = Bytes.U16(data, deltas + low * 2);
                var range = Bytes.U16(data, ranges + low * 2);
                if (range == 0)
                {
                    return (code + delta) & 0xFFFF;
                }

                var at = ranges + low * 2 + range + (code - first) * 2;
                var glyph = at + 2 <= end ? Bytes.U16(data, at) : 0;
                return glyph == 0 ? null : (glyph + delta) & 0xFFFF;
            case 6:
                var firstCode = Bytes.U16(data, table + 6);
                var count = Bytes.U16(data, table + 8);
                return code >= firstCode && code < firstCode + count ? Bytes.U16(data, table + 10 + (code - firstCode) * 2) : null;
            case 12:
                // The groups are sorted by their first codes: the last that starts at or before the code.
                var groups = (int)Math.Min(Bytes.U32(data, table + 12), (uint)Math.Max(0, (end - table - 16) / 12));
                var (from, to) = (0, groups);
                while (from < to)
                {
                    var middle = (from + to) / 2;
                    if (Bytes.U32(data, table + 16 + middle * 12) <= (uint)code)
                    {
                        from = middle + 1;
                    }
                    else
                    {
                        to = middle;
                    }
                }

                if (from == 0)
                {
                    return null;
                }

                var group = table + 16 + (from - 1) * 12;
                var start = Bytes.U32(data, group);
                if ((uint)code > Bytes.U32(data, group + 4))
                {
                    return null;
                }

                var found = Bytes.U32(data, group + 8) + ((uint)code - start);
                return found < MaxGlyphs ? (int)found : null;
            default:
                return null;
        }
    }

    /// <summary>A glyph by its name in a <c>post</c> table of format 2.</summary>
    public override int? GlyphOfName(string name)
    {
        if (_names is null)
        {
            _names = [];
            try
            {
                ReadPostNames(_names);
            }
            catch (FontDamageException)
            {
            }
        }

        return _names.TryGetValue(name, out var glyph) ? glyph : null;
    }

    private void ReadPostNames(Dictionary<string, int> names)
    {
        if (_post is not { } post || post.Length < 34 || Bytes.U32(_data, post.Offset) != 0x00020000)
        {
            return;
        }

        var count = Math.Min(Bytes.U16(_data, post.Offset + 32), GlyphCount);
        var strings = new List<string>();
        var at = post.Offset + 34 + Bytes.U16(_data, post.Offset + 32) * 2;
        var end = post.Offset + post.Length;
        while (at < end && strings.Count < MaxGlyphs)
        {
            var length = Bytes.U8(_data, at);
            if (at + 1 + length > end)
            {
                break;
            }

            strings.Add(Encoding.ASCII.GetString(_data, at + 1, length));
            at += 1 + length;
        }

        for (var glyph = 0; glyph < count; glyph++)
        {
            var index = Bytes.U16(_data, post.Offset + 34 + glyph * 2);
            var name = index < 258 ? FontEncodings.MacGlyphs[index] : index - 258 < strings.Count ? strings[index - 258] : null;
            if (name is not null)
            {
                names.TryAdd(name, glyph);
            }
        }
    }

    protected override RasterPath? Read(int glyph)
    {
        var path = new RasterPath();
        var points = 0;
        var components = 0;
        AddGlyph(path, glyph, Affine.Identity, 0, ref points, ref components);
        return path;
    }

    private void AddGlyph(RasterPath path, int glyph, Affine transform, int depth, ref int points, ref int components)
    {
        Effort++;
        if (glyph < 0 || glyph >= GlyphCount || depth > MaxDepth || ++components > MaxComponents)
        {
            throw new FontDamageException();
        }

        var start = _loca[glyph];
        var end = _loca[glyph + 1];
        if (end <= start)
        {
            return; // an empty glyph, a space
        }

        var at = _glyf + start;
        var limit = _glyf + end;
        var contours = Bytes.S16(_data, at);
        if (contours >= 0)
        {
            AddSimple(path, at, limit, contours, transform, ref points);
            return;
        }

        // A composite: components placed by offsets (point matching is taken as no offset) and a 2×2 transform.
        at += 10;
        for (var component = 0; component < 256; component++)
        {
            var flags = Bytes.U16(_data, at);
            var index = Bytes.U16(_data, at + 2);
            at += 4;
            double dx, dy;
            if ((flags & 1) != 0)
            {
                (dx, dy) = (Bytes.S16(_data, at), Bytes.S16(_data, at + 2));
                at += 4;
            }
            else
            {
                (dx, dy) = ((sbyte)Bytes.U8(_data, at), (sbyte)Bytes.U8(_data, at + 1));
                at += 2;
            }

            if ((flags & 2) == 0)
            {
                (dx, dy) = (0, 0);
            }

            double a = 1, b = 0, c = 0, d = 1;
            if ((flags & 8) != 0)
            {
                a = d = F2Dot14(at);
                at += 2;
            }
            else if ((flags & 0x40) != 0)
            {
                (a, d) = (F2Dot14(at), F2Dot14(at + 2));
                at += 4;
            }
            else if ((flags & 0x80) != 0)
            {
                (a, b, c, d) = (F2Dot14(at), F2Dot14(at + 2), F2Dot14(at + 4), F2Dot14(at + 6));
                at += 8;
            }

            AddGlyph(path, index, transform.After(new Affine(a, b, c, d, dx, dy)), depth + 1, ref points, ref components);
            if ((flags & 0x20) == 0 || at >= limit)
            {
                break;
            }
        }
    }

    private double F2Dot14(int at) => Bytes.S16(_data, at) / 16384.0;

    private void AddSimple(RasterPath path, int at, int limit, int contours, Affine transform, ref int points)
    {
        var data = _data;
        var ends = new int[contours];
        var count = 0;
        for (var index = 0; index < contours; index++)
        {
            ends[index] = Bytes.U16(data, at + 10 + index * 2);
            if (index > 0 && ends[index] < count)
            {
                throw new FontDamageException();
            }

            count = ends[index] + 1;
        }

        points += count;
        Effort += count;
        if (points > MaxGlyphPoints)
        {
            throw new FontDamageException();
        }

        var cursor = at + 10 + contours * 2;
        cursor += 2 + Bytes.U16(data, cursor);
        var flags = new byte[count];
        for (var index = 0; index < count;)
        {
            var flag = (byte)Bytes.U8(data, cursor++);
            flags[index++] = flag;
            if ((flag & 8) != 0)
            {
                for (var repeat = Bytes.U8(data, cursor++); repeat > 0 && index < count; repeat--)
                {
                    flags[index++] = flag;
                }
            }
        }

        var xs = new int[count];
        var ys = new int[count];
        var value = 0;
        for (var index = 0; index < count; index++)
        {
            var flag = flags[index];
            if ((flag & 2) != 0)
            {
                var step = Bytes.U8(data, cursor++);
                value += (flag & 0x10) != 0 ? step : -step;
            }
            else if ((flag & 0x10) == 0)
            {
                value += Bytes.S16(data, cursor);
                cursor += 2;
            }

            xs[index] = value;
        }

        value = 0;
        for (var index = 0; index < count; index++)
        {
            var flag = flags[index];
            if ((flag & 4) != 0)
            {
                var step = Bytes.U8(data, cursor++);
                value += (flag & 0x20) != 0 ? step : -step;
            }
            else if ((flag & 0x20) == 0)
            {
                value += Bytes.S16(data, cursor);
                cursor += 2;
            }

            ys[index] = value;
        }

        if (cursor > limit + 3)
        {
            throw new FontDamageException();
        }

        var first = 0;
        foreach (var last in ends)
        {
            AddContour(path, xs, ys, flags, first, last, transform);
            first = last + 1;
        }
    }

    /// <summary>A closed contour of quadratic splines: two off-curve points imply an on-curve point between them.</summary>
    private static void AddContour(RasterPath path, int[] xs, int[] ys, byte[] flags, int first, int last, Affine transform)
    {
        var count = last - first + 1;
        if (count < 2)
        {
            return;
        }

        (double X, double Y) Point(int index) => (xs[first + index % count], ys[first + index % count]);
        bool On(int index) => (flags[first + index % count] & 1) != 0;

        // Start at an on-curve point, or between the first two off-curve points.
        var begin = Enumerable.Range(0, count).FirstOrDefault(On, -1);
        (double X, double Y) start;
        if (begin < 0)
        {
            var (p0, p1) = (Point(0), Point(1));
            start = ((p0.X + p1.X) / 2, (p0.Y + p1.Y) / 2);
            begin = 1;
        }
        else
        {
            start = Point(begin);
            begin++;
        }

        var mapped = transform.Apply(start.X, start.Y);
        path.MoveTo(mapped.X, mapped.Y);
        var current = start;
        (double X, double Y)? control = null;
        for (var step = 0; step < count; step++)
        {
            var index = begin + step;
            var point = Point(index);
            if (On(index))
            {
                if (control is { } c)
                {
                    Quad(path, current, c, point, transform);
                }
                else
                {
                    var to = transform.Apply(point.X, point.Y);
                    path.LineTo(to.X, to.Y);
                }

                current = point;
                control = null;
            }
            else if (control is { } c)
            {
                var middle = ((c.X + point.X) / 2, (c.Y + point.Y) / 2);
                Quad(path, current, c, middle, transform);
                current = middle;
                control = point;
            }
            else
            {
                control = point;
            }
        }

        if (control is { } last2)
        {
            Quad(path, current, last2, start, transform);
        }

        path.Close();
    }

    private static void Quad(RasterPath path, (double X, double Y) from, (double X, double Y) control, (double X, double Y) to, Affine transform)
    {
        var c1 = transform.Apply(from.X + 2.0 / 3 * (control.X - from.X), from.Y + 2.0 / 3 * (control.Y - from.Y));
        var c2 = transform.Apply(to.X + 2.0 / 3 * (control.X - to.X), to.Y + 2.0 / 3 * (control.Y - to.Y));
        var end = transform.Apply(to.X, to.Y);
        path.CurveTo(c1.X, c1.Y, c2.X, c2.Y, end.X, end.Y);
    }
}

/// <summary>A CFF font (Type 2 charstrings): name-keyed with a charset and encoding, or CID-keyed with font dicts.</summary>
internal sealed class CffProgram : FontProgram
{
    private readonly byte[] _data;
    private readonly List<(int Start, int End)> _charStrings;
    private readonly List<(int Start, int End)> _globalSubrs;
    private readonly List<(int Start, int End)>[] _localSubrs;
    private readonly byte[] _fontDicts;
    private readonly int[] _charset;
    private readonly bool _cid;
    private readonly Dictionary<int, int> _encoding = [];
    private Dictionary<string, int>? _names;
    private Dictionary<int, int>? _cids;
    private Affine?[] _fdMatrices = [];
    private readonly List<(int Start, int End)> _strings;

    private CffProgram(byte[] data, List<(int, int)> charStrings, List<(int, int)> globalSubrs, List<(int, int)>[] localSubrs,
        byte[] fontDicts, int[] charset, bool cid, List<(int, int)> strings)
    {
        _data = data;
        _charStrings = charStrings;
        _globalSubrs = globalSubrs;
        _localSubrs = localSubrs;
        _fontDicts = fontDicts;
        _charset = charset;
        _cid = cid;
        _strings = strings;
    }

    public override int GlyphCount => _charStrings.Count;

    public static FontProgram? Load(byte[] data, int start, int end)
    {
        if (end > data.Length || end - start < 4)
        {
            return null;
        }

        var header = Bytes.U8(data, start + 2);
        var (_, afterNames) = Index(data, start + header, end);
        var (tops, afterTops) = Index(data, afterNames, end);
        var (strings, afterStrings) = Index(data, afterTops, end);
        var (globalSubrs, _) = Index(data, afterStrings, end);
        if (tops.Count == 0)
        {
            return null;
        }

        var top = Dict(data, tops[0].Start, tops[0].End);
        if (!top.TryGetValue(17, out var charStringsAt) || charStringsAt.Length == 0)
        {
            return null;
        }

        var (charStrings, _) = Index(data, start + (int)charStringsAt[0], end);
        if (charStrings.Count == 0 || charStrings.Count > MaxGlyphs)
        {
            return null;
        }

        var cid = top.ContainsKey(1230);
        List<(int, int)>[] localSubrs;
        Affine?[] fdMatrices = [];
        byte[] fontDicts;
        if (cid && top.TryGetValue(1236, out var fdArrayAt) && fdArrayAt.Length > 0)
        {
            // Font dicts may share a Private dict: its subroutines are read once.
            var (fds, _) = Index(data, start + (int)fdArrayAt[0], end);
            var shared = new Dictionary<(int, int), List<(int, int)>>();
            var dicts = fds.Take(256).Select(fd => Dict(data, fd.Start, fd.End)).ToArray();
            localSubrs = dicts.Select(dict =>
            {
                var key = dict.TryGetValue(18, out var at) && at.Length >= 2 ? ((int)at[0], (int)at[1]) : (-1, -1);
                if (!shared.TryGetValue(key, out var subrs))
                {
                    subrs = Subrs(data, start, end, dict);
                    shared[key] = subrs;
                }

                return subrs;
            }).ToArray();
            fdMatrices = dicts.Select(dict => dict.TryGetValue(1207, out var m) ? MatrixOf(m) : null).ToArray();
            fontDicts = new byte[charStrings.Count];
            if (top.TryGetValue(1237, out var fdSelectAt) && fdSelectAt.Length > 0)
            {
                ReadFdSelect(data, start + (int)fdSelectAt[0], fontDicts, localSubrs.Length);
            }
        }
        else
        {
            localSubrs = [Subrs(data, start, end, top)];
            fontDicts = new byte[charStrings.Count];
        }

        var charset = ReadCharset(data, start, top.TryGetValue(15, out var charsetAt) && charsetAt.Length > 0 ? (int)charsetAt[0] : 0, charStrings.Count);
        var program = new CffProgram(data, charStrings, globalSubrs, localSubrs, fontDicts, charset, cid, strings);
        var topMatrix = top.TryGetValue(1207, out var matrix) ? MatrixOf(matrix) : null;
        if (topMatrix is { } given)
        {
            program.Matrix = given;
        }

        // A font dict's matrix applies before the top one (as FreeType reads CID fonts); without a top one it stands alone.
        program._fdMatrices = fdMatrices.Select(fd => fd is { } own ? (topMatrix ?? Affine.Identity).After(own) : (Affine?)null).ToArray();

        if (!cid)
        {
            program.ReadEncoding(start, top.TryGetValue(16, out var encodingAt) && encodingAt.Length > 0 ? (int)encodingAt[0] : 0);
        }

        return program;
    }

    private static Affine? MatrixOf(double[] m)
        => m.Length == 6 && m.All(double.IsFinite) && Math.Abs(m[0] * m[3] - m[1] * m[2]) > 1e-12 ? new Affine(m[0], m[1], m[2], m[3], m[4], m[5]) : null;

    public override Affine MatrixOf(int glyph)
        => _fdMatrices.Length > 0 && glyph >= 0 && glyph < _fontDicts.Length && _fdMatrices[Math.Min(_fontDicts[glyph], _fdMatrices.Length - 1)] is { } own ? own : Matrix;

    private static List<(int, int)> Subrs(byte[] data, int start, int end, Dictionary<int, double[]> fontDict)
    {
        if (!fontDict.TryGetValue(18, out var privateAt) || privateAt.Length < 2)
        {
            return [];
        }

        var (size, offset) = ((int)privateAt[0], (int)privateAt[1]);
        if (size < 0 || offset < 0 || start + offset + size > end)
        {
            return [];
        }

        var privateDict = Dict(data, start + offset, start + offset + size);
        return privateDict.TryGetValue(19, out var subrsAt) && subrsAt.Length > 0
            ? Index(data, start + offset + (int)subrsAt[0], end).Items
            : [];
    }

    private static void ReadFdSelect(byte[] data, int at, byte[] fontDicts, int count)
    {
        switch (Bytes.U8(data, at))
        {
            case 0:
                for (var glyph = 0; glyph < fontDicts.Length; glyph++)
                {
                    fontDicts[glyph] = (byte)Math.Min(Bytes.U8(data, at + 1 + glyph), Math.Max(count - 1, 0));
                }

                break;
            case 3:
                var ranges = Bytes.U16(data, at + 1);
                var reached = 0;
                for (var index = 0; index < ranges; index++)
                {
                    // Ranges follow each other; one that goes back is damage (and could repeat the work).
                    var first = Math.Max(Bytes.U16(data, at + 3 + index * 3), reached);
                    var fd = Bytes.U8(data, at + 5 + index * 3);
                    var next = Bytes.U16(data, at + 6 + index * 3);
                    reached = Math.Max(reached, next);
                    for (var glyph = first; glyph < next && glyph < fontDicts.Length; glyph++)
                    {
                        fontDicts[glyph] = (byte)Math.Min(fd, Math.Max(count - 1, 0));
                    }
                }

                break;
        }
    }

    /// <summary>The SID (or CID) of each glyph.</summary>
    private static int[] ReadCharset(byte[] data, int start, int offset, int glyphs)
    {
        var charset = new int[glyphs];
        if (offset is 0 or 1 or 2)
        {
            // ISOAdobe (and, as an approximation, the expert sets): glyph n is SID n.
            for (var glyph = 0; glyph < glyphs; glyph++)
            {
                charset[glyph] = offset == 0 && glyph <= 228 ? glyph : 0;
            }

            return charset;
        }

        var at = start + offset;
        var format = Bytes.U8(data, at++);
        var next = 1;
        while (next < glyphs)
        {
            if (format == 0)
            {
                charset[next++] = Bytes.U16(data, at);
                at += 2;
                continue;
            }

            var first = Bytes.U16(data, at);
            var left = format == 1 ? Bytes.U8(data, at + 2) : Bytes.U16(data, at + 2);
            at += format == 1 ? 3 : 4;
            if (format is not (1 or 2))
            {
                break;
            }

            for (var step = 0; step <= left && next < glyphs; step++)
            {
                charset[next++] = first + step;
            }
        }

        return charset;
    }

    private void ReadEncoding(int start, int offset)
    {
        if (offset is 0 or 1)
        {
            // Standard (and, approximately, expert): code to name to glyph.
            for (var code = 0; code < 256; code++)
            {
                if (FontEncodings.Standard[code] is var name && name != ".notdef" && GlyphOfName(name) is { } glyph)
                {
                    _encoding[code] = glyph;
                }
            }

            return;
        }

        var at = start + offset;
        var format = Bytes.U8(_data, at);
        if ((format & 0x7F) == 0)
        {
            var count = Bytes.U8(_data, at + 1);
            for (var glyph = 1; glyph <= count && glyph < GlyphCount; glyph++)
            {
                _encoding.TryAdd(Bytes.U8(_data, at + 1 + glyph), glyph);
            }

            at += 2 + count;
        }
        else
        {
            var ranges = Bytes.U8(_data, at + 1);
            var glyph = 1;
            for (var index = 0; index < ranges; index++)
            {
                var first = Bytes.U8(_data, at + 2 + index * 2);
                var left = Bytes.U8(_data, at + 3 + index * 2);
                for (var step = 0; step <= left && glyph < GlyphCount; step++)
                {
                    _encoding.TryAdd(first + step, glyph++);
                }
            }

            at += 2 + ranges * 2;
        }

        if ((format & 0x80) != 0)
        {
            var supplements = Bytes.U8(_data, at);
            for (var index = 0; index < supplements; index++)
            {
                var code = Bytes.U8(_data, at + 1 + index * 3);
                if (GlyphOfName(StringOf(Bytes.U16(_data, at + 2 + index * 3))) is { } glyph)
                {
                    _encoding[code] = glyph;
                }
            }
        }
    }

    private string StringOf(int sid)
    {
        if (sid < FontEncodings.CffStrings.Length)
        {
            return FontEncodings.CffStrings[sid];
        }

        var index = sid - FontEncodings.CffStrings.Length;
        return index < _strings.Count ? Encoding.Latin1.GetString(_data, _strings[index].Start, _strings[index].End - _strings[index].Start) : string.Empty;
    }

    public override int? GlyphOfName(string name)
    {
        if (_cid)
        {
            return null;
        }

        if (_names is null)
        {
            _names = [];
            for (var glyph = 0; glyph < _charset.Length; glyph++)
            {
                _names.TryAdd(StringOf(_charset[glyph]), glyph);
            }
        }

        return _names.TryGetValue(name, out var found) ? found : null;
    }

    public override int? GlyphOfCode(int code) => _encoding.TryGetValue(code, out var glyph) ? glyph : null;

    public override int GlyphOfCid(int cid)
    {
        if (!_cid)
        {
            return cid;
        }

        if (_cids is null)
        {
            _cids = [];
            for (var glyph = 0; glyph < _charset.Length; glyph++)
            {
                _cids.TryAdd(_charset[glyph], glyph);
            }
        }

        return _cids.TryGetValue(cid, out var found) ? found : 0;
    }

    /// <summary>An INDEX: its items as byte ranges and where it ends.</summary>
    internal static (List<(int Start, int End)> Items, int End) Index(byte[] data, int at, int end)
    {
        var count = Bytes.U16(data, at);
        if (count == 0)
        {
            return ([], at + 2);
        }

        var size = Bytes.U8(data, at + 2);
        if (size is < 1 or > 4)
        {
            throw new FontDamageException();
        }

        var offsets = at + 3;
        var baseAt = offsets + (count + 1) * size - 1;
        var items = new List<(int, int)>(count);
        var previous = Bytes.Offset(data, offsets, size);
        for (var index = 1; index <= count; index++)
        {
            var next = Bytes.Offset(data, offsets + index * size, size);
            if (next < previous || baseAt + (long)next > end)
            {
                throw new FontDamageException();
            }

            items.Add((baseAt + previous, baseAt + next));
            previous = next;
        }

        return (items, baseAt + previous);
    }

    /// <summary>A DICT: operands by operator (escaped operators as 1200 + the second byte).</summary>
    internal static Dictionary<int, double[]> Dict(byte[] data, int at, int end)
    {
        var result = new Dictionary<int, double[]>();
        var operands = new List<double>();
        while (at < end)
        {
            var b0 = Bytes.U8(data, at);
            if (b0 <= 21)
            {
                var op = b0 == 12 ? 1200 + Bytes.U8(data, ++at) : b0;
                at++;
                result[op] = [.. operands];
                operands.Clear();
                continue;
            }

            if (operands.Count > 48)
            {
                throw new FontDamageException();
            }

            switch (b0)
            {
                case 28:
                    operands.Add((short)Bytes.U16(data, at + 1));
                    at += 3;
                    break;
                case 29:
                    operands.Add((int)Bytes.U32(data, at + 1));
                    at += 5;
                    break;
                case 30:
                    at = Real(data, at + 1, end, operands);
                    break;
                case >= 32 and <= 246:
                    operands.Add(b0 - 139);
                    at++;
                    break;
                case >= 247 and <= 250:
                    operands.Add((b0 - 247) * 256 + Bytes.U8(data, at + 1) + 108);
                    at += 2;
                    break;
                case >= 251 and <= 254:
                    operands.Add(-(b0 - 251) * 256 - Bytes.U8(data, at + 1) - 108);
                    at += 2;
                    break;
                default:
                    at++;
                    break;
            }
        }

        return result;
    }

    private static int Real(byte[] data, int at, int end, List<double> operands)
    {
        var text = new StringBuilder();
        while (at < end && text.Length < 64)
        {
            var b = Bytes.U8(data, at++);
            foreach (var nibble in new[] { b >> 4, b & 0xF })
            {
                switch (nibble)
                {
                    case <= 9: text.Append((char)('0' + nibble)); break;
                    case 0xA: text.Append('.'); break;
                    case 0xB: text.Append('E'); break;
                    case 0xC: text.Append("E-"); break;
                    case 0xE: text.Append('-'); break;
                    case 0xF:
                        operands.Add(double.TryParse(text.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0);
                        return at;
                }
            }
        }

        operands.Add(0);
        return at;
    }

    protected override RasterPath? Read(int glyph)
    {
        var builder = new OutlineBuilder();
        Run(builder, glyph, 0);
        builder.Finish();
        return builder.Path;
    }

    private void Run(OutlineBuilder builder, int glyph, int depth)
    {
        var (start, end) = _charStrings[glyph];
        var local = _localSubrs[Math.Min(_fontDicts[glyph], _localSubrs.Length - 1)];
        new Type2Interpreter(this, builder, local, depth).Execute(start, end, 0);
    }

    /// <summary>The Type 2 charstring machine (Adobe TN 5177): outlines only; hints are skipped.</summary>
    private sealed class Type2Interpreter(CffProgram font, OutlineBuilder builder, List<(int Start, int End)> local, int depth)
    {
        private readonly double[] _stack = new double[48];
        private readonly double[] _transient = new double[32];
        private int _count;
        private int _stems;
        private bool _widthDone;
        private bool _ended;
        private int _operations;

        public void Execute(int at, int end, int level)
        {
            if (level > 10)
            {
                throw new FontDamageException();
            }

            var data = font._data;
            while (at < end && !_ended)
            {
                font.Effort++;
                if (++_operations > 100_000)
                {
                    throw new FontDamageException();
                }

                var b0 = data[at];
                if (b0 >= 32 || b0 == 28)
                {
                    double value;
                    if (b0 == 28)
                    {
                        value = (short)Bytes.U16(data, at + 1);
                        at += 3;
                    }
                    else if (b0 <= 246)
                    {
                        value = b0 - 139;
                        at++;
                    }
                    else if (b0 <= 250)
                    {
                        value = (b0 - 247) * 256 + Bytes.U8(data, at + 1) + 108;
                        at += 2;
                    }
                    else if (b0 <= 254)
                    {
                        value = -(b0 - 251) * 256 - Bytes.U8(data, at + 1) - 108;
                        at += 2;
                    }
                    else
                    {
                        value = (int)Bytes.U32(data, at + 1) / 65536.0;
                        at += 5;
                    }

                    Push(value);
                    continue;
                }

                at++;
                switch (b0)
                {
                    case 1 or 3 or 18 or 23: // hstem, vstem, hstemhm, vstemhm
                        Width(_count % 2 == 1);
                        _stems += _count / 2;
                        _count = 0;
                        break;
                    case 19 or 20: // hintmask, cntrmask: stems before it are vstems
                        Width(_count % 2 == 1);
                        _stems += _count / 2;
                        _count = 0;
                        at += (_stems + 7) / 8;
                        break;
                    case 21: // rmoveto
                        Width(_count > 2);
                        builder.MoveBy(Arg(_count - 2), Arg(_count - 1));
                        _count = 0;
                        break;
                    case 22: // hmoveto
                        Width(_count > 1);
                        builder.MoveBy(Arg(_count - 1), 0);
                        _count = 0;
                        break;
                    case 4: // vmoveto
                        Width(_count > 1);
                        builder.MoveBy(0, Arg(_count - 1));
                        _count = 0;
                        break;
                    case 5: // rlineto
                        for (var index = 0; index + 1 < _count; index += 2)
                        {
                            builder.LineBy(_stack[index], _stack[index + 1]);
                        }

                        _count = 0;
                        break;
                    case 6 or 7: // hlineto, vlineto: alternating
                        var horizontal = b0 == 6;
                        for (var index = 0; index < _count; index++, horizontal = !horizontal)
                        {
                            builder.LineBy(horizontal ? _stack[index] : 0, horizontal ? 0 : _stack[index]);
                        }

                        _count = 0;
                        break;
                    case 8: // rrcurveto
                        for (var index = 0; index + 5 < _count; index += 6)
                        {
                            Curve(index);
                        }

                        _count = 0;
                        break;
                    case 24: // rcurveline
                        var curves = 0;
                        for (; curves + 6 <= _count - 2; curves += 6)
                        {
                            Curve(curves);
                        }

                        if (curves + 1 < _count)
                        {
                            builder.LineBy(_stack[curves], _stack[curves + 1]);
                        }

                        _count = 0;
                        break;
                    case 25: // rlinecurve
                        var lines = 0;
                        for (; lines + 2 <= _count - 6; lines += 2)
                        {
                            builder.LineBy(_stack[lines], _stack[lines + 1]);
                        }

                        if (lines + 5 < _count)
                        {
                            Curve(lines);
                        }

                        _count = 0;
                        break;
                    case 26: // vvcurveto
                        {
                            var index = 0;
                            var dx1 = _count % 4 == 1 ? _stack[index++] : 0;
                            for (; index + 3 < _count; index += 4, dx1 = 0)
                            {
                                builder.CurveBy(dx1, _stack[index], _stack[index + 1], _stack[index + 2], 0, _stack[index + 3]);
                            }

                            _count = 0;
                            break;
                        }

                    case 27: // hhcurveto
                        {
                            var index = 0;
                            var dy1 = _count % 4 == 1 ? _stack[index++] : 0;
                            for (; index + 3 < _count; index += 4, dy1 = 0)
                            {
                                builder.CurveBy(_stack[index], dy1, _stack[index + 1], _stack[index + 2], _stack[index + 3], 0);
                            }

                            _count = 0;
                            break;
                        }

                    case 30 or 31: // vhcurveto, hvcurveto: alternating, the last may end with a free coordinate
                        {
                            var horizontalStart = b0 == 31;
                            for (var index = 0; index + 3 < _count; index += 4, horizontalStart = !horizontalStart)
                            {
                                var last = index + 5 == _count ? _stack[index + 4] : 0;
                                if (horizontalStart)
                                {
                                    builder.CurveBy(_stack[index], 0, _stack[index + 1], _stack[index + 2], last, _stack[index + 3]);
                                }
                                else
                                {
                                    builder.CurveBy(0, _stack[index], _stack[index + 1], _stack[index + 2], _stack[index + 3], last);
                                }
                            }

                            _count = 0;
                            break;
                        }

                    case 10: // callsubr
                        CallSubr(local, at, level);
                        break;
                    case 29: // callgsubr
                        CallSubr(font._globalSubrs, at, level);
                        break;
                    case 11: // return
                        return;
                    case 14: // endchar, with four arguments an accented character (seac)
                        Width(_count is 1 or 5);
                        if (_count >= 4)
                        {
                            var (adx, ady) = (Arg(_count - 4), Arg(_count - 3));
                            var (baseCode, accentCode) = ((int)Arg(_count - 2), (int)Arg(_count - 1));
                            Accent(baseCode, accentCode, adx, ady);
                        }

                        _ended = true;
                        return;
                    case 12:
                        Escape(Bytes.U8(data, at++));
                        break;
                    default:
                        _count = 0;
                        break;
                }
            }
        }

        private void Push(double value)
        {
            if (_count >= _stack.Length)
            {
                throw new FontDamageException();
            }

            _stack[_count++] = value;
        }

        private double Arg(int index) => index >= 0 && index < _count ? _stack[index] : 0;

        /// <summary>The first operand of the first stack-clearing operator may be the advance width; it is dropped.</summary>
        private void Width(bool present)
        {
            if (!_widthDone && present && _count > 0)
            {
                Array.Copy(_stack, 1, _stack, 0, _count - 1);
                _count--;
            }

            _widthDone = true;
        }

        private void Curve(int index)
            => builder.CurveBy(_stack[index], _stack[index + 1], _stack[index + 2], _stack[index + 3], _stack[index + 4], _stack[index + 5]);

        private void CallSubr(List<(int Start, int End)> subrs, int at, int level)
        {
            if (_count == 0)
            {
                throw new FontDamageException();
            }

            var bias = subrs.Count < 1240 ? 107 : subrs.Count < 33900 ? 1131 : 32768;
            var index = (int)_stack[--_count] + bias;
            if (index < 0 || index >= subrs.Count)
            {
                throw new FontDamageException();
            }

            Execute(subrs[index].Start, subrs[index].End, level + 1);
        }

        private void Accent(int baseCode, int accentCode, double adx, double ady)
        {
            if (depth > 0 || baseCode is < 0 or > 255 || accentCode is < 0 or > 255)
            {
                return;
            }

            if (font.GlyphOfName(FontEncodings.Standard[baseCode]) is { } baseGlyph)
            {
                builder.Finish();
                font.Run(builder.Nested(0, 0), baseGlyph, depth + 1);
            }

            if (font.GlyphOfName(FontEncodings.Standard[accentCode]) is { } accentGlyph)
            {
                builder.Finish();
                font.Run(builder.Nested(adx, ady), accentGlyph, depth + 1);
            }
        }

        private void Escape(int op)
        {
            double Pop() => _count > 0 ? _stack[--_count] : throw new FontDamageException();
            switch (op)
            {
                case 35: // flex
                    if (_count >= 12)
                    {
                        Curve(0);
                        Curve(6);
                    }

                    _count = 0;
                    break;
                case 34: // hflex
                    if (_count >= 7)
                    {
                        var s = _stack;
                        builder.CurveBy(s[0], 0, s[1], s[2], s[3], 0);
                        builder.CurveBy(s[4], 0, s[5], -s[2], s[6], 0);
                    }

                    _count = 0;
                    break;
                case 36: // hflex1
                    if (_count >= 9)
                    {
                        var s = _stack;
                        builder.CurveBy(s[0], s[1], s[2], s[3], s[4], 0);
                        builder.CurveBy(s[5], 0, s[6], s[7], s[8], -(s[1] + s[3] + s[7]));
                    }

                    _count = 0;
                    break;
                case 37: // flex1: the last point moves along the axis the curve travels most
                    if (_count >= 11)
                    {
                        var s = _stack;
                        var dx = s[0] + s[2] + s[4] + s[6] + s[8];
                        var dy = s[1] + s[3] + s[5] + s[7] + s[9];
                        builder.CurveBy(s[0], s[1], s[2], s[3], s[4], s[5]);
                        if (Math.Abs(dx) > Math.Abs(dy))
                        {
                            builder.CurveBy(s[6], s[7], s[8], s[9], s[10], -dy);
                        }
                        else
                        {
                            builder.CurveBy(s[6], s[7], s[8], s[9], -dx, s[10]);
                        }
                    }

                    _count = 0;
                    break;
                case 3: Binary((a, b) => a != 0 && b != 0 ? 1 : 0); break; // and
                case 4: Binary((a, b) => a != 0 || b != 0 ? 1 : 0); break; // or
                case 5: Push(Pop() == 0 ? 1 : 0); break; // not
                case 9: Push(Math.Abs(Pop())); break;
                case 10: Binary((a, b) => a + b); break;
                case 11: Binary((a, b) => a - b); break;
                case 12: Binary((a, b) => b == 0 ? 0 : a / b); break;
                case 14: Push(-Pop()); break;
                case 15: Binary((a, b) => a == b ? 1 : 0); break;
                case 18: Pop(); break; // drop
                case 20: // put
                    var slot = (int)Pop();
                    var stored = Pop();
                    if (slot is >= 0 and < 32)
                    {
                        _transient[slot] = stored;
                    }

                    break;
                case 21: // get
                    var from = (int)Pop();
                    Push(from is >= 0 and < 32 ? _transient[from] : 0);
                    break;
                case 22: // ifelse
                    var (v2, v1, s2, s1) = (Pop(), Pop(), Pop(), Pop());
                    Push(v1 <= v2 ? s1 : s2);
                    break;
                case 23: Push(0.5); break; // random: a fixed value keeps the output the same
                case 24: Binary((a, b) => a * b); break;
                case 26: Push(Math.Sqrt(Math.Max(Pop(), 0))); break;
                case 27: var top = Pop(); Push(top); Push(top); break; // dup
                case 28: var (y, x) = (Pop(), Pop()); Push(y); Push(x); break; // exch
                case 29: // index
                    var i = (int)Pop();
                    Push(i < 0 || i >= _count ? (_count > 0 ? _stack[_count - 1] : 0) : _stack[_count - 1 - i]);
                    break;
                case 30: // roll
                    var shift = (int)Pop();
                    var n = (int)Pop();
                    if (n > 0 && n <= _count)
                    {
                        var part = _stack[(_count - n).._count];
                        for (var k = 0; k < n; k++)
                        {
                            _stack[_count - n + ((k + shift) % n + n) % n] = part[k];
                        }
                    }

                    break;
                default:
                    _count = 0;
                    break;
            }

            void Binary(Func<double, double, double> function)
            {
                var b = Pop();
                var a = Pop();
                Push(function(a, b));
            }
        }
    }
}

/// <summary>Builds a glyph outline from relative moves, as charstrings draw; each moveto closes the figure before.</summary>
internal sealed class OutlineBuilder
{
    private double _x;
    private double _y;
    private double _offsetX;
    private double _offsetY;
    private bool _open;
    private int _points;

    public RasterPath Path { get; } = new();

    public double X => _x;

    public double Y => _y;

    /// <summary>The same path, drawn from another origin (the parts of an accented character).</summary>
    public OutlineBuilder Nested(double x, double y) => new(Path, x, y);

    public OutlineBuilder()
    {
    }

    private OutlineBuilder(RasterPath path, double x, double y)
    {
        Path = path;
        (_offsetX, _offsetY) = (x, y);
    }

    public void SetPoint(double x, double y) => (_x, _y) = (x, y);

    public void MoveBy(double dx, double dy)
    {
        Finish();
        _x += dx;
        _y += dy;
        Count(1);
        Path.MoveTo(_x + _offsetX, _y + _offsetY);
        _open = true;
    }

    public void LineBy(double dx, double dy)
    {
        Begin();
        _x += dx;
        _y += dy;
        Count(1);
        Path.LineTo(_x + _offsetX, _y + _offsetY);
    }

    public void CurveBy(double dx1, double dy1, double dx2, double dy2, double dx3, double dy3)
    {
        Begin();
        var (x1, y1) = (_x + dx1, _y + dy1);
        var (x2, y2) = (x1 + dx2, y1 + dy2);
        (_x, _y) = (x2 + dx3, y2 + dy3);
        Count(3);
        Path.CurveTo(x1 + _offsetX, y1 + _offsetY, x2 + _offsetX, y2 + _offsetY, _x + _offsetX, _y + _offsetY);
    }

    public void Finish()
    {
        if (_open)
        {
            Path.Close();
            _open = false;
        }
    }

    // A charstring may draw before its first moveto; it starts at the current point.
    private void Begin()
    {
        if (!_open)
        {
            Path.MoveTo(_x + _offsetX, _y + _offsetY);
            _open = true;
        }
    }

    private void Count(int points)
    {
        _points += points;
        if (_points > FontProgram.MaxGlyphPoints)
        {
            throw new FontDamageException();
        }
    }
}

/// <summary>A Type 1 font (FontFile): the eexec-encrypted Private dictionary with Subrs and CharStrings.</summary>
internal sealed class Type1Program : FontProgram
{
    private readonly List<byte[]> _charStrings = [];
    private readonly Dictionary<string, int> _names = [];
    private readonly Dictionary<int, string> _encoding = [];
    private readonly List<byte[]?> _subrs = [];
    private int _lenIV = 4;

    public override int GlyphCount => _charStrings.Count;

    public override int? GlyphOfName(string name) => _names.TryGetValue(name, out var glyph) ? glyph : null;

    public override int? GlyphOfCode(int code) => _encoding.TryGetValue(code, out var name) ? GlyphOfName(name) : null;

    public static FontProgram? Load(byte[] data, int length1)
    {
        // A PFB file: segments of clear text and binary, each with a six-byte header.
        if (data[0] == 0x80)
        {
            var joined = new List<byte>();
            var firstLength = 0;
            var at = 0;
            while (at + 6 <= data.Length && data[at] == 0x80 && data[at + 1] is 1 or 2)
            {
                var length = (int)Math.Min((uint)(data[at + 2] | (data[at + 3] << 8) | (data[at + 4] << 16)) | ((long)data[at + 5] << 24), data.Length - at - 6);
                if (data[at + 1] == 1 && firstLength == 0)
                {
                    firstLength = length;
                }

                joined.AddRange(data.AsSpan(at + 6, length));
                at += 6 + length;
            }

            data = [.. joined];
            length1 = firstLength;
        }

        var text = Encoding.Latin1.GetString(data);
        var eexec = text.IndexOf("eexec", StringComparison.Ordinal);
        if (eexec < 0)
        {
            return null;
        }

        var binaryStart = length1 > eexec && length1 < data.Length ? length1 : eexec + 5;
        while (binaryStart < data.Length && data[binaryStart] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
        {
            binaryStart++;
        }

        var program = new Type1Program();
        program.ReadClearText(text[..eexec]);
        var encrypted = data.AsSpan(binaryStart).ToArray();
        if (encrypted.Length >= 4 && encrypted.Take(4).All(b => Uri.IsHexDigit((char)b)))
        {
            encrypted = FromHex(encrypted);
        }

        program.ReadPrivate(Decrypt(encrypted, 55665, 4));

        // Subroutines are decrypted once; a glyph may call one thousands of times.
        for (var index = 0; index < program._subrs.Count; index++)
        {
            program._subrs[index] = program._subrs[index] is { } subr ? program.Plain(subr) : null;
        }

        return program._charStrings.Count == 0 ? null : program;
    }

    private static byte[] FromHex(byte[] hex)
    {
        var output = new List<byte>(hex.Length / 2);
        var high = -1;
        foreach (var b in hex)
        {
            var value = b is >= (byte)'0' and <= (byte)'9' ? b - '0' : (b | 0x20) is >= 'a' and <= 'f' ? (b | 0x20) - 'a' + 10 : -1;
            if (value < 0)
            {
                continue;
            }

            if (high < 0)
            {
                high = value;
            }
            else
            {
                output.Add((byte)(high << 4 | value));
                high = -1;
            }
        }

        return [.. output];
    }

    internal static byte[] Decrypt(byte[] data, int key, int skip)
    {
        var r = key;
        var output = new byte[Math.Max(data.Length - skip, 0)];
        for (var index = 0; index < data.Length; index++)
        {
            var cipher = data[index];
            var plain = (byte)(cipher ^ (r >> 8));
            r = ((cipher + r) * 52845 + 22719) & 0xFFFF;
            if (index >= skip)
            {
                output[index - skip] = plain;
            }
        }

        return output;
    }

    private void ReadClearText(string text)
    {
        var matrix = text.IndexOf("/FontMatrix", StringComparison.Ordinal);
        if (matrix >= 0)
        {
            var open = text.IndexOfAny(['[', '{'], matrix);
            var close = open < 0 ? -1 : text.IndexOfAny([']', '}'], open);
            if (close > open)
            {
                var values = text[(open + 1)..close].Split((char[])[' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(part => double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : double.NaN)
                    .ToArray();
                if (values.Length == 6 && values.All(double.IsFinite) && Math.Abs(values[0] * values[3] - values[1] * values[2]) > 1e-12)
                {
                    Matrix = new Affine(values[0], values[1], values[2], values[3], values[4], values[5]);
                }
            }
        }

        var encoding = text.IndexOf("/Encoding", StringComparison.Ordinal);
        if (encoding < 0)
        {
            return;
        }

        var rest = text[encoding..];
        if (rest.StartsWith("/Encoding StandardEncoding", StringComparison.Ordinal))
        {
            for (var code = 0; code < 256; code++)
            {
                if (FontEncodings.Standard[code] != ".notdef")
                {
                    _encoding[code] = FontEncodings.Standard[code];
                }
            }

            return;
        }

        // dup <code> /<name> put, up to the readonly def that ends the array.
        var end = rest.IndexOf(" def", StringComparison.Ordinal);
        var tokens = (end < 0 ? rest : rest[..end]).Split((char[])[' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index + 3 < tokens.Length; index++)
        {
            if (tokens[index] == "dup" && int.TryParse(tokens[index + 1], out var code) && code is >= 0 and < 256
                && tokens[index + 2].StartsWith('/') && tokens[index + 3] == "put")
            {
                _encoding[code] = tokens[index + 2][1..];
            }
        }
    }

    /// <summary>Reads /lenIV, /Subrs and /CharStrings from the decrypted Private part.</summary>
    private void ReadPrivate(byte[] data)
    {
        var at = 0;
        var tokens = new List<string>();
        var section = 0; // 1: Subrs, 2: CharStrings
        while (at < data.Length)
        {
            var b = data[at];
            if (b is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
            {
                at++;
                continue;
            }

            var start = at;
            while (at < data.Length && data[at] is not ((byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t'))
            {
                at++;
            }

            var token = Encoding.Latin1.GetString(data, start, at - start);
            switch (token)
            {
                case "/Subrs":
                    section = 1;
                    break;
                case "/CharStrings":
                    section = 2;
                    break;
            }

            if (tokens.Count > 0 && tokens[^1] == "/lenIV" && int.TryParse(token, out var lenIV) && lenIV is >= -1 and <= 16)
            {
                _lenIV = lenIV;
            }

            // <length> RD <binary>: the binary follows one space after the RD token.
            if ((token is "RD" or "-|") && tokens.Count >= 1 && int.TryParse(tokens[^1], out var length) && length >= 0 && at + 1 + length <= data.Length)
            {
                var binary = data.AsSpan(at + 1, length).ToArray();
                at += 1 + length;
                if (section == 1 && tokens.Count >= 2 && int.TryParse(tokens[^2], out var subr) && subr is >= 0 and < 65_536)
                {
                    while (_subrs.Count <= subr)
                    {
                        _subrs.Add(null);
                    }

                    _subrs[subr] = binary;
                }
                else if (section == 2 && tokens.Count >= 2 && tokens[^2].StartsWith('/') && _charStrings.Count < MaxGlyphs)
                {
                    _names.TryAdd(tokens[^2][1..], _charStrings.Count);
                    _charStrings.Add(binary);
                }

                tokens.Clear();
                continue;
            }

            tokens.Add(token);
            if (tokens.Count > 8)
            {
                tokens.RemoveAt(0);
            }
        }
    }

    private byte[] Plain(byte[] charString) => _lenIV < 0 ? charString : Decrypt(charString, 4330, _lenIV);

    protected override RasterPath? Read(int glyph)
    {
        var builder = new OutlineBuilder();
        new Type1Interpreter(this, builder, 0).Execute(Plain(_charStrings[glyph]), 0);
        builder.Finish();
        return builder.Path;
    }

    /// <summary>The Type 1 charstring machine (Adobe Type 1 Font Format, chapter 6) with flex and accented characters.</summary>
    private sealed class Type1Interpreter(Type1Program font, OutlineBuilder builder, int depth)
    {
        private readonly double[] _stack = new double[24];
        private readonly Stack<double> _results = new();
        private readonly List<(double X, double Y)> _flex = [];
        private int _count;
        private bool _flexing;
        private bool _ended;
        private int _operations;
        private (double X, double Y) _flexOrigin;

        public void Execute(byte[] code, int level)
        {
            if (level > 10)
            {
                throw new FontDamageException();
            }

            var at = 0;
            while (at < code.Length && !_ended)
            {
                font.Effort++;
                if (++_operations > 100_000)
                {
                    throw new FontDamageException();
                }

                int v = code[at++];
                if (v >= 32)
                {
                    double value = v switch
                    {
                        <= 246 => v - 139,
                        <= 250 => (v - 247) * 256 + Bytes.U8(code, at++) + 108,
                        <= 254 => -(v - 251) * 256 - Bytes.U8(code, at++) - 108,
                        _ => (int)Bytes.U32(code, (at += 4) - 4),
                    };
                    Push(value);
                    continue;
                }

                switch (v)
                {
                    case 13: // hsbw: side bearing and width; the glyph starts at the side bearing
                        builder.SetPoint(builder.X + Arg(0), builder.Y);
                        _count = 0;
                        break;
                    case 9: // closepath
                        builder.Finish();
                        _count = 0;
                        break;
                    case 21: // rmoveto
                        MoveBy(Arg(0), Arg(1));
                        break;
                    case 22: // hmoveto
                        MoveBy(Arg(0), 0);
                        break;
                    case 4: // vmoveto
                        MoveBy(0, Arg(0));
                        break;
                    case 5:
                        builder.LineBy(Arg(0), Arg(1));
                        _count = 0;
                        break;
                    case 6:
                        builder.LineBy(Arg(0), 0);
                        _count = 0;
                        break;
                    case 7:
                        builder.LineBy(0, Arg(0));
                        _count = 0;
                        break;
                    case 8:
                        builder.CurveBy(Arg(0), Arg(1), Arg(2), Arg(3), Arg(4), Arg(5));
                        _count = 0;
                        break;
                    case 30: // vhcurveto
                        builder.CurveBy(0, Arg(0), Arg(1), Arg(2), Arg(3), 0);
                        _count = 0;
                        break;
                    case 31: // hvcurveto
                        builder.CurveBy(Arg(0), 0, Arg(1), Arg(2), 0, Arg(3));
                        _count = 0;
                        break;
                    case 10: // callsubr
                        var index = _count > 0 ? (int)_stack[--_count] : -1;
                        if (index < 0 || index >= font._subrs.Count || font._subrs[index] is not { } subr)
                        {
                            throw new FontDamageException();
                        }

                        Execute(subr, level + 1);
                        break;
                    case 11: // return
                        return;
                    case 14: // endchar
                        builder.Finish();
                        _ended = true;
                        return;
                    case 12:
                        Escape(Bytes.U8(code, at++));
                        break;
                    default: // hstem, vstem and the rest only hint
                        _count = 0;
                        break;
                }
            }
        }

        private void Push(double value)
        {
            if (_count >= _stack.Length)
            {
                throw new FontDamageException();
            }

            _stack[_count++] = value;
        }

        private double Arg(int index) => index < _count ? _stack[index] : 0;

        private void MoveBy(double dx, double dy)
        {
            if (_flexing)
            {
                // Inside flex the moves collect the curve points.
                builder.SetPoint(builder.X + dx, builder.Y + dy);
                _flex.Add((builder.X, builder.Y));
            }
            else
            {
                builder.MoveBy(dx, dy);
            }

            _count = 0;
        }

        private void Escape(int op)
        {
            switch (op)
            {
                case 6: // seac: asb adx ady bchar achar
                    var (asb, adx, ady) = (Arg(0), Arg(1), Arg(2));
                    var (baseCode, accentCode) = ((int)Arg(3), (int)Arg(4));
                    _count = 0;
                    if (depth == 0 && baseCode is >= 0 and < 256 && accentCode is >= 0 and < 256)
                    {
                        builder.Finish();
                        if (font.GlyphOfName(FontEncodings.Standard[baseCode]) is { } baseGlyph)
                        {
                            new Type1Interpreter(font, builder.Nested(0, 0), 1).Execute(font.Plain(font._charStrings[baseGlyph]), 0);
                        }

                        if (font.GlyphOfName(FontEncodings.Standard[accentCode]) is { } accentGlyph)
                        {
                            // As FreeType places it: the accent's own side bearing applies from adx - asb.
                            new Type1Interpreter(font, builder.Nested(adx - asb, ady), 1)
                                .Execute(font.Plain(font._charStrings[accentGlyph]), 0);
                        }
                    }

                    _ended = true;
                    break;
                case 7: // sbw
                    builder.SetPoint(builder.X + Arg(0), builder.Y + Arg(1));
                    _count = 0;
                    break;
                case 12: // div
                    if (_count >= 2)
                    {
                        var divisor = _stack[--_count];
                        _stack[_count - 1] = divisor == 0 ? 0 : _stack[_count - 1] / divisor;
                    }

                    break;
                case 16: // callothersubr: flex (0, 1, 2), hint replacement (3) and the rest
                    var other = _count > 0 ? (int)_stack[--_count] : -1;
                    var arguments = _count > 0 ? Math.Min((int)_stack[--_count], _count) : 0;
                    var values = _stack[(_count - arguments).._count];
                    _count -= arguments;
                    switch (other)
                    {
                        case 1:
                            _flexing = true;
                            _flex.Clear();
                            _flexOrigin = (builder.X, builder.Y);
                            break;
                        case 0 when _flexing:
                            // A reference point, then the two curves' control and end points.
                            _flexing = false;
                            if (_flex.Count >= 7)
                            {
                                Draw(_flex, 1);
                                Draw(_flex, 4);
                            }

                            break;
                    }

                    for (var index = values.Length - 1; index >= 0; index--)
                    {
                        _results.Push(values[index]);
                    }

                    break;
                case 17: // pop
                    Push(_results.Count > 0 ? _results.Pop() : 0);
                    break;
                default: // dotsection, vstem3, hstem3, setcurrentpoint (the point is kept already)
                    _count = 0;
                    break;
            }
        }

        /// <summary>One flex curve from three collected points, drawn from where the flex began.</summary>
        private void Draw(List<(double X, double Y)> points, int first)
        {
            var start = first == 1 ? _flexOrigin : points[first - 1];
            var (c1, c2, end) = (points[first], points[first + 1], points[first + 2]);
            builder.SetPoint(start.X, start.Y);
            builder.CurveBy(c1.X - start.X, c1.Y - start.Y, c2.X - c1.X, c2.Y - c1.Y, end.X - c2.X, end.Y - c2.Y);
        }
    }
}
