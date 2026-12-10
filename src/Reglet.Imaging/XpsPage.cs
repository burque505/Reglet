using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>A clip of the XPS page: its geometry in device units, inside the clips before it.</summary>
internal sealed record XpsClip(XpsClip? Parent, string Data, int Depth);

/// <summary>
/// Collects the markup of one XPS fixed page while <see cref="PdfPagePainter"/> runs a PDF page in vector mode (ADR-0053
/// phase 8): paths, strokes, images and text as XPS elements, and what the painter could only draw as pixels as images.
/// Coordinates are the painter's device units, <c>deviceScale</c> of them a point; the page's root
/// canvas scales them to XPS's 1/96 inch.
/// </summary>
internal sealed class XpsPage(XpsResources resources, double deviceScale)
{
    private readonly StringBuilder _body = new();
    private readonly List<XpsClip> _open = [];

    /// <summary>The parts (images, fonts) the page draws, for its required-resource relationships.</summary>
    public HashSet<string> Parts { get; } = new(StringComparer.Ordinal);

    public long Length => _body.Length;

    public void Fill(RasterPath path, Affine ctm, bool evenOdd, (double R, double G, double B) color, double alpha, XpsClip? clip)
    {
        Enter(clip);
        _body.Append("<Path Data=\"").Append(Geometry(path, ctm, evenOdd)).Append("\" Fill=\"").Append(Color(color, alpha)).Append("\"/>");
    }

    public void Stroke(RasterPath path, Affine ctm, double width, int cap, int join, double miterLimit, double[] dashes, double phase,
        (double R, double G, double B) color, double alpha, XpsClip? clip)
    {
        Enter(clip);

        // Drawn in user space through the CTM, so that a stretched mapping widens the line as in the PDF. A width of 0 is the
        // thinnest line the device shows: a quarter of a point here.
        var minScale = MinScale(ctm);
        if (minScale <= 0)
        {
            return;
        }

        if (width <= 0)
        {
            width = 0.25 * deviceScale / minScale;
        }
        var capName = cap switch { 1 => "Round", 2 => "Square", _ => "Flat" };
        _body.Append("<Path Data=\"").Append(Geometry(path, Affine.Identity, evenOdd: false))
            .Append("\" RenderTransform=\"").Append(Matrix(ctm))
            .Append("\" Stroke=\"").Append(Color(color, alpha))
            .Append("\" StrokeThickness=\"").Append(Number(width))
            .Append("\" StrokeStartLineCap=\"").Append(capName).Append("\" StrokeEndLineCap=\"").Append(capName)
            .Append("\" StrokeLineJoin=\"").Append(join switch { 1 => "Round", 2 => "Bevel", _ => "Miter" }).Append('"');
        if (join == 0)
        {
            // XPS measures the miter against half the line's width, PDF against all of it.
            _body.Append(" StrokeMiterLimit=\"").Append(Number(Math.Max(miterLimit, 1) * 2)).Append('"');
        }

        if (dashes.Length > 0)
        {
            // XPS counts dashes in line widths.
            _body.Append(" StrokeDashArray=\"").AppendJoin(' ', dashes.Select(dash => Number(dash / width)))
                .Append("\" StrokeDashOffset=\"").Append(Number(phase / width))
                .Append("\" StrokeDashCap=\"").Append(capName).Append('"');
        }

        _body.Append("/>");
    }

    /// <summary>An image on the unit square of <paramref name="ctm"/>, its first row at the top (PDF's image space).</summary>
    public void Image(int width, int height, byte[]? rgb, byte[]? alpha, (double R, double G, double B)? color, Affine ctm, double opacity, XpsClip? clip)
    {
        var part = resources.Image(width, height, rgb, alpha, color);
        Enter(clip);
        Parts.Add(part);
        var placement = ctm.After(new Affine(1, 0, 0, -1, 0, 1));
        _body.Append("<Path Data=\"M 0,0 L 1,0 1,1 0,1 Z\" RenderTransform=\"").Append(Matrix(placement)).Append('"');
        if (opacity < 1)
        {
            _body.Append(" Opacity=\"").Append(Number(opacity)).Append('"');
        }

        _body.Append("><Path.Fill><ImageBrush ImageSource=\"").Append(part)
            .Append("\" Viewbox=\"0,0,").Append(width).Append(',').Append(height)
            .Append("\" ViewboxUnits=\"Absolute\" Viewport=\"0,0,1,1\" ViewportUnits=\"Absolute\" TileMode=\"None\"/></Path.Fill></Path>");
    }

    /// <summary>What the painter drew as pixels, at its device position (already clipped).</summary>
    public void Pixels(int left, int top, int width, int height, byte[] rgba)
    {
        var part = resources.Image(width, height, rgba);
        Enter(null);
        Parts.Add(part);
        _body.Append("<Path Data=\"M ").Append(left).Append(',').Append(top).Append(" L ").Append(left + width).Append(',').Append(top)
            .Append(' ').Append(left + width).Append(',').Append(top + height).Append(' ').Append(left).Append(',').Append(top + height)
            .Append(" Z\"><Path.Fill><ImageBrush ImageSource=\"").Append(part)
            .Append("\" Viewbox=\"0,0,").Append(width).Append(',').Append(height)
            .Append("\" ViewboxUnits=\"Absolute\" Viewport=\"").Append(left).Append(',').Append(top).Append(',').Append(width).Append(',').Append(height)
            .Append("\" ViewportUnits=\"Absolute\" TileMode=\"None\"/></Path.Fill></Path>");
    }

    /// <summary>
    /// A run of glyphs of an embedded or stand-in TrueType font (<paramref name="xpsFont"/>), placed one by one:
    /// <paramref name="glyphs"/> holds each glyph's index, its origin along the baseline in text space, how much it is
    /// stretched across (a stand-in to the PDF's widths, as the rasterizer draws it) and the text it shows;
    /// <paramref name="ctm"/> maps text space (the font size included, y up) to device units. Glyphs stretched alike share
    /// one element.
    /// </summary>
    public void Glyphs(XpsFont xpsFont, Affine ctm, IReadOnlyList<(int Glyph, double X, double Stretch, string Text)> glyphs, (double R, double G, double B) color, double alpha, XpsClip? clip)
    {
        if (glyphs.Count == 0)
        {
            return;
        }

        var font = resources.Font(xpsFont, glyphs.Select(glyph => glyph.Glyph));
        Enter(clip);
        Parts.Add(font);
        for (var first = 0; first < glyphs.Count;)
        {
            var stretch = glyphs[first].Stretch;
            var last = first;
            while (last + 1 < glyphs.Count && Math.Abs(glyphs[last + 1].Stretch - stretch) < 0.005)
            {
                last++;
            }

            Element(xpsFont, font, ctm, glyphs, first, last, color, alpha);
            first = last + 1;
        }
    }

    private void Element(XpsFont xpsFont, string font, Affine ctm, IReadOnlyList<(int Glyph, double X, double Stretch, string Text)> glyphs, int first, int last,
        (double R, double G, double B) color, double alpha)
    {
        // XPS's glyph space runs down; an em of 100 keeps the advances (in hundredths of an em) whole enough.
        var (start, stretch) = (glyphs[first].X, glyphs[first].Stretch);
        var placement = ctm.After(new Affine(0.01 * stretch, 0, 0, -0.01, start, 0));
        _body.Append("<Glyphs RenderTransform=\"").Append(Matrix(placement))
            .Append("\" OriginX=\"0\" OriginY=\"0\" FontRenderingEmSize=\"100\" FontUri=\"").Append(font)
            .Append("\" Fill=\"").Append(Color(color, alpha))
            .Append(xpsFont.Italic ? "\" StyleSimulations=\"ItalicSimulation" : string.Empty).Append("\" Indices=\"");

        // One cluster per glyph: "(characters:1)index,advance".
        var text = new StringBuilder();
        for (var index = first; index <= last; index++)
        {
            var (glyph, x, _, shown) = glyphs[index];
            if (index > first)
            {
                _body.Append(';');
            }

            var characters = shown.Length == 0 ? 1 : shown.Length;
            if (characters != 1)
            {
                _body.Append('(').Append(characters).Append(":1)");
            }

            // The last glyph moves nothing after it: it keeps the font's own advance (MuPDF reports an advance there as an error).
            _body.Append(glyph);
            if (index < last)
            {
                _body.Append(',').Append(Number((glyphs[index + 1].X - x) / stretch * 100));
            }

            text.Append(shown.Length == 0 ? "\uFFFD" : shown);
        }

        // A string starting with "{" would be read as an escape.
        _body.Append("\" UnicodeString=\"").Append(text.Length > 0 && text[0] == '{' ? "{}" : string.Empty).Append(Escape(text.ToString())).Append("\"/>");
    }

    /// <summary>A transparent area that leads to <paramref name="address"/> when clicked.</summary>
    public void Link(double left, double top, double width, double height, string address)
    {
        Enter(null);
        _body.Append("<Path Data=\"").Append(Rectangle(left, top, width, height)).Append("\" Fill=\"#00FFFFFF\" FixedPage.NavigateUri=\"")
            .Append(Escape(address)).Append("\"/>");
    }

    /// <summary>A named element at the page's left edge at height <paramref name="y"/>, which links lead to.</summary>
    public void Target(string name, double y)
    {
        Enter(null);
        _body.Append("<Path Name=\"").Append(name).Append("\" Data=\"").Append(Rectangle(0, y, 1, 1)).Append("\" Fill=\"#00FFFFFF\"/>");
    }

    private static string Rectangle(double left, double top, double width, double height)
        => $"M {Number(left)},{Number(top)} L {Number(left + width)},{Number(top)} {Number(left + width)},{Number(top + height)} {Number(left)},{Number(top + height)} Z";

    /// <summary>The page's markup: its size in XPS units, its content in device units scaled down.</summary>
    public string Markup(double width, double height, string language)
    {
        Enter(null);
        var scale = 96 / 72.0 / deviceScale;
        return new StringBuilder()
            .Append("<FixedPage xmlns=\"http://schemas.microsoft.com/xps/2005/06\" xml:lang=\"").Append(language).Append("\" Width=\"").Append(Number(width))
            .Append("\" Height=\"").Append(Number(height)).Append("\"><Canvas RenderTransform=\"").Append(Number(scale)).Append(",0,0,")
            .Append(Number(scale)).Append(",0,0\">").Append(_body).Append("</Canvas></FixedPage>").ToString();
    }

    /// <summary>Closes the clip canvases <paramref name="clip"/> does not share and opens its own.</summary>
    private void Enter(XpsClip? clip)
    {
        var chain = new List<XpsClip>();
        for (var node = clip; node is not null; node = node.Parent)
        {
            chain.Add(node);
        }

        chain.Reverse();
        var shared = 0;
        while (shared < _open.Count && shared < chain.Count && ReferenceEquals(_open[shared], chain[shared]))
        {
            shared++;
        }

        for (var index = _open.Count - 1; index >= shared; index--)
        {
            _body.Append("</Canvas>");
            _open.RemoveAt(index);
        }

        for (var index = shared; index < chain.Count; index++)
        {
            _body.Append("<Canvas Clip=\"").Append(chain[index].Data).Append("\">");
            _open.Add(chain[index]);
        }
    }

    /// <summary>A path in XPS's abbreviated geometry, through <paramref name="map"/>; F 0 is even-odd, F 1 non-zero.</summary>
    internal static string Geometry(RasterPath path, Affine map, bool evenOdd)
    {
        var data = new StringBuilder(evenOdd ? "F 0" : "F 1");
        void Point((double X, double Y) point)
        {
            var (x, y) = map.Apply(point.X, point.Y);
            data.Append(Number(x)).Append(',').Append(Number(y));
        }

        foreach (var figure in path.Figures)
        {
            data.Append(" M ");
            Point(figure.Start);
            foreach (var (c1, c2, to, curve) in figure.Segments)
            {
                data.Append(curve ? " C " : " L ");
                if (curve)
                {
                    Point(c1);
                    data.Append(' ');
                    Point(c2);
                    data.Append(' ');
                }

                Point(to);
            }

            if (figure.Closed)
            {
                data.Append(" Z");
            }
        }

        // A path of no figures still needs one, to clip everything away or draw nothing.
        return path.IsEmpty ? data.Append(" M 0,0 Z").ToString() : data.ToString();
    }

    /// <summary>How much the mapping shrinks along the axis it shrinks most.</summary>
    private static double MinScale(Affine m)
    {
        var sum = (m.A * m.A + m.B * m.B + m.C * m.C + m.D * m.D) / 2;
        var max = Math.Sqrt(sum + Math.Sqrt(Math.Pow((m.A * m.A + m.B * m.B - m.C * m.C - m.D * m.D) / 2, 2) + Math.Pow(m.A * m.C + m.B * m.D, 2)));
        return max > 0 ? Math.Abs(m.Determinant) / max : 0;
    }

    private static string Matrix(Affine m)
        => $"{Number(m.A)},{Number(m.B)},{Number(m.C)},{Number(m.D)},{Number(m.E)},{Number(m.F)}";

    private static string Color((double R, double G, double B) color, double alpha)
    {
        static int Byte(double value) => (int)Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0, 0, 1) * 255);
        return $"#{Byte(alpha):X2}{Byte(color.R):X2}{Byte(color.G):X2}{Byte(color.B):X2}";
    }

    internal static string Number(double value)
    {
        var rounded = Math.Round(double.IsFinite(value) ? value : 0, 4);
        return (rounded == 0 ? 0 : rounded).ToString("0.####", CultureInfo.InvariantCulture);
    }

    internal static string Escape(string text)
        => XmlText.Clean(text, InvalidXmlCharacterBehavior.Replace).Replace("&", "&amp;").Replace("<", "&lt;").Replace("\"", "&quot;")
            .Replace("\t", "&#9;").Replace("\n", "&#10;").Replace("\r", "&#13;");
}
