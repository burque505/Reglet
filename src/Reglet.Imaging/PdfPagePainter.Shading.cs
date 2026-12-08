namespace Reglet;

/// <summary>
/// Shadings and patterns (ADR-0053 phase 7c, second step): the sh operator and shading patterns of all seven types,
/// tiling patterns (coloured and uncoloured), for fills, strokes and text. As poppler's Splash does, an axial, radial or
/// function-based shading takes its colour at each pixel's corner mapped back into shading space; meshes are filled
/// triangle by triangle, every pixel each touches (patches cut into triangles first); a tiling pattern's cell is drawn
/// once into a tile at the page's resolution and repeated.
/// </summary>
internal sealed partial class PdfPagePainter
{
    private const int MaxPatternDepth = 3;

    /// <summary>The pixels one pattern tile may have.</summary>
    private const long MaxTilePixels = 4_000_000;

    /// <summary>The bytes of pattern tiles and shading buffers one page keeps for reuse.</summary>
    private const long MaxPatternCacheBytes = 64L * 1024 * 1024;

    /// <summary>The colours a univariate shading samples along its axis, interpolated between.</summary>
    private const int ShadingSamples = 1024;

    /// <summary>A colour for each pixel, and how much of it there is (0 where the source has none).</summary>
    private abstract class PixelSource
    {
        public abstract int Get(int x, int y, out int red, out int green, out int blue);

        public long Bytes { get; init; }
    }

    private readonly Dictionary<PdfDictionary, (Affine Matrix, (double, double, double)? Color, PixelSource Source)> _patternCache = new(ReferenceEqualityComparer.Instance);
    private long _patternCacheBytes;
    private int _patternDepth;

    /// <summary>Whether a cached source still covers the visible pixels (a mesh's buffer is cut to the clip it was made under).</summary>
    private bool Covers(PixelSource source)
    {
        if (source is not BufferShaded buffer)
        {
            return true;
        }

        var (x0, y0, x1, y1) = _state.ClipBox ?? (0, 0, _width, _height);
        return buffer.Covers((int)Math.Clamp(Math.Floor(x0), 0, _width), (int)Math.Clamp(Math.Floor(y0), 0, _height),
            (int)Math.Clamp(Math.Ceiling(x1), 0, _width), (int)Math.Clamp(Math.Ceiling(y1), 0, _height));
    }

    private bool Keep(PdfDictionary key, Affine matrix, (double, double, double)? color, PixelSource source)
    {
        if (_root._patternCacheBytes + source.Bytes > MaxPatternCacheBytes)
        {
            return false;
        }

        _root._patternCacheBytes += source.Bytes;
        _patternCache[key] = (matrix, color, source);
        return true;
    }

    private static Affine? Inverse(Affine m)
    {
        var determinant = m.A * m.D - m.B * m.C;
        if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-12)
        {
            return null;
        }

        var (a, b, c, d) = (m.D / determinant, -m.B / determinant, -m.C / determinant, m.A / determinant);
        return new Affine(a, b, c, d, -(a * m.E + c * m.F), -(b * m.E + d * m.F));
    }

    /// <summary>sh: the shading over the whole clip (and its box, if it has one).</summary>
    private void DrawShading(PdfValue? value)
    {
        if (!Invertible(_state.Ctm) || _state.FillAlpha <= 0)
        {
            return;
        }

        // A shading drawn again through the same matrix reuses its colours.
        var key = _file.GetStream(value)?.Dictionary ?? _file.Dictionary(value);
        PixelSource? source;
        if (key is not null && _patternCache.TryGetValue(key, out var cached) && cached.Matrix == _state.Ctm && cached.Color is null && Covers(cached.Source))
        {
            source = cached.Source;
        }
        else if ((source = ShadingSource(value, _state.Ctm)) is null)
        {
            return;
        }
        else if (key is not null)
        {
            Keep(key, _state.Ctm, null, source);
        }

        var (x0, y0, x1, y1) = _state.ClipBox ?? (0, 0, _width, _height);
        (x0, y0, x1, y1) = (Math.Max(x0, 0), Math.Max(y0, 0), Math.Min(x1, _width), Math.Min(y1, _height));
        if (x0 >= x1 || y0 >= y1)
        {
            return;
        }

        _raster.Clear();
        _raster.AddPolygon([(x0, y0), (x1, y0), (x1, y1), (x0, y1)]);
        Paint(evenOdd: false, (0, 0, 0), _state.FillAlpha, source);
    }

    /// <summary>scn with a pattern name: the pattern and, for an uncoloured one, the colour in the underlying space.</summary>
    private void SetPattern(bool fill, ColorSpace space, PdfValue? pattern, double[] components)
    {
        (double, double, double)? color = space.Base is { } underlying && components.Length >= underlying.Components ? ToRgb(underlying, components) : null;
        if (fill)
        {
            (_state.FillSpace, _state.FillColor, _state.FillPattern, _state.FillPatternColor) = (space, null, pattern, color);
        }
        else
        {
            (_state.StrokeSpace, _state.StrokeColor, _state.StrokePattern, _state.StrokePatternColor) = (space, null, pattern, color);
        }
    }

    /// <summary>The fill's or stroke's pattern as a colour source, or null (with a warning) when it cannot be drawn.</summary>
    private PixelSource? PatternSource(bool fill)
    {
        var (value, color) = fill ? (_state.FillPattern, _state.FillPatternColor) : (_state.StrokePattern, _state.StrokePatternColor);
        var stream = _file.GetStream(value);
        var dictionary = stream?.Dictionary ?? _file.Dictionary(value);
        if (dictionary is null)
        {
            _warn("PDF raster: a pattern that cannot be read is left out.");
            return null;
        }

        var matrix = _state.PatternBase.After(Matrix(dictionary.Get("Matrix")) ?? Affine.Identity);
        if (!Invertible(matrix))
        {
            return null;
        }

        // An uncoloured pattern in a None separation paints nothing.
        if ((fill ? _state.FillSpace : _state.StrokeSpace).Base is { NonMarking: true })
        {
            return null;
        }

        if (_patternCache.TryGetValue(dictionary, out var cached) && cached.Matrix == matrix && cached.Color == color && Covers(cached.Source))
        {
            return cached.Source;
        }

        PixelSource? source = _file.Integer(dictionary.Get("PatternType")) switch
        {
            1 when stream is not null => TileSource(stream, matrix, color),
            2 => WithBackground(dictionary.Get("Shading"), ShadingSource(dictionary.Get("Shading"), matrix)),
            _ => null,
        };
        if (source is null)
        {
            return null;
        }

        Keep(dictionary, matrix, color, source);
        return source;
    }

    /// <summary>A shading pattern's shading with its /Background where the shading paints nothing, as poppler fills it.</summary>
    private PixelSource? WithBackground(PdfValue? value, PixelSource? source)
    {
        var shading = _file.GetStream(value)?.Dictionary ?? _file.Dictionary(value);
        if (source is null || shading is null || _file.Array(shading.Get("Background")) is not { } background)
        {
            return source;
        }

        var spaceValue = shading.Get("ColorSpace");
        var space = spaceValue is null ? null : _file.Resolve(spaceValue) is PdfName name ? Space(name.Name, null) : Space(spaceValue, null, 0);
        if (space is null || space.NonMarking || Numbers(background, space.Kind == "Indexed" ? 1 : space.Components) is not { } values)
        {
            return source;
        }

        var (r, g, b) = ToRgb(space, values);
        return new Backed(source, ((int)(Channel(r) + 0.5f), (int)(Channel(g) + 0.5f), (int)(Channel(b) + 0.5f))) { Bytes = source.Bytes };
    }

    private sealed class Backed(PixelSource inner, (int R, int G, int B) background) : PixelSource
    {
        public override int Get(int x, int y, out int red, out int green, out int blue)
        {
            var alpha = inner.Get(x, y, out red, out green, out blue);
            if (alpha > 0)
            {
                return alpha;
            }

            (red, green, blue) = background;
            return 255;
        }
    }

    /// <summary>A shading through <paramref name="matrix"/> (shading space to device), or null with a warning.</summary>
    private PixelSource? ShadingSource(PdfValue? value, Affine matrix)
    {
        var stream = _file.GetStream(value);
        var shading = stream?.Dictionary ?? _file.Dictionary(value);
        var type = shading is null ? 0 : (int)Math.Clamp(_file.Integer(shading.Get("ShadingType")) ?? 0, 0, 8);
        if (shading is null || type is < 1 or > 7 || (type >= 4 && stream is null) || Inverse(matrix) is not { } inverse)
        {
            _warn("PDF raster: a shading that cannot be read is left out.");
            return null;
        }

        var spaceValue = shading.Get("ColorSpace");
        var space = spaceValue is null ? null : _file.Resolve(spaceValue) is PdfName name ? Space(name.Name, null) : Space(spaceValue, null, 0);
        var function = shading.Get("Function") is { } functionValue ? PdfFunction.ReadAny(_file, functionValue, Spend, _root._functions) : null;
        if (space is null || space.Kind == "Pattern" || (space.Kind == "Indexed" && function is not null) || (shading.Get("Function") is not null && function is null)
            || (function is not null && type != 1 && function.Inputs != 1) || (function is not null && type == 1 && function.Inputs != 2))
        {
            _warn("PDF raster: a shading that cannot be read is left out.");
            return null;
        }

        // A shading in a None separation paints nothing.
        if (space.NonMarking)
        {
            return null;
        }

        var box = Numbers(shading.Get("BBox"), 4);
        var converter = new ShadingColor(this, space, function);
        Shaded? source = type switch
        {
            1 => FunctionShading(shading, matrix, converter),
            2 or 3 => Univariate(shading, type, converter),
            _ => MeshShading(stream!, type, space, function, matrix, converter),
        };
        if (source is null)
        {
            _warn("PDF raster: a shading that cannot be read is left out.");
            return null;
        }

        source.Inverse = inverse;
        source.Box = box is null ? null : (Math.Min(box[0], box[2]), Math.Min(box[1], box[3]), Math.Max(box[0], box[2]), Math.Max(box[1], box[3]));
        return source;
    }

    /// <summary>A shading's colours: its components (or its function's outputs) to RGB bytes as poppler quantizes them.</summary>
    private sealed class ShadingColor(PdfPagePainter painter, ColorSpace space, PdfFunction? function)
    {
        private readonly double[] _components = new double[Math.Max(space.Components, function?.Outputs ?? 0)];
        private bool _warned;

        public int Inputs => function?.Inputs ?? space.Components;

        public (int R, int G, int B) Convert(ReadOnlySpan<double> values)
        {
            if (function is not null)
            {
                function.Evaluate(values, _components);
            }
            else
            {
                values[..Math.Min(values.Length, _components.Length)].CopyTo(_components);
            }

            var (r, g, b) = painter.ToRgb(space, _components, warn: !_warned);
            _warned = true;
            return ((int)(Channel(r) + 0.5f), (int)(Channel(g) + 0.5f), (int)(Channel(b) + 0.5f));
        }
    }

    /// <summary>A shading's colour at a point of shading space, within its box.</summary>
    private abstract class Shaded : PixelSource
    {
        public Affine Inverse;
        public (double X0, double Y0, double X1, double Y1)? Box;

        public override int Get(int x, int y, out int red, out int green, out int blue)
        {
            var (u, v) = Inverse.Apply(x, y);
            if (Box is { } box && (u < box.X0 || u > box.X1 || v < box.Y0 || v > box.Y1))
            {
                (red, green, blue) = (0, 0, 0);
                return 0;
            }

            return At(u, v, x, y, out red, out green, out blue);
        }

        protected abstract int At(double u, double v, int x, int y, out int red, out int green, out int blue);
    }

    /// <summary>Type 1: a function of the point over its domain.</summary>
    private Shaded? FunctionShading(PdfDictionary shading, Affine matrix, ShadingColor converter)
    {
        var domain = Numbers(shading.Get("Domain"), 4) ?? [0, 1, 0, 1];
        var inner = Matrix(shading.Get("Matrix")) ?? Affine.Identity;
        if (converter.Inputs != 2 || Inverse(inner) is not { } toDomain)
        {
            return null;
        }

        return new FunctionShaded(converter, toDomain, domain);
    }

    private sealed class FunctionShaded(ShadingColor converter, Affine toDomain, double[] domain) : Shaded
    {
        protected override int At(double u, double v, int x, int y, out int red, out int green, out int blue)
        {
            // The shading's own matrix maps its domain into shading space; the point goes back through it.
            var (s, t) = toDomain.Apply(u, v);
            if (s < domain[0] || s > domain[1] || t < domain[2] || t > domain[3])
            {
                (red, green, blue) = (0, 0, 0);
                return 0;
            }

            (red, green, blue) = converter.Convert([s, t]);
            return 255;
        }
    }

    /// <summary>Types 2 and 3: colours along an axis or between two circles, sampled at <see cref="ShadingSamples"/> places.</summary>
    private Shaded? Univariate(PdfDictionary shading, int type, ShadingColor converter)
    {
        var coords = Numbers(shading.Get("Coords"), type == 2 ? 4 : 6);
        var domain = Numbers(shading.Get("Domain"), 2) ?? [0, 1];
        var extend = _file.Array(shading.Get("Extend")) is { Items.Count: 2 } flags
            ? (flags.Items[0] is PdfBoolean { Value: true }, flags.Items[1] is PdfBoolean { Value: true })
            : (false, false);
        if (coords is null || converter.Inputs != 1 || (type == 3 && (coords[2] < 0 || coords[5] < 0)))
        {
            return null;
        }

        var samples = new (int R, int G, int B)[ShadingSamples];
        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = converter.Convert([domain[0] + index * (domain[1] - domain[0]) / (samples.Length - 1)]);
        }

        Spend(ShadingSamples);
        return type == 2 ? new Axial(coords, extend, samples) : new Radial(coords, extend, samples);
    }

    private abstract class UnivariateShaded((int R, int G, int B)[] samples) : Shaded
    {
        /// <summary>The colour at s (0 to 1 along the shading), the samples interpolated.</summary>
        protected int Color(double s, out int red, out int green, out int blue)
        {
            var position = Math.Clamp(s, 0, 1) * (samples.Length - 1);
            var low = (int)position;
            var high = Math.Min(low + 1, samples.Length - 1);
            var fraction = position - low;
            var (a, b) = (samples[low], samples[high]);
            red = (int)(a.R + (b.R - a.R) * fraction + 0.5);
            green = (int)(a.G + (b.G - a.G) * fraction + 0.5);
            blue = (int)(a.B + (b.B - a.B) * fraction + 0.5);
            return 255;
        }
    }

    private sealed class Axial(double[] c, (bool Before, bool After) extend, (int R, int G, int B)[] samples) : UnivariateShaded(samples)
    {
        private readonly double _length = (c[2] - c[0]) * (c[2] - c[0]) + (c[3] - c[1]) * (c[3] - c[1]);

        protected override int At(double u, double v, int x, int y, out int red, out int green, out int blue)
        {
            (red, green, blue) = (0, 0, 0);
            var s = _length == 0 ? 0 : ((u - c[0]) * (c[2] - c[0]) + (v - c[1]) * (c[3] - c[1])) / _length;
            if ((s < 0 && !extend.Before) || (s > 1 && !extend.After) || !double.IsFinite(s))
            {
                return 0;
            }

            return Color(s, out red, out green, out blue);
        }
    }

    /// <summary>The largest s whose circle passes through the point and has no negative radius (ISO 32000-1, 8.7.4.5.4).</summary>
    private sealed class Radial(double[] c, (bool Before, bool After) extend, (int R, int G, int B)[] samples) : UnivariateShaded(samples)
    {
        protected override int At(double u, double v, int x, int y, out int red, out int green, out int blue)
        {
            (red, green, blue) = (0, 0, 0);
            var (dx, dy, dr) = (c[3] - c[0], c[4] - c[1], c[5] - c[2]);
            var (px, py) = (u - c[0], v - c[1]);
            var a = dx * dx + dy * dy - dr * dr;
            var b = px * dx + py * dy + c[2] * dr;
            var k = px * px + py * py - c[2] * c[2];
            double first, second;
            if (Math.Abs(a) < 1e-12)
            {
                if (b == 0)
                {
                    return 0;
                }

                first = second = k / (2 * b);
            }
            else
            {
                var discriminant = b * b - a * k;
                if (discriminant < 0)
                {
                    return 0;
                }

                var root = Math.Sqrt(discriminant);
                (first, second) = ((b + root) / a, (b - root) / a);
                if (first < second)
                {
                    (first, second) = (second, first);
                }
            }

            bool Usable(double s) => double.IsFinite(s) && c[2] + s * dr >= 0 && ((s >= 0 && s <= 1) || (s > 1 && extend.After) || (s < 0 && extend.Before));
            return Usable(first) ? Color(first, out red, out green, out blue) : Usable(second) ? Color(second, out red, out green, out blue) : 0;
        }
    }

    /// <summary>A mesh's triangles filled into a buffer over the visible pixels.</summary>
    private sealed class BufferShaded(int left, int top, int width, byte[] rgb, byte[] set) : Shaded
    {
        private readonly int _height = width == 0 ? 0 : (int)(set.LongLength / width);

        public bool Covers(int x0, int y0, int x1, int y1) => x0 >= left && y0 >= top && x1 <= left + width && y1 <= top + _height;

        public override int Get(int x, int y, out int red, out int green, out int blue)
        {
            var index = (long)(y - top) * width + (x - left);
            if (x < left || x >= left + width || y < top || index >= set.LongLength || set[index] == 0)
            {
                (red, green, blue) = (0, 0, 0);
                return 0;
            }

            if (Box is { } box)
            {
                var (u, v) = Inverse.Apply(x + 0.5, y + 0.5);
                if (u < box.X0 || u > box.X1 || v < box.Y0 || v > box.Y1)
                {
                    (red, green, blue) = (0, 0, 0);
                    return 0;
                }
            }

            (red, green, blue) = (rgb[index * 3], rgb[index * 3 + 1], rgb[index * 3 + 2]);
            return 255;
        }

        protected override int At(double u, double v, int x, int y, out int red, out int green, out int blue) => throw new NotSupportedException();
    }

    /// <summary>A vertex of a mesh: device position and colour values (components, or the function's input).</summary>
    private readonly record struct Vertex(double X, double Y, double[] Values);

    /// <summary>Types 4 to 7: triangles (patches cut into them), each colour interpolated across it.</summary>
    private Shaded? MeshShading(PdfStreamValue stream, int type, ColorSpace space, PdfFunction? function, Affine matrix, ShadingColor converter)
    {
        var dictionary = stream.Dictionary;
        var coordinateBits = (int)(_file.Integer(dictionary.Get("BitsPerCoordinate")) ?? 0);
        var componentBits = (int)(_file.Integer(dictionary.Get("BitsPerComponent")) ?? 0);
        var flagBits = (int)(_file.Integer(dictionary.Get("BitsPerFlag")) ?? 8);
        var values = function is null ? space.Components : 1;
        var decode = Numbers(dictionary.Get("Decode"), 4 + 2 * values);
        var perRow = (int)(_file.Integer(dictionary.Get("VerticesPerRow")) ?? 0);
        if (coordinateBits is not (1 or 2 or 4 or 8 or 12 or 16 or 24 or 32) || componentBits is not (1 or 2 or 4 or 8 or 12 or 16)
            || (type != 5 && flagBits is not (2 or 4 or 8)) || decode is null || values < 1 || (type == 5 && perRow < 2))
        {
            return null;
        }

        // The visible pixels (the clip's box on the page): the mesh is drawn into them once.
        var (cx0, cy0, cx1, cy1) = _state.ClipBox ?? (0, 0, _width, _height);
        var left = (int)Math.Clamp(Math.Floor(cx0), 0, _width);
        var top = (int)Math.Clamp(Math.Floor(cy0), 0, _height);
        var right = (int)Math.Clamp(Math.Ceiling(cx1), 0, _width);
        var bottom = (int)Math.Clamp(Math.Ceiling(cy1), 0, _height);
        if (left >= right || top >= bottom)
        {
            return new BufferShaded(0, 0, 0, [], []);
        }

        var (width, height) = (right - left, bottom - top);
        var rgb = new byte[(long)width * height * 3];
        var set = new byte[(long)width * height];
        Spend((long)width * height);
        var data = Decoded(stream);

        // Each vertex starts on a byte: a lattice row longer than the data has no complete row to draw.
        if (type == 5 && perRow > data.LongLength)
        {
            return new BufferShaded(left, top, width, rgb, set) { Bytes = rgb.LongLength + set.LongLength };
        }

        var reader = new MeshReader(data, coordinateBits, componentBits, flagBits, decode, values, matrix);
        var buffer = new MeshBuffer(this, left, top, width, height, rgb, set, converter, function is not null ? decode[4..6] : null);
        switch (type)
        {
            case 4:
                FreeFormTriangles(reader, buffer);
                break;
            case 5:
                LatticeTriangles(reader, buffer, perRow);
                break;
            default:
                Patches(reader, buffer, tensor: type == 7);
                break;
        }

        return new BufferShaded(left, top, width, rgb, set) { Bytes = rgb.LongLength + set.LongLength };
    }

    private void FreeFormTriangles(MeshReader reader, MeshBuffer buffer)
    {
        Vertex? a = null, b = null, c = null;
        while (!_stopped && reader.HasMore)
        {
            var flag = reader.Flag();
            if (reader.Vertex() is not { } vertex)
            {
                break;
            }

            reader.Align();
            switch (flag)
            {
                case 0:
                    // A new triangle: this vertex and the next two (whose flags do not matter).
                    reader.Flag();
                    var second = reader.Vertex();
                    reader.Align();
                    reader.Flag();
                    var third = reader.Vertex();
                    reader.Align();
                    if (second is null || third is null)
                    {
                        return;
                    }

                    (a, b, c) = (vertex, second, third);
                    break;
                case 1 when b is not null && c is not null:
                    (a, b, c) = (b, c, vertex);
                    break;
                case 2 when a is not null && c is not null:
                    (b, c) = (c, vertex);
                    break;
                default:
                    continue;
            }

            buffer.Triangle(a.Value, b!.Value, c!.Value);
        }
    }

    private void LatticeTriangles(MeshReader reader, MeshBuffer buffer, int perRow)
    {
        Vertex[]? previous = null;
        while (!_stopped && reader.HasMore)
        {
            var row = new Vertex[perRow];
            for (var index = 0; index < perRow; index++)
            {
                if (reader.Vertex() is not { } vertex)
                {
                    return;
                }

                // Each vertex starts on a byte, as poppler reads them.
                row[index] = vertex;
                reader.Align();
            }

            if (previous is not null)
            {
                for (var index = 0; index + 1 < perRow; index++)
                {
                    buffer.Triangle(previous[index], previous[index + 1], row[index]);
                    buffer.Triangle(previous[index + 1], row[index + 1], row[index]);
                }
            }

            previous = row;
        }
    }

    /// <summary>Coons (12 points) and tensor-product (16) patches, cut into a grid of triangles fine enough to look smooth.</summary>
    private void Patches(MeshReader reader, MeshBuffer buffer, bool tensor)
    {
        // Points in the file's order, as p(u, v) indices: around the edge from (0, 0) up, across, down and back, then the inner four.
        (int U, int V)[] order = [(0, 0), (0, 1), (0, 2), (0, 3), (1, 3), (2, 3), (3, 3), (3, 2), (3, 1), (3, 0), (2, 0), (1, 0), (1, 1), (1, 2), (2, 2), (2, 1)];
        (double X, double Y)[]? last = null;
        double[][]? lastColors = null;
        var count = tensor ? 16 : 12;
        while (!_stopped && reader.HasMore)
        {
            var flag = reader.Flag();
            var points = new (double X, double Y)[16];
            var colors = new double[4][];
            int first;
            if (flag == 0 || last is null)
            {
                first = 0;
            }
            else
            {
                // The new patch shares an edge of the last one (ISO 32000-1, table 85).
                int[] shared = flag switch { 1 => [3, 4, 5, 6], 2 => [6, 7, 8, 9], _ => [9, 10, 11, 0] };
                for (var index = 0; index < 4; index++)
                {
                    points[index] = last[shared[index]];
                }

                (colors[0], colors[1]) = flag switch { 1 => (lastColors![1], lastColors[2]), 2 => (lastColors![2], lastColors[3]), _ => (lastColors![3], lastColors[0]) };
                first = 4;
            }

            for (var index = first; index < count; index++)
            {
                if (reader.Point() is not { } point)
                {
                    return;
                }

                points[index] = point;
            }

            for (var index = first == 0 ? 0 : 2; index < 4; index++)
            {
                if (reader.Values() is not { } color)
                {
                    return;
                }

                colors[index] = color;
            }

            reader.Align();
            var grid = new (double X, double Y)[4, 4];
            for (var index = 0; index < count; index++)
            {
                grid[order[index].U, order[index].V] = points[index];
            }

            if (!tensor)
            {
                CoonsInterior(grid);
            }

            last = points;
            lastColors = colors;
            DrawPatch(grid, colors, buffer);
        }
    }

    /// <summary>The inner points of a Coons patch from its boundary (ISO 32000-1, 8.7.4.5.8).</summary>
    private static void CoonsInterior((double X, double Y)[,] p)
    {
        (double X, double Y) Inner(int i, int j)
        {
            // p11 from its corner p00, the edge points beside it and the far corners, mirrored for the others.
            var (ci, cj) = (i == 1 ? 0 : 3, j == 1 ? 0 : 3);
            var (ni, nj) = (i == 1 ? 1 : 2, j == 1 ? 1 : 2);
            var (fi, fj) = (3 - ci, 3 - cj);
            double Coordinate(Func<(double X, double Y), double> c)
                => (-4 * c(p[ci, cj]) + 6 * (c(p[ci, nj]) + c(p[ni, cj])) - 2 * (c(p[ci, fj]) + c(p[fi, cj])) + 3 * (c(p[fi, nj]) + c(p[ni, fj])) - c(p[fi, fj])) / 9;
            return (Coordinate(point => point.X), Coordinate(point => point.Y));
        }

        (p[1, 1], p[1, 2], p[2, 2], p[2, 1]) = (Inner(1, 1), Inner(1, 2), Inner(2, 2), Inner(2, 1));
    }

    private void DrawPatch((double X, double Y)[,] p, double[][] colors, MeshBuffer buffer)
    {
        // Fine enough that each cell is about two pixels across its control points' extent, at most 64 a side.
        var xs = new List<double>();
        var ys = new List<double>();
        foreach (var point in p)
        {
            xs.Add(point.X);
            ys.Add(point.Y);
        }

        var extent = Math.Max(xs.Max() - xs.Min(), ys.Max() - ys.Min());
        var n = double.IsFinite(extent) ? (int)Math.Clamp(Math.Ceiling(extent / 2), 1, 64) : 1;
        Spend((long)n * n * 8);
        static double B(int i, double t) => i switch
        {
            0 => (1 - t) * (1 - t) * (1 - t),
            1 => 3 * t * (1 - t) * (1 - t),
            2 => 3 * t * t * (1 - t),
            _ => t * t * t,
        };

        var vertices = new Vertex[n + 1, n + 1];
        var components = colors[0].Length;
        for (var iu = 0; iu <= n; iu++)
        {
            for (var iv = 0; iv <= n; iv++)
            {
                var (u, v) = ((double)iu / n, (double)iv / n);
                double x = 0, y = 0;
                for (var i = 0; i < 4; i++)
                {
                    for (var j = 0; j < 4; j++)
                    {
                        var weight = B(i, u) * B(j, v);
                        x += weight * p[i, j].X;
                        y += weight * p[i, j].Y;
                    }
                }

                // The colour is bilinear in u and v between the corners c1 (0, 0), c2 (0, 1), c3 (1, 1), c4 (1, 0).
                var values = new double[components];
                for (var k = 0; k < components; k++)
                {
                    values[k] = (1 - u) * (1 - v) * colors[0][k] + (1 - u) * v * colors[1][k] + u * v * colors[2][k] + u * (1 - v) * colors[3][k];
                }

                vertices[iu, iv] = new Vertex(x, y, values);
            }
        }

        for (var iu = 0; iu < n && !_stopped; iu++)
        {
            for (var iv = 0; iv < n; iv++)
            {
                buffer.Triangle(vertices[iu, iv], vertices[iu + 1, iv], vertices[iu, iv + 1]);
                buffer.Triangle(vertices[iu + 1, iv], vertices[iu + 1, iv + 1], vertices[iu, iv + 1]);
            }
        }
    }

    /// <summary>Reads a mesh's packed values: flags, coordinates (through the matrix to device) and colour values.</summary>
    private sealed class MeshReader(byte[] data, int coordinateBits, int componentBits, int flagBits, double[] decode, int values, Affine matrix)
    {
        private long _bit;

        public bool HasMore => _bit + 8 <= data.LongLength * 8;

        private ulong? Bits(int count)
        {
            if (_bit + count > data.LongLength * 8)
            {
                _bit = data.LongLength * 8;
                return null;
            }

            ulong value = 0;
            for (var taken = 0; taken < count; taken++, _bit++)
            {
                value = value << 1 | (uint)((data[_bit >> 3] >> (7 - (int)(_bit & 7))) & 1);
            }

            return value;
        }

        public void Align() => _bit = (_bit + 7) / 8 * 8;

        public int Flag() => (int)(Bits(flagBits) ?? 0);

        private static double Decoded(ulong raw, int bits, double low, double high)
            => low + raw * (high - low) / (bits == 32 ? uint.MaxValue : (1UL << bits) - 1);

        public (double X, double Y)? Point()
        {
            if (Bits(coordinateBits) is not { } x || Bits(coordinateBits) is not { } y)
            {
                return null;
            }

            return matrix.Apply(Decoded(x, coordinateBits, decode[0], decode[1]), Decoded(y, coordinateBits, decode[2], decode[3]));
        }

        public double[]? Values()
        {
            var result = new double[values];
            for (var index = 0; index < values; index++)
            {
                if (Bits(componentBits) is not { } raw)
                {
                    return null;
                }

                result[index] = Decoded(raw, componentBits, decode[4 + 2 * index], decode[5 + 2 * index]);
            }

            return result;
        }

        public Vertex? Vertex()
            => Point() is { } point && Values() is { } color ? new Vertex(point.X, point.Y, color) : null;
    }

    /// <summary>
    /// Fills triangles into the buffer as Splash does (measured with pdftoppm): every pixel the triangle touches, from
    /// the floor of its extent to the floor of the other end, as images are placed; the values affine across the
    /// triangle, taken at the pixel's top left corner and kept within the triangle.
    /// </summary>
    private sealed class MeshBuffer(PdfPagePainter painter, int left, int top, int width, int height, byte[] rgb, byte[] set, ShadingColor converter, double[]? functionRange)
    {
        // A function of one input is sampled along its range, as for axial shadings.
        private readonly (int R, int G, int B)[]? _samples = functionRange is null ? null : Enumerable.Range(0, ShadingSamples)
            .Select(index => converter.Convert([functionRange![0] + index * (functionRange[1] - functionRange[0]) / (ShadingSamples - 1)])).ToArray();

        public void Triangle(Vertex a, Vertex b, Vertex c)
        {
            var area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
            if (!double.IsFinite(area) || Math.Abs(area) < 1e-12)
            {
                return;
            }

            var (minY, maxY) = (Math.Min(a.Y, Math.Min(b.Y, c.Y)), Math.Max(a.Y, Math.Max(b.Y, c.Y)));
            var y0 = (int)Math.Clamp(Math.Floor(minY), top, top + height);
            var y1 = (int)Math.Clamp(Math.Floor(maxY) + 1, top, top + height);
            var components = a.Values.Length;
            Span<double> values = stackalloc double[components];
            for (var y = y0; y < y1; y++)
            {
                // The triangle's extent across the row's band: every pixel it touches, from floor to floor.
                var (low, high) = (Math.Max(y, minY), Math.Min(y + 1, maxY));
                var (from, to) = (double.PositiveInfinity, double.NegativeInfinity);
                Extent(a, b, low, high, ref from, ref to);
                Extent(b, c, low, high, ref from, ref to);
                Extent(c, a, low, high, ref from, ref to);

                if (!double.IsFinite(from))
                {
                    continue;
                }

                double centre = y;
                var x0 = (int)Math.Clamp(Math.Floor(from), left, left + width);
                var x1 = (int)Math.Clamp(Math.Floor(to) + 1, left, left + width);
                painter.Spend(2L * (x1 - x0) + 4);
                for (var x = x0; x < x1; x++)
                {
                    // Barycentric weights of the pixel's corner.
                    var (px, py) = ((double)x, centre);
                    var wb = ((px - a.X) * (c.Y - a.Y) - (c.X - a.X) * (py - a.Y)) / area;
                    var wc = ((b.X - a.X) * (py - a.Y) - (px - a.X) * (b.Y - a.Y)) / area;
                    (wb, wc) = (Math.Max(wb, 0), Math.Max(wc, 0));
                    var wa = 1 - wb - wc;
                    if (wa < 0)
                    {
                        (wb, wc, wa) = (wb / (wb + wc), wc / (wb + wc), 0);
                    }

                    for (var k = 0; k < components; k++)
                    {
                        values[k] = wa * a.Values[k] + wb * b.Values[k] + wc * c.Values[k];
                    }

                    (int R, int G, int B) color;
                    if (_samples is not null)
                    {
                        var range = functionRange![1] - functionRange[0];
                        var position = range == 0 ? 0 : Math.Clamp((values[0] - functionRange[0]) / range, 0, 1) * (ShadingSamples - 1);
                        color = _samples[(int)(position + 0.5)];
                    }
                    else
                    {
                        color = converter.Convert(values);
                    }

                    var index = (long)(y - top) * width + (x - left);
                    (rgb[index * 3], rgb[index * 3 + 1], rgb[index * 3 + 2]) = ((byte)color.R, (byte)color.G, (byte)color.B);
                    set[index] = 1;
                }
            }
        }
    }

    /// <summary>Widens [from, to] by where an edge runs within the band of rows from low to high.</summary>
    private static void Extent(Vertex p, Vertex q, double low, double high, ref double from, ref double to)
    {
        var (top, bottom) = (Math.Min(p.Y, q.Y), Math.Max(p.Y, q.Y));
        if (bottom < low || top > high)
        {
            return;
        }

        if (p.Y == q.Y)
        {
            (from, to) = (Math.Min(from, Math.Min(p.X, q.X)), Math.Max(to, Math.Max(p.X, q.X)));
            return;
        }

        foreach (var y in (ReadOnlySpan<double>)[Math.Max(top, low), Math.Min(bottom, high)])
        {
            var x = p.X + (y - p.Y) * (q.X - p.X) / (q.Y - p.Y);
            (from, to) = (Math.Min(from, x), Math.Max(to, x));
        }
    }

    /// <summary>A tiling pattern: its cell drawn into a tile (one period, the neighbours' overlap included) and repeated.</summary>
    private PixelSource? TileSource(PdfStreamValue stream, Affine matrix, (double R, double G, double B)? color)
    {
        var dictionary = stream.Dictionary;
        var paintType = _file.Integer(dictionary.Get("PaintType")) ?? 1;
        var box = Numbers(dictionary.Get("BBox"), 4);
        var xStep = Math.Abs(_file.Number(dictionary.Get("XStep")) ?? 0);
        var yStep = Math.Abs(_file.Number(dictionary.Get("YStep")) ?? 0);
        if (box is null || !double.IsFinite(xStep) || !double.IsFinite(yStep) || xStep < 1e-6 || yStep < 1e-6 || (paintType == 2 && color is null))
        {
            _warn("PDF raster: a pattern that cannot be read is left out.");
            return null;
        }

        if (_patternDepth >= MaxPatternDepth)
        {
            _warn("PDF raster: patterns nested more than three deep are left out.");
            return null;
        }

        // The tile at the page's resolution along each axis of the pattern, within the pixel limit.
        var scaleX = Math.Sqrt(matrix.A * matrix.A + matrix.B * matrix.B);
        var scaleY = Math.Sqrt(matrix.C * matrix.C + matrix.D * matrix.D);
        var tileWidth = Math.Clamp(Math.Ceiling(xStep * scaleX), 1, MaxTilePixels);
        var tileHeight = Math.Clamp(Math.Ceiling(yStep * scaleY), 1, MaxTilePixels);
        if (tileWidth * tileHeight > MaxTilePixels)
        {
            var shrink = Math.Sqrt(MaxTilePixels / (tileWidth * tileHeight));
            (tileWidth, tileHeight) = (Math.Max(1, Math.Floor(tileWidth * shrink)), Math.Max(1, Math.Floor(tileHeight * shrink)));
        }

        var (width, height) = ((int)tileWidth, (int)tileHeight);
        var (bx0, by0, bx1, by1) = (Math.Min(box[0], box[2]), Math.Min(box[1], box[3]), Math.Max(box[0], box[2]), Math.Max(box[1], box[3]));
        if (!(bx1 > bx0) || !(by1 > by0))
        {
            // A box of no area: the cell paints nothing.
            return null;
        }

        Spend((long)width * height);
        var tile = new PdfPagePainter(this, width, height);
        var device = new Affine(width / xStep, 0, 0, height / yStep, 0, 0);
        var content = _file.DecodeStream(stream);
        var resources = _file.Dictionary(dictionary.Get("Resources"));

        // Each copy of the cell whose box reaches into the period [0, XStep) × [0, YStep): at most 8 along each axis
        // (a box much larger than the step is cut to the copies nearest the cell).
        var (iFrom, iTo) = (Copies(-bx1 / xStep, true), Copies((xStep - bx0) / xStep, false));
        var (jFrom, jTo) = (Copies(-by1 / yStep, true), Copies((yStep - by0) / yStep, false));
        static long Copies(double value, bool low) => (long)Math.Clamp(low ? Math.Floor(value) : Math.Ceiling(value), -4, 4);
        var copies = 0;
        for (var i = iFrom; i <= iTo; i++)
        {
            for (var j = jFrom; j <= jTo; j++)
            {
                if (bx1 + i * xStep <= 0 || bx0 + i * xStep >= xStep || by1 + j * yStep <= 0 || by0 + j * yStep >= yStep)
                {
                    continue;
                }

                copies++;
                Spend(10_000 + content.Length + (long)width * height);
                tile.RunTile(content, resources, device.After(new Affine(1, 0, 0, 1, i * xStep, j * yStep)), (bx0, by0, bx1, by1), _depth + 1);
                if (_stopped)
                {
                    return null;
                }
            }
        }

        if (Inverse(matrix) is not { } inverse)
        {
            return null;
        }

        (int, int, int)? fixedColor = paintType == 2 && color is { } c ? ((int)(Channel(c.R) + 0.5f), (int)(Channel(c.G) + 0.5f), (int)(Channel(c.B) + 0.5f)) : null;
        return new Tiled(tile._pixels, tile._alpha, width, height, inverse, xStep, yStep, fixedColor) { Bytes = (long)width * height * 4 };
    }

    /// <summary>A tile's cell: a fresh state in pattern space, clipped to the pattern's box.</summary>
    private void RunTile(byte[] content, PdfDictionary? resources, Affine device, (double X0, double Y0, double X1, double Y1) box, int depth)
    {
        if (depth >= MaxFormDepth)
        {
            _warn("PDF raster: forms nested more than 16 deep are left out.");
            return;
        }

        ReaderGuard.EnsureStack();
        _state = new GraphicsState { Ctm = device, PatternBase = device };
        _path = new RasterPath();
        _path.Rectangle(box.X0, box.Y0, box.X1 - box.X0, box.Y1 - box.Y0);
        _pendingClip = false;
        EndPath();
        Execute(content, resources, depth);
    }

    /// <summary>
    /// A tile repeated: each pixel samples it bilinearly (wrapping around), so that a turned tile's edges are smoothed as
    /// poppler smooths the tile image it draws; where the tile's pixels meet the page's, the sample is the tile's own.
    /// </summary>
    private sealed class Tiled(byte[] pixels, byte[] tileAlpha, int width, int height, Affine inverse, double xStep, double yStep, (int R, int G, int B)? color) : PixelSource
    {
        public override int Get(int x, int y, out int red, out int green, out int blue)
        {
            // poppler lays its tiles one pixel row lower than the pattern's place (measured with pdftoppm).
            var (u, v) = inverse.Apply(x + 0.5, y - 0.5);
            var tx = u * width / xStep - 0.5;
            var ty = v * height / yStep - 0.5;
            var (x0, y0) = (Math.Floor(tx), Math.Floor(ty));
            var (fx, fy) = (tx - x0, ty - y0);
            if (!double.IsFinite(fx) || !double.IsFinite(fy))
            {
                (red, green, blue) = (0, 0, 0);
                return 0;
            }

            // The four tile pixels around the point, wrapped; colours weighted by their alpha.
            double alpha = 0, r = 0, g = 0, b = 0;
            for (var corner = 0; corner < 4; corner++)
            {
                var weight = ((corner & 1) == 0 ? 1 - fx : fx) * ((corner & 2) == 0 ? 1 - fy : fy);
                if (weight <= 1e-9)
                {
                    continue;
                }

                var cx = (long)(x0 + (corner & 1)) % width;
                var cy = (long)(y0 + (corner >> 1)) % height;
                var pixel = (cy < 0 ? cy + height : cy) * width + (cx < 0 ? cx + width : cx);
                var a = tileAlpha[pixel] * weight;
                alpha += a;
                r += pixels[pixel * 3] * a;
                g += pixels[pixel * 3 + 1] * a;
                b += pixels[pixel * 3 + 2] * a;
            }

            if (alpha <= 0)
            {
                (red, green, blue) = (0, 0, 0);
                return 0;
            }

            (red, green, blue) = color ?? ((int)(r / alpha + 0.5), (int)(g / alpha + 0.5), (int)(b / alpha + 0.5));
            return (int)(alpha + 0.5);
        }
    }
}
