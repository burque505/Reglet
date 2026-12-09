namespace Reglet;

/// <summary>A PDF path in user space: subpaths of lines and cubic Béziers.</summary>
internal sealed class RasterPath
{
    /// <summary>The most points one path keeps; a hostile stream could otherwise grow it without end.</summary>
    public const int MaxPoints = 1_000_000;

    private readonly List<Figure> _figures = [];
    private int _points;

    internal sealed class Figure((double X, double Y) start)
    {
        public (double X, double Y) Start { get; } = start;

        /// <summary>Each segment ends at its point; a curve has its two control points too.</summary>
        public List<((double X, double Y) C1, (double X, double Y) C2, (double X, double Y) To, bool Curve)> Segments { get; } = [];

        public bool Closed { get; set; }
    }

    public bool IsEmpty => _figures.Count == 0;

    public bool Overflowed { get; private set; }

    /// <summary>The points the path holds (curves count their control points).</summary>
    public int PointCount => _points;

    public (double X, double Y)? Current { get; private set; }

    public IReadOnlyList<Figure> Figures => _figures;

    public void MoveTo(double x, double y)
    {
        if (Count(1))
        {
            _figures.Add(new Figure((x, y)));
            Current = (x, y);
        }
    }

    public void LineTo(double x, double y)
    {
        if (Current is null)
        {
            return;
        }

        if (Count(1))
        {
            Open().Segments.Add(((x, y), (x, y), (x, y), false));
            Current = (x, y);
        }
    }

    public void CurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        if (Current is null)
        {
            return;
        }

        if (Count(3))
        {
            Open().Segments.Add(((x1, y1), (x2, y2), (x3, y3), true));
            Current = (x3, y3);
        }
    }

    public void Close()
    {
        if (_figures.Count > 0 && Current is not null)
        {
            _figures[^1].Closed = true;
            Current = _figures[^1].Start;
        }
    }

    public void Rectangle(double x, double y, double width, double height)
    {
        MoveTo(x, y);
        LineTo(x + width, y);
        LineTo(x + width, y + height);
        LineTo(x, y + height);
        Close();
    }

    /// <summary>Adds the figures of another path through a mapping (a glyph placed on the page).</summary>
    public void Append(RasterPath other, Affine map)
    {
        foreach (var figure in other._figures)
        {
            if (Overflowed)
            {
                return;
            }

            var start = map.Apply(figure.Start.X, figure.Start.Y);
            MoveTo(start.X, start.Y);
            foreach (var (c1, c2, to, curve) in figure.Segments)
            {
                var end = map.Apply(to.X, to.Y);
                if (curve)
                {
                    var (p1, p2) = (map.Apply(c1.X, c1.Y), map.Apply(c2.X, c2.Y));
                    CurveTo(p1.X, p1.Y, p2.X, p2.Y, end.X, end.Y);
                }
                else
                {
                    LineTo(end.X, end.Y);
                }
            }

            if (figure.Closed)
            {
                Close();
            }
        }
    }

    private Figure Open()
    {
        // A segment after a closed figure starts a new one at the point it closed at.
        if (_figures[^1].Closed)
        {
            _figures.Add(new Figure(_figures[^1].Start));
        }

        return _figures[^1];
    }

    private bool Count(int points)
    {
        if (_points + points > MaxPoints)
        {
            Overflowed = true;
            return false;
        }

        _points += points;
        return true;
    }

    /// <summary>
    /// The figures as polylines through <paramref name="map"/>, curves split so that no chord strays more than
    /// <paramref name="tolerance"/> (in the units after mapping) from the curve.
    /// </summary>
    // Null when the figures would flatten to more than maxPoints points.
    public List<(List<(double X, double Y)> Points, bool Closed)>? Flatten(Affine map, double tolerance, int maxPoints = int.MaxValue)
    {
        var result = new List<(List<(double X, double Y)>, bool)>(_figures.Count);
        long total = 0;
        foreach (var figure in _figures)
        {
            var points = new List<(double X, double Y)> { map.Apply(figure.Start.X, figure.Start.Y) };
            foreach (var (c1, c2, to, curve) in figure.Segments)
            {
                var end = map.Apply(to.X, to.Y);
                if (curve)
                {
                    AddCurve(points, points[^1], map.Apply(c1.X, c1.Y), map.Apply(c2.X, c2.Y), end, tolerance);
                }
                else
                {
                    points.Add(end);
                }

                // Checked a segment: one figure of many curves would else be flattened whole first.
                if (total + points.Count > maxPoints)
                {
                    return null;
                }
            }

            total += points.Count;
            if (total > maxPoints)
            {
                return null;
            }

            result.Add((points, figure.Closed));
        }

        return result;
    }

    private static void AddCurve(
        List<(double X, double Y)> points, (double X, double Y) p0, (double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3, double tolerance)
    {
        // The second differences bound how far the chords stray (as in most rasterizers).
        var dd = Math.Max(
            Math.Sqrt(Square(p0.X - 2 * p1.X + p2.X) + Square(p0.Y - 2 * p1.Y + p2.Y)),
            Math.Sqrt(Square(p1.X - 2 * p2.X + p3.X) + Square(p1.Y - 2 * p2.Y + p3.Y)));
        var steps = double.IsFinite(dd) ? (int)Math.Clamp(Math.Ceiling(Math.Sqrt(0.75 * dd / tolerance)), 1, 256) : 1;
        for (var step = 1; step <= steps; step++)
        {
            var t = (double)step / steps;
            var u = 1 - t;
            points.Add((
                u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X,
                u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y));
        }
    }

    private static double Square(double value) => value * value;
}

/// <summary>Stroke outlines as polygons that all turn the same way, so that the non-zero rule unites them.</summary>
internal static class Stroker
{
    /// <summary>The most dash pieces one stroke is cut into; more draw the line solid.</summary>
    private const int MaxDashPieces = 200_000;

    // budget counts down the points made; below 0 the outline was cut short.
    public static List<List<(double X, double Y)>> Outline(
        List<(List<(double X, double Y)> Points, bool Closed)> lines,
        double width,
        int cap,
        int join,
        double miterLimit,
        double[] dashes,
        double phase,
        double tolerance,
        ref int budget)
    {
        var half = width / 2;
        var polygons = new List<List<(double X, double Y)>>();
        foreach (var (raw, closed) in lines)
        {
            if (budget < 0)
            {
                break;
            }

            var points = Distinct(raw);
            if (closed && points.Count > 1 && points[0] == points[^1])
            {
                points.RemoveAt(points.Count - 1);
            }

            if (points.Count == 1)
            {
                // A zero-length subpath draws a dot with round and square caps.
                if (cap == 1)
                {
                    polygons.Add(Circle(points[0], half, tolerance));
                    budget -= polygons[^1].Count;
                }
                else if (cap == 2)
                {
                    var (x, y) = points[0];
                    polygons.Add([(x - half, y - half), (x + half, y - half), (x + half, y + half), (x - half, y + half)]);
                    budget -= 4;
                }

                continue;
            }

            if (dashes.Length > 0)
            {
                var path = new List<(double X, double Y)>(points);
                if (closed)
                {
                    path.Add(points[0]);
                }

                foreach (var piece in Dash(path, dashes, phase, budget))
                {
                    Line(polygons, piece, closed: false, half, cap, join, miterLimit, tolerance, ref budget);
                    if (budget < 0)
                    {
                        break;
                    }
                }
            }
            else
            {
                Line(polygons, points, closed, half, cap, join, miterLimit, tolerance, ref budget);
            }
        }

        foreach (var polygon in polygons)
        {
            if (Area(polygon) < 0)
            {
                polygon.Reverse();
            }
        }

        return polygons;
    }

    private static void Line(
        List<List<(double X, double Y)>> polygons, List<(double X, double Y)> points, bool closed, double half, int cap, int join, double miterLimit, double tolerance, ref int budget)
    {
        if (points.Count < 2)
        {
            return;
        }

        var before = polygons.Count;

        // The budget is counted as the polygons are made: one long line would else build them all before it is cut short.
        var segments = closed ? points.Count : points.Count - 1;
        for (var index = 0; index < segments && budget >= 0; index++, budget -= 4)
        {
            var a = points[index];
            var b = points[(index + 1) % points.Count];
            var (nx, ny) = Normal(a, b);
            polygons.Add([(a.X + nx * half, a.Y + ny * half), (b.X + nx * half, b.Y + ny * half), (b.X - nx * half, b.Y - ny * half), (a.X - nx * half, a.Y - ny * half)]);
        }

        // Joins at the inner points, and where a closed line meets itself.
        before = polygons.Count;
        for (var index = closed ? 0 : 1; index < (closed ? points.Count : points.Count - 1) && budget >= 0; index++)
        {
            var previous = points[(index - 1 + points.Count) % points.Count];
            Join(polygons, previous, points[index], points[(index + 1) % points.Count], half, join, miterLimit, tolerance);
            for (; before < polygons.Count; before++)
            {
                budget -= polygons[before].Count;
            }
        }

        if (!closed)
        {
            Cap(polygons, points[1], points[0], half, cap, tolerance);
            Cap(polygons, points[^2], points[^1], half, cap, tolerance);
        }

        for (var index = before; index < polygons.Count; index++)
        {
            budget -= polygons[index].Count;
        }
    }

    private static void Join(
        List<List<(double X, double Y)>> polygons, (double X, double Y) a, (double X, double Y) p, (double X, double Y) b, double half, int join, double miterLimit, double tolerance)
    {
        var (n0x, n0y) = Normal(a, p);
        var (n1x, n1y) = Normal(p, b);
        var (d0x, d0y) = (n0y, -n0x);
        var (d1x, d1y) = (n1y, -n1x);
        var cross = d0x * d1y - d0y * d1x;
        var dot = d0x * d1x + d0y * d1y;
        if (Math.Abs(cross) < 1e-9 && dot > 0)
        {
            return;
        }

        if (join == 1)
        {
            polygons.Add(Circle(p, half, tolerance));
            return;
        }

        // The outer side is right of a left turn (the normal points left of the direction).
        var side = cross > 0 ? -1 : 1;
        var outer0 = (p.X + side * n0x * half, p.Y + side * n0y * half);
        var outer1 = (p.X + side * n1x * half, p.Y + side * n1y * half);

        // The miter's length over the line width is 1 / sin(θ/2), θ the angle between the segments (cos θ = -dot).
        var sinHalf = Math.Sqrt(Math.Max(0, (1 + dot) / 2));
        if (join == 0 && sinHalf > 1e-9 && 1 / sinHalf <= miterLimit)
        {
            var scale = half / (1 + n0x * n1x + n0y * n1y);
            var tip = (p.X + side * (n0x + n1x) * scale, p.Y + side * (n0y + n1y) * scale);
            polygons.Add([p, outer0, tip, outer1]);
        }
        else
        {
            polygons.Add([p, outer0, outer1]);
            if (Math.Abs(cross) < 1e-9)
            {
                polygons.Add([p, (p.X - side * n0x * half, p.Y - side * n0y * half), (p.X - side * n1x * half, p.Y - side * n1y * half)]);
            }
        }
    }

    private static void Cap(List<List<(double X, double Y)>> polygons, (double X, double Y) from, (double X, double Y) end, double half, int cap, double tolerance)
    {
        if (cap == 1)
        {
            polygons.Add(Circle(end, half, tolerance));
        }
        else if (cap == 2)
        {
            var (nx, ny) = Normal(from, end);
            var (dx, dy) = (ny, -nx);
            polygons.Add([
                (end.X + nx * half, end.Y + ny * half), (end.X + nx * half + dx * half, end.Y + ny * half + dy * half),
                (end.X - nx * half + dx * half, end.Y - ny * half + dy * half), (end.X - nx * half, end.Y - ny * half)]);
        }
    }

    /// <summary>The unit normal left of the direction from <paramref name="a"/> to <paramref name="b"/>.</summary>
    private static (double X, double Y) Normal((double X, double Y) a, (double X, double Y) b)
    {
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var length = Math.Sqrt(dx * dx + dy * dy);
        return length > 0 ? (-dy / length, dx / length) : (0, 0);
    }

    public static List<(double X, double Y)> Circle((double X, double Y) center, double radius, double tolerance)
    {
        var steps = radius > tolerance
            ? (int)Math.Clamp(Math.Ceiling(Math.PI / Math.Acos(1 - tolerance / radius)), 8, 256)
            : 8;
        var points = new List<(double X, double Y)>(steps);
        for (var step = 0; step < steps; step++)
        {
            var angle = 2 * Math.PI * step / steps;
            points.Add((center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle)));
        }

        return points;
    }

    private static List<List<(double X, double Y)>> Dash(List<(double X, double Y)> points, double[] dashes, double phase, int budget)
    {
        var period = dashes.Sum();
        var length = 0.0;
        for (var index = 1; index < points.Count; index++)
        {
            length += Distance(points[index - 1], points[index]);
        }

        // Too many pieces (a tiny pattern on a long line) are as good as a solid line.
        if (!(period > 0) || length / period * dashes.Length > Math.Min(MaxDashPieces, budget / 4))
        {
            return [points];
        }

        var at = phase % period;
        if (at < 0)
        {
            at += period;
        }

        var dash = 0;
        while (at >= dashes[dash])
        {
            at -= dashes[dash];
            dash = (dash + 1) % dashes.Length;
        }

        var left = dashes[dash] - at;
        var on = dash % 2 == 0;
        var pieces = new List<List<(double X, double Y)>>();
        var current = on ? new List<(double X, double Y)> { points[0] } : null;
        for (var index = 1; index < points.Count; index++)
        {
            var from = points[index - 1];
            var to = points[index];
            var segment = Distance(from, to);
            var done = 0.0;
            while (segment - done > left)
            {
                done += left;
                var t = done / segment;
                var point = (from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t);
                if (on)
                {
                    current!.Add(point);
                    pieces.Add(current);
                    current = null;
                }
                else
                {
                    current = [point];
                }

                on = !on;
                dash = (dash + 1) % dashes.Length;
                left = dashes[dash];
            }

            left -= segment - done;
            current?.Add(to);
        }

        if (current is { Count: > 1 })
        {
            pieces.Add(current);
        }

        return pieces;
    }

    private static List<(double X, double Y)> Distinct(List<(double X, double Y)> points)
    {
        var result = new List<(double X, double Y)>(points.Count);
        foreach (var point in points)
        {
            if (result.Count == 0 || result[^1] != point)
            {
                result.Add(point);
            }
        }

        return result;
    }

    private static double Distance((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));

    private static double Area(List<(double X, double Y)> polygon)
    {
        var sum = 0.0;
        for (var index = 0; index < polygon.Count; index++)
        {
            var (x0, y0) = polygon[index];
            var (x1, y1) = polygon[(index + 1) % polygon.Count];
            sum += x0 * y1 - x1 * y0;
        }

        return sum;
    }
}
