namespace Reglet;

/// <summary>Options for <see cref="PdfRasterizer"/>.</summary>
public sealed record PdfRasterOptions
{
    /// <summary>The default options: 96 pixels an inch, no password.</summary>
    public static PdfRasterOptions Default { get; } = new();

    /// <summary>Pixels an inch (1 to 2,400); 96 by default, as a screen shows a page at 100 %.</summary>
    public double Resolution { get; init; } = 96;

    /// <summary>The password of an encrypted PDF, or null.</summary>
    public string? Password { get; init; }

    /// <summary>
    /// The fonts that stand in for fonts a PDF names but does not embed (Helvetica, Times, Courier and others): the same
    /// family, else one of its class (Arial, Liberation Sans and the like), stretched to the PDF's widths. Null for the
    /// installed fonts (<see cref="FontCollection.FromSystem"/>, read once); <see cref="FontCollection.Empty"/> leaves such
    /// text out with a warning.
    /// </summary>
    public FontCollection? FontCollection { get; init; }
}

/// <summary>A page drawn as a PNG image.</summary>
/// <param name="Png">The PNG file: RGB on white, no transparency.</param>
/// <param name="Width">Its width in pixels.</param>
/// <param name="Height">Its height in pixels.</param>
/// <param name="Warnings">What the page holds and the image leaves out.</param>
public sealed record PdfPageImage(byte[] Png, int Width, int Height, IReadOnlyList<ReadWarning> Warnings);

/// <summary>
/// Draws PDF pages as PNG images with Reglet's own renderer (ADR-0053 phases 7a to 7d): filled and stroked paths with
/// anti-aliasing, the non-zero and even-odd rules, line widths, caps, joins and dashes, clipping, form XObjects,
/// annotation appearances, grey, RGB and CMYK colours and constant opacity; text in embedded TrueType, CFF, Type 1 and
/// Type 3 fonts, and in installed fonts for those that are not embedded; images (JPEG, JPEG 2000, JBIG2 and fax images
/// decoded) with their masks; shadings and tiling patterns; spot colours through their tint transforms; blend modes, soft
/// masks and transparency groups.
/// </summary>
public static class PdfRasterizer
{
    private static readonly Lazy<FontCollection> SystemFonts = new(FontCollection.FromSystem);

    /// <summary>Counts the pages of a PDF.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="pdf"/> is null.</exception>
    /// <exception cref="DocumentValidationException">The file is not a PDF or is damaged.</exception>
    public static int CountPages(Stream pdf, PdfRasterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        options ??= PdfRasterOptions.Default;
        return ReaderGuard.Run("PDF", () => PdfPageOperations.CollectPages(Load(pdf, options)).Count);
    }

    /// <summary>Draws one page.</summary>
    /// <param name="pdf">The PDF.</param>
    /// <param name="pageNumber">The page, counted from 1.</param>
    /// <param name="options">Resolution and password; null for the defaults.</param>
    /// <param name="cancellationToken">Stops a long page.</param>
    /// <exception cref="ArgumentNullException"><paramref name="pdf"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The page or the resolution is out of range.</exception>
    /// <exception cref="DocumentValidationException">The file is not a PDF or is damaged.</exception>
    /// <exception cref="ImageException">The image would exceed <see cref="ResourceLimits.MaxImagePixels"/>.</exception>
    public static PdfPageImage RenderPage(Stream pdf, int pageNumber, PdfRasterOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        options ??= PdfRasterOptions.Default;
        CheckResolution(options);
        var (file, pages) = ReaderGuard.Run("PDF", () =>
        {
            var loaded = Load(pdf, options);
            return (loaded, PdfPageOperations.CollectPages(loaded));
        });

        if (pages.Count == 0)
        {
            throw new DocumentValidationException("PDF: the file has no pages.");
        }

        // Checked outside the guard, which takes argument errors for damage.
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageNumber, pages.Count);
        return ReaderGuard.Run("PDF", () => Render(file, pages[pageNumber - 1], options, cancellationToken));
    }

    /// <summary>Draws every page.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="pdf"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The resolution is out of range.</exception>
    /// <exception cref="DocumentValidationException">The file is not a PDF or is damaged.</exception>
    /// <exception cref="ImageException">An image would exceed <see cref="ResourceLimits.MaxImagePixels"/>.</exception>
    public static IReadOnlyList<PdfPageImage> RenderPages(Stream pdf, PdfRasterOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        options ??= PdfRasterOptions.Default;
        CheckResolution(options);
        return ReaderGuard.Run("PDF", () =>
        {
            var file = Load(pdf, options);
            return PdfPageOperations.CollectPages(file).Select(page => Render(file, page, options, cancellationToken)).ToList();
        });
    }

    internal static void CheckResolution(PdfRasterOptions options)
    {
        if (!(options.Resolution is >= 1 and <= 2400))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Resolution, "The resolution must be between 1 and 2,400 pixels an inch.");
        }
    }

    private static PdfFile Load(Stream pdf, PdfRasterOptions options)
        => PdfFile.Load(ReaderGuard.ReadAllBounded(pdf, "PDF"), options.Password);

    private static PdfPageImage Render(PdfFile file, (int Page, PdfDictionary Inherited) entry, PdfRasterOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var page = file.Dictionary(new PdfReference(entry.Page))
            ?? throw new DocumentValidationException("PDF: a page object is missing.");
        var warnings = new List<ReadWarning>();
        void Warn(string message)
        {
            if (!warnings.Any(warning => warning.Message == message))
            {
                warnings.Add(new ReadWarning(message));
            }
        }

        var (width, height, device, _, _) = Frame(file, page, entry.Inherited, options.Resolution / 72, Warn);
        var painter = new PdfPagePainter(file, width, height, options.FontCollection ?? SystemFonts.Value, Warn, cancellationToken);
        var resources = file.Dictionary(page.Get("Resources") ?? entry.Inherited.Get("Resources"));
        painter.Run(PdfDocumentReader.ReadContents(file, page), resources, device);
        painter.DrawAnnotations(page, device);
        return new PdfPageImage(painter.ToPng(), width, height, warnings);
    }

    /// <summary>
    /// A page's size in device pixels (and in points) and the mapping from PDF space (y up) to them (y down), turned as /Rotate says;
    /// <paramref name="scale"/> is the device pixels a point.
    /// </summary>
    /// <exception cref="ImageException">The page would exceed <see cref="ResourceLimits.MaxImagePixels"/>.</exception>
    internal static (int Width, int Height, Affine Device, double Points, double PointsHigh) Frame(PdfFile file, PdfDictionary page, PdfDictionary inherited, double scale, Action<string> warn)
    {
        // The crop box is what a viewer shows; the media box stands in, A4 when neither is usable.
        // ISO 32000-1, 7.7.3.3: the crop box is cut to the media box.
        var media = Box(file, page.Get("MediaBox") ?? inherited.Get("MediaBox"));
        var box = Box(file, page.Get("CropBox") ?? inherited.Get("CropBox")) is { } crop
            ? media is { } within
                ? (Math.Max(crop.X0, within.X0), Math.Max(crop.Y0, within.Y0), Math.Min(crop.X1, within.X1), Math.Min(crop.Y1, within.Y1))
                : crop
            : media;
        if (box is { } cut && (cut.X1 <= cut.X0 || cut.Y1 <= cut.Y0))
        {
            box = media;
        }
        if (box is null)
        {
            warn("PDF raster: a page without a usable /MediaBox is drawn as A4.");
            box = (0, 0, 595.276, 841.89);
        }

        var (x0, y0, x1, y1) = box.Value;
        var rotate = (int)((file.Integer(page.Get("Rotate") ?? inherited.Get("Rotate")) ?? 0) % 360 + 360) % 360 / 90 * 90;
        var (boxWidth, boxHeight) = rotate is 90 or 270 ? (y1 - y0, x1 - x0) : (x1 - x0, y1 - y0);
        // A part of a pixel counts as a whole one (as poppler does), past rounding noise.
        var width = Math.Max(1, (int)Math.Ceiling(boxWidth * scale - 1e-6));
        var height = Math.Max(1, (int)Math.Ceiling(boxHeight * scale - 1e-6));
        if ((long)width * height > ResourceLimits.Default.MaxImagePixels)
        {
            throw new ImageException($"The page image of {width} × {height} pixels exceeds the pixel limit.");
        }

        // PDF space (y up) to pixels (y down), turned as /Rotate says (clockwise).
        var device = rotate switch
        {
            90 => new Affine(0, scale, scale, 0, -y0 * scale, -x0 * scale),
            180 => new Affine(-scale, 0, 0, scale, x1 * scale, -y0 * scale),
            270 => new Affine(0, -scale, -scale, 0, y1 * scale, x1 * scale),
            _ => new Affine(scale, 0, 0, -scale, -x0 * scale, y1 * scale),
        };

        return (width, height, device, boxWidth, boxHeight);
    }

    private static (double X0, double Y0, double X1, double Y1)? Box(PdfFile file, PdfValue? value)
    {
        if (file.Array(value) is not { Items.Count: 4 } array)
        {
            return null;
        }

        var numbers = array.Items.Select(file.Number).ToArray();
        if (numbers.Any(number => number is null || !double.IsFinite(number.Value)))
        {
            return null;
        }

        var (left, right) = (Math.Min(numbers[0]!.Value, numbers[2]!.Value), Math.Max(numbers[0]!.Value, numbers[2]!.Value));
        var (bottom, top) = (Math.Min(numbers[1]!.Value, numbers[3]!.Value), Math.Max(numbers[1]!.Value, numbers[3]!.Value));

        // ISO 32000-1, annex C: a side of at most 14,400 units.
        return right - left is > 0 and <= 14_400 && top - bottom is > 0 and <= 14_400 ? (left, bottom, right, top) : null;
    }
}
