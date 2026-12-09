namespace Reglet;

/// <summary>
/// Tiling patterns as poppler draws them (Gfx::doTilingPatternFill, SplashOutputDev::tilingPatternFill). The tiles that
/// cover the clip's box in pattern space are drawn into a layer over the shape's pixels, which the shape's coverage then
/// paints (poppler clips to the shape and draws the tiles). Where the step equals the pattern's box and more than four
/// tiles are needed, one tile is drawn into a bitmap of poppler's size, repeated into an image and placed through
/// Splash's image matrix (copied pixel for pixel where that is upright and unscaled); otherwise each cell is drawn as a
/// form clipped to its box.
/// </summary>
internal sealed partial class PdfPagePainter
{
    /// <summary>poppler's largest tile bitmap (0x800000 pixels) and side (16384).</summary>
    private const long MaxTileSurface = 0x800000;

    /// <summary>The largest image of repeated tiles, in pixels (four bytes each); larger ones are drawn cell by cell.</summary>
    private const long MaxTileImage = 16_000_000;

    /// <summary>A tiling pattern over a device box, as poppler fills it.</summary>
    /// <param name="stream">The pattern.</param>
    /// <param name="pattern">Pattern space to device space.</param>
    /// <param name="inverse">Device space to pattern space.</param>
    /// <param name="color">An uncoloured pattern's colour.</param>
    /// <param name="area">The clip's box as poppler keeps it once the shape clips: the cells are those reaching into it.</param>
    /// <param name="pixels">The device box the layer covers (a stroke's miters may reach beyond the area).</param>
    /// <param name="cell">The state a cell drawn as a form starts in (poppler draws it in the filling state).</param>
    private PixelSource? TileSource(PdfStreamValue stream, Affine pattern, Affine inverse, (double R, double G, double B)? color, (double X0, double Y0, double X1, double Y1) area,
        (double X0, double Y0, double X1, double Y1) pixels, Func<GraphicsState> cell)
    {
        var dictionary = stream.Dictionary;
        var paintType = _file.Integer(dictionary.Get("PaintType")) ?? 1;
        var box = Numbers(dictionary.Get("BBox"), 4);
        var xStep = Math.Abs(_file.Number(dictionary.Get("XStep")) ?? 0);
        var yStep = Math.Abs(_file.Number(dictionary.Get("YStep")) ?? 0);
        if (box is null || box.Any(value => !double.IsFinite(value)) || !double.IsFinite(xStep) || !double.IsFinite(yStep) || xStep < 1e-6 || yStep < 1e-6
            || (paintType == 2 && color is null))
        {
            _warn("PDF raster: a pattern that cannot be read is left out.");
            return null;
        }

        if (_patternDepth >= MaxPatternDepth)
        {
            _warn("PDF raster: patterns nested more than three deep are left out.");
            return null;
        }

        // The layer: the box's pixels on the page, at least one (a line of no width has an area of none).
        var left = (int)Math.Clamp(Math.Floor(pixels.X0), 0, _width);
        var top = (int)Math.Clamp(Math.Floor(pixels.Y0), 0, _height);
        var right = (int)Math.Clamp(Math.Max(Math.Ceiling(pixels.X1), left + 1), 0, _width);
        var bottom = (int)Math.Clamp(Math.Max(Math.Ceiling(pixels.Y1), top + 1), 0, _height);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        // The cells that reach into the area, in pattern space (Gfx: the clip box's corners, then the box's extent).
        var (xMin, yMin, xMax, yMax) = (double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity);
        foreach (var (x, y) in new[] { (area.X0, area.Y0), (area.X0, area.Y1), (area.X1, area.Y0), (area.X1, area.Y1) })
        {
            var (u, v) = inverse.Apply(x, y);
            (xMin, yMin, xMax, yMax) = (Math.Min(xMin, u), Math.Min(yMin, v), Math.Max(xMax, u), Math.Max(yMax, v));
        }

        // A cell index as a whole number, 0 for NaN (a cast of NaN differs between platforms).
        static int Index(double value) => double.IsNaN(value) ? 0 : (int)Math.Clamp(value, -1e9, 1e9);
        var (xi0, xi1) = box[0] < box[2]
            ? (Index(Math.Ceiling((xMin - box[2]) / xStep)), Index(Math.Floor((xMax - box[0]) / xStep)) + 1)
            : (Index(Math.Ceiling((xMin - box[0]) / xStep)), Index(Math.Floor((xMax - box[2]) / xStep)) + 1);
        var (yi0, yi1) = box[1] < box[3]
            ? (Index(Math.Ceiling((yMin - box[3]) / yStep)), Index(Math.Floor((yMax - box[1]) / yStep)) + 1)
            : (Index(Math.Ceiling((yMin - box[1]) / yStep)), Index(Math.Floor((yMax - box[3]) / yStep)) + 1);
        if (xi1 <= xi0 || yi1 <= yi0)
        {
            return null;
        }

        // The layer counts against the page's memory for masks while it is made (patterns within patterns hold several).
        var (layerWidth, layerHeight) = (right - left, bottom - top);
        var bytes = (long)layerWidth * layerHeight * 4;
        if (_root._maskBytes + bytes > MaxMaskBytes)
        {
            _warn("PDF raster: patterns beyond the memory limit for masks are left out.");
            return null;
        }

        _root._maskBytes += bytes;
        try
        {
            return Lay(stream, pattern, color, (xi0, yi0, xi1, yi1), box, xStep, yStep, (left, top, layerWidth, layerHeight), cell);
        }
        finally
        {
            _root._maskBytes -= bytes;
        }
    }

    /// <summary>Draws the cells into a layer of the given pixels.</summary>
    private Layer? Lay(PdfStreamValue stream, Affine pattern, (double R, double G, double B)? color, (int X0, int Y0, int X1, int Y1) cells, double[] box, double xStep, double yStep,
        (int Left, int Top, int Width, int Height) pixels, Func<GraphicsState> cell)
    {
        var dictionary = stream.Dictionary;
        var paintType = _file.Integer(dictionary.Get("PaintType")) ?? 1;
        var (xi0, yi0, xi1, yi1) = cells;
        var (left, top, layerWidth, layerHeight) = pixels;
        Spend((long)layerWidth * layerHeight);
        var layer = new PdfPagePainter(this, layerWidth, layerHeight);
        var shift = new Affine(1, 0, 0, 1, -left, -top);
        var content = _file.DecodeStream(stream);
        var resources = _file.Dictionary(dictionary.Get("Resources"));
        (int R, int G, int B)? fixedColor = paintType == 2 && color is { } c ? ((int)(Channel(c.R) + 0.5f), (int)(Channel(c.G) + 0.5f), (int)(Channel(c.B) + 0.5f)) : null;
        var matrix = Matrix(dictionary.Get("Matrix")) ?? Affine.Identity;
        if (!TileImage(dictionary, layer, shift, content, resources, pattern, matrix, box, xStep, yStep, (xi0, yi0, xi1, yi1), fixedColor))
        {
            // Each cell as a form, clipped to its box, drawn as on the page (poppler draws them there).
            layer._strokeAdjust = _strokeAdjust;
            var (bx0, by0, bx1, by1) = (Math.Min(box[0], box[2]), Math.Min(box[1], box[3]), Math.Max(box[0], box[2]), Math.Max(box[1], box[3]));
            for (long yi = yi0; yi < yi1 && !_stopped; yi++)
            {
                for (long xi = xi0; xi < xi1 && !_stopped; xi++)
                {
                    Spend(10_000 + content.Length);
                    layer.RunTile(content, resources, shift.After(pattern.After(new Affine(1, 0, 0, 1, xi * xStep, yi * yStep))), (bx0, by0, bx1, by1), _depth + 1, cell());
                }
            }

            if (fixedColor is { } cellColor)
            {
                for (long pixel = 0; pixel < layer._alpha.LongLength; pixel++)
                {
                    (layer._pixels[pixel * 3], layer._pixels[pixel * 3 + 1], layer._pixels[pixel * 3 + 2]) = ((byte)cellColor.R, (byte)cellColor.G, (byte)cellColor.B);
                }
            }
        }

        return _stopped ? null : new Layer(layer._pixels, layer._alpha, left, top, layerWidth, layerHeight) { Bytes = (long)layerWidth * layerHeight * 4 };
    }

    /// <summary>
    /// The pattern's matrices multiplied out as poppler's Gfx and tilingPatternFill do: pattern to device through the
    /// current user space (PTM·BTM·CTM⁻¹, then the CTM), and its inverse from PTM·BTM. The rounding matters: a turned
    /// page leaves the pattern's upright matrix with entries a hair from zero, and Splash then places the tiles as a
    /// turned image. Each a·b + c·d is fused as clang contracts it (fma(a, b, c·d)), as the arm64 build of poppler the
    /// checks compare with computes it. Null where poppler finds a matrix singular.
    /// </summary>
    private static (Affine Pattern, Affine Inverse)? PopplerPattern(Affine ptm, Affine btm, Affine ctm)
    {
        var det = Sum(ctm.A, ctm.D, -ctm.B, ctm.C);
        if (!(Math.Abs(det) >= 0.000001))
        {
            return null;
        }

        det = 1 / det;
        var (i0, i1, i2, i3) = (ctm.D * det, -ctm.B * det, -ctm.C * det, ctm.A * det);
        var (i4, i5) = (Sum(ctm.C, ctm.F, -ctm.D, ctm.E) * det, Sum(ctm.B, ctm.E, -ctm.A, ctm.F) * det);
        var m1 = Concat(ptm, btm);
        var (a, b, c, d, e, f) = (m1.A, m1.B, m1.C, m1.D, m1.E, m1.F);
        var m = Concat(m1, new Affine(i0, i1, i2, i3, i4, i5));
        var pattern = Concat(m, ctm);
        var inverseDet = 1 / Sum(a, d, -b, c);
        if (!double.IsFinite(inverseDet))
        {
            return null;
        }

        var inverse = new Affine(d * inverseDet, -b * inverseDet, -c * inverseDet, a * inverseDet, Sum(c, f, -d, e) * inverseDet, Sum(b, e, -a, f) * inverseDet);
        return (pattern, inverse);
    }

    /// <summary>a·b + c·d as clang fuses it: fma(a, b, c·d).</summary>
    private static double Sum(double a, double b, double c, double d) => Math.FusedMultiplyAdd(a, b, c * d);

    /// <summary>poppler's matrix product m·n (m first), fused as <see cref="Sum"/>.</summary>
    private static Affine Concat(Affine m, Affine n) => new(
        Sum(m.A, n.A, m.B, n.C), Sum(m.A, n.B, m.B, n.D), Sum(m.C, n.A, m.D, n.C), Sum(m.C, n.B, m.D, n.D),
        Sum(m.E, n.A, m.F, n.C) + n.E, Sum(m.E, n.B, m.F, n.D) + n.F);

    /// <summary>
    /// poppler's tilingPatternFill: one tile drawn into a bitmap and repeated as an image; false where poppler draws the
    /// cells one by one instead (a step other than the box, four tiles or fewer, a tile beyond its size limit).
    /// </summary>
    private bool TileImage(PdfDictionary dictionary, PdfPagePainter layer, Affine shift, byte[] content, PdfDictionary? resources, Affine pattern, Affine patternMatrix, double[] box,
        double xStep, double yStep, (int X0, int Y0, int X1, int Y1) cells, (int R, int G, int B)? fixedColor)
    {
        var (width, height) = (box[2] - box[0], box[3] - box[1]);
        if (xStep != width || yStep != height)
        {
            return false;
        }

        // The pattern's matrix to the device with the box's corner as its origin.
        var (a, b, c, d) = (pattern.A, pattern.B, pattern.C, pattern.D);
        var (e, f) = (Sum(box[0], a, box[1], c) + pattern.E, Sum(box[0], b, box[1], d) + pattern.F);
        if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(c) || !double.IsFinite(d) || !double.IsFinite(e) || !double.IsFinite(f))
        {
            return false;
        }

        var (x0, y0, x1, y1) = cells;
        var matE = Sum(x0 * xStep, a, y0 * yStep, c) + e;
        var matF = Sum(x0 * xStep, b, y0 * yStep, d) + f;
        double kx, ky;
        if (Math.Abs(b) > Math.Abs(a))
        {
            (kx, ky) = (-b, c - a * d / b);
        }
        else
        {
            (kx, ky) = (a, d - b * c / a);
        }

        var resultWidthValue = Math.Ceiling(Math.Abs(kx * width * ((long)x1 - x0)));
        var resultHeightValue = Math.Ceiling(Math.Abs(ky * height * ((long)y1 - y0)));
        if (!(resultWidthValue <= int.MaxValue) || !(resultHeightValue <= int.MaxValue))
        {
            return false;
        }

        var (resultWidth, resultHeight) = ((int)resultWidthValue, (int)resultHeightValue);

        // The tile's scale: the pattern matrix's larger entry along each axis at the output's resolution.
        var dpi = _root._deviceScale;
        var (m0, m3) = (Math.Max(Math.Abs(patternMatrix.A), Math.Abs(patternMatrix.C)) * dpi, Math.Max(Math.Abs(patternMatrix.B), Math.Abs(patternMatrix.D)) * dpi);
        (kx, ky) = (width * m0, height * m3);
        if (!(Math.Abs(kx) <= int.MaxValue) || !(Math.Abs(ky) <= int.MaxValue))
        {
            return false;
        }

        var (surfaceWidth, surfaceHeight) = ((int)Math.Ceiling(Math.Abs(kx)), (int)Math.Ceiling(Math.Abs(ky)));
        if (surfaceWidth == 0 || surfaceHeight == 0)
        {
            return false;
        }

        var sx = resultWidth / (surfaceWidth * (double)(x1 - x0));
        var sy = resultHeight / (surfaceHeight * (double)(y1 - y0));
        (m0, m3) = (m0 * sx, m3 * sy);
        (kx, ky) = (width * m0, height * m3);
        int repeatX, repeatY;
        if (Math.Abs(kx) < 1 && Math.Abs(ky) < 1)
        {
            // A tile of less than a pixel: drawn at two pixels and repeated once a cell.
            kx = Math.Min(kx, ky);
            ky = 2 / kx;
            (m0, m3) = (m0 * ky, m3 * ky);
            (kx, ky) = (width * m0, height * m3);
            if (!(Math.Abs(kx) <= 16384) || !(Math.Abs(ky) <= 16384))
            {
                return false;
            }

            (surfaceWidth, surfaceHeight) = ((int)Math.Ceiling(Math.Abs(kx)), (int)Math.Ceiling(Math.Abs(ky)));
            (repeatX, repeatY) = (x1 - x0, y1 - y0);
            while ((long)repeatX * repeatY > MaxTileSurface)
            {
                repeatX = repeatX > 1 ? repeatX / 2 : repeatX;
                repeatY = repeatY > 1 ? repeatY / 2 : repeatY;
            }
        }
        else
        {
            if ((long)surfaceWidth * surfaceHeight > MaxTileSurface)
            {
                return false;
            }

            while (Math.Abs(kx) > 16384 || Math.Abs(ky) > 16384)
            {
                (m0, m3) = (m0 / 2, m3 / 2);
                (kx, ky) = (width * m0, height * m3);
            }

            // The limit again: the size now follows the area filled (a form's matrix included), not the pattern's alone.
            (surfaceWidth, surfaceHeight) = ((int)Math.Ceiling(Math.Abs(kx)), (int)Math.Ceiling(Math.Abs(ky)));
            if (surfaceWidth == 0 || surfaceHeight == 0 || (long)surfaceWidth * surfaceHeight > MaxTileSurface)
            {
                return false;
            }

            repeatX = resultWidth / surfaceWidth + (resultWidth % surfaceWidth != 0 ? 1 : 0);
            repeatY = resultHeight / surfaceHeight + (resultHeight % surfaceHeight != 0 ? 1 : 0);
            (repeatX, repeatY) = (Math.Max(repeatX, x1 - x0), Math.Max(repeatY, y1 - y0));
        }

        // The image of repeated tiles, through the pattern's matrix scaled to all of them.
        var (matA, matB, matC, matD) = (width * repeatX * a, width * repeatX * b, height * repeatY * c, height * repeatY * d);
        if (surfaceWidth == 0 || surfaceHeight == 0 || (long)repeatX * repeatY <= 4
            || (long)surfaceWidth * repeatX > int.MaxValue || (long)surfaceHeight * repeatY > int.MaxValue)
        {
            return false;
        }

        (resultWidth, resultHeight) = (surfaceWidth * repeatX, surfaceHeight * repeatY);
        if (Math.Abs(matB) > Math.Abs(matA))
        {
            (kx, ky) = (-matB, matC - matA * matD / matB);
        }
        else
        {
            (kx, ky) = (matA, matD - matB * matC / matA);
        }

        (kx, ky) = (resultWidth / (Math.Abs(kx) + 1), resultHeight / (Math.Abs(ky) + 1));
        (matA, matB, matC, matD) = (matA * kx, matB * kx, matC * ky, matD * ky);
        var fastBlit = matA > 0 && matB == 0 && matC == 0 && matD > 0;
        if (!fastBlit && (long)resultWidth * resultHeight > MaxTileImage)
        {
            return false;
        }

        // The tile: pattern space scaled to the bitmap (its rows downwards, as Splash's), the box's corner at its origin;
        // not clipped to the box, as poppler draws it. Kept for the page by its pattern and scale.
        if (Tile(dictionary, content, resources, (m0, m3), box, (surfaceWidth, surfaceHeight)) is not { } tile)
        {
            return true;
        }

        if (fastBlit)
        {
            // An image whose corner is beyond any page puts nothing on this one.
            if (!(Math.Abs(matE) < 1e9 && Math.Abs(matF) < 1e9))
            {
                return true;
            }

            // Copied pixel for pixel, tile after tile, from the floor of the image's corner.
            var (originX, originY) = ((long)Math.Floor(matE) - (long)-shift.E, (long)Math.Floor(matF) - (long)-shift.F);
            Spend((long)repeatX * repeatY + (long)layer._width * layer._height);
            for (var y = 0; y < layer._height; y++)
            {
                var ty = (y - originY) % surfaceHeight;
                var row = (y - originY) / surfaceHeight;
                if (y < originY || row >= repeatY)
                {
                    continue;
                }

                for (var x = 0; x < layer._width; x++)
                {
                    var column = (x - originX) / surfaceWidth;
                    if (x < originX || column >= repeatX)
                    {
                        continue;
                    }

                    var from = ty * surfaceWidth + (x - originX) % surfaceWidth;
                    var to = (long)y * layer._width + x;
                    layer._alpha[to] = tile.Alpha[from];
                    (layer._pixels[to * 3], layer._pixels[to * 3 + 1], layer._pixels[to * 3 + 2]) = fixedColor is { } solid
                        ? ((byte)solid.R, (byte)solid.G, (byte)solid.B)
                        : (tile.Pixels[from * 3], tile.Pixels[from * 3 + 1], tile.Pixels[from * 3 + 2]);
                }
            }

            return true;
        }

        // poppler's tilingBitmapSrc: each row the tile's row repeated across. A coloured tile's last alpha column takes the
        // one before it; an uncoloured tile is drawn grey (in its own state, black unless it sets a colour) and each
        // channel is 255 − (255 − colour)(255 − grey)/255, its last row (past 50) the alpha of the one above.
        var imageBytes = (long)resultWidth * resultHeight * 4;
        if (_root._maskBytes + imageBytes > MaxMaskBytes)
        {
            return false;
        }

        _root._maskBytes += imageBytes;
        try
        {
            DrawTiles(layer, shift, tile, (surfaceWidth, surfaceHeight), (resultWidth, resultHeight), (matA, matB, matC, matD, matE, matF), fixedColor);
        }
        finally
        {
            _root._maskBytes -= imageBytes;
        }

        return true;
    }

    /// <summary>A tile drawn (or kept from an earlier fill of the page): its pixels and alpha.</summary>
    private (byte[] Pixels, byte[] Alpha)? Tile(PdfDictionary dictionary, byte[] content, PdfDictionary? resources, (double X, double Y) scale, double[] box, (int Width, int Height) size)
    {
        var key = (dictionary, scale.X, scale.Y, size.Width, size.Height);
        if (_root._tiles.TryGetValue(key, out var kept))
        {
            return kept;
        }

        Spend((long)size.Width * size.Height + 10_000 + content.Length);
        var tile = new PdfPagePainter(this, size.Width, size.Height);
        tile.RunTile(content, resources, new Affine(scale.X, 0, 0, scale.Y, -box[0] * scale.X, -box[1] * scale.Y), null, _depth + 1);
        if (_stopped)
        {
            return null;
        }

        var bytes = (long)size.Width * size.Height * 4;
        if (_root._patternCacheBytes + bytes <= MaxPatternCacheBytes)
        {
            _root._patternCacheBytes += bytes;
            _root._tiles[key] = (tile._pixels, tile._alpha);
        }

        return (tile._pixels, tile._alpha);
    }

    /// <summary>Tiles kept for the page, by pattern, scale and bitmap size.</summary>
    private readonly Dictionary<(PdfDictionary, double, double, int, int), (byte[] Pixels, byte[] Alpha)> _tiles = new(new TileKeyComparer());

    private sealed class TileKeyComparer : IEqualityComparer<(PdfDictionary, double, double, int, int)>
    {
        public bool Equals((PdfDictionary, double, double, int, int) x, (PdfDictionary, double, double, int, int) y)
            => ReferenceEquals(x.Item1, y.Item1) && x.Item2.Equals(y.Item2) && x.Item3.Equals(y.Item3) && x.Item4 == y.Item4 && x.Item5 == y.Item5;

        public int GetHashCode((PdfDictionary, double, double, int, int) key)
            => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Item1), key.Item2, key.Item3, key.Item4, key.Item5);
    }

    /// <summary>The tile repeated into an image as tilingBitmapSrc reads it, placed through the image matrix.</summary>
    private void DrawTiles(PdfPagePainter layer, Affine shift, (byte[] Pixels, byte[] Alpha) tile, (int Width, int Height) surface, (int Width, int Height) result,
        (double A, double B, double C, double D, double E, double F) mat, (int R, int G, int B)? fixedColor)
    {
        var (surfaceWidth, surfaceHeight) = surface;
        var (resultWidth, resultHeight) = result;
        Spend(2L * resultWidth * resultHeight);
        var rgb = new byte[(long)resultWidth * resultHeight * 3];
        var alpha = new byte[(long)resultWidth * resultHeight];
        for (var y = 0; y < resultHeight; y++)
        {
            var ty = y % surfaceHeight;
            var alphaRow = fixedColor is not null && ty == surfaceHeight - 1 && ty > 50 ? ty - 1 : ty;
            for (var x = 0; x < resultWidth; x++)
            {
                var tx = x % surfaceWidth;
                var alphaColumn = fixedColor is null && tx == surfaceWidth - 1 && surfaceWidth > 1 ? tx - 1 : tx;
                var to = (long)y * resultWidth + x;
                alpha[to] = tile.Alpha[alphaRow * surfaceWidth + alphaColumn];
                var from = ty * surfaceWidth + tx;
                var (red, green, blue) = (tile.Pixels[from * 3], tile.Pixels[from * 3 + 1], tile.Pixels[from * 3 + 2]);
                if (fixedColor is { } paint)
                {
                    var ink = 255 - (int)((0.3 * red + 0.59 * green + 0.11 * blue) + 0.5);
                    (red, green, blue) = ((byte)(255 - Div255((255 - paint.R) * ink)), (byte)(255 - Div255((255 - paint.G) * ink)), (byte)(255 - Div255((255 - paint.B) * ink)));
                }

                (rgb[to * 3], rgb[to * 3 + 1], rgb[to * 3 + 2]) = (red, green, blue);
            }
        }

        var image = new ImageSource(resultWidth, resultHeight, rgb, alpha, Smooth: true);
        layer.Place(image, null, interpolate: false, (mat.A, mat.B, mat.C, mat.D, mat.E + shift.E, mat.F + shift.F), tiling: true);
    }

    /// <summary>A tiling pattern's layer: its pixels over the shape's box, nothing elsewhere.</summary>
    private sealed class Layer(byte[] pixels, byte[] alpha, int left, int top, int width, int height) : PixelSource
    {
        public override int Get(int x, int y, out int red, out int green, out int blue)
        {
            var (lx, ly) = (x - left, y - top);
            if (lx < 0 || ly < 0 || lx >= width || ly >= height)
            {
                (red, green, blue) = (0, 0, 0);
                return 0;
            }

            var at = (long)ly * width + lx;
            (red, green, blue) = (pixels[at * 3], pixels[at * 3 + 1], pixels[at * 3 + 2]);
            return alpha[at];
        }
    }
}
