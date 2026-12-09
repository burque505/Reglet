using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>
/// translates EMF and WMF pictures into SVG (ADR-0053 phase 6): every writer takes the SVG, and the PDF draws it as
/// vectors through the SVG converter. GDI records become paths, text and embedded images in the coordinates of the
/// picture; what cannot be translated is reported.
/// </summary>
internal static class Metafile
{
    public static bool IsMetafile(ReadOnlySpan<byte> data) => IsEmf(data) || IsWmf(data);

    internal static bool IsEmf(ReadOnlySpan<byte> data)
        => data.Length >= 88 && BinaryPrimitives.ReadUInt32LittleEndian(data) == 1
            && BinaryPrimitives.ReadUInt32LittleEndian(data[40..]) == 0x464D4520;

    internal static bool IsWmf(ReadOnlySpan<byte> data)
        => (data.Length >= 40 && BinaryPrimitives.ReadUInt32LittleEndian(data) == 0x9AC6CDD7)
            || (data.Length >= 18 && BinaryPrimitives.ReadUInt16LittleEndian(data) is 1 or 2
                && BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) == 9
                && BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) is 0x100 or 0x300);

    /// <summary>The picture as SVG; <paramref name="warn"/> gets what is not translated. An <see cref="ImageException"/> when nothing can be drawn.</summary>
    public static byte[] ToSvg(ReadOnlySpan<byte> data, Action<string> warn, ReaderGuard.MediaBudget? media = null)
    {
        try
        {
            return IsEmf(data) ? EmfPlayer.Play(data, warn, media)
                : IsWmf(data) ? WmfPlayer.Play(data, warn, media)
                : throw new ImageException("The picture is not an EMF or WMF file.");
        }
        catch (Exception exception) when (IsDamage(exception))
        {
            throw new ImageException("The picture is damaged.", exception);
        }
    }

    /// <summary>The exceptions damaged values cause while records are read and drawn.</summary>
    internal static bool IsDamage(Exception exception)
        => exception is ArgumentException or OverflowException or IndexOutOfRangeException or DivideByZeroException or InvalidDataException;
}

/// <summary>x' = A·x + C·y + E, y' = B·x + D·y + F.</summary>
internal readonly record struct Affine(double A, double B, double C, double D, double E, double F)
{
    public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);

    public (double X, double Y) Apply(double x, double y) => (A * x + C * y + E, B * x + D * y + F);

    /// <summary>This after <paramref name="first"/>: first is applied to a point, then this.</summary>
    public Affine After(Affine first) => new(
        A * first.A + C * first.B, B * first.A + D * first.B,
        A * first.C + C * first.D, B * first.C + D * first.D,
        A * first.E + C * first.F + E, B * first.E + D * first.F + F);

    public double Determinant => A * D - B * C;
}

internal sealed record MetafilePen(int Style, double Width, uint Color, bool Cosmetic, double[]? Dashes = null)
{
    public static readonly MetafilePen Black = new(0, 0, 0, true);
    public bool IsNull => (Style & 0xF) == 5;
}

internal sealed record MetafileBrush(int Style, uint Color, int Hatch)
{
    public static readonly MetafileBrush White = new(0, 0xFFFFFF, 0);
}

internal sealed record MetafileFont(double Height, int Escapement, int Weight, bool Italic, bool Underline, bool StrikeOut, int Charset, string Face)
{
    public static readonly MetafileFont Default = new(0, 0, 400, false, false, false, 0, "Arial");
}

/// <summary>A logical palette: the colours that PALETTEINDEX values name.</summary>
internal sealed record MetafilePalette(uint[] Colors);

/// <summary>A GDI object the translation keeps only so that its slot is taken (regions).</summary>
internal sealed record MetafileOther(string What);

/// <summary>The device context: what SaveDC keeps and RestoreDC brings back.</summary>
internal sealed class MetafileState
{
    public MetafilePen Pen = MetafilePen.Black;
    public MetafileBrush Brush = MetafileBrush.White;
    public MetafileFont Font = MetafileFont.Default;
    public uint TextColor;
    public uint BackColor = 0xFFFFFF;
    public bool Opaque = true;
    public bool EvenOdd = true;
    public int TextAlign;
    public double MiterLimit = 10;
    public bool Clockwise;
    public int MapMode = 1;
    public double WindowX, WindowY, WindowWidth = 1, WindowHeight = 1;
    public double ViewportX, ViewportY, ViewportWidth = 1, ViewportHeight = 1;
    public Affine World = Affine.Identity;
    public string[] Clip = [];
    public uint[]? Palette;
    public double X, Y;

    public MetafileState Clone() => (MetafileState)MemberwiseClone();
}

/// <summary>
/// plays GDI drawing calls in logical coordinates into SVG in output coordinates (device pixels for EMF, the
/// placeable bounds for WMF). Arcs and ellipses become Bézier curves before the transformation, so every mapping,
/// sheared or not, stays exact.
/// </summary>
internal sealed class MetafileCanvas
{
    private const int MaxClips = 16;
    private const int MaxSaved = 1024;

    private readonly StringBuilder _body = new();
    private readonly StringBuilder _defs = new();
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly Stack<MetafileState> _saved = new();
    private readonly Dictionary<string, string> _hatches = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Encoding> _encodings = new();
    private readonly Action<string> _warn;
    private readonly double _viewX, _viewY, _viewWidth, _viewHeight, _widthPoints, _heightPoints;
    private string[]? _openClip;
    private StringBuilder? _path;
    private bool _figure;
    private int _ids;
    private long _pixels;

    /// <summary>The budget of the document the picture is read for; its bitmaps count against it.</summary>
    public ReaderGuard.MediaBudget? Media { get; set; }

    public MetafileCanvas(Action<string> warn, (double X, double Y, double Width, double Height) view, double widthPoints, double heightPoints, double devicePixel)
    {
        _warn = warn;
        (_viewX, _viewY, _viewWidth, _viewHeight) = view;
        _widthPoints = widthPoints;
        _heightPoints = heightPoints;
        DevicePixel = devicePixel;
    }

    public MetafileState State { get; private set; } = new();

    /// <summary>One device pixel in output units: the width of a cosmetic pen.</summary>
    public double DevicePixel { get; }

    /// <summary>Device pixels a millimetre, for the fixed map modes of EMF.</summary>
    public double PixelsPerMmX { get; init; } = 96 / 25.4;

    public double PixelsPerMmY { get; init; } = 96 / 25.4;

    public int Elements { get; private set; }

    public void Report(string what)
    {
        if (_reported.Add(what))
        {
            _warn(what);
        }
    }

    /// <summary>Stops a picture whose translation grows beyond the image size limit (the SVG must still be written).</summary>
    public void CheckSize()
    {
        if ((long)_body.Length + _defs.Length + (_path?.Length ?? 0) > ResourceLimits.Default.MaxImageBytes)
        {
            throw new ImageException("The translated drawing exceeds the image size limit.");
        }
    }

    public byte[] Finish()
    {
        CloseClipGroups();
        var svg = new StringBuilder(_body.Length + _defs.Length + 256);
        svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(N(_widthPoints)).Append("pt\" height=\"")
            .Append(N(_heightPoints)).Append("pt\" viewBox=\"").Append(N(_viewX)).Append(' ').Append(N(_viewY)).Append(' ')
            .Append(N(_viewWidth)).Append(' ').Append(N(_viewHeight)).Append("\" preserveAspectRatio=\"none\">\n");
        if (_defs.Length > 0)
        {
            svg.Append("<defs>\n").Append(_defs).Append("</defs>\n");
        }

        svg.Append(_body).Append("</svg>\n");
        return Encoding.UTF8.GetBytes(svg.ToString());
    }

    // ---- state ----

    public void Save()
    {
        if (_saved.Count >= MaxSaved)
        {
            Report("device contexts saved too deeply are not kept");
            return;
        }

        _saved.Push(State.Clone());
    }

    /// <summary>RestoreDC: a negative number counts back from the last save, a positive one names the save.</summary>
    public void Restore(int which)
    {
        var count = which < 0 ? -which : _saved.Count - which + 1;
        if (count <= 0 || count > _saved.Count)
        {
            return;
        }

        for (var index = 1; index < count; index++)
        {
            _saved.Pop();
        }

        State = _saved.Pop();
    }

    public Affine Transform
    {
        get
        {
            var state = State;
            double scaleX, scaleY;
            switch (state.MapMode)
            {
                case 2: (scaleX, scaleY) = (PixelsPerMmX * 0.1, -PixelsPerMmY * 0.1); break;
                case 3: (scaleX, scaleY) = (PixelsPerMmX * 0.01, -PixelsPerMmY * 0.01); break;
                case 4: (scaleX, scaleY) = (PixelsPerMmX * 0.254, -PixelsPerMmY * 0.254); break;
                case 5: (scaleX, scaleY) = (PixelsPerMmX * 0.0254, -PixelsPerMmY * 0.0254); break;
                case 6: (scaleX, scaleY) = (PixelsPerMmX * 25.4 / 1440, -PixelsPerMmY * 25.4 / 1440); break;
                case 7 or 8:
                    scaleX = state.ViewportWidth / state.WindowWidth;
                    scaleY = state.ViewportHeight / state.WindowHeight;
                    if (state.MapMode == 7)
                    {
                        var scale = Math.Min(Math.Abs(scaleX), Math.Abs(scaleY));
                        (scaleX, scaleY) = (Math.CopySign(scale, scaleX), Math.CopySign(scale, scaleY));
                    }

                    break;
                default: (scaleX, scaleY) = (1, 1); break;
            }

            var page = new Affine(scaleX, 0, 0, scaleY, state.ViewportX - state.WindowX * scaleX, state.ViewportY - state.WindowY * scaleY);
            return page.After(state.World);
        }
    }

    // ---- clipping ----

    public void ResetClip() => State.Clip = [];

    public void IntersectClip(double left, double top, double right, double bottom)
        => AddClip(RectanglePath(left, top, right, bottom), false, replace: false);

    public void ExcludeClip(double left, double top, double right, double bottom)
        => AddClip(OutsidePath() + RectanglePath(left, top, right, bottom), true, replace: false);

    /// <summary>RGN_AND (1), RGN_DIFF (4) and RGN_COPY (5) with a path in output coordinates; the others are reported.</summary>
    public void Clip(string outputPath, int mode, bool evenOdd)
    {
        switch (mode)
        {
            case 1: AddClip(outputPath, evenOdd, replace: false); break;
            case 4: AddClip(OutsidePath() + outputPath, true, replace: false); break;
            case 5: AddClip(outputPath, evenOdd, replace: true); break;
            default: Report("clipping regions combined by union or exclusive or are left out"); break;
        }
    }

    private void AddClip(string path, bool evenOdd, bool replace)
    {
        if (!replace && State.Clip.Length >= MaxClips)
        {
            Report("more than 16 nested clipping regions are left out");
            return;
        }

        var id = "c" + (++_ids).ToString(CultureInfo.InvariantCulture);
        _defs.Append("<clipPath id=\"").Append(id).Append("\"><path d=\"").Append(path).Append('"')
            .Append(evenOdd ? " clip-rule=\"evenodd\"" : "").Append("/></clipPath>\n");
        State.Clip = replace ? [id] : [.. State.Clip, id];
    }

    private string OutsidePath()
    {
        var margin = 10 * Math.Max(_viewWidth, _viewHeight);
        return Rect(_viewX - margin, _viewY - margin, _viewX + _viewWidth + margin, _viewY + _viewHeight + margin);
    }

    private static string Rect(double left, double top, double right, double bottom)
        => $"M{N(left)} {N(top)}H{N(right)}V{N(bottom)}H{N(left)}Z";

    /// <summary>Rectangles in output coordinates (a region of an EMF clip) as one path.</summary>
    public static string RegionPath(IEnumerable<(double Left, double Top, double Right, double Bottom)> rectangles)
        => string.Concat(rectangles.Select(rectangle => Rect(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom)));

    private void SyncClip()
    {
        if (ReferenceEquals(_openClip, State.Clip) || (_openClip is null && State.Clip.Length == 0))
        {
            return;
        }

        CloseClipGroups();
        foreach (var id in State.Clip)
        {
            _body.Append("<g clip-path=\"url(#").Append(id).Append(")\">\n");
        }

        _openClip = State.Clip;
    }

    private void CloseClipGroups()
    {
        if (_openClip is null)
        {
            return;
        }

        for (var index = 0; index < _openClip.Length; index++)
        {
            _body.Append("</g>\n");
        }

        _openClip = null;
    }

    // ---- paths ----

    public bool InPath => _path is not null;

    public void BeginPath()
    {
        _path = new StringBuilder();
        _figure = false;
    }

    public void AbortPath() => _path = null;

    public void CloseFigure()
    {
        if (_path is not null && _figure)
        {
            _path.Append('Z');
            _figure = false;
        }
    }

    /// <summary>The path of the last bracket in output coordinates, taken (null without one).</summary>
    public string? TakePath()
    {
        var path = _path?.ToString();
        _path = null;
        return string.IsNullOrEmpty(path) ? null : path;
    }

    /// <summary>FillPath, StrokePath and StrokeAndFillPath.</summary>
    public void DrawPath(string path, bool fill, bool stroke) => Shape(path, fill, stroke);

    public void MoveTo(double x, double y)
    {
        State.X = x;
        State.Y = y;
        if (_path is not null)
        {
            _path.Append('M').Append(Point(x, y));
            _figure = true;
        }
    }

    public void LineTo(double x, double y) => PolyTo([(x, y)], bezier: false);

    /// <summary>PolylineTo and PolyBezierTo: from the current position, which moves to the last point.</summary>
    public void PolyTo(IReadOnlyList<(double X, double Y)> points, bool bezier)
    {
        if (points.Count == 0 || (bezier && points.Count % 3 != 0))
        {
            return;
        }

        var segments = Segments(points, 0, bezier);
        if (_path is not null)
        {
            StartFigure();
            _path.Append(segments);
        }
        else
        {
            Shape("M" + Point(State.X, State.Y) + segments, fill: false, stroke: true);
        }

        (State.X, State.Y) = points[^1];
    }

    /// <summary>Polyline, Polygon, PolyBezier, PolyPolyline and PolyPolygon.</summary>
    public void Poly(IReadOnlyList<IReadOnlyList<(double X, double Y)>> figures, bool closed, bool bezier = false)
    {
        var path = new StringBuilder();
        foreach (var points in figures)
        {
            if (points.Count < 2 || (bezier && (points.Count - 1) % 3 != 0))
            {
                continue;
            }

            path.Append('M').Append(Point(points[0].X, points[0].Y)).Append(Segments(points, 1, bezier));
            if (closed)
            {
                path.Append('Z');
            }
        }

        Figure(path.ToString(), closed);
    }

    /// <summary>PolyDraw: points with the types move (6), line (2) and Bézier (4, three at a time), each perhaps closing (1).</summary>
    public void PolyDraw(IReadOnlyList<(double X, double Y)> points, ReadOnlySpan<byte> types)
    {
        var own = _path is null;
        if (own)
        {
            // A line or curve first starts at the current position (StartFigure).
            BeginPath();
        }

        for (var index = 0; index < points.Count; index++)
        {
            switch (types[index] & ~1)
            {
                case 6: MoveTo(points[index].X, points[index].Y); break;
                case 2: LineTo(points[index].X, points[index].Y); break;
                case 4 when index + 2 < points.Count:
                    PolyTo([points[index], points[index + 1], points[index + 2]], bezier: true);
                    index += 2;
                    break;
                default: continue;
            }

            if ((types[index] & 1) != 0)
            {
                CloseFigure();
            }
        }

        if (own && TakePath() is { } path)
        {
            Shape(path, fill: false, stroke: true);
        }
    }

    public void Rectangle(double left, double top, double right, double bottom)
        => Figure(RectanglePath(left, top, right, bottom), closed: true);

    public void RoundRectangle(double left, double top, double right, double bottom, double width, double height)
    {
        (left, right) = (Math.Min(left, right), Math.Max(left, right));
        (top, bottom) = (Math.Min(top, bottom), Math.Max(top, bottom));
        var rx = Math.Min(Math.Abs(width) / 2, (right - left) / 2);
        var ry = Math.Min(Math.Abs(height) / 2, (bottom - top) / 2);
        if (rx <= 0 || ry <= 0)
        {
            Rectangle(left, top, right, bottom);
            return;
        }

        var path = new StringBuilder();
        path.Append('M').Append(Point(right - rx, top));
        Arc(path, right - rx, top + ry, rx, ry, Math.PI / 2, -Math.PI / 2);
        path.Append('L').Append(Point(right, bottom - ry));
        Arc(path, right - rx, bottom - ry, rx, ry, 0, -Math.PI / 2);
        path.Append('L').Append(Point(left + rx, bottom));
        Arc(path, left + rx, bottom - ry, rx, ry, -Math.PI / 2, -Math.PI / 2);
        path.Append('L').Append(Point(left, top + ry));
        Arc(path, left + rx, top + ry, rx, ry, Math.PI, -Math.PI / 2);
        path.Append('Z');
        Figure(path.ToString(), closed: true);
    }

    public void Ellipse(double left, double top, double right, double bottom)
    {
        var (cx, cy, rx, ry) = Box(left, top, right, bottom);
        var path = new StringBuilder();
        path.Append('M').Append(Point(cx + rx, cy));
        Arc(path, cx, cy, rx, ry, 0, 2 * Math.PI);
        path.Append('Z');
        Figure(path.ToString(), closed: true);
    }

    public enum ArcKind
    {
        Arc,
        ArcTo,
        Chord,
        Pie,
    }

    /// <summary>Arc, ArcTo, Chord and Pie: the radials through the start and end points cut the ellipse of the box.</summary>
    public void Arc(ArcKind kind, double left, double top, double right, double bottom, double startX, double startY, double endX, double endY)
    {
        var (cx, cy, rx, ry) = Box(left, top, right, bottom);
        if (rx <= 0 || ry <= 0)
        {
            return;
        }

        var start = Math.Atan2(-(startY - cy) / ry, (startX - cx) / rx);
        var end = Math.Atan2(-(endY - cy) / ry, (endX - cx) / rx);
        var sweep = end - start;
        while (sweep <= 0)
        {
            sweep += 2 * Math.PI;
        }

        // Counterclockwise as seen on the page; a mirroring mapping turns the logical sense round.
        var clockwise = State.Clockwise != (Transform.Determinant < 0);
        if (clockwise)
        {
            sweep -= 2 * Math.PI;
            if (sweep == 0)
            {
                sweep = -2 * Math.PI;
            }
        }

        var first = Point(cx + rx * Math.Cos(start), cy - ry * Math.Sin(start));
        var path = new StringBuilder();
        switch (kind)
        {
            case ArcKind.Pie:
                path.Append('M').Append(Point(cx, cy)).Append('L').Append(first);
                break;
            case ArcKind.ArcTo when _path is null:
                path.Append('M').Append(Point(State.X, State.Y)).Append('L').Append(first);
                break;
            case ArcKind.ArcTo:
                StartFigure();
                path.Append('L').Append(first);
                break;
            default:
                path.Append('M').Append(first);
                break;
        }

        Arc(path, cx, cy, rx, ry, start, sweep);
        if (kind is ArcKind.Chord or ArcKind.Pie)
        {
            path.Append('Z');
        }

        if (kind == ArcKind.ArcTo)
        {
            (State.X, State.Y) = (cx + rx * Math.Cos(start + sweep), cy - ry * Math.Sin(start + sweep));
            if (_path is not null)
            {
                _path.Append(path);
                return;
            }
        }

        Figure(path.ToString(), closed: kind is ArcKind.Chord or ArcKind.Pie);
    }

    /// <summary>AngleArc: a line from the current position to the start of a circular arc (degrees, counterclockwise).</summary>
    public void AngleArc(double cx, double cy, double radius, double startDegrees, double sweepDegrees)
    {
        var start = startDegrees * Math.PI / 180;
        var sweep = Math.Clamp(sweepDegrees, -360, 360) * Math.PI / 180;
        if (Transform.Determinant < 0)
        {
            (start, sweep) = (-start, -sweep);
        }

        var path = new StringBuilder();
        var first = Point(cx + radius * Math.Cos(start), cy - radius * Math.Sin(start));
        if (_path is null)
        {
            path.Append('M').Append(Point(State.X, State.Y));
        }
        else
        {
            StartFigure();
        }

        path.Append('L').Append(first);
        Arc(path, cx, cy, radius, radius, start, sweep);
        (State.X, State.Y) = (cx + radius * Math.Cos(start + sweep), cy - radius * Math.Sin(start + sweep));
        if (_path is not null)
        {
            _path.Append(path);
        }
        else
        {
            Shape(path.ToString(), fill: false, stroke: true);
        }
    }

    /// <summary>SetPixel: one device pixel of a colour.</summary>
    public void Pixel(double x, double y, uint color)
    {
        var (px, py) = Transform.Apply(x, y);
        Emit($"<rect x=\"{N(px)}\" y=\"{N(py)}\" width=\"{N(DevicePixel)}\" height=\"{N(DevicePixel)}\" fill=\"{Color(color)}\"/>");
    }

    /// <summary>A rectangle filled with a brush or a colour and no outline (PatBlt, BitBlt without a source, FillRgn).</summary>
    public void FillArea(string outputPath, MetafileBrush brush)
    {
        if (Fill(brush) is { } fill)
        {
            Emit($"<path d=\"{outputPath}\" fill=\"{fill}\"/>");
        }
    }

    public string RectanglePath(double left, double top, double right, double bottom)
        => "M" + Point(left, top) + "L" + Point(right, top) + "L" + Point(right, bottom) + "L" + Point(left, bottom) + "Z";

    private void Figure(string path, bool closed)
    {
        if (path.Length == 0)
        {
            return;
        }

        if (_path is not null)
        {
            _path.Append(path);
            _figure = !closed;
            return;
        }

        Shape(path, fill: closed, stroke: true);
    }

    private void StartFigure()
    {
        if (!_figure)
        {
            _path!.Append('M').Append(Point(State.X, State.Y));
            _figure = true;
        }
    }

    private string Segments(IReadOnlyList<(double X, double Y)> points, int from, bool bezier)
    {
        var segments = new StringBuilder();
        for (var index = from; index < points.Count; index++)
        {
            if (!bezier)
            {
                segments.Append('L');
            }
            else if ((index - from) % 3 == 0)
            {
                segments.Append('C');
            }
            else
            {
                segments.Append(' ');
            }

            segments.Append(Point(points[index].X, points[index].Y));
        }

        return segments.ToString();
    }

    private static (double Cx, double Cy, double Rx, double Ry) Box(double left, double top, double right, double bottom)
        => ((left + right) / 2, (top + bottom) / 2, Math.Abs(right - left) / 2, Math.Abs(bottom - top) / 2);

    /// <summary>Bézier segments of at most a quarter turn along the ellipse (angles counterclockwise on a y-down page).</summary>
    private void Arc(StringBuilder path, double cx, double cy, double rx, double ry, double start, double sweep)
    {
        var parts = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 2) - 1e-9));
        var step = sweep / parts;
        var k = 4.0 / 3 * Math.Tan(step / 4);
        for (var part = 0; part < parts; part++)
        {
            var a = start + part * step;
            var b = a + step;
            var (ax, ay) = (cx + rx * Math.Cos(a), cy - ry * Math.Sin(a));
            var (bx, by) = (cx + rx * Math.Cos(b), cy - ry * Math.Sin(b));
            path.Append('C').Append(Point(ax - k * rx * Math.Sin(a), ay - k * ry * Math.Cos(a)))
                .Append(' ').Append(Point(bx + k * rx * Math.Sin(b), by + k * ry * Math.Cos(b)))
                .Append(' ').Append(Point(bx, by));
        }
    }

    // ---- painting ----

    private void Shape(string path, bool fill, bool stroke)
    {
        var fillValue = fill ? Fill(State.Brush) : null;
        var strokeValue = stroke ? Stroke(State.Pen) : null;
        if (fillValue is null && strokeValue is null)
        {
            return;
        }

        var element = new StringBuilder("<path d=\"").Append(path).Append("\" fill=\"").Append(fillValue ?? "none").Append('"');
        if (fillValue is not null && !State.EvenOdd)
        {
            element.Append(" fill-rule=\"nonzero\"");
        }
        else if (fillValue is not null)
        {
            element.Append(" fill-rule=\"evenodd\"");
        }

        Emit(element.Append(strokeValue).Append("/>").ToString());
    }

    private string? Fill(MetafileBrush brush)
    {
        switch (brush.Style)
        {
            case 0:
                return Color(brush.Color);
            case 1:
                return null;
            case 2 when brush.Hatch is >= 0 and <= 5:
                return Hatch(brush.Hatch, brush.Color);
            default:
                Report("pattern brushes are left out");
                return null;
        }
    }

    private string Hatch(int style, uint color)
    {
        var background = State.Opaque ? Color(State.BackColor) : null;
        var key = $"{style}:{color}:{background}";
        if (_hatches.TryGetValue(key, out var id))
        {
            return $"url(#{id})";
        }

        id = "h" + (++_ids).ToString(CultureInfo.InvariantCulture);
        _hatches[key] = id;
        var size = 8 * DevicePixel;
        var half = N(size / 2);
        var full = N(size);
        var lines = style switch
        {
            0 => $"M0 {half}H{full}",
            1 => $"M{half} 0V{full}",
            2 => $"M0 0L{full} {full}",
            3 => $"M0 {full}L{full} 0",
            4 => $"M0 {half}H{full}M{half} 0V{full}",
            _ => $"M0 0L{full} {full}M0 {full}L{full} 0",
        };
        _defs.Append("<pattern id=\"").Append(id).Append("\" patternUnits=\"userSpaceOnUse\" width=\"").Append(full)
            .Append("\" height=\"").Append(full).Append("\">");
        if (background is not null)
        {
            _defs.Append("<rect width=\"").Append(full).Append("\" height=\"").Append(full).Append("\" fill=\"").Append(background).Append("\"/>");
        }

        _defs.Append("<path d=\"").Append(lines).Append("\" fill=\"none\" stroke=\"").Append(Color(color))
            .Append("\" stroke-width=\"").Append(N(DevicePixel)).Append("\"/></pattern>\n");
        return $"url(#{id})";
    }

    private string? Stroke(MetafilePen pen)
    {
        if (pen.IsNull)
        {
            return null;
        }

        var width = pen.Cosmetic || pen.Width <= 0 ? DevicePixel : pen.Width * Scale;
        var result = new StringBuilder(" stroke=\"").Append(Color(pen.Color)).Append("\" stroke-width=\"").Append(N(width)).Append('"');
        result.Append(" stroke-linecap=\"").Append((pen.Style & 0xF00) switch { 0x100 => "square", 0x200 => "butt", _ => "round" }).Append('"');
        var join = (pen.Style & 0xF000) switch { 0x1000 => "bevel", 0x2000 => "miter", _ => "round" };
        result.Append(" stroke-linejoin=\"").Append(join).Append('"');
        if (join == "miter")
        {
            result.Append(" stroke-miterlimit=\"").Append(N(Math.Max(1, State.MiterLimit))).Append('"');
        }

        // GDI draws cosmetic dashes in device pixels and geometric ones in multiples of the width.
        var unit = pen.Cosmetic || pen.Width <= 0 ? DevicePixel : width;
        double[]? dashes = (pen.Style & 0xF) switch
        {
            1 => pen.Cosmetic ? [18, 6] : [3, 1],
            2 => pen.Cosmetic ? [3, 3] : [1, 1],
            3 => pen.Cosmetic ? [9, 6, 3, 6] : [3, 1, 1, 1],
            4 => pen.Cosmetic ? [9, 3, 3, 3, 3, 3] : [3, 1, 1, 1, 1, 1],
            7 when pen.Dashes is { Length: > 0 } user => user.Select(value => value * Scale / unit).ToArray(),
            _ => null,
        };
        if (dashes is not null && dashes.Any(value => value > 0))
        {
            result.Append(" stroke-dasharray=\"").Append(string.Join(' ', dashes.Select(value => N(Math.Max(0, value) * unit)))).Append('"');
        }

        return result.ToString();
    }

    /// <summary>The length scale of the current mapping (for pen widths).</summary>
    private double Scale => Math.Sqrt(Math.Abs(Transform.Determinant));

    public string Color(uint value)
    {
        if (value >> 24 == 1)
        {
            if (State.Palette is { } palette && (value & 0xFFFF) < palette.Length)
            {
                value = palette[value & 0xFFFF];
            }
            else
            {
                Report("colours of a palette that is not selected are drawn black");
                return "#000000";
            }
        }

        return $"#{value & 0xFF:x2}{(value >> 8) & 0xFF:x2}{(value >> 16) & 0xFF:x2}";
    }

    private void Emit(string element)
    {
        SyncClip();
        _body.Append(element).Append('\n');
        Elements++;
    }

    private string Point(double x, double y)
    {
        var (px, py) = Transform.Apply(x, y);
        Track(px, py);
        return N(px) + " " + N(py);
    }

    /// <summary>The bounds, in output units, of what was drawn (the size of a WMF that sets no window).</summary>
    public (double Left, double Top, double Right, double Bottom)? Extent { get; private set; }

    private void Track(double x, double y)
    {
        if (double.IsFinite(x) && double.IsFinite(y))
        {
            Extent = Extent is var (left, top, right, bottom)
                ? (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y))
                : (x, y, x, y);
        }
    }

    public static string N(double value)
        => double.IsFinite(value) ? (Math.Round(Math.Clamp(value, -1e9, 1e9), 3) + 0.0).ToString("0.###", CultureInfo.InvariantCulture) : "0";

    // ---- text ----

    public Encoding TextEncoding(int charset)
    {
        var codePage = Charsets.CodePage(charset) is var page and not 0 ? page : 1252;
        if (!_encodings.TryGetValue(codePage, out var encoding))
        {
            encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
            _encodings[codePage] = encoding;
        }

        return encoding;
    }

    /// <summary>
    /// ExtTextOut and TextOut at a reference point in logical units. <paramref name="advances"/> are the cell widths
    /// (the text is stretched to their sum), <paramref name="rises"/> the vertical offsets of ETO_PDY;
    /// <paramref name="opaque"/> is filled with the background first, <paramref name="clip"/> clips the text.
    /// </summary>
    public void Text(double x, double y, string text, double[]? advances, double[]? rises = null,
        (double Left, double Top, double Right, double Bottom)? opaque = null, (double Left, double Top, double Right, double Bottom)? clip = null)
    {
        var state = State;
        var saved = state.Clip;
        if (clip is { } bounds)
        {
            IntersectClip(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        }

        if (opaque is { } box)
        {
            Emit($"<path d=\"{RectanglePath(box.Left, box.Top, box.Right, box.Bottom)}\" fill=\"{Color(state.BackColor)}\"/>");
        }

        var font = state.Font;
        var (clean, kept) = Clean(text, font);
        if (clean.Length > 0)
        {
            DrawText(x, y, clean, kept, text.Length, advances, rises);
        }

        state.Clip = saved;
    }

    private void DrawText(double x, double y, string text, List<int> kept, int count, double[]? advances, double[]? rises)
    {
        var state = State;
        var font = state.Font;
        if (advances is not null && advances.Length < count)
        {
            advances = null;
        }

        var transform = Transform;
        // shortcut: a positive height is the cell height, taken as 1.15 em, and the ascent and descent as 0.9 and 0.2 em (Arial); fine until a font's own metrics are wanted.
        var em = font.Height < 0 ? -font.Height : font.Height > 0 ? font.Height / 1.15 : 12 * DevicePixel / Math.Max(1e-9, Scale);
        var width = advances?.Take(count).Sum();
        if ((state.TextAlign & 1) != 0)
        {
            // TA_UPDATECP: the text starts at the current position and moves it on (by half an em a character when the widths are not given).
            (x, y) = (state.X, state.Y);
            state.X += width ?? 0.5 * em * text.Length;
        }

        var baseline = (state.TextAlign & 24) switch { 24 => 0, 8 => -0.2 * em, _ => 0.9 * em };
        var anchor = (state.TextAlign & 6) switch { 6 => "middle", 2 => "end", _ => "start" };

        // The glyphs stand upright on the page whatever the mapping mirrors; the escapement turns them counterclockwise.
        var linear = transform with { E = 0, F = 0 };
        if (linear.Determinant < 0)
        {
            linear = linear with { C = -linear.C, D = -linear.D };
        }

        var angle = font.Escapement / 10.0 * Math.PI / 180;
        var rotation = new Affine(Math.Cos(angle), -Math.Sin(angle), Math.Sin(angle), Math.Cos(angle), 0, 0);
        var (originX, originY) = transform.Apply(x, y);
        Track(originX, originY);
        var matrix = linear.After(rotation) with { E = originX, F = originY };
        var matrixText = $"matrix({N6(matrix.A)} {N6(matrix.B)} {N6(matrix.C)} {N6(matrix.D)} {N(matrix.E)} {N(matrix.F)})";
        var color = Color(state.TextColor);
        var left = anchor switch { "middle" => -(width ?? 0) / 2, "end" => -(width ?? 0), _ => 0 };

        // Widths that jump (backwards, or far beyond a glyph) and vertical offsets place each character on its own.
        if (advances is not null && (rises is not null && rises.Any(rise => rise != 0) || advances.Take(count).Any(advance => advance < 0 || advance > 3 * em)))
        {
            // Running sums: the widths before each kept character.
            double offset = 0, rise = 0;
            var summed = 0;
            for (var index = 0; index < kept.Count; index++)
            {
                var source = kept[index];
                for (; summed < source && summed < advances.Length; summed++)
                {
                    offset += advances[summed];
                    rise += rises is not null && summed < rises.Length ? rises[summed] : 0;
                }

                var length = index + 1 < kept.Count && kept[index + 1] == source + 1 && char.IsHighSurrogate(text[index]) ? 2 : 1;
                Emit(TextElement(text.Substring(index, length), left + offset, baseline - rise, "start", null, matrixText, font, em, color));
                CheckSize();
                index += length - 1;
            }
        }
        else
        {
            Emit(TextElement(text, 0, baseline, anchor, width is > 0 ? width : null, matrixText, font, em, color));
        }

        if (font.Underline || font.StrikeOut)
        {
            // shortcut: without character widths the line is half an em a character long; measuring the font would make it exact.
            var lineWidth = width is > 0 ? width.Value : 0.5 * em * text.Length;
            left = anchor switch { "middle" => -lineWidth / 2, "end" => -lineWidth, _ => 0 };
            foreach (var offset in new[] { font.Underline ? 0.1 : double.NaN, font.StrikeOut ? -0.3 : double.NaN })
            {
                if (!double.IsNaN(offset))
                {
                    Emit($"<rect x=\"{N6(left)}\" y=\"{N6(baseline + offset * em)}\" width=\"{N6(lineWidth)}\" height=\"{N6(0.06 * em)}\" transform=\"{matrixText}\" fill=\"{color}\"/>");
                }
            }
        }
    }

    private static string TextElement(string text, double x, double y, string anchor, double? length, string matrix, MetafileFont font, double em, string color)
    {
        var element = new StringBuilder("<text x=\"").Append(N6(x)).Append("\" y=\"").Append(N6(y)).Append("\" transform=\"").Append(matrix)
            .Append("\" font-family=\"").Append(Escape(font.Face.Length > 0 ? font.Face : "Arial")).Append("\" font-size=\"").Append(N6(em)).Append('"');
        if (font.Weight >= 600)
        {
            element.Append(" font-weight=\"bold\"");
        }

        if (font.Italic)
        {
            element.Append(" font-style=\"italic\"");
        }

        if (anchor != "start")
        {
            element.Append(" text-anchor=\"").Append(anchor).Append('"');
        }

        if (length is { } textLength)
        {
            element.Append(" textLength=\"").Append(N6(textLength)).Append("\" lengthAdjust=\"spacing\"");
        }

        return element.Append(" fill=\"").Append(color).Append("\" xml:space=\"preserve\">").Append(Escape(text)).Append("</text>").ToString();
    }

    private static string N6(double value)
        => double.IsFinite(value) ? (Math.Round(Math.Clamp(value, -1e9, 1e9), 6) + 0.0).ToString("0.######", CultureInfo.InvariantCulture) : "0";

    private const string SymbolUpper = "ΑΒΧΔΕΦΓΗΙϑΚΛΜΝΟΠΘΡΣΤΥςΩΞΨΖ";
    private const string SymbolLower = "αβχδεφγηιϕκλμνοπθρστυϖωξψζ";

    /// <summary>
    /// Text cut at a NUL, without control characters, and the index in the original text of each character kept;
    /// the Symbol font's letters as the Greek ones they show.
    /// </summary>
    private (string Text, List<int> Kept) Clean(string text, MetafileFont font)
    {
        var symbol = font.Face.Equals("Symbol", StringComparison.OrdinalIgnoreCase);
        if (font.Charset == 2 && !symbol)
        {
            Report("text in a symbol font is drawn with a substitute font");
        }

        var result = new StringBuilder(text.Length);
        var kept = new List<int>(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var raw = text[index];
            if (raw == '\0')
            {
                break;
            }

            var character = symbol && raw is >= '\uF020' and <= '\uF0FF' ? (char)(raw - 0xF000) : raw;
            if (character < ' ')
            {
                continue;
            }

            if (symbol)
            {
                // shortcut: only the Greek letters and the common operators of the Symbol font are mapped; the rest keeps its code.
                character = character switch
                {
                    >= 'A' and <= 'Z' => SymbolUpper[character - 'A'],
                    >= 'a' and <= 'z' => SymbolLower[character - 'a'],
                    '\u00A3' => '≤', '\u00A5' => '∞', '\u00AC' => '←', '\u00AE' => '→', '\u00B1' => '±', '\u00B3' => '≥',
                    '\u00B4' => '×', '\u00B6' => '∂', '\u00B9' => '≠', '\u00BB' => '≈', '\u00D6' => '√', '\u00D7' => '⋅',
                    '\u00E5' => '∑', '\u00F2' => '∫', '\u00B8' => '÷', '\u00CE' => '∈', '\u00C6' => '∅', '\u00A2' => '′',
                    _ => character,
                };
            }

            result.Append(character);
            kept.Add(index);
        }

        return (result.ToString(), kept);
    }

    /// <summary>XML text: markup escaped, characters XML does not allow (lone surrogates) as U+FFFD.</summary>
    public static string Escape(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                result.Append(character).Append(text[++index]);
                continue;
            }

            result.Append(character switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                _ when char.IsSurrogate(character) || character is '￾' or '￿' || (character < ' ' && character is not ('\t' or '\n' or '\r')) => "�",
                _ => character.ToString(),
            });
        }

        return result.ToString();
    }

    // ---- pictures ----

    /// <summary>
    /// a device-independent bitmap (its BITMAPINFO and bits) drawn into a logical rectangle; <paramref name="source"/>
    /// is the part of the bitmap (left, top from the top row, width, height), <paramref name="alpha"/> keeps the alpha
    /// of a 32-bit bitmap (AlphaBlend, premultiplied).
    /// </summary>
    public void Picture(ReadOnlySpan<byte> info, ReadOnlySpan<byte> bits, (int X, int Y, int Width, int Height)? source,
        double x, double y, double width, double height, bool alpha = false, double opacity = 1, ColorKey key = ColorKey.None)
    {
        if (info.Length < 12)
        {
            Report("a bitmap without a header is left out");
            return;
        }

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(info);
        var core = headerSize == 12;
        var bitmapWidth = core ? BinaryPrimitives.ReadUInt16LittleEndian(info[4..]) : BinaryPrimitives.ReadInt32LittleEndian(info[4..]);
        var bitmapHeight = core ? BinaryPrimitives.ReadInt16LittleEndian(info[6..]) : BinaryPrimitives.ReadInt32LittleEndian(info[8..]);
        var compression = core || info.Length < 20 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(info[16..]);
        string mime;
        byte[] picture;
        if (compression is 4 or 5)
        {
            // BI_JPEG and BI_PNG: the bits are the file.
            mime = compression == 4 ? "image/jpeg" : "image/png";
            picture = bits.ToArray();
        }
        else
        {
            if (Decode(info, bits, bitmapWidth, bitmapHeight) is not { } raster)
            {
                return;
            }

            var pixelsData = raster.Pixels;
            var hasAlpha = raster.HasAlpha;
            var bitCount = core ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(info[14..]);
            if (alpha && bitCount == 32 && compression == 0)
            {
                hasAlpha = Unpremultiply(pixelsData, bits, raster.Width, raster.Height, bitmapHeight > 0);
            }

            var (left, top, cropWidth, cropHeight) = (0, 0, raster.Width, raster.Height);
            if (source is { } part && (part.X != 0 || part.Y != 0 || part.Width != raster.Width || part.Height != raster.Height))
            {
                left = Math.Clamp(part.X, 0, raster.Width);
                top = Math.Clamp(part.Y, 0, raster.Height);
                cropWidth = Math.Clamp(Math.Abs(part.Width), 0, raster.Width - left);
                cropHeight = Math.Clamp(Math.Abs(part.Height), 0, raster.Height - top);
                if (cropWidth == 0 || cropHeight == 0)
                {
                    return;
                }

                var cropped = new byte[(long)cropWidth * cropHeight * 4];
                for (var row = 0; row < cropHeight; row++)
                {
                    Array.Copy(pixelsData, ((long)(top + row) * raster.Width + left) * 4, cropped, (long)row * cropWidth * 4, cropWidth * 4);
                }

                pixelsData = cropped;
            }

            if (key != ColorKey.None)
            {
                // SRCAND leaves the page where the bitmap is white, SRCPAINT where it is black: those pixels become clear.
                var clear = key == ColorKey.White ? (byte)255 : (byte)0;
                for (var pixel = 0; pixel < pixelsData.Length; pixel += 4)
                {
                    if (pixelsData[pixel] == clear && pixelsData[pixel + 1] == clear && pixelsData[pixel + 2] == clear)
                    {
                        pixelsData[pixel + 3] = 0;
                        hasAlpha = true;
                    }
                }
            }

            mime = "image/png";
            picture = PngEncoder.Encode(cropWidth, cropHeight, pixelsData, hasAlpha);
        }

        var place = Transform.After(new Affine(width, 0, 0, height, x, y));
        Track(place.E, place.F);
        Track(place.E + place.A + place.C, place.F + place.B + place.D);
        // The SVG converter places an image through its group's transformation.
        var element = new StringBuilder("<g transform=\"matrix(")
            .Append(N6(place.A)).Append(' ').Append(N6(place.B)).Append(' ').Append(N6(place.C)).Append(' ').Append(N6(place.D)).Append(' ')
            .Append(N(place.E)).Append(' ').Append(N(place.F)).Append(")\"><image x=\"0\" y=\"0\" width=\"1\" height=\"1\" preserveAspectRatio=\"none\"");
        if (opacity < 1)
        {
            element.Append(" opacity=\"").Append(N6(Math.Max(0, opacity))).Append('"');
        }

        element.Append(" href=\"data:").Append(mime).Append(";base64,").Append(Convert.ToBase64String(picture)).Append("\"/></g>");
        Emit(element.ToString());
    }

    /// <summary>A DIB decoded within the picture's pixel budget; null (reported) when it cannot be.</summary>
    private ImageConversion.Raster? Decode(ReadOnlySpan<byte> info, ReadOnlySpan<byte> bits, long bitmapWidth, long bitmapHeight)
    {
        var pixels = Math.Abs(bitmapWidth * bitmapHeight);
        if (pixels <= 0 || (_pixels += pixels) > ResourceLimits.Default.MaxImagePixels)
        {
            Report("bitmaps beyond the pixel limit are left out");
            return null;
        }

        var file = new byte[14 + info.Length + bits.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), 14 + info.Length);
        info.CopyTo(file.AsSpan(14));
        bits.CopyTo(file.AsSpan(14 + info.Length));
        try
        {
            return ImageConversion.Decode(file, Media);
        }
        catch (ImageException)
        {
            Report("a damaged bitmap is left out");
            return null;
        }
    }

    /// <summary>The raster operations a bitmap is drawn with: copy, or AND and OR, which a clear colour stands in for.</summary>
    public enum ColorKey
    {
        None,
        White,
        Black,
    }

    /// <summary>The colour key of a raster operation with a source, null for one that is not translated.</summary>
    public static ColorKey? BitmapKey(uint operation) => operation switch
    {
        0xCC0020 => ColorKey.None,
        0x8800C6 => ColorKey.White,
        0xEE0086 => ColorKey.Black,
        _ => null,
    };

    /// <summary>PatBlt and a blit without a bitmap: the brush, black or white over a logical rectangle.</summary>
    public void Fill(uint operation, double x, double y, double width, double height)
    {
        var area = RectanglePath(x, y, x + width, y + height);
        switch (operation)
        {
            case 0xF00021: FillArea(area, State.Brush); break;
            case 0x000042: FillArea(area, new MetafileBrush(0, 0, 0)); break;
            case 0xFF0062: FillArea(area, MetafileBrush.White); break;
            case 0xAA0029: break;
            default: Report("raster operations other than copy are left out"); break;
        }
    }

    /// <summary>A pattern brush as the average colour of its bitmap (reported when the pattern is not one colour).</summary>
    public MetafileBrush PatternBrush(ReadOnlySpan<byte> info, ReadOnlySpan<byte> bits)
    {
        if (info.Length < 12)
        {
            return new MetafileBrush(3, 0, 0);
        }

        var core = BinaryPrimitives.ReadInt32LittleEndian(info) == 12;
        var width = core ? BinaryPrimitives.ReadUInt16LittleEndian(info[4..]) : BinaryPrimitives.ReadInt32LittleEndian(info[4..]);
        var height = core ? BinaryPrimitives.ReadInt16LittleEndian(info[6..]) : BinaryPrimitives.ReadInt32LittleEndian(info[8..]);
        if (Decode(info, bits, width, height) is not { } raster)
        {
            return new MetafileBrush(3, 0, 0);
        }

        long red = 0, green = 0, blue = 0;
        var pixels = raster.Pixels;
        var count = pixels.Length / 4;
        for (var pixel = 0; pixel < pixels.Length; pixel += 4)
        {
            red += pixels[pixel];
            green += pixels[pixel + 1];
            blue += pixels[pixel + 2];
        }

        var uniform = true;
        for (var pixel = 4; pixel < pixels.Length && uniform; pixel += 4)
        {
            uniform = pixels[pixel] == pixels[0] && pixels[pixel + 1] == pixels[1] && pixels[pixel + 2] == pixels[2];
        }

        if (!uniform)
        {
            Report("pattern brushes are drawn in the average colour of their pattern");
        }

        return new MetafileBrush(0, (uint)(red / count) | (uint)(green / count) << 8 | (uint)(blue / count) << 16, 0);
    }

    /// <summary>The alpha of premultiplied 32-bit rows (BGRA, bottom-up unless the height is negative) into RGBA pixels from the top.</summary>
    private static bool Unpremultiply(byte[] pixels, ReadOnlySpan<byte> bits, int width, int height, bool bottomUp)
    {
        var stride = width * 4;
        var any = false;
        for (var row = 0; row < height; row++)
        {
            var source = (bottomUp ? height - 1 - row : row) * stride;
            if (source + stride > bits.Length)
            {
                break;
            }

            for (var column = 0; column < width; column++)
            {
                var a = bits[source + column * 4 + 3];
                var target = (row * width + column) * 4;
                if (a is > 0 and < 255)
                {
                    for (var channel = 0; channel < 3; channel++)
                    {
                        pixels[target + channel] = (byte)Math.Min(255, pixels[target + channel] * 255 / a);
                    }
                }

                pixels[target + 3] = a;
                any |= a != 255;
            }
        }

        return any;
    }
}

/// <summary>Windows character sets (LOGFONT, RTF <c>\fcharset</c>) to code pages; 0 for none (symbol and default).</summary>
internal static class Charsets
{
    public static int CodePage(int charset) => charset switch
    {
        0 => 1252,
        77 => 10000,
        128 => 932,
        129 => 949,
        130 => 1361,
        134 => 936,
        136 => 950,
        161 => 1253,
        162 => 1254,
        163 => 1258,
        177 => 1255,
        178 => 1256,
        186 => 1257,
        204 => 1251,
        222 => 874,
        238 => 1250,
        254 => 437,
        255 => 850,
        _ => 0,
    };
}
