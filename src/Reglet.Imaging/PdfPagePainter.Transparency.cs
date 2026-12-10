namespace Reglet;

/// <summary>
/// Transparency (ADR-0053 phase 7c, third step): blend modes, soft masks in the graphics state and transparency groups,
/// as poppler's Splash composes them (its pipe, blend functions, <c>beginTransparencyGroup</c>, <c>setSoftMask</c> and
/// <c>composite</c>): a group is drawn into a buffer of its box's pixels, unclipped within it, then laid onto the page
/// through the clip, its opacity, blend mode and soft mask; a soft mask is the luminosity or alpha of its group.
/// </summary>
internal sealed partial class PdfPagePainter
{
    /// <summary>The blend modes by number (ISO 32000-1, 11.3.5); 0 is Normal.</summary>
    private static readonly string[] BlendModes =
    [
        "Normal", "Multiply", "Screen", "Overlay", "Darken", "Lighten", "ColorDodge", "ColorBurn", "HardLight", "SoftLight",
        "Difference", "Exclusion", "Hue", "Saturation", "Color", "Luminosity",
    ];

    /// <summary>The pixels the buffer being drawn into covers: the page, or a group's box.</summary>
    private int _left;
    private int _top;
    private int _stride;
    private int _rows;

    /// <summary>
    /// Whether hairlines are set on pixel centres (stroke adjustment): poppler does so on the page only; groups, soft
    /// masks and pattern tiles are drawn by a Splash of their own without it.
    /// </summary>
    private bool _strokeAdjust = true;

    /// <summary>Within a non-isolated group, the alpha of what lies under it (Splash's alpha0).</summary>
    private byte[]? _alpha0;

    /// <summary>
    /// Within a knockout group, the buffer the group is drawn over: each element replaces what the group drew before it
    /// by its shape, and blends with this backdrop (Splash's <c>groupBackBitmap</c>).
    /// </summary>
    private Backdrop? _knockout;

    /// <summary>A buffer's colours by page coordinates.</summary>
    private sealed record Backdrop(byte[] Pixels, int Left, int Top, int Stride);

    /// <summary>Isolated soft masks made on this page, by their dictionary, with the state their group inherited (16 each at most).</summary>
    private readonly Dictionary<PdfDictionary, List<(GraphicsState State, PdfDictionary? Resources, StateMask Mask)>> _softMasks = new(ReferenceEqualityComparer.Instance);

    /// <summary>Blend mode arrays read on this page, by their object.</summary>
    private readonly Dictionary<PdfArray, int?> _blendArrays = new(ReferenceEqualityComparer.Instance);

    /// <summary>A soft mask of the graphics state over the page: its values within a box, <paramref name="Fill"/> outside it.</summary>
    private sealed record StateMask(int Left, int Top, int Width, int Height, byte[] Data, byte Fill)
    {
        public int At(int x, int y)
            => x >= Left && x < Left + Width && y >= Top && y < Top + Height ? Data[(long)(y - Top) * Width + (x - Left)] : Fill;
    }

    /// <summary>A blend mode as poppler reads it: a known name, or the first known name of an array (else Normal).</summary>
    private int? BlendMode(PdfValue? value)
    {
        switch (_file.Resolve(value))
        {
            case PdfName name:
                return name.Name == "Compatible" ? 0 : Array.IndexOf(BlendModes, name.Name) is var index and >= 0 ? index : null;
            case PdfArray array:
                // An array is read once a page (it may hold many names).
                if (!_blendArrays.TryGetValue(array, out var known))
                {
                    Spend(array.Items.Count);
                    known = 0;
                    foreach (var item in array.Items)
                    {
                        if (_file.Resolve(item) is not PdfName entry)
                        {
                            known = null;
                            break;
                        }

                        if (entry.Name == "Compatible" || Array.IndexOf(BlendModes, entry.Name) >= 0)
                        {
                            known = Math.Max(0, Array.IndexOf(BlendModes, entry.Name));
                            break;
                        }
                    }

                    _blendArrays[array] = known;
                }

                return known;
            default:
                return null;
        }
    }

    /// <summary>
    /// Splash's general pipe for one pixel, the source alpha final (soft mask applied): the blend mode against what is
    /// there, and within a non-isolated group the alpha of what lies under the group (alphaI and alphaIm1).
    /// </summary>
    private void PutGeneral(long pixel, int aSrc, int red, int green, int blue, int shape, int x, int y)
    {
        if (_vector is not null)
        {
            Mark(x, y);
        }

        var at = pixel * 3;
        var (dr, dg, db) = ((int)_pixels[at], (int)_pixels[at + 1], (int)_pixels[at + 2]);
        var (kr, kg, kb) = (dr, dg, db);
        int aDest = _alpha[pixel];
        int aResult, alphaI, alphaIm1;
        if (_knockout is { } back)
        {
            // Knockout: what the group drew here gives way by the element's shape; blending is against the backdrop.
            aResult = Math.Min(255, aSrc + Div255(aDest * (255 - shape)));
            var from = ((long)(y - back.Top) * back.Stride + (x - back.Left)) * 3;
            (kr, kg, kb) = (back.Pixels[from], back.Pixels[from + 1], back.Pixels[from + 2]);
            if (_alpha0 is { } under)
            {
                int alpha0 = under[pixel];
                (alphaI, alphaIm1) = (aResult + alpha0 - Div255(aResult * alpha0), alpha0);
            }
            else
            {
                (alphaI, alphaIm1) = (aResult, 0);
            }
        }
        else if (_alpha0 is { } under)
        {
            aResult = aSrc + aDest - Div255(aSrc * aDest);
            int alpha0 = under[pixel];
            alphaI = aResult + alpha0 - Div255(aResult * alpha0);
            alphaIm1 = alpha0 + aDest - Div255(alpha0 * aDest);
        }
        else
        {
            aResult = aSrc + aDest - Div255(aSrc * aDest);
            (alphaI, alphaIm1) = (aResult, aDest);
        }

        if (alphaI == 0)
        {
            (_pixels[at], _pixels[at + 1], _pixels[at + 2]) = (0, 0, 0);
        }
        else if (_state.Blend == 0)
        {
            _pixels[at] = (byte)(((alphaI - aSrc) * dr + aSrc * red) / alphaI);
            _pixels[at + 1] = (byte)(((alphaI - aSrc) * dg + aSrc * green) / alphaI);
            _pixels[at + 2] = (byte)(((alphaI - aSrc) * db + aSrc * blue) / alphaI);
        }
        else
        {
            var (br, bg, bb) = Blend(_state.Blend, red, green, blue, kr, kg, kb);
            _pixels[at] = (byte)(((alphaI - aSrc) * dr + aSrc * ((255 - alphaIm1) * red + alphaIm1 * br) / 255) / alphaI);
            _pixels[at + 1] = (byte)(((alphaI - aSrc) * dg + aSrc * ((255 - alphaIm1) * green + alphaIm1 * bg) / 255) / alphaI);
            _pixels[at + 2] = (byte)(((alphaI - aSrc) * db + aSrc * ((255 - alphaIm1) * blue + alphaIm1 * bb) / 255) / alphaI);
        }

        _alpha[pixel] = (byte)aResult;
    }

    /// <summary>A blend mode's colour of a source over a destination, as poppler's <c>splashOutBlend</c> functions compute it.</summary>
    private static (int R, int G, int B) Blend(int mode, int sr, int sg, int sb, int dr, int dg, int db)
    {
        switch (mode)
        {
            case 12:
            {
                var (r, g, b) = SetSaturation(sr, sg, sb, Saturation(dr, dg, db));
                return SetLuminosity(r, g, b, Luminosity(dr, dg, db));
            }

            case 13:
            {
                var (r, g, b) = SetSaturation(dr, dg, db, Saturation(sr, sg, sb));
                return SetLuminosity(r, g, b, Luminosity(dr, dg, db));
            }

            case 14:
                return SetLuminosity(sr, sg, sb, Luminosity(dr, dg, db));
            case 15:
                return SetLuminosity(dr, dg, db, Luminosity(sr, sg, sb));
            default:
                return (Separable(mode, sr, dr), Separable(mode, sg, dg), Separable(mode, sb, db));
        }
    }

    private static int Separable(int mode, int src, int dest)
    {
        switch (mode)
        {
            case 1: return dest * src / 255;
            case 2: return dest + src - dest * src / 255;
            case 3: return dest < 0x80 ? src * 2 * dest / 255 : 255 - 2 * ((255 - src) * (255 - dest)) / 255;
            case 4: return Math.Min(dest, src);
            case 5: return Math.Max(dest, src);
            case 6: return src == 255 ? 255 : Math.Min(dest * 255 / (255 - src), 255);
            case 7:
                if (src == 0)
                {
                    return 0;
                }

                var burn = (255 - dest) * 255 / src;
                return burn <= 255 ? 255 - burn : 0;
            case 8: return src < 0x80 ? dest * 2 * src / 255 : 255 - 2 * ((255 - dest) * (255 - src)) / 255;
            case 9:
                if (src < 0x80)
                {
                    return dest - (255 - 2 * src) * dest * (255 - dest) / (255 * 255);
                }

                var x = dest < 0x40 ? ((16 * dest - 12 * 255) * dest / 255 + 4 * 255) * dest / 255 : (int)Math.Sqrt(255.0 * dest);
                return dest + (2 * src - 255) * (x - dest) / 255;
            case 10: return Math.Abs(dest - src);
            case 11: return dest + src - 2 * dest * src / 255;
            default: return src;
        }
    }

    private static int Luminosity(int r, int g, int b) => (r * 77 + g * 151 + b * 28 + 0x80) >> 8;

    private static int Saturation(int r, int g, int b) => Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));

    private static (int, int, int) SetLuminosity(int r, int g, int b, int luminosity)
    {
        var d = luminosity - Luminosity(r, g, b);
        (r, g, b) = (r + d, g + d, b + d);
        var lum = Luminosity(r, g, b);
        var (min, max) = (Math.Min(r, Math.Min(g, b)), Math.Max(r, Math.Max(g, b)));
        if (min < 0)
        {
            int Clip(int c) => Math.Clamp(lum + (c - lum) * lum / (lum - min), 0, 255);
            return (Clip(r), Clip(g), Clip(b));
        }

        if (max > 255)
        {
            int Clip(int c) => Math.Clamp(lum + (c - lum) * (255 - lum) / (max - lum), 0, 255);
            return (Clip(r), Clip(g), Clip(b));
        }

        return (r, g, b);
    }

    /// <summary>poppler's <c>setSat</c>: the smallest component 0, the largest the saturation, the middle scaled (ties as it sorts them).</summary>
    private static (int, int, int) SetSaturation(int r, int g, int b, int saturation)
    {
        Span<int> result = [0, 0, 0];
        int min, mid, max, minAt, midAt, maxAt;
        (min, minAt, mid, midAt) = r < g ? (r, 0, g, 1) : (g, 1, r, 0);
        if (b > mid)
        {
            (max, maxAt) = (b, 2);
        }
        else if (b > min)
        {
            (max, maxAt, mid, midAt) = (mid, midAt, b, 2);
        }
        else
        {
            (max, maxAt, mid, midAt, min, minAt) = (mid, midAt, min, minAt, b, 2);
        }

        if (max > min)
        {
            result[midAt] = Math.Clamp((mid - min) * saturation / (max - min), 0, 255);
            result[maxAt] = Math.Clamp(saturation, 0, 255);
        }
        else
        {
            result[midAt] = result[maxAt] = 0;
        }

        result[minAt] = 0;
        return (result[0], result[1], result[2]);
    }

    /// <summary>Whether a form's transparency group needs a buffer of its own, as poppler decides (<c>checkTransparencyGroup</c>).</summary>
    private bool NeedsGroup(PdfDictionary group, PdfDictionary? resources)
    {
        if (_file.Resolve(group.Get("I")) is PdfBoolean { Value: true } || _file.Resolve(group.Get("K")) is PdfBoolean { Value: true }
            || _state.FillAlpha != 1 || _state.StrokeAlpha != 1 || _state.Blend != 0 || _state.SoftMask is not null)
        {
            return true;
        }

        if (_file.Dictionary(resources?.Get("ExtGState")) is not { } states)
        {
            return false;
        }

        foreach (var (_, value) in states.Entries)
        {
            Spend(1);
            if (_file.Dictionary(value) is not { } state)
            {
                continue;
            }

            if (BlendMode(state.Get("BM")) is > 0
                || _file.Number(state.Get("ca")) is { } fill && Math.Clamp(fill, 0, 1) != 1
                || _file.Number(state.Get("CA")) is { } stroke && Math.Clamp(stroke, 0, 1) != 1
                || _file.Resolve(state.Get("AIS")) is PdfBoolean { Value: true }
                || state.Get("SMask") is { } mask && _file.Name(mask) != "None")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The pixels a group's box covers within the buffer being drawn into (the page, or an enclosing group's box), as
    /// poppler's <c>beginTransparencyGroup</c> rounds and clamps them.
    /// </summary>
    private (int X, int Y, int Width, int Height) GroupBox(Affine ctm, double[] box)
    {
        var corners = new[] { ctm.Apply(box[0], box[1]), ctm.Apply(box[0], box[3]), ctm.Apply(box[2], box[1]), ctm.Apply(box[2], box[3]) };
        var (xMin, xMax) = (corners.Min(point => point.X), corners.Max(point => point.X));
        var (yMin, yMax) = (corners.Min(point => point.Y), corners.Max(point => point.Y));
        var x = (int)Math.Clamp(Math.Floor(double.IsNaN(xMin) ? 0 : Math.Clamp(xMin, -1e9, 1e9)), _left, _left + _stride - 1);
        var y = (int)Math.Clamp(Math.Floor(double.IsNaN(yMin) ? 0 : Math.Clamp(yMin, -1e9, 1e9)), _top, _top + _rows - 1);
        var width = (int)Math.Clamp(Math.Ceiling(double.IsNaN(xMax) ? 0 : Math.Clamp(xMax, -1e9, 1e9)) - (x - 1), 1, _left + _stride - x);
        var height = (int)Math.Clamp(Math.Ceiling(double.IsNaN(yMax) ? 0 : Math.Clamp(yMax, -1e9, 1e9)) - (y - 1), 1, _top + _rows - y);
        return (x, y, width, height);
    }

    /// <summary>The buffer being drawn into, to put back after a group.</summary>
    private readonly record struct Surface(byte[] Pixels, byte[] Alpha, byte[]? Alpha0, Backdrop? Knockout, int Left, int Top, int Stride, int Rows);

    /// <summary>
    /// Starts a group's buffer over <paramref name="area"/>: transparent for an isolated group, else the colours under
    /// it with no alpha of its own (and what lies under kept as alpha0). Null when the page's memory limit is reached.
    /// </summary>
    private Surface? BeginGroup((int X, int Y, int Width, int Height) area, bool isolated, bool knockout)
    {
        var count = (long)area.Width * area.Height;
        var bytes = count * (isolated ? 4 : 5);
        if (_root._maskBytes + bytes > MaxMaskBytes)
        {
            _warn("PDF raster: transparency past the page's memory limit is drawn without its group.");
            return null;
        }

        _root._maskBytes += bytes;
        // Everything drawn in a knockout group takes the general pipe; its buffer's pixels once more stand for that (roughly:
        // the cost falls on each pixel drawn, as for non-isolated groups).
        Spend(knockout ? 2 * count : count);
        var outer = new Surface(_pixels, _alpha, _alpha0, _knockout, _left, _top, _stride, _rows);
        var pixels = new byte[count * 3];
        var alpha = new byte[count];
        byte[]? alpha0 = null;
        if (!isolated)
        {
            // Splash's blitTransparent: the colours under the group; within another non-isolated group, its alpha
            // corrected by what lies under that one (blitCorrectedAlpha).
            alpha0 = new byte[count];
            for (var row = 0; row < area.Height; row++)
            {
                var from = (long)(area.Y + row - _top) * _stride + (area.X - _left);
                Array.Copy(_pixels, from * 3, pixels, (long)row * area.Width * 3, area.Width * 3L);
                for (var column = 0; column < area.Width; column++)
                {
                    int under = _alpha[from + column];
                    alpha0[(long)row * area.Width + column] = _alpha0 is null ? (byte)under : (byte)(_alpha0[from + column] + under - Div255(_alpha0[from + column] * under));
                }
            }
        }

        // The buffer under the group stays as it is while the group is drawn, so it serves as the knockout backdrop.
        var back = knockout ? new Backdrop(_pixels, _left, _top, _stride) : null;
        (_pixels, _alpha, _alpha0, _knockout, _left, _top, _stride, _rows) = (pixels, alpha, alpha0, back, area.X, area.Y, area.Width, area.Height);
        _surfaces++;
        return outer;
    }

    private Surface EndGroup(Surface outer, (int X, int Y, int Width, int Height) area, bool isolated)
    {
        var group = new Surface(_pixels, _alpha, _alpha0, _knockout, _left, _top, _stride, _rows);
        (_pixels, _alpha, _alpha0, _knockout, _left, _top, _stride, _rows) = (outer.Pixels, outer.Alpha, outer.Alpha0, outer.Knockout, outer.Left, outer.Top, outer.Stride, outer.Rows);
        _root._maskBytes -= (long)area.Width * area.Height * (isolated ? 4 : 5);
        _surfaces--;
        return group;
    }

    /// <summary>
    /// The state a group's content starts in: the caller's colours and text state, but Normal, opaque, without soft
    /// mask, unclipped within the box, and with the line settings a new Splash starts with (poppler copies only the colours).
    /// </summary>
    private void GroupState((int X, int Y, int Width, int Height) area)
    {
        _state.LineWidth = 1;
        (_state.Cap, _state.Join, _state.MiterLimit) = (0, 0, 10);
        (_state.Dashes, _state.DashPhase) = ([], 0);
        _state.Blend = 0;
        _state.FillAlpha = _state.StrokeAlpha = 1;
        _state.SoftMask = null;
        _state.ClipBox = (area.X, area.Y, area.X + area.Width, area.Y + area.Height);
        _state.ClipMask = null;
    }

    /// <summary>A form that is a transparency group needing its own buffer: drawn there, then laid onto the page.</summary>
    private bool DrawGroup(PdfStreamValue form, PdfDictionary? resources, int depth)
    {
        if (_file.Dictionary(form.Dictionary.Get("Group")) is not { } group || _file.Name(group.Get("S")) != "Transparency"
            || Numbers(form.Dictionary.Get("BBox"), 4) is not { } box || depth >= MaxFormDepth
            || !NeedsGroup(group, _file.Dictionary(form.Dictionary.Get("Resources"))))
        {
            return false;
        }

        var isolated = _file.Resolve(group.Get("I")) is PdfBoolean { Value: true };
        var knockout = _file.Resolve(group.Get("K")) is PdfBoolean { Value: true };
        var outerState = _state;
        var area = GroupBox(_state.Ctm.After(Matrix(form.Dictionary.Get("Matrix")) ?? Affine.Identity), box);
        if (BeginGroup(area, isolated, knockout) is not { } outer)
        {
            return false;
        }

        _state = outerState.Clone();
        GroupState(area);
        var adjust = _strokeAdjust;
        _strokeAdjust = false;
        DrawForm(form, resources, depth, clipToBox: false);
        _strokeAdjust = adjust;
        var drawn = EndGroup(outer, area, isolated);
        _state = outerState;
        Composite(drawn, area, !isolated);
        return true;
    }

    /// <summary>
    /// Splash's <c>composite</c>: each pixel of the group the clip lets through, its alpha as shape, with the state's
    /// opacity, soft mask and blend mode; for a non-isolated group the colour under it taken back out first.
    /// </summary>
    private void Composite(Surface group, (int X, int Y, int Width, int Height) area, bool nonIsolated)
    {
        var aInput = (int)Math.Round(_state.FillAlpha * 255, MidpointRounding.AwayFromZero);
        var box = _state.ClipBox;
        var mask = _state.ClipMask;
        var softMask = _state.SoftMask;
        Spend(2L * area.Width * area.Height);
        for (var y = area.Y; y < area.Y + area.Height && !_stopped; y++)
        {
            if (box is { } rowClip && (y + 1 <= rowClip.Y0 || y >= rowClip.Y1))
            {
                continue;
            }

            for (var x = area.X; x < area.X + area.Width; x++)
            {
                if ((box is { } clip && (x + 1 <= clip.X0 || x >= clip.X1)) || (mask is not null && mask.At(x, y) == 0))
                {
                    continue;
                }

                var source = (long)(y - area.Y) * area.Width + (x - area.X);
                int shape = group.Alpha[source];
                if (shape == 0 || x < _left || y < _top || x >= _left + _stride || y >= _top + _rows)
                {
                    continue;
                }

                var pixel = (long)(y - _top) * _stride + (x - _left);
                var (r, g, b) = ((int)group.Pixels[source * 3], (int)group.Pixels[source * 3 + 1], (int)group.Pixels[source * 3 + 2]);
                if (nonIsolated)
                {
                    int aDest = _alpha[pixel];
                    var t = aDest * 255 / shape - aDest;
                    int Correct(int c, int dest) => Math.Clamp(c + (c - dest) * t / 255, 0, 255);
                    (r, g, b) = (Correct(r, _pixels[pixel * 3]), Correct(g, _pixels[pixel * 3 + 1]), Correct(b, _pixels[pixel * 3 + 2]));
                }

                var aSrc = softMask is null ? Div255(aInput * shape) : Div255(Div255(aInput * softMask.At(x, y)) * shape);
                PutGeneral(pixel, aSrc, r, g, b, shape, x, y);
            }
        }
    }

    /// <summary>
    /// An ExtGState's /SMask: its group drawn as poppler's <c>setSoftMask</c> does (the luminosity over the backdrop
    /// colour when the group names its colour space, or the alpha), through the transfer function.
    /// </summary>
    private void SetSoftMask(PdfValue value, PdfDictionary? resources, int depth)
    {
        if (_file.Name(value) == "None")
        {
            _state.SoftMask = null;
            return;
        }

        if (_file.Dictionary(value) is not { } dictionary || _file.GetStream(dictionary.Get("G")) is not { } form
            || _file.Dictionary(form.Dictionary.Get("Group")) is not { } group || Numbers(form.Dictionary.Get("BBox"), 4) is not { } box)
        {
            return;
        }

        if (depth >= MaxFormDepth)
        {
            _warn("PDF raster: forms nested more than 16 deep are left out.");
            return;
        }

        var alpha = _file.Name(dictionary.Get("S")) == "Alpha";
        var transfer = dictionary.Get("TR") is { } transferValue && _file.Name(transferValue) is not ("Identity" or "Default")
            ? PdfFunction.ReadAny(_file, transferValue, Spend, _root._functions) is { Inputs: 1, Outputs: 1 } function ? function : null
            : null;
        var isolated = _file.Resolve(group.Get("I")) is PdfBoolean { Value: true };
        var knockout = _file.Resolve(group.Get("K")) is PdfBoolean { Value: true };
        var space = group.Get("CS") is { } spaceValue ? (_file.Resolve(spaceValue) is PdfName name ? Space(name.Name, resources) : Space(spaceValue, resources, 0)) : null;

        // A mask drawn again under the same inherited state is the same (a non-isolated group's depends on the page under it).
        if (isolated && _softMasks.TryGetValue(dictionary, out var known))
        {
            Spend(known.Count);
            if (known.FirstOrDefault(entry => entry.Resources == resources && SameInherited(entry.State, _state)).Mask is { } same)
            {
                _state.SoftMask = same;
                return;
            }
        }

        // The backdrop colour: /BC in the group's space, else that space's initial colour (black).
        var backdrop = space?.Initial ?? [];
        if (_file.Array(dictionary.Get("BC")) is { } colour && space is not null)
        {
            backdrop = new double[Math.Max(space.Components, 1)];
            for (var index = 0; index < Math.Min(colour.Items.Count, backdrop.Length); index++)
            {
                backdrop[index] = Math.Clamp(_file.Number(colour.Items[index]) ?? 0, 0, 1);
            }
        }

        var area = GroupBox(_state.Ctm.After(Matrix(form.Dictionary.Get("Matrix")) ?? Affine.Identity), box);
        var count = (long)area.Width * area.Height;
        if (BeginGroup(area, isolated, knockout) is not { } outer)
        {
            // Past the memory limit (warned) the mask is not applied, nor kept from before.
            _state.SoftMask = null;
            return;
        }

        var inherited = _state.Clone();
        var outerState = _state;
        _state = outerState.Clone();
        GroupState(area);
        var adjust = _strokeAdjust;
        _strokeAdjust = false;
        DrawForm(form, resources, depth, clipToBox: false);
        _strokeAdjust = adjust;
        var drawn = EndGroup(outer, area, isolated);
        _state = outerState;

        // Splash's compositeBackground with the backdrop colour, then each pixel's luminosity or alpha.
        var (br, bg, bb) = space is null ? (0, 0, 0) : RgbBytes(ToRgb(space, backdrop, warn: false));
        var data = new byte[count];
        Spend(2 * count);
        Span<double> output = stackalloc double[1];
        for (long pixel = 0; pixel < count; pixel++)
        {
            int a = drawn.Alpha[pixel];
            double level;
            if (alpha)
            {
                if (transfer is null)
                {
                    data[pixel] = (byte)a;
                    continue;
                }

                level = a / 255.0;
            }
            else
            {
                var (r, g, b) = ((int)drawn.Pixels[pixel * 3], (int)drawn.Pixels[pixel * 3 + 1], (int)drawn.Pixels[pixel * 3 + 2]);
                if (space is not null && a != 255)
                {
                    (r, g, b) = a == 0 ? (br, bg, bb) : (Div255((255 - a) * br + a * r), Div255((255 - a) * bg + a * g), Div255((255 - a) * bb + a * b));
                }

                level = 0.3 / 255.0 * r + 0.59 / 255.0 * g + 0.11 / 255.0 * b;
            }

            if (transfer is not null)
            {
                transfer.Evaluate([level], output);
                level = output[0];
            }

            data[pixel] = (byte)(int)Math.Clamp(level * 255.0 + 0.5, 0, 255);
        }

        // Outside the group's box, the backdrop's grey where the group names its space (else none).
        // A mask's memory is not held against the page's mask limit: each of its pixels costs work, which bounds them.
        var fill = space is null ? (byte)0 : (byte)(int)(Math.Clamp(Grey(space, backdrop), 0, 1) * 255 + 0.5);
        var softMask = new StateMask(area.X, area.Y, area.Width, area.Height, data, fill);
        _state.SoftMask = softMask;
        if (isolated)
        {
            if (!_softMasks.TryGetValue(dictionary, out var list))
            {
                _softMasks[dictionary] = list = [];
            }

            if (list.Count < 16)
            {
                list.Add((inherited, resources, softMask));
            }
        }
    }

    /// <summary>Whether a mask group would start from the same state: the matrix, colours, patterns and text state it inherits.</summary>
    private static bool SameInherited(GraphicsState a, GraphicsState b)
        => a.Ctm == b.Ctm && a.FillColor == b.FillColor && a.StrokeColor == b.StrokeColor && a.FillSpace == b.FillSpace && a.StrokeSpace == b.StrokeSpace
            && ReferenceEquals(a.FillPattern, b.FillPattern) && ReferenceEquals(a.StrokePattern, b.StrokePattern)
            && a.FillPatternColor == b.FillPatternColor && a.StrokePatternColor == b.StrokePatternColor && a.PatternBase == b.PatternBase
            && ReferenceEquals(a.Font, b.Font) && a.FontSize == b.FontSize && a.CharSpacing == b.CharSpacing && a.WordSpacing == b.WordSpacing
            && a.HorizontalScale == b.HorizontalScale && a.Leading == b.Leading && a.Rise == b.Rise && a.Render == b.Render;

    private static (int, int, int) RgbBytes((double R, double G, double B) color)
        => ((int)(Channel(color.R) + 0.5f), (int)(Channel(color.G) + 0.5f), (int)(Channel(color.B) + 0.5f));

    /// <summary>A colour's grey as poppler's colour spaces give it (<c>getGray</c>).</summary>
    private double Grey(ColorSpace space, double[] values)
    {
        double V(int index) => index < values.Length ? values[index] : 0;
        switch (space.Kind)
        {
            case "Gray":
                return V(0);
            case "RGB":
                return 0.3 * V(0) + 0.59 * V(1) + 0.11 * V(2);
            case "CMYK":
                return 1 - V(3) - 0.3 * V(0) - 0.59 * V(1) - 0.11 * V(2);
            default:
                var (r, g, b) = ToRgb(space, values, warn: false);
                return 0.3 * r + 0.59 * g + 0.11 * b;
        }
    }
}
