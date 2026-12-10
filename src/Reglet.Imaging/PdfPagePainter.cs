namespace Reglet;

/// <summary>Runs a page's content stream onto RGB pixels (ADR-0053 phases 7a to 7c: paths, clipping, forms, colours, text, images).</summary>
internal sealed partial class PdfPagePainter
{
    private const int MaxFormDepth = 16;
    private const int MaxSavedStates = 1024;
    private const int MaxOperands = 4096;

    /// <summary>The clips one XPS element may sit in, as nested canvases.</summary>
    private const int MaxVectorClips = 64;

    /// <summary>The characters of XPS markup one page may write.</summary>
    private const long MaxMarkup = 64_000_000;

    /// <summary>The XPS markup charged to the work so far.</summary>
    private long _markup;

    /// <summary>The points one painting operation may flatten and outline into (dashes and joins included).</summary>
    private const int MaxShapePoints = 4_000_000;

    /// <summary>The bytes of clip masks one page may allocate; further clips stand in by their bounding box.</summary>
    private const long MaxMaskBytes = 256L * 1024 * 1024;

    /// <summary>How far a curve's chords may stray from it, in pixels.</summary>
    private const double Tolerance = 0.2;

    /// <summary>The work one page may cost (pixels and edge crossings visited); a hostile file could ask for more.</summary>
    internal static long MaxWork { get; set; } = 1_000_000_000;

    private readonly PdfFile _file;
    private readonly int _width;
    private readonly int _height;
    private byte[] _pixels;

    /// <summary>How opaque each pixel is: the page starts transparent and is laid on white paper at the end, as pdftoppm does.</summary>
    private byte[] _alpha;
    private readonly ScanlineRasterizer _raster;
    private readonly Action<string> _warn;
    private readonly CancellationToken _cancellationToken;
    private readonly FontCache _fontCache;
    private readonly FontCollection _fonts;

    /// <summary>The page's painter: pattern tiles are drawn by painters of their own that share its work and memory limits.</summary>
    private PdfPagePainter _root;
    private readonly Dictionary<PdfArray, ColorSpace> _spaces = new(ReferenceEqualityComparer.Instance);

    /// <summary>PDF functions read on this page (the root's is shared with the tiles), by their object.</summary>
    private readonly Dictionary<object, PdfFunction?> _functions = new(ReferenceEqualityComparer.Instance);
    private int _depth;
    private readonly Dictionary<PdfDictionary, RasterFont> _loadedFonts = new(ReferenceEqualityComparer.Instance);
    private Affine _textMatrix = Affine.Identity;
    private Affine _lineMatrix = Affine.Identity;
    private RasterPath? _textClip;
    private GraphicsState _state = new();
    private RasterPath _path = new();
    private bool? _pendingClip;
    private long _work;
    private long _operations;
    private long _maskBytes;
    private bool _stopped;

    /// <summary>The page's device pixels a point (poppler's resolution over 72), on the root painter.</summary>
    private double _deviceScale = 1;

    /// <summary>
    /// The XPS page in vector mode (ADR-0053 phase 8): what XPS can draw goes there as elements; the rest is drawn as pixels,
    /// which go there as an image before the next element, so that the order stays. Only the page's root painter has it.
    /// </summary>
    private readonly XpsPage? _vector;

    /// <summary>The device pixels drawn since the last element went to the XPS page (empty while X0 &gt; X1).</summary>
    private (int X0, int Y0, int X1, int Y1) _dirty = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);

    /// <summary>Transparency groups (and soft masks being drawn) open on their own surfaces: what they hold is drawn as pixels.</summary>
    private int _surfaces;

    public PdfPagePainter(PdfFile file, int width, int height, FontCollection fonts, Action<string> warn, CancellationToken cancellationToken, XpsPage? vector = null)
    {
        _vector = vector;
        _file = file;
        _root = this;
        _fonts = fonts;
        _fontCache = new FontCache(fonts, Decoded);
        _width = width;
        _height = height;
        (_stride, _rows) = (width, height);
        _pixels = new byte[(long)width * height * 3];
        Array.Fill(_pixels, (byte)255);
        _alpha = new byte[(long)width * height];
        _raster = new ScanlineRasterizer(width, height);
        _warn = warn;
        _cancellationToken = cancellationToken;
    }

    /// <summary>A painter for a pattern's tile, sharing the page's limits.</summary>
    private PdfPagePainter(PdfPagePainter parent, int width, int height)
        : this(parent._file, width, height, parent._fonts, parent._warn, parent._cancellationToken)
    {
        _root = parent._root;
        _patternDepth = parent._patternDepth + 1;
        _strokeAdjust = false;
    }

    private sealed class GraphicsState
    {
        public Affine Ctm = Affine.Identity;
        public ColorSpace FillSpace = ColorSpace.Gray;
        public ColorSpace StrokeSpace = ColorSpace.Gray;
        public (double R, double G, double B)? FillColor = (0, 0, 0);
        public (double R, double G, double B)? StrokeColor = (0, 0, 0);
        public double LineWidth = 1;
        public int Cap;
        public int Join;
        public double MiterLimit = 10;
        public double[] Dashes = [];
        public double DashPhase;
        public double FillAlpha = 1;
        public double StrokeAlpha = 1;

        /// <summary>The blend mode (0 Normal, then as <see cref="BlendModes"/>) and the soft mask (ISO 32000-1, 11.6).</summary>
        public int Blend;
        public StateMask? SoftMask;

        // Patterns: the pattern object, the colour of an uncoloured one, and the space patterns map into (ISO 32000-1, 8.7.3.1).
        public PdfValue? FillPattern;
        public PdfValue? StrokePattern;
        public (double R, double G, double B)? FillPatternColor;
        public (double R, double G, double B)? StrokePatternColor;
        public Affine PatternBase = Affine.Identity;

        // The text state (ISO 32000-1, 9.3).
        public RasterFont? Font;
        public double FontSize;
        public double CharSpacing;
        public double WordSpacing;
        public double HorizontalScale = 1;
        public double Leading;
        public double Rise;
        public int Render;

        /// <summary>The clip as a rectangle in pixels and, for any other shape, a coverage mask.</summary>
        public (double X0, double Y0, double X1, double Y1)? ClipBox;
        public Mask? ClipMask;

        /// <summary>In vector mode, the clip as XPS geometry.</summary>
        public XpsClip? VectorClip;

        public GraphicsState Clone() => (GraphicsState)MemberwiseClone();
    }

    /// <summary>Clip coverage for the pixels of a box; outside it nothing is visible.</summary>
    private sealed record Mask(int X, int Y, int Width, int Height, byte[] Data)
    {
        public byte At(int x, int y)
            => x >= X && x < X + Width && y >= Y && y < Y + Height ? Data[(long)(y - Y) * Width + (x - X)] : (byte)0;
    }

    /// <summary>A colour space as far as the rasterizer maps it to RGB.</summary>
    /// <param name="Kind">Gray, RGB, CMYK, CalGray, CalRGB, Lab, Indexed, Spot (Separation and DeviceN) or Pattern.</param>
    /// <param name="Components">The colour values it takes.</param>
    /// <param name="Base">An indexed space's base, a spot colour's alternate, a pattern space's underlying space.</param>
    /// <param name="High">An indexed space's highest index.</param>
    /// <param name="Lookup">An indexed space's table.</param>
    /// <param name="Function">A spot colour's tint transform.</param>
    /// <param name="NonMarking">Separation /None: paints nothing.</param>
    /// <param name="Calibration">CIE-based spaces: the white point, then CalGray's gamma; CalRGB's three gammas and its
    /// matrix; Lab's ranges of a* and b*.</param>
    private sealed record ColorSpace(string Kind, int Components, ColorSpace? Base = null, int High = 0, byte[]? Lookup = null, PdfFunction? Function = null, bool NonMarking = false,
        double[]? Calibration = null)
    {
        public static readonly ColorSpace Gray = new("Gray", 1);
        public static readonly ColorSpace Rgb = new("RGB", 3);
        public static readonly ColorSpace Cmyk = new("CMYK", 4);
        public static readonly ColorSpace Pattern = new("Pattern", 0);

        public double[] Initial => Kind switch
        {
            "CMYK" => [0, 0, 0, 1],
            "Lab" when Calibration is { } lab => [0, LabDefault(lab[3], lab[4]), LabDefault(lab[5], lab[6])],
            "Spot" => Enumerable.Repeat(1.0, Components).ToArray(),
            _ => new double[Components],
        };
    }

    public void Run(byte[] content, PdfDictionary? resources, Affine device)
    {
        _state = new GraphicsState { Ctm = device, PatternBase = device };
        _deviceScale = Math.Sqrt(Math.Abs(device.A * device.D - device.B * device.C));
        Execute(content, resources, depth: 0);
    }

    public byte[] ToPng()
    {
        // Splash's compositeBackground: what is not opaque is laid on white, rounded.
        var paper = new byte[_pixels.LongLength];
        for (long pixel = 0; pixel < _alpha.LongLength; pixel++)
        {
            var alpha = _alpha[pixel];
            for (var channel = 0; channel < 3; channel++)
            {
                var at = pixel * 3 + channel;
                paper[at] = alpha switch
                {
                    0 => 255,
                    255 => _pixels[at],
                    _ => (byte)Div255((255 - alpha) * 255 + alpha * _pixels[at]),
                };
            }
        }

        return PngEncoder.Encode(_width, _height, 3, paper, null);
    }

    /// <summary>
    /// Splash's pipe for one pixel: the source's alpha over the destination's, the colour weighted by them and divided
    /// (truncated) by the resulting alpha. Blend modes, soft masks and groups take the general way.
    /// </summary>
    /// <remarks><paramref name="shape"/> is the pixel's coverage without opacity or soft mask, which a knockout group knocks out by.</remarks>
    private void Put(int x, int y, int alpha, int red, int green, int blue, int shape = 255)
    {
        if (x < _left || y < _top || x >= _left + _stride || y >= _top + _rows)
        {
            return;
        }

        if (_vector is not null)
        {
            Mark(x, y);
        }

        var pixel = (long)(y - _top) * _stride + (x - _left);
        if (_state.Blend != 0 || _state.SoftMask is not null || _alpha0 is not null || _knockout is not null)
        {
            var masked = _state.SoftMask is { } softMask ? Div255(alpha * softMask.At(x, y)) : alpha;
            if (masked > 0 || (_knockout is not null && shape > 0))
            {
                PutGeneral(pixel, masked, red, green, blue, shape, x, y);
            }

            return;
        }

        var at = pixel * 3;
        if (alpha >= 255)
        {
            (_pixels[at], _pixels[at + 1], _pixels[at + 2]) = ((byte)red, (byte)green, (byte)blue);
            _alpha[pixel] = 255;
            return;
        }

        var under = _alpha[pixel];
        var result = alpha + under - Div255(alpha * under);
        if (result == 0)
        {
            return;
        }

        _pixels[at] = (byte)(((result - alpha) * _pixels[at] + alpha * red) / result);
        _pixels[at + 1] = (byte)(((result - alpha) * _pixels[at + 1] + alpha * green) / result);
        _pixels[at + 2] = (byte)(((result - alpha) * _pixels[at + 2] + alpha * blue) / result);
        _alpha[pixel] = (byte)result;
    }

    /// <summary>Draws the normal appearance of each visible annotation (form fields, stamps, comments' icons).</summary>
    public void DrawAnnotations(PdfDictionary page, Affine device)
    {
        if (_file.Array(page.Get("Annots")) is not { } annotations)
        {
            return;
        }

        foreach (var item in annotations.Items)
        {
            Spend(1);
            if (_stopped || _file.Dictionary(item) is not { } annotation || _file.Name(annotation.Get("Subtype")) == "Popup")
            {
                continue;
            }

            // Hidden (2) and NoView (32) annotations are not shown.
            if (((_file.Integer(annotation.Get("F")) ?? 0) & (2 | 32)) != 0
                || _file.Dictionary(annotation.Get("AP")) is not { } appearances
                || Numbers(annotation.Get("Rect"), 4) is not { } rect)
            {
                continue;
            }

            var normal = appearances.Get("N");
            var form = _file.GetStream(normal)
                ?? (_file.Name(annotation.Get("AS")) is { } state ? _file.GetStream(_file.Dictionary(normal)?.Get(state)) : null);
            if (form is null)
            {
                continue;
            }

            // ISO 32000-1, 12.5.5: the form's box, through its matrix, is fitted into the annotation's rectangle.
            var matrix = Matrix(form.Dictionary.Get("Matrix")) ?? Affine.Identity;
            if (Numbers(form.Dictionary.Get("BBox"), 4) is not { } box)
            {
                continue;
            }

            var corners = new[] { matrix.Apply(box[0], box[1]), matrix.Apply(box[2], box[1]), matrix.Apply(box[0], box[3]), matrix.Apply(box[2], box[3]) };
            var (left, right) = (corners.Min(point => point.X), corners.Max(point => point.X));
            var (bottom, top) = (corners.Min(point => point.Y), corners.Max(point => point.Y));
            var (rectLeft, rectBottom) = (Math.Min(rect[0], rect[2]), Math.Min(rect[1], rect[3]));
            var (rectWidth, rectHeight) = (Math.Abs(rect[2] - rect[0]), Math.Abs(rect[3] - rect[1]));
            if (right - left <= 0 || top - bottom <= 0)
            {
                continue;
            }

            var fit = new Affine(rectWidth / (right - left), 0, 0, rectHeight / (top - bottom), 0, 0);
            fit = fit with { E = rectLeft - left * fit.A, F = rectBottom - bottom * fit.D };
            _state = new GraphicsState { Ctm = device.After(fit) };
            DrawForm(form, null, depth: 0);
        }
    }

    private void Execute(byte[] content, PdfDictionary? resources, int depth)
    {
        // The nesting the content runs at: a pattern's tile drawn from here goes on counting from it.
        var outerDepth = _depth;
        _depth = depth;
        try
        {
            ExecuteAt(content, resources, depth);
        }
        finally
        {
            _depth = outerDepth;
        }
    }

    private void ExecuteAt(byte[] content, PdfDictionary? resources, int depth)
    {
        var parser = new PdfObjectParser(new PdfLexer(content));
        var operands = new List<PdfValue>();
        var saved = new Stack<GraphicsState>();
        while (!_stopped)
        {
            var token = parser.Peek(0);
            if (token.Kind == PdfTokenKind.EndOfFile)
            {
                break;
            }

            if (token.Kind != PdfTokenKind.Keyword)
            {
                if (operands.Count > MaxOperands)
                {
                    operands.Clear();
                }

                // Damage keeps what was drawn, as viewers do: a stray "]" or ">>" is skipped, operands cut short end the stream.
                if (token.Kind is PdfTokenKind.ArrayClose or PdfTokenKind.DictionaryClose)
                {
                    parser.Advance();
                    Spend(16);
                    _warn("PDF raster: damaged content is skipped.");
                    continue;
                }

                try
                {
                    operands.Add(parser.ParseValue());
                }
                catch (DocumentValidationException)
                {
                    _warn("PDF raster: damaged content is left out from where it cannot be read.");
                    break;
                }

                continue;
            }

            var operation = parser.Advance().Text!;
            if (++_operations % 256 == 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
            }

            // Every operator costs (as much as a few pixels take), so that forms drawing forms cannot run on without painting.
            Spend(16);

            if (operation == "BI")
            {
                DrawInlineImage(content, parser, resources);
            }
            else
            {
                Operate(operation, operands, resources, saved, depth);
            }

            operands.Clear();
        }
    }

    private void Operate(string operation, List<PdfValue> operands, PdfDictionary? resources, Stack<GraphicsState> saved, int depth)
    {
        double N(int index) => index < operands.Count ? operands[index] switch
        {
            PdfInteger integer => integer.Value,
            PdfReal real => real.Value,
            _ => double.NaN,
        } : double.NaN;

        bool Has(int count) => operands.Count >= count && Enumerable.Range(operands.Count - count, count).All(index => double.IsFinite(N(index)));

        // Operands are taken from the end, as viewers do when a stream has stray values before them.
        double A(int count, int index) => N(operands.Count - count + index);

        switch (operation)
        {
            case "q":
                if (saved.Count < MaxSavedStates)
                {
                    saved.Push(_state.Clone());
                }
                else
                {
                    _warn("PDF raster: graphics states nested too deep are not saved.");
                }

                break;
            case "Q":
                if (saved.Count > 0)
                {
                    _state = saved.Pop();
                }

                break;
            case "cm" when Has(6):
                _state.Ctm = _state.Ctm.After(new Affine(A(6, 0), A(6, 1), A(6, 2), A(6, 3), A(6, 4), A(6, 5)));
                break;
            case "w" when Has(1): _state.LineWidth = Math.Abs(A(1, 0)); break;
            case "J" when Has(1): _state.Cap = (int)Math.Clamp(A(1, 0), 0, 2); break;
            case "j" when Has(1): _state.Join = (int)Math.Clamp(A(1, 0), 0, 2); break;
            case "M" when Has(1): _state.MiterLimit = Math.Max(1, A(1, 0)); break;
            case "d" when operands.Count >= 2 && operands[^2] is PdfArray dashArray:
                SetDash(dashArray, N(operands.Count - 1));
                break;
            case "gs" when operands.Count >= 1 && operands[^1] is PdfName stateName:
                ApplyExtGState(Resource(resources, "ExtGState", stateName.Name), resources, depth);
                break;

            // Path construction.
            case "m" when Has(2): _path.MoveTo(A(2, 0), A(2, 1)); break;
            case "l" when Has(2): _path.LineTo(A(2, 0), A(2, 1)); break;
            case "c" when Has(6): _path.CurveTo(A(6, 0), A(6, 1), A(6, 2), A(6, 3), A(6, 4), A(6, 5)); break;
            case "v" when Has(4) && _path.Current is { } current: _path.CurveTo(current.X, current.Y, A(4, 0), A(4, 1), A(4, 2), A(4, 3)); break;
            case "y" when Has(4): _path.CurveTo(A(4, 0), A(4, 1), A(4, 2), A(4, 3), A(4, 2), A(4, 3)); break;
            case "h": _path.Close(); break;
            case "re" when Has(4): _path.Rectangle(A(4, 0), A(4, 1), A(4, 2), A(4, 3)); break;

            // Painting.
            case "f" or "F": Fill(evenOdd: false); EndPath(); break;
            case "f*": Fill(evenOdd: true); EndPath(); break;
            case "S": Stroke(); EndPath(); break;
            case "s": _path.Close(); Stroke(); EndPath(); break;
            case "B": Fill(evenOdd: false); Stroke(); EndPath(); break;
            case "B*": Fill(evenOdd: true); Stroke(); EndPath(); break;
            case "b": _path.Close(); Fill(evenOdd: false); Stroke(); EndPath(); break;
            case "b*": _path.Close(); Fill(evenOdd: true); Stroke(); EndPath(); break;
            case "n": EndPath(); break;
            case "W": _pendingClip = false; break;
            case "W*": _pendingClip = true; break;

            // Colour.
            case "g" when Has(1): SetColor(fill: true, ColorSpace.Gray, [A(1, 0)]); break;
            case "G" when Has(1): SetColor(fill: false, ColorSpace.Gray, [A(1, 0)]); break;
            case "rg" when Has(3): SetColor(fill: true, ColorSpace.Rgb, [A(3, 0), A(3, 1), A(3, 2)]); break;
            case "RG" when Has(3): SetColor(fill: false, ColorSpace.Rgb, [A(3, 0), A(3, 1), A(3, 2)]); break;
            case "k" when Has(4): SetColor(fill: true, ColorSpace.Cmyk, [A(4, 0), A(4, 1), A(4, 2), A(4, 3)]); break;
            case "K" when Has(4): SetColor(fill: false, ColorSpace.Cmyk, [A(4, 0), A(4, 1), A(4, 2), A(4, 3)]); break;
            case "cs" or "CS" when operands.Count >= 1 && operands[^1] is PdfName spaceName:
                var space = Space(spaceName.Name, resources);
                SetColor(operation == "cs", space, space.Initial);
                break;
            case "sc" or "scn" or "SC" or "SCN":
                var fill = operation[0] == 's';
                var target = fill ? _state.FillSpace : _state.StrokeSpace;
                if (target.Kind == "Pattern" && operands.Count > 0 && operands[^1] is PdfName patternName)
                {
                    // An uncoloured pattern's colour comes first, in the underlying space.
                    var components = operands.Take(operands.Count - 1)
                        .Select(operand => operand switch { PdfInteger integer => (double)integer.Value, PdfReal real => real.Value, _ => double.NaN })
                        .Where(double.IsFinite).TakeLast(target.Base?.Components ?? 0).ToArray();
                    SetPattern(fill, target, Resource(resources, "Pattern", patternName.Name), components);
                }
                else if (target.Kind == "Pattern" || operands.Count > 0 && operands[^1] is PdfName)
                {
                    SetColor(fill, target, null);
                }
                else if (target.Components > 0 && Has(target.Components))
                {
                    SetColor(fill, target, Enumerable.Range(0, target.Components).Select(index => A(target.Components, index)).ToArray());
                }

                break;

            // XObjects, text and the rest.
            case "Do" when operands.Count >= 1 && operands[^1] is PdfName objectName:
                DrawXObject(Resource(resources, "XObject", objectName.Name), resources, depth);
                break;
            // Text (ISO 32000-1, 9.4).
            case "BT":
                _textMatrix = _lineMatrix = Affine.Identity;
                _textClip = null;
                break;
            case "ET":
                EndText();
                break;
            case "Tc" when Has(1): _state.CharSpacing = A(1, 0); break;
            case "Tw" when Has(1): _state.WordSpacing = A(1, 0); break;
            case "Tz" when Has(1): _state.HorizontalScale = A(1, 0) / 100; break;
            case "TL" when Has(1): _state.Leading = A(1, 0); break;
            case "Ts" when Has(1): _state.Rise = A(1, 0); break;
            case "Tr" when Has(1): _state.Render = (int)Math.Clamp(A(1, 0), 0, 7); break;
            case "Tf" when operands.Count >= 2 && operands[^2] is PdfName fontName && double.IsFinite(N(operands.Count - 1)):
                _state.Font = LoadFont(Resource(resources, "Font", fontName.Name));
                _state.FontSize = N(operands.Count - 1);
                break;
            case "Td" when Has(2): MoveLine(A(2, 0), A(2, 1)); break;
            case "TD" when Has(2):
                _state.Leading = -A(2, 1);
                MoveLine(A(2, 0), A(2, 1));
                break;
            case "Tm" when Has(6):
                _textMatrix = _lineMatrix = new Affine(A(6, 0), A(6, 1), A(6, 2), A(6, 3), A(6, 4), A(6, 5));
                break;
            case "T*": MoveLine(0, -_state.Leading); break;
            case "Tj" when operands.Count >= 1 && operands[^1] is PdfString shown:
                ShowText([shown], resources, depth);
                break;
            case "'" when operands.Count >= 1 && operands[^1] is PdfString nextLine:
                MoveLine(0, -_state.Leading);
                ShowText([nextLine], resources, depth);
                break;
            case "\"" when operands.Count >= 3 && operands[^1] is PdfString spaced && double.IsFinite(N(operands.Count - 3)) && double.IsFinite(N(operands.Count - 2)):
                _state.WordSpacing = N(operands.Count - 3);
                _state.CharSpacing = N(operands.Count - 2);
                MoveLine(0, -_state.Leading);
                ShowText([spaced], resources, depth);
                break;
            case "TJ" when operands.Count >= 1 && operands[^1] is PdfArray parts:
                ShowText(parts.Items, resources, depth);
                break;
            case "sh" when operands.Count >= 1 && operands[^1] is PdfName shadingName:
                DrawShading(Resource(resources, "Shading", shadingName.Name));
                break;
        }
    }

    private void MoveLine(double x, double y)
    {
        _lineMatrix = _lineMatrix.After(new Affine(1, 0, 0, 1, x, y));
        _textMatrix = _lineMatrix;
    }

    private RasterFont? LoadFont(PdfValue? value)
    {
        if (_file.Dictionary(value) is not { } font)
        {
            return null;
        }

        if (!_loadedFonts.TryGetValue(font, out var loaded))
        {
            // A font costs what reading its program takes: ten thousand pixels' worth and its bytes.
            Spend(10_000);
            try
            {
                loaded = RasterFont.Load(_file, font, _fontCache);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                loaded = RasterFont.Broken("PDF raster: text in a damaged font is left out.");
            }

            _loadedFonts[font] = loaded;
        }

        return loaded;
    }

    /// <summary>
    /// Shows strings and the position adjustments between them (TJ): the glyphs of one call are filled, stroked or
    /// added to the text clip together, as the rendering mode says.
    /// </summary>
    private void ShowText(IEnumerable<PdfValue> parts, PdfDictionary? resources, int depth)
    {
        if (_state.Font is not { } font)
        {
            _warn("PDF raster: text in a font missing from the resources is left out.");
            return;
        }

        if (font.Problem is { } problem)
        {
            _warn(problem);
        }

        if (font.Note is { } note)
        {
            _warn(note);
        }

        var size = _state.FontSize;
        var scale = _state.HorizontalScale;
        var shapes = new RasterPath();

        // In vector mode text in a TrueType font becomes XPS glyphs, placed along the baseline from where the call starts;
        // invisible text (OCR layers) stays as transparent glyphs, so that it can still be found.
        var embeddable = Native ? font.Embeddable : null;
        var em = size * scale;
        List<(int Glyph, double X, double Stretch, string Text)>? run =
            embeddable is not null && font.CharProcs is null && !font.Vertical && _state.Render is 0 or 3
            && _state.FillColor is not null && !_state.FillSpace.NonMarking && double.IsFinite(em) && Math.Abs(em) > 1e-9 && double.IsFinite(_state.Rise)
                ? []
                : null;
        var runStart = _textMatrix;
        var along = 0.0;
        foreach (var part in parts)
        {
            if (part is PdfInteger or PdfReal)
            {
                var adjust = (part is PdfInteger integer ? integer.Value : ((PdfReal)part).Value) / 1000 * size;
                if (double.IsFinite(adjust))
                {
                    _textMatrix = _textMatrix.After(font.Vertical ? new Affine(1, 0, 0, 1, 0, -adjust) : new Affine(1, 0, 0, 1, -adjust * scale, 0));
                    along -= adjust * scale;
                }

                continue;
            }

            if (part is not PdfString text)
            {
                continue;
            }

            foreach (var (code, cid, space) in font.Codes(text.Bytes))
            {
                Spend(16);
                if (_stopped)
                {
                    return;
                }

                var width = font.Width(code, cid);
                var textSpace = new Affine(size * scale, 0, 0, size, 0, _state.Rise);
                if (font.Vertical)
                {
                    // The glyph hangs from its vertical origin (ISO 32000-1, 9.7.4.3).
                    textSpace = textSpace.After(new Affine(1, 0, 0, 1, -width / 2, -font.VerticalMetrics.OriginY / 1000));
                }

                if (run is not null)
                {
                    if (font.GlyphIndex(code, cid) is { } index)
                    {
                        run.Add((index, along / em, font.Stretch(code, cid, index), font.Text(code)));
                    }
                }
                else if (font.CharProcs is not null)
                {
                    if (_state.Render is not (3 or 7))
                    {
                        DrawType3Glyph(font, code, textSpace, resources, depth);
                    }
                }
                else
                {
                    // Reading a glyph's program counts as work, so that a font of costly glyphs cannot run on.
                    var effort = font.Effort;
                    var glyph = font.Glyph(code, cid);
                    Spend(font.Effort - effort);
                    if (glyph is { } shape)
                    {
                        // Placing a glyph copies its points: four units each (measured), also for a cached glyph and invisible text.
                        Spend(4L * shape.Outline.PointCount);
                        shapes.Append(shape.Outline, _textMatrix.After(textSpace).After(shape.Matrix));
                    }
                }

                var spacing = _state.CharSpacing + (space ? _state.WordSpacing : 0);
                _textMatrix = _textMatrix.After(font.Vertical
                    ? new Affine(1, 0, 0, 1, 0, font.VerticalMetrics.Advance / 1000 * size + spacing)
                    : new Affine(1, 0, 0, 1, (width * size + spacing) * scale, 0));
                along += (width * size + spacing) * scale;
            }
        }

        if (font.Missing)
        {
            _warn("PDF raster: characters the installed stand-in font lacks are left out.");
        }

        if (run is not null)
        {
            if (run.Count > 0 && Invertible(_state.Ctm))
            {
                Flush();
                var placement = _state.Ctm.After(runStart).After(new Affine(em, 0, 0, size, 0, _state.Rise));
                _vector!.Glyphs(embeddable!, placement, run, _state.FillColor!.Value, _state.Render == 3 ? 0 : _state.FillAlpha, _state.VectorClip);
            }

            return;
        }

        PaintText(shapes);
    }

    private void PaintText(RasterPath shapes)
    {
        if (shapes.Overflowed)
        {
            _warn("PDF raster: paths with more than a million points are cut short.");
        }

        var render = _state.Render;
        if (render >= 4)
        {
            Spend(4L * shapes.PointCount);
            _textClip ??= new RasterPath();
            _textClip.Append(shapes, Affine.Identity);
        }

        if (shapes.IsEmpty || render is 3 or 7)
        {
            return;
        }

        var (outerPath, outerClip) = (_path, _pendingClip);
        _path = shapes;
        _pendingClip = null;
        if (render is 0 or 2 or 4 or 6)
        {
            Fill(evenOdd: false);
        }

        if (render is 1 or 2 or 5 or 6)
        {
            Stroke();
        }

        (_path, _pendingClip) = (outerPath, outerClip);
    }

    /// <summary>ET: text shown with a clipping mode clips what follows, all of it together (nothing shown clips all).</summary>
    private void EndText()
    {
        if (_textClip is not { } clip)
        {
            return;
        }

        _textClip = null;
        var (outerPath, outerClip) = (_path, _pendingClip);
        _path = clip;
        Clip(evenOdd: false);
        (_path, _pendingClip) = (outerPath, outerClip);
    }

    /// <summary>A Type 3 glyph: its procedure runs like a form, in glyph space through the font matrix.</summary>
    private void DrawType3Glyph(RasterFont font, int code, Affine textSpace, PdfDictionary? resources, int depth)
    {
        if (font.Name(code) is not { } name || _file.GetStream(font.CharProcs!.Get(name)) is not { } procedure)
        {
            return;
        }

        if (depth >= MaxFormDepth)
        {
            _warn("PDF raster: forms nested more than 16 deep are left out.");
            return;
        }

        ReaderGuard.EnsureStack();
        var saved = _state;
        var (outerPath, outerClip, textMatrix, lineMatrix, textClip) = (_path, _pendingClip, _textMatrix, _lineMatrix, _textClip);
        _state = saved.Clone();
        _state.Ctm = _state.Ctm.After(_textMatrix.After(textSpace).After(font.FontMatrix));
        _path = new RasterPath();
        _pendingClip = null;
        _textClip = null;
        var content = _file.DecodeStream(procedure);
        Spend(10_000 + content.Length);
        Execute(content, font.Resources ?? resources, depth + 1);
        _state = saved;
        (_path, _pendingClip, _textMatrix, _lineMatrix, _textClip) = (outerPath, outerClip, textMatrix, lineMatrix, textClip);
    }

    private void EndPath()
    {
        if (_path.Overflowed)
        {
            _warn("PDF raster: paths with more than a million points are cut short.");
        }

        if (_pendingClip is { } evenOdd)
        {
            Clip(evenOdd);
        }

        _pendingClip = null;
        _path = new RasterPath();
    }

    private void Fill(bool evenOdd)
    {
        if (_path.IsEmpty || !Invertible(_state.Ctm))
        {
            return;
        }

        PixelSource? source = null;
        if (_state.FillSpace.NonMarking)
        {
            return;
        }

        if (_state.FillColor is not { } color)
        {
            if (PathBounds(_state.Ctm, 0) is not { } bounds || (source = PatternSource(fill: true, bounds)) is null)
            {
                return;
            }

            color = (0, 0, 0);
        }
        else if (Native)
        {
            Spend(_path.PointCount);
            Flush();
            _vector!.Fill(_path, _state.Ctm, evenOdd, color, _state.FillAlpha, _state.VectorClip);
            return;
        }

        if (Flatten(_state.Ctm, Tolerance) is not { } lines)
        {
            return;
        }

        _raster.Clear();
        if (_strokeAdjust && source is null && lines is [{ Points: var corners }] && Rectangle(corners) is { } box)
        {
            // Splash's stroke adjustment of a filled rectangle: each edge rounded to the pixel grid (at least a pixel wide);
            // a pattern's fill clips instead, and clips are not adjusted.
            var (x0, x1) = (Math.Floor(box.X0 + 0.5), Math.Floor(box.X1 + 0.5));
            var (y0, y1) = (Math.Floor(box.Y0 + 0.5), Math.Floor(box.Y1 + 0.5));
            (x1, y1) = (x1 == x0 ? x1 + 1 : x1, y1 == y0 ? y1 + 1 : y1);
            _raster.AddPolygon([(x0, y0), (x1, y0), (x1, y1), (x0, y1)]);
        }
        else
        {
            foreach (var (points, _) in lines)
            {
                if (points.Count > 2)
                {
                    _raster.AddPolygon(points);
                }
            }
        }

        Paint(evenOdd, color, _state.FillAlpha, source);
    }

    private void Stroke()
    {
        var ctm = _state.Ctm;
        if (_path.IsEmpty || !Invertible(ctm))
        {
            return;
        }

        PixelSource? source = null;
        if (_state.StrokeSpace.NonMarking)
        {
            return;
        }

        if (_state.StrokeColor is not { } color)
        {
            // The cells reach the clip's box poppler takes (half the width out); the layer reaches as far as miters may.
            if (PathBounds(ctm, _state.LineWidth) is not { } bounds
                || (source = PatternSource(fill: false, bounds, PathBounds(ctm, Math.Max(_state.LineWidth, 1 / Math.Sqrt(Math.Abs(ctm.A * ctm.D - ctm.B * ctm.C))) * Math.Max(_state.MiterLimit, 1) + 2))) is null)
            {
                return;
            }

            color = (0, 0, 0);
        }
        else if (Native)
        {
            Spend(_path.PointCount);
            Flush();
            _vector!.Stroke(_path, ctm, _state.LineWidth, _state.Cap, _state.Join, _state.MiterLimit, _state.Dashes, _state.DashPhase,
                color, _state.StrokeAlpha, _state.VectorClip);
            return;
        }

        // The stroke is outlined in user space, so that a stretched mapping widens it as it should.
        var (a, b, c, d) = (ctm.A, ctm.B, ctm.C, ctm.D);
        var sum = (a * a + b * b + c * c + d * d) / 2;
        var maxScale = Math.Sqrt(sum + Math.Sqrt(Math.Pow((a * a + b * b - c * c - d * d) / 2, 2) + Math.Pow(a * c + b * d, 2)));
        var tolerance = Tolerance / maxScale;

        // No line is thinner than one pixel (a width of 0 included), as Acrobat and poppler draw them; thinner ones would fade.
        // The widest a line can show is across the axis the mapping stretches most, the thinnest across the other.
        // Without stroke adjustment (tiles, groups: Splash draws them without it) a line keeps its width, but for width 0.
        var minScale = Math.Abs(a * d - b * c) / maxScale;
        var width = _strokeAdjust || _state.LineWidth <= 0 ? Math.Max(_state.LineWidth, 1 / minScale) : _state.LineWidth;
        var budget = MaxShapePoints;
        List<List<(double X, double Y)>> outlines;
        if (width * maxScale <= 1.5 && _strokeAdjust)
        {
            // A hairline is one pixel wide through pixel centres (stroke adjustment, as viewers do), else it smears over two rows.
            if (Flatten(ctm, Tolerance) is not { } lines)
            {
                return;
            }

            foreach (var (points, _) in lines)
            {
                for (var index = 0; index < points.Count; index++)
                {
                    points[index] = (Math.Floor(points[index].X) + 0.5, Math.Floor(points[index].Y) + 0.5);
                }
            }

            var scale = Math.Sqrt(Math.Abs(a * d - b * c));
            var dashes = _state.Dashes.Select(dash => dash * scale).ToArray();
            outlines = Stroker.Outline(lines, 1, _state.Cap, _state.Join, _state.MiterLimit, dashes, _state.DashPhase * scale, Tolerance, ref budget);
        }
        else
        {
            if (Flatten(Affine.Identity, tolerance) is not { } lines)
            {
                return;
            }

            outlines = Stroker.Outline(lines, width, _state.Cap, _state.Join, _state.MiterLimit, _state.Dashes, _state.DashPhase, tolerance, ref budget);
            foreach (var polygon in outlines)
            {
                for (var index = 0; index < polygon.Count; index++)
                {
                    polygon[index] = ctm.Apply(polygon[index].X, polygon[index].Y);
                }
            }
        }

        if (budget < 0)
        {
            _warn("PDF raster: strokes of more than four million outline points are cut short.");
        }

        Spend(MaxShapePoints - Math.Max(budget, 0));
        _raster.Clear();
        foreach (var polygon in outlines)
        {
            _raster.AddPolygon(polygon);
        }

        Paint(evenOdd: false, color, _state.StrokeAlpha, source);
    }

    /// <summary>
    /// The clip's box once the path clips, as poppler's GfxState keeps it: the path's points through the mapping (widened
    /// by half the line width for a stroke, by the mapping's x and y scales as poppler takes them), cut by the clip's box.
    /// </summary>
    private (double X0, double Y0, double X1, double Y1)? PathBounds(Affine map, double lineWidth)
    {
        var (x0, y0, x1, y1) = (double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity);
        void Add((double X, double Y) point)
        {
            var (x, y) = map.Apply(point.X, point.Y);
            (x0, y0, x1, y1) = (Math.Min(x0, x), Math.Min(y0, y), Math.Max(x1, x), Math.Max(y1, y));
        }

        foreach (var figure in _path.Figures)
        {
            Add(figure.Start);
            foreach (var (c1, c2, to, curve) in figure.Segments)
            {
                if (curve)
                {
                    Add(c1);
                    Add(c2);
                }

                Add(to);
            }
        }

        if (lineWidth > 0)
        {
            var across = 0.5 * lineWidth * Math.Max(Math.Abs(map.A), Math.Abs(map.C));
            var down = 0.5 * lineWidth * Math.Max(Math.Abs(map.A), Math.Abs(map.D));
            (x0, y0, x1, y1) = (x0 - across, y0 - down, x1 + across, y1 + down);
        }

        return ClipBounds((x0, y0, x1, y1));
    }

    /// <summary>A device box cut by the clip's box (the page, each clip's box), or null where nothing is left.</summary>
    private (double X0, double Y0, double X1, double Y1)? ClipBounds((double X0, double Y0, double X1, double Y1) box)
    {
        var (x0, y0, x1, y1) = _state.ClipBox ?? (0, 0, _width, _height);
        (x0, y0, x1, y1) = (Math.Max(Math.Max(x0, 0), box.X0), Math.Max(Math.Max(y0, 0), box.Y0), Math.Min(Math.Min(x1, _width), box.X1), Math.Min(Math.Min(y1, _height), box.Y1));
        if (_state.ClipMask is { } mask)
        {
            (x0, y0, x1, y1) = (Math.Max(x0, mask.X), Math.Max(y0, mask.Y), Math.Min(x1, mask.X + mask.Width), Math.Min(y1, mask.Y + mask.Height));
        }

        return x0 <= x1 && y0 <= y1 ? (x0, y0, x1, y1) : null;
    }

    /// <summary>Paints the rasterized shape in the colour, or in the source's colours where it has them.</summary>
    private void Paint(bool evenOdd, (double R, double G, double B) color, double alpha, PixelSource? pattern = null)
    {
        var (red, green, blue) = (Channel(color.R), Channel(color.G), Channel(color.B));
        var box = _state.ClipBox;
        var mask = _state.ClipMask;
        var opacity = (float)Math.Clamp(alpha, 0, 1);
        // In a knockout group even a transparent shape clears what the group drew under it.
        var knockout = _knockout is not null;
        if (opacity <= 0 && !knockout)
        {
            return;
        }

        var (redByte, greenByte, blueByte) = ((int)(red + 0.5f), (int)(green + 0.5f), (int)(blue + 0.5f));
        var imageWidth = _width;
        Rasterize(evenOdd, (y, x0, x1, cover) =>
        {
            // Past the work limit the rest of the shape is left out (a pattern's colours may cost much a pixel).
            if (_stopped)
            {
                return;
            }

            // The clip box limits the row and its columns; only its edge pixels are partly covered.
            var rowCover = 1f;
            var (first, last) = (x0, x1);
            var (boxLeft, boxRight) = (0.0, (double)imageWidth);
            if (box is { } clip)
            {
                rowCover = (float)Overlap(y, clip.Y0, clip.Y1);
                if (rowCover <= 0)
                {
                    return;
                }

                (boxLeft, boxRight) = (clip.X0, clip.X1);
                first = Math.Max(first, (int)Math.Floor(Math.Max(boxLeft, 0)));
                last = Math.Min(last, (int)Math.Ceiling(Math.Min(boxRight, imageWidth)) - 1);
            }

            var rowOpacity = opacity * rowCover;

            // A pattern's colour costs more than a fixed one: a few units a pixel.
            if (pattern is not null && last >= first)
            {
                Spend(4L * (last - first + 1));
            }

            for (var x = first; x <= last; x++)
            {
                var coverage = cover[x] * rowOpacity;
                var edge = x < boxLeft + 1 || x + 1 > boxRight ? (float)Overlap(x, boxLeft, boxRight) : 1f;
                coverage *= edge;
                if (mask is not null)
                {
                    coverage *= mask.At(x, y) / 255f;
                }

                // The shape a knockout group knocks out by: the coverage without opacity.
                var shape = 255;
                if (knockout)
                {
                    var area = cover[x] * rowCover * edge * (mask is null ? 1f : mask.At(x, y) / 255f);
                    shape = area >= 1 ? 255 : (int)(area * 255 + 0.5f);
                }

                if (coverage <= 0 && (!knockout || shape <= 0))
                {
                    continue;
                }

                var source = coverage >= 1 ? 255 : (int)(coverage * 255 + 0.5f);
                if (pattern is not null && (source > 0 || knockout))
                {
                    if (_stopped)
                    {
                        return;
                    }

                    var tile = pattern.Get(x, y, out var r, out var g, out var b);
                    (source, shape) = tile >= 255 ? (source, shape) : (Div255(source * tile), Div255(shape * tile));
                    if (source > 0 || (knockout && shape > 0))
                    {
                        Put(x, y, source, r, g, b, shape);
                    }
                }
                else if (source > 0 || knockout)
                {
                    Put(x, y, source, redByte, greenByte, blueByte, shape);
                }
            }
        });
    }

    private void Clip(bool evenOdd)
    {
        RasterClip(evenOdd);
        if (_vector is null)
        {
            return;
        }

        var depth = (_state.VectorClip?.Depth ?? 0) + 1;
        if (depth <= MaxVectorClips)
        {
            var geometry = Invertible(_state.Ctm) ? XpsPage.Geometry(_path, _state.Ctm, evenOdd) : "F 1 M 0,0 Z";
            _state.VectorClip = new XpsClip(_state.VectorClip, geometry, depth);
            return;
        }

        // Nested deeper than an XPS reader may follow, the deepest clip becomes the box of all of them, as the painter keeps it.
        _warn("PDF raster: clips nested more than 64 deep clip by their bounding box.");
        var (x0, y0, x1, y1) = ClipBounds((0, 0, _width, _height)) ?? (0, 0, 0, 0);
        var box = new RasterPath();
        box.Rectangle(x0, y0, x1 - x0, y1 - y0);
        _state.VectorClip = new XpsClip(_state.VectorClip!.Parent, XpsPage.Geometry(box, Affine.Identity, evenOdd: false), MaxVectorClips);
    }

    private void RasterClip(bool evenOdd)
    {
        if (!Invertible(_state.Ctm) || Flatten(_state.Ctm, Tolerance) is not { } points)
        {
            _state.ClipBox = (0, 0, 0, 0);
            _state.ClipMask = null;
            return;
        }

        // An axis-aligned rectangle (the common case: tables, pages, forms) needs no mask.
        if (points is [{ Points: var corners }] && Rectangle(corners) is { } rectangle)
        {
            IntersectBox(rectangle);
            return;
        }

        // The mask covers the shape's box within the current clip only.
        var all = points.SelectMany(line => line.Points).ToList();
        var bounds = all.Count == 0
            ? (0.0, 0.0, 0.0, 0.0)
            : (all.Min(point => point.X), all.Min(point => point.Y), all.Max(point => point.X), all.Max(point => point.Y));
        var current = _state.ClipBox ?? (0, 0, _width, _height);
        var left = (int)Math.Clamp(Math.Floor(Math.Max(bounds.Item1, current.X0)), 0, _width);
        var top = (int)Math.Clamp(Math.Floor(Math.Max(bounds.Item2, current.Y0)), 0, _height);
        var right = (int)Math.Clamp(Math.Ceiling(Math.Min(bounds.Item3, current.X1)), 0, _width);
        var bottom = (int)Math.Clamp(Math.Ceiling(Math.Min(bounds.Item4, current.Y1)), 0, _height);
        if (_state.ClipMask is { } outer)
        {
            (left, top) = (Math.Max(left, outer.X), Math.Max(top, outer.Y));
            (right, bottom) = (Math.Min(right, outer.X + outer.Width), Math.Min(bottom, outer.Y + outer.Height));
        }

        if (right <= left || bottom <= top)
        {
            _state.ClipBox = (0, 0, 0, 0);
            _state.ClipMask = null;
            return;
        }

        var size = (long)(right - left) * (bottom - top);
        if (_root._maskBytes + size > MaxMaskBytes)
        {
            _warn("PDF raster: clips beyond the memory limit for masks clip by their bounding box.");
            IntersectBox((left, top, right, bottom));
            return;
        }

        _root._maskBytes += size;
        Spend(size);
        var data = new byte[size];
        var width = right - left;
        _raster.Clear();
        foreach (var (polygon, _) in points)
        {
            if (polygon.Count > 2)
            {
                _raster.AddPolygon(polygon);
            }
        }

        Rasterize(evenOdd, (y, x0, x1, cover) =>
        {
            if (y < top || y >= bottom)
            {
                return;
            }

            var row = (long)(y - top) * width;
            for (var x = Math.Max(x0, left); x <= Math.Min(x1, right - 1); x++)
            {
                data[row + x - left] = (byte)(cover[x] * 255 + 0.5f);
            }
        });

        var mask = new Mask(left, top, width, bottom - top, data);
        if (_state.ClipMask is { } previous)
        {
            for (var y = top; y < bottom; y++)
            {
                for (var x = left; x < right; x++)
                {
                    var at = (long)(y - top) * width + x - left;
                    data[at] = (byte)((data[at] * previous.At(x, y) + 127) / 255);
                }
            }
        }

        _state.ClipMask = mask;
    }

    private void IntersectBox((double X0, double Y0, double X1, double Y1) box)
    {
        var current = _state.ClipBox ?? (0, 0, _width, _height);
        _state.ClipBox = (Math.Max(current.X0, box.X0), Math.Max(current.Y0, box.Y0), Math.Min(current.X1, box.X1), Math.Min(current.Y1, box.Y1));
    }

    /// <summary>The current path flattened, or null (with a warning) when it would exceed the point limit.</summary>
    private List<(List<(double X, double Y)> Points, bool Closed)>? Flatten(Affine map, double tolerance)
    {
        var lines = _path.Flatten(map, tolerance, MaxShapePoints);
        if (lines is null)
        {
            _warn("PDF raster: paths of more than four million points once curves are flattened are left out.");
            return null;
        }

        Spend(lines.Sum(line => (long)line.Points.Count));
        return lines;
    }

    /// <summary>Whether the current state draws as an XPS element: no blend mode, soft mask or group surface in the way.</summary>
    private bool Native => _vector is not null && _surfaces == 0 && _state.Blend == 0 && _state.SoftMask is null;

    private void Mark(int x, int y)
        => _dirty = (Math.Min(_dirty.X0, x), Math.Min(_dirty.Y0, y), Math.Max(_dirty.X1, x), Math.Max(_dirty.Y1, y));

    /// <summary>Hands the pixels drawn since the last element to the XPS page as an image, and clears them.</summary>
    private void Flush()
    {
        var (x0, y0, x1, y1) = (Math.Max(_dirty.X0, 0), Math.Max(_dirty.Y0, 0), Math.Min(_dirty.X1, _width - 1), Math.Min(_dirty.Y1, _height - 1));
        _dirty = (int.MaxValue, int.MaxValue, int.MinValue, int.MinValue);
        if (_vector is null || x0 > x1 || y0 > y1)
        {
            return;
        }

        // Only the pixels something covers: a shape's box often reaches past what it drew.
        var (left, top, right, bottom) = (int.MaxValue, int.MaxValue, -1, -1);
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                if (_alpha[(long)y * _width + x] != 0)
                {
                    (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
                }
            }
        }

        Spend((long)(x1 - x0 + 1) * (y1 - y0 + 1));
        if (right >= 0)
        {
            var (width, height) = (right - left + 1, bottom - top + 1);
            var rgba = new byte[(long)width * height * 4];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var pixel = (long)(top + y) * _width + left + x;
                    var at = ((long)y * width + x) * 4;
                    (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]) = (_pixels[pixel * 3], _pixels[pixel * 3 + 1], _pixels[pixel * 3 + 2], _alpha[pixel]);
                }
            }

            _vector.Pixels(left, top, width, height, rgba);
        }

        for (var y = y0; y <= y1; y++)
        {
            var row = (long)y * _width;
            Array.Fill(_pixels, (byte)255, (int)((row + x0) * 3), (x1 - x0 + 1) * 3);
            Array.Clear(_alpha, (int)(row + x0), x1 - x0 + 1);
        }
    }

    /// <summary>In vector mode, hands what is left drawn as pixels to the XPS page.</summary>
    public void Finish() => Flush();

    private void Spend(long units)
    {
        var root = _root;

        // The XPS markup a page writes counts as work too, a unit a character, and is bounded.
        if (root._vector is { } vector && vector.Length > root._markup)
        {
            units += vector.Length - root._markup;
            root._markup = vector.Length;
            if (vector.Length > MaxMarkup && !root._stopped)
            {
                root._stopped = true;
                _warn("PDF raster: the page's XPS markup exceeds 64 million characters; the rest is left out.");
            }
        }

        root._work += units;
        if (root._work > MaxWork && !root._stopped)
        {
            root._stopped = true;
            _warn("PDF raster: the page draws more than the work limit allows; the rest is left out.");
        }

        _stopped = root._stopped;
    }

    private void Rasterize(bool evenOdd, Action<int, int, int, float[]> row)
    {
        if (!_stopped)
        {
            Spend(_raster.Fill(evenOdd, row, MaxWork - _root._work));
        }
    }

    private void DrawXObject(PdfValue? value, PdfDictionary? resources, int depth)
    {
        if (_file.GetStream(value) is not { } stream)
        {
            return;
        }

        switch (_file.Name(stream.Dictionary.Get("Subtype")))
        {
            case "Form":
                var saved = _state;
                _state = saved.Clone();
                if (!DrawGroup(stream, resources, depth))
                {
                    DrawForm(stream, resources, depth);
                }

                _state = saved;
                break;
            case "Image":
                DrawImageXObject(stream, resources);
                break;
        }
    }

    /// <summary>A form XObject: its matrix, clipped to its box, with its own resources (or the caller's).</summary>
    /// <remarks>A group's form is not clipped to its box: its buffer is the box's pixels (poppler clips the page, not the group).</remarks>
    private void DrawForm(PdfStreamValue form, PdfDictionary? resources, int depth, bool clipToBox = true)
    {
        if (depth >= MaxFormDepth)
        {
            _warn("PDF raster: forms nested more than 16 deep are left out.");
            return;
        }

        ReaderGuard.EnsureStack();
        _state.Ctm = _state.Ctm.After(Matrix(form.Dictionary.Get("Matrix")) ?? Affine.Identity);
        _state.PatternBase = _state.Ctm;
        var outerPath = _path;
        var outerClip = _pendingClip;
        _path = new RasterPath();
        _pendingClip = null;
        if (clipToBox && Numbers(form.Dictionary.Get("BBox"), 4) is { } box)
        {
            _path.Rectangle(box[0], box[1], box[2] - box[0], box[3] - box[1]);
            _pendingClip = false;
            EndPath();
        }

        // A form costs what decoding and setting it up takes, about ten thousand pixels' worth.
        var content = _file.DecodeStream(form);
        Spend(10_000 + content.Length);
        Execute(content, _file.Dictionary(form.Dictionary.Get("Resources")) ?? resources, depth + 1);
        _path = outerPath;
        _pendingClip = outerClip;
    }

    private void SetDash(PdfArray array, double phase)
    {
        var values = array.Items.Select(_file.Number).ToArray();

        // A pattern that cannot be drawn (negative, all zero, too long) draws a solid line, as viewers do.
        if (values.Length > 64 || values.Any(value => value is not { } number || !double.IsFinite(number) || number < 0) || values.All(value => value == 0))
        {
            _state.Dashes = [];
            return;
        }

        var dashes = values.Select(value => value!.Value).ToArray();
        _state.Dashes = dashes.Length % 2 == 1 ? [.. dashes, .. dashes] : dashes;
        _state.DashPhase = double.IsFinite(phase) ? phase : 0;
    }

    private void ApplyExtGState(PdfValue? value, PdfDictionary? resources, int depth)
    {
        if (_file.Dictionary(value) is not { } state)
        {
            return;
        }

        if (_file.Number(state.Get("LW")) is { } width && double.IsFinite(width))
        {
            _state.LineWidth = Math.Abs(width);
        }

        if (_file.Integer(state.Get("LC")) is { } cap)
        {
            _state.Cap = (int)Math.Clamp(cap, 0, 2);
        }

        if (_file.Integer(state.Get("LJ")) is { } join)
        {
            _state.Join = (int)Math.Clamp(join, 0, 2);
        }

        if (_file.Number(state.Get("ML")) is { } miter && double.IsFinite(miter))
        {
            _state.MiterLimit = Math.Max(1, miter);
        }

        if (_file.Array(state.Get("D")) is { Items.Count: 2 } dash && _file.Array(dash.Items[0]) is { } pattern)
        {
            SetDash(pattern, _file.Number(dash.Items[1]) ?? 0);
        }

        if (_file.Number(state.Get("CA")) is { } strokeAlpha && double.IsFinite(strokeAlpha))
        {
            _state.StrokeAlpha = Math.Clamp(strokeAlpha, 0, 1);
        }

        if (_file.Number(state.Get("ca")) is { } fillAlpha && double.IsFinite(fillAlpha))
        {
            _state.FillAlpha = Math.Clamp(fillAlpha, 0, 1);
        }

        if (BlendMode(state.Get("BM")) is { } blend)
        {
            _state.Blend = blend;
            if (blend != 0 && _vector is not null)
            {
                _warn("PDF raster: what a blend mode paints is drawn as an image that does not blend with what lies under it.");
            }
        }

        if (state.Get("SMask") is { } softMask)
        {
            SetSoftMask(softMask, resources, depth);
        }
    }

    private void SetColor(bool fill, ColorSpace space, double[]? values)
    {
        // A pattern space set anew (or a colour without a pattern) paints nothing until a pattern is named.
        var color = values is null || space.Kind == "Pattern" ? ((double, double, double)?)null : ToRgb(space, values);
        if (fill)
        {
            (_state.FillSpace, _state.FillColor, _state.FillPattern, _state.FillPatternColor) = (space, color, null, null);
        }
        else
        {
            (_state.StrokeSpace, _state.StrokeColor, _state.StrokePattern, _state.StrokePatternColor) = (space, color, null, null);
        }
    }

    private (double R, double G, double B) ToRgb(ColorSpace space, double[] values, bool warn = true)
    {
        double V(int index) => index < values.Length ? Math.Clamp(values[index], 0, 1) : 0;
        double Raw(int index) => index < values.Length && double.IsFinite(values[index]) ? values[index] : 0;
        switch (space.Kind)
        {
            case "Gray":
                return (V(0), V(0), V(0));
            case "RGB":
                return (V(0), V(1), V(2));
            case "CMYK":
                return CmykToRgb(Math.Clamp(V(0), 0, 1), Math.Clamp(V(1), 0, 1), Math.Clamp(V(2), 0, 1), Math.Clamp(V(3), 0, 1));
            case "Indexed" when space.Base is { } baseSpace && space.Lookup is { } lookup:
                var entry = (int)Math.Clamp(Math.Round(values.Length > 0 && double.IsFinite(values[0]) ? values[0] : 0), 0, space.High);
                // The table's bytes over the base's default ranges (Lab's L* 0 to 100, a* and b* their ranges), as poppler maps them.
                var components = new double[baseSpace.Components];
                for (var index = 0; index < components.Length; index++)
                {
                    var at = entry * baseSpace.Components + index;
                    var (low, range) = DefaultRange(baseSpace, index);
                    components[index] = low + (at < lookup.Length ? lookup[at] / 255.0 : 0) * range;
                }

                return ToRgb(baseSpace, components, warn);
            case "Lab" when space.Calibration is { } lab:
                // L*a*b* to XYZ, by the white point, as poppler's GfxLabColorSpace (the values not clamped).
                double Cie(double value) => value >= 6.0 / 29.0 ? value * value * value : 108.0 / 841.0 * (value - 4.0 / 29.0);
                var t1 = (Fixed(Raw(0)) + 16) / 116;
                return CieToRgb(Cie(t1 + Fixed(Raw(1)) / 500) * lab[0], Cie(t1) * lab[1], Cie(t1 - Fixed(Raw(2)) / 200) * lab[2], lab);
            case "CalGray" when space.Calibration is { } gray:
                var level = Math.Pow(Fixed(V(0)), gray[3]);
                return CieToRgb(gray[0] * level, gray[1] * level, gray[2] * level, gray);
            case "CalRGB" when space.Calibration is { } cal:
                var (a, b, c) = (Math.Pow(Fixed(V(0)), cal[3]), Math.Pow(Fixed(V(1)), cal[4]), Math.Pow(Fixed(V(2)), cal[5]));
                return CieToRgb(cal[6] * a + cal[9] * b + cal[12] * c, cal[7] * a + cal[10] * b + cal[13] * c, cal[8] * a + cal[11] * b + cal[14] * c, cal);
            case "Spot" when space.Function is { } tint && space.Base is { } alternate:
                // The tint transform gives the colour in the alternate space, as viewers show spot colours.
                Span<double> output = stackalloc double[Math.Max(tint.Outputs, alternate.Components)];
                tint.Evaluate(values, output);
                return ToRgb(alternate, output[..Math.Max(tint.Outputs, alternate.Components)].ToArray(), warn);
            default:
                // Spot colours whose tint transform cannot be read: the more ink, the darker.
                if (warn)
                {
                    _warn("PDF raster: spot colours are drawn grey.");
                }

                var ink = values.Where(double.IsFinite).Select(value => Math.Clamp(value, 0, 1)).DefaultIfEmpty(0).Max();
                return (1 - ink, 1 - ink, 1 - ink);
        }
    }

    /// <summary>A component's default range: Lab's L* from 0 to 100 and a* and b* over their ranges, others 0 to 1.</summary>
    private static (double Low, double Range) DefaultRange(ColorSpace space, int component) => space.Kind == "Lab" && space.Calibration is { } lab
        ? component switch { 0 => (0, 100), 1 => (lab[3], lab[4] - lab[3]), _ => (lab[5], lab[6] - lab[5]) }
        : (0, 1);

    /// <summary>A CalRGB matrix, its identity's entries where it gives none.</summary>
    private static double[] MatrixOrIdentity(double[] matrix) => [.. matrix.Select((value, index) => double.IsNaN(value) ? index % 4 == 0 ? 1 : 0 : value)];

    /// <summary>Lab's ranges of a* and b*, -100 to 100 where they are not given.</summary>
    private static double[] RangeOrDefault(double[] range) => [.. range.Select((value, index) => double.IsNaN(value) ? index % 2 == 0 ? -100 : 100 : value)];

    /// <summary>Lab's default a* or b*: 0, or the end of the range nearest to it.</summary>
    private static double LabDefault(double min, double max) => min > 0 ? Fixed(min) : max < 0 ? Fixed(max) : 0;

    /// <summary>A colour value as poppler holds it: 16.16 fixed point, cut towards zero (and kept within its range).</summary>
    private static double Fixed(double value) => (int)(Math.Clamp(double.IsNaN(value) ? 0 : value, -32767, 32767) * 65536) / 65536.0;

    /// <summary>
    /// XYZ relative to a white point to sRGB as poppler converts CIE-based colours without a colour management profile:
    /// Bradford-adapted to D65 (unless the white point is D65), its XYZ-to-sRGB matrix, clipped, then the sRGB curve.
    /// </summary>
    private static (double R, double G, double B) CieToRgb(double x, double y, double z, double[] white)
    {
        var (wx, wy, wz) = (white[0], white[1], white[2]);
        if (wx != 0.9505 || wy != 1.0 || wz != 1.0890)
        {
            var rho = (0.8951000 * x + 0.2664000 * y - 0.1614000 * z) / (0.8951000 * wx + 0.2664000 * wy - 0.1614000 * wz);
            var gamma = (-0.7502000 * x + 1.7135000 * y + 0.0367000 * z) / (-0.7502000 * wx + 1.7135000 * wy + 0.0367000 * wz);
            var beta = (0.0389000 * x - 0.0685000 * y + 1.0296000 * z) / (0.0389000 * wx - 0.0685000 * wy + 1.0296000 * wz);
            x = 0.92918329 * rho - 0.15299782 * gamma + 0.17428453 * beta;
            y = 0.40698452 * rho + 0.53931108 * gamma + 0.05370440 * beta;
            z = -0.00802913 * rho + 0.04166125 * gamma + 1.05519788 * beta;
        }

        static double Curve(double value)
        {
            value = double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
            return value <= 0.03928 / 12.92321 ? value * 12.92321 : 1.055 * Math.Pow(value, 1.0 / 2.4) - 0.055;
        }

        return (Curve(3.240449 * x - 1.537136 * y - 0.498531 * z), Curve(-0.969265 * x + 1.876011 * y + 0.041556 * z), Curve(0.055643 * x - 0.204026 * y + 1.057229 * z));
    }

    private ColorSpace Space(string name, PdfDictionary? resources, int depth = 0)
        => name switch
        {
            "DeviceGray" or "G" or "CalGray" => ColorSpace.Gray,
            "DeviceRGB" or "RGB" or "CalRGB" => ColorSpace.Rgb,
            "DeviceCMYK" or "CMYK" => ColorSpace.Cmyk,
            "Pattern" => ColorSpace.Pattern,
            _ => Resource(resources, "ColorSpace", name) is { } value ? Space(value, resources, depth) : ColorSpace.Gray,
        };

    private ColorSpace Space(PdfValue value, PdfDictionary? resources, int depth)
    {
        if (depth > 4)
        {
            return ColorSpace.Gray;
        }

        if (_file.Resolve(value) is PdfName name)
        {
            return Space(name.Name, null, depth + 1);
        }

        if (_file.Array(value) is not { Items.Count: > 0 } array || _file.Name(array.Items[0]) is not { } family)
        {
            return ColorSpace.Gray;
        }

        switch (family)
        {
            case "ICCBased" when array.Items.Count > 1 && _file.GetStream(array.Items[1]) is { } profile:
                return (_file.Integer(profile.Dictionary.Get("N")) ?? 3) switch { 1 => ColorSpace.Gray, 4 => ColorSpace.Cmyk, _ => ColorSpace.Rgb };
            case "CalRGB" or "CalGray" or "Lab":
                // CIE-based spaces: the parameters poppler reads, its defaults where they are missing.
                var parameters = array.Items.Count > 1 ? _file.Dictionary(array.Items[1]) : null;
                double[] Numbers(string key, int count, double fallback)
                {
                    var items = _file.Array(parameters?.Get(key))?.Items;
                    var result = new double[count];
                    for (var index = 0; index < count; index++)
                    {
                        result[index] = items is { } list && list.Count == count && _file.Number(list[index]) is { } number && double.IsFinite(number) ? number : fallback;
                    }

                    return result;
                }

                var white = Numbers("WhitePoint", 3, 1);
                return family switch
                {
                    "CalGray" => new ColorSpace("CalGray", 1, Calibration: [.. white, _file.Number(parameters?.Get("Gamma")) is { } gamma && double.IsFinite(gamma) ? gamma : 1]),
                    "CalRGB" => new ColorSpace("CalRGB", 3, Calibration: [.. white, .. Numbers("Gamma", 3, 1), .. MatrixOrIdentity(Numbers("Matrix", 9, double.NaN))]),
                    _ => new ColorSpace("Lab", 3, Calibration: [.. white, .. RangeOrDefault(Numbers("Range", 4, double.NaN))]),
                };
            case "Pattern":
                return array.Items.Count > 1 ? ColorSpace.Pattern with { Base = Space(array.Items[1], resources, depth + 1) } : ColorSpace.Pattern;
            case "Indexed" or "I" when array.Items.Count >= 4:
                var baseSpace = Space(array.Items[1], resources, depth + 1);
                var high = (int)Math.Clamp(_file.Integer(array.Items[2]) ?? 0, 0, 255);
                var lookup = _file.Resolve(array.Items[3]) switch
                {
                    PdfString text => text.Bytes,
                    PdfStreamValue stream => Decoded(stream),
                    _ => [],
                };
                return new ColorSpace("Indexed", 1, baseSpace, high, lookup);
            case "Separation" or "DeviceN" when array.Items.Count >= 4:
                // Read once a page: a tint transform may be a large sampled function.
                if (_spaces.TryGetValue(array, out var known))
                {
                    return known;
                }

                var names = family == "Separation" ? [array.Items[1]] : _file.Array(array.Items[1])?.Items ?? [];
                var count = Math.Clamp(names.Count, 1, 32);
                var alternate = Space(array.Items[2], resources, depth + 1);
                var tint = PdfFunction.Read(_file, array.Items[3], Spend, _root._functions);
                var spot = new ColorSpace("Spot", count, alternate, Function: tint is { } f && f.Inputs == count ? f : null,
                    NonMarking: names.Count > 0 && names.All(name => _file.Name(name) == "None"));
                // Only a space read in full is kept (deeper ones may have been cut short by the nesting limit).
                if (depth == 0)
                {
                    _spaces[array] = spot;
                }

                return spot;
            case "Separation":
                return new ColorSpace("Spot", 1);
            case "DeviceN" when array.Items.Count > 1:
                return new ColorSpace("Spot", Math.Clamp(_file.Array(array.Items[1])?.Items.Count ?? 1, 1, 32));
            default:
                return Space(family, null, depth + 1);
        }
    }

    private byte[] Decoded(PdfStreamValue stream)
    {
        var data = _file.DecodeStream(stream);
        Spend(data.Length);
        return data;
    }

    private PdfValue? Resource(PdfDictionary? resources, string category, string name)
        => _file.Dictionary(resources?.Get(category))?.Get(name);

    private double[]? Numbers(PdfValue? value, int count)
    {
        if (_file.Array(value) is not { } array || array.Items.Count != count)
        {
            return null;
        }

        var numbers = new double[count];
        for (var index = 0; index < count; index++)
        {
            if (_file.Number(array.Items[index]) is not { } number || !double.IsFinite(number))
            {
                return null;
            }

            numbers[index] = number;
        }

        return numbers;
    }

    private Affine? Matrix(PdfValue? value)
        => Numbers(value, 6) is { } m ? new Affine(m[0], m[1], m[2], m[3], m[4], m[5]) : null;

    private static bool Invertible(Affine m)
    {
        var determinant = m.A * m.D - m.B * m.C;
        return double.IsFinite(determinant) && Math.Abs(determinant) > 1e-12 && double.IsFinite(m.E) && double.IsFinite(m.F);
    }

    /// <summary>The rectangle a closed polygon of four corners with axis-aligned sides covers, or null.</summary>
    private static (double X0, double Y0, double X1, double Y1)? Rectangle(List<(double X, double Y)> points)
    {
        if (points.Count is < 4 or > 5 || (points.Count == 5 && points[4] != points[0]))
        {
            return null;
        }

        // The sides run across and down in turn (a shape like 0 0, 10 0, 0 0, 0 10 encloses nothing).
        for (var index = 0; index < 4; index++)
        {
            var (a, b) = (points[index], points[(index + 1) % 4]);
            var across = Math.Abs(a.Y - b.Y) <= 1e-6 && Math.Abs(a.X - b.X) > 1e-6;
            var down = Math.Abs(a.X - b.X) <= 1e-6 && Math.Abs(a.Y - b.Y) > 1e-6;
            var wantAcross = (index % 2 == 0) == (Math.Abs(points[0].Y - points[1].Y) <= 1e-6);
            if (!(wantAcross ? across : down))
            {
                return null;
            }
        }

        var xs = points.Take(4).Select(point => point.X).ToArray();
        var ys = points.Take(4).Select(point => point.Y).ToArray();
        return (xs.Min(), ys.Min(), xs.Max(), ys.Max());
    }

    /// <summary>How much of the pixel <paramref name="at"/> (0 to 1) lies between <paramref name="from"/> and <paramref name="to"/>.</summary>
    private static double Overlap(int at, double from, double to) => Math.Clamp(Math.Min(at + 1, to) - Math.Max(at, from), 0, 1);

    /// <summary>
    /// CMYK to RGB as xpdf and poppler convert device CMYK without a colour profile: the RGB of each of the sixteen
    /// ink combinations (a press's cyan is 0/173/239, its black 35/31/32), weighted by how much of each the colour has.
    /// </summary>
    private static (double R, double G, double B) CmykToRgb(double c, double m, double y, double k)
    {
        var (c1, m1, y1, k1) = (1 - c, 1 - m, 1 - y, 1 - k);
        var x = c1 * m1 * y1 * k1;
        double r = x, g = x, b = x;
        x = c1 * m1 * y1 * k;
        r += 0.1373 * x;
        g += 0.1216 * x;
        b += 0.1255 * x;
        x = c1 * m1 * y * k1;
        r += x;
        g += 0.9490 * x;
        x = c1 * m1 * y * k;
        r += 0.1098 * x;
        g += 0.1020 * x;
        x = c1 * m * y1 * k1;
        r += 0.9255 * x;
        b += 0.5490 * x;
        x = c1 * m * y1 * k;
        r += 0.1412 * x;
        x = c1 * m * y * k1;
        r += 0.9294 * x;
        g += 0.1098 * x;
        b += 0.1412 * x;
        x = c1 * m * y * k;
        r += 0.1333 * x;
        x = c * m1 * y1 * k1;
        g += 0.6784 * x;
        b += 0.9373 * x;
        x = c * m1 * y1 * k;
        g += 0.0588 * x;
        b += 0.1412 * x;
        x = c * m1 * y * k1;
        g += 0.6510 * x;
        b += 0.3137 * x;
        x = c * m1 * y * k;
        g += 0.0745 * x;
        x = c * m * y1 * k1;
        r += 0.1804 * x;
        g += 0.1922 * x;
        b += 0.5725 * x;
        x = c * m * y1 * k;
        b += 0.0078 * x;
        x = c * m * y * k1;
        r += 0.2118 * x;
        g += 0.2119 * x;
        b += 0.2235 * x;
        return (r, g, b);
    }

    /// <summary>A colour component as poppler quantizes it: to 16.16 fixed point (truncated), then to a byte (rounded).</summary>
    private static float Channel(double value)
    {
        var fixedPoint = (int)(Math.Clamp(value, 0, 1) * 65536);
        return ((fixedPoint << 8) - fixedPoint + 0x8000) >> 16;
    }

}
