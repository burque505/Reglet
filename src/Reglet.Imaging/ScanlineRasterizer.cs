namespace Reglet;

/// <summary>
/// Turns polygons in device pixels into coverage: 16 sample lines a pixel row, each crossed exactly in x, with the
/// non-zero or even-odd rule (ADR-0053 phase 7a).
/// </summary>
internal sealed class ScanlineRasterizer
{
    private const int Samples = 16;
    private const float SampleWeight = 1f / Samples;

    private readonly int _width;
    private readonly int _height;
    private readonly float[] _cover;
    private readonly float[] _run;
    private readonly List<Edge> _edges = [];
    private readonly List<int> _active = [];
    private readonly List<(double X, int Winding)> _crossings = [];

    public ScanlineRasterizer(int width, int height)
    {
        _width = width;
        _height = height;
        _cover = new float[width + 2];
        _run = new float[width + 2];
    }

    /// <summary>The number of edges of the current shape.</summary>
    public int EdgeCount => _edges.Count;

    private readonly record struct Edge(double X0, double Y0, double X1, double Y1, int Winding)
    {
        public double XAt(double y) => X0 + (y - Y0) * (X1 - X0) / (Y1 - Y0);
    }

    public void Clear() => _edges.Clear();

    /// <summary>Adds a closed polygon in device pixels.</summary>
    public void AddPolygon(IReadOnlyList<(double X, double Y)> points)
    {
        for (var index = 0; index < points.Count; index++)
        {
            AddLine(points[index], points[(index + 1) % points.Count]);
        }
    }

    public void AddLine((double X, double Y) from, (double X, double Y) to)
    {
        // Coordinates beyond a trillion pixels are garbage; their differences would overflow to infinity.
        if (from.Y == to.Y || !(Math.Abs(from.X) < 1e12 && Math.Abs(from.Y) < 1e12 && Math.Abs(to.X) < 1e12 && Math.Abs(to.Y) < 1e12))
        {
            return;
        }

        _edges.Add(from.Y < to.Y ? new Edge(from.X, from.Y, to.X, to.Y, 1) : new Edge(to.X, to.Y, from.X, from.Y, -1));
    }

    /// <summary>
    /// Calls <paramref name="row"/> for every pixel row the shape touches with the coverage (0 to 1) of the pixels
    /// <c>x0</c> to <c>x1</c>; returns the pixels visited, the work it cost.
    /// </summary>
    public long Fill(bool evenOdd, Action<int, int, int, float[]> row, long budget = long.MaxValue)
    {
        if (_edges.Count == 0)
        {
            return 0;
        }

        _edges.Sort((a, b) => a.Y0.CompareTo(b.Y0));
        var minY = Math.Max(0, (int)Math.Floor(_edges[0].Y0));
        var maxY = double.NegativeInfinity;
        foreach (var edge in _edges)
        {
            maxY = Math.Max(maxY, edge.Y1);
        }

        var lastRow = (int)Math.Min(_height - 1, Math.Ceiling(maxY));
        var next = 0;
        long work = 0;
        _active.Clear();
        for (var y = minY; y <= lastRow && work <= budget; y++)
        {
            // Rows that no edge reaches are skipped.
            if (_active.Count == 0 && next < _edges.Count && _edges[next].Y0 >= y + 1)
            {
                y = (int)Math.Min(lastRow, Math.Floor(_edges[next].Y0));
            }

            work += Samples;
            int left = int.MaxValue, right = -1;
            for (var sample = 0; sample < Samples; sample++)
            {
                var sampleY = y + (sample + 0.5) / Samples;
                while (next < _edges.Count && _edges[next].Y0 <= sampleY)
                {
                    _active.Add(next++);
                }

                var kept = 0;
                for (var at = 0; at < _active.Count; at++)
                {
                    if (_edges[_active[at]].Y1 > sampleY)
                    {
                        _active[kept++] = _active[at];
                    }
                }

                _active.RemoveRange(kept, _active.Count - kept);
                if (_active.Count == 0)
                {
                    if (next >= _edges.Count)
                    {
                        break;
                    }

                    continue;
                }

                _crossings.Clear();
                foreach (var index in _active)
                {
                    var edge = _edges[index];
                    if (edge.Y0 <= sampleY)
                    {
                        _crossings.Add((edge.XAt(sampleY), edge.Winding));
                    }
                }

                work += _crossings.Count;
                SortByX(_crossings);
                var winding = 0;
                var start = 0.0;
                foreach (var (x, step) in _crossings)
                {
                    var wasInside = evenOdd ? (winding & 1) != 0 : winding != 0;
                    winding += step;
                    var isInside = evenOdd ? (winding & 1) != 0 : winding != 0;
                    if (!wasInside && isInside)
                    {
                        start = x;
                    }
                    else if (wasInside && !isInside)
                    {
                        Span(start, x, ref left, ref right);
                    }
                }
            }

            if (right < left)
            {
                continue;
            }

            // Whole pixels were counted as a running sum, partial ones directly.
            var run = 0f;
            for (var x = left; x <= right; x++)
            {
                run += _run[x];
                var value = _cover[x] + run;
                _cover[x] = value < 0 ? 0 : value > 1 ? 1 : value;
                _run[x] = 0;
            }

            _run[right + 1] = 0;
            row(y, left, right, _cover);
            Array.Clear(_cover, left, right - left + 1);
            work += right - left + 1;
        }

        return work;
    }

    /// <summary>Insertion sort for the usual few crossings of a row, a full sort for many.</summary>
    private static void SortByX(List<(double X, int Winding)> crossings)
    {
        if (crossings.Count > 16)
        {
            crossings.Sort((a, b) => a.X.CompareTo(b.X));
            return;
        }

        for (var index = 1; index < crossings.Count; index++)
        {
            var item = crossings[index];
            var at = index - 1;
            while (at >= 0 && crossings[at].X > item.X)
            {
                crossings[at + 1] = crossings[at];
                at--;
            }

            crossings[at + 1] = item;
        }
    }

    private void Span(double from, double to, ref int left, ref int right)
    {
        from = Math.Clamp(from, 0, _width);
        to = Math.Clamp(to, 0, _width);
        if (to <= from)
        {
            return;
        }

        var first = (int)from;
        var last = (int)to;
        if (first == last)
        {
            _cover[first] += (float)(to - from) * SampleWeight;
        }
        else
        {
            _cover[first] += (float)(first + 1 - from) * SampleWeight;
            if (last > first + 1)
            {
                _run[first + 1] += SampleWeight;
                _run[last] -= SampleWeight;
            }

            if (last < _width)
            {
                _cover[last] += (float)(to - last) * SampleWeight;
            }
        }

        left = Math.Min(left, first);
        right = Math.Max(right, Math.Min(last, _width - 1));
    }
}
