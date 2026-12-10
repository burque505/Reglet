using System.Text;
using System.Xml;

namespace Reglet;

/// <summary>
/// Writes a document as XPS (ECMA-388), laid out as <see cref="PdfDocumentWriter"/> lays it out (ADR-0053 phase 8): the
/// document is written as PDF into memory and each page translated into an XPS fixed page. Paths, strokes, clips, images,
/// text in TrueType fonts (embedded, or the installed font standing in for a standard one), links and the metadata are
/// carried over as XPS; text in other fonts as its outlines; shadings, patterns, blend modes and soft masks as images.
/// </summary>
public sealed class XpsDocumentWriter : IDocumentWriter
{
    /// <summary>
    /// The painter's device units a point: images that stand in for what XPS cannot draw have 192 pixels an inch, fewer on a
    /// page too large for that within <see cref="ResourceLimits.MaxImagePixels"/>.
    /// </summary>
    private const double DeviceScale = 192 / 72.0;

    private const string FixedRepresentation = "http://schemas.microsoft.com/xps/2005/06/fixedrepresentation";
    private const string RequiredResource = "http://schemas.microsoft.com/xps/2005/06/required-resource";
    private const string XpsNamespace = "http://schemas.microsoft.com/xps/2005/06";

    private static readonly Lazy<FontCollection> SystemFonts = new(FontCollection.FromSystem);

    /// <inheritdoc/>
    Task<WriteResult> IDocumentWriter.WriteAsync(PortableDocument document, Stream output, CancellationToken cancellationToken)
        => WriteAsync(document, output, null, cancellationToken);

    /// <summary>Writes the document as XPS to the stream.</summary>
    /// <param name="document">The document.</param>
    /// <param name="output">Target stream; it remains open.</param>
    /// <param name="options">The layout options (fonts, limits), as for PDF; null for the defaults. Encryption, a signature and
    /// PDF/A do not apply. The standard fonts the layout does not embed are drawn with <see cref="PdfWriteOptions.FontCollection"/>
    /// when it has them, else with the installed fonts.</param>
    /// <param name="cancellationToken">Stops the layout or a long page.</param>
    /// <returns>The PDF writer's warnings (content it could not lay out) and what the XPS leaves out.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> or <paramref name="output"/> is null.</exception>
    /// <exception cref="DocumentValidationException">The document exceeds a limit of the layout, or its PDF is larger than 512 MB.</exception>
    /// <exception cref="ArgumentException">The write options do not fit together (as <see cref="PdfDocumentWriter.WriteAsync"/>).</exception>
    /// <exception cref="UnsupportedFeatureException">Content the layout cannot take, with <see cref="WriteOptions.UnsupportedContent"/> set to throw.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <remarks>In the browser (WebAssembly) the layout gives control back between pages; await the task there, do not block on it.</remarks>
    public async Task<WriteResult> WriteAsync(
        PortableDocument document,
        Stream output,
        PdfWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);

        // The pages are translated from the written PDF, which needs no password, signature or PDF/A for that.
        var layout = (options ?? PdfWriteOptions.Default) with { Encryption = null, Signature = null, PdfA = PdfAConformance.None };
        using var pdf = new MemoryStream();
        var result = await new PdfDocumentWriter().WriteAsync(document, pdf, layout, cancellationToken).ConfigureAwait(false);
        if (pdf.Length > ReaderGuard.MaxInputBytes)
        {
            throw new DocumentValidationException("The document laid out as PDF is larger than 512 MB, more than the XPS writer reads.");
        }

        var warnings = result.Warnings.ToList();
        using var package = new MemoryStream();
        var file = PdfFile.Load(pdf.ToArray(), null);
        Translate(file, document.Metadata, package, layout.FontCollection ?? SystemFonts.Value, message =>
        {
            if (!warnings.Any(warning => warning.Message == message))
            {
                warnings.Add(new WriteWarning(message));
            }
        }, cancellationToken);

        package.Position = 0;
        await package.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return new WriteResult(warnings);
    }

    /// <summary>Translates every page of a PDF into an XPS package; damage that can only come from the file is reported as such.</summary>
    internal static void Translate(PdfFile file, DocumentMetadata metadata, Stream output, FontCollection fonts, Action<string> warn, CancellationToken cancellationToken)
        => ReaderGuard.Run("PDF", () =>
        {
            TranslatePages(file, metadata, output, fonts, warn, cancellationToken);
            return true;
        });

    private static void TranslatePages(PdfFile file, DocumentMetadata metadata, Stream output, FontCollection fonts, Action<string> warn, CancellationToken cancellationToken)
    {
        var pages = PdfPageOperations.CollectPages(file);
        if (pages.Count == 0)
        {
            throw new DocumentValidationException("PDF: the file has no pages.");
        }

        var pageNumbers = pages.Select((entry, index) => (entry.Page, index + 1)).ToDictionary(pair => pair.Page, pair => pair.Item2);

        // Bookmarks (named destinations) and the outline's entries become named elements of their page, which links and the
        // document structure's outline point to.
        var points = new List<(int Page, double Y, string Name)>();
        string Point(int page, double y)
        {
            var name = "Target" + (points.Count + 1);
            points.Add((page, y, name));
            return name;
        }

        var targets = new Dictionary<string, (int Page, double Y, string Name)>(StringComparer.Ordinal);
        foreach (var (name, pageObject, y) in PdfPageOperations.CollectNamedDestinations(file))
        {
            if (pageNumbers.TryGetValue(pageObject, out var number) && !targets.ContainsKey(name))
            {
                targets[name] = (number, y, Point(number, y));
            }
        }

        var outline = new List<(int Level, string Title, string Name)>();
        void Walk(IReadOnlyList<PdfPageOperations.OutlineNode> nodes, int level)
        {
            foreach (var node in nodes)
            {
                // An entry without a page of this document is left out; its children move up to its place.
                var inside = pageNumbers.TryGetValue(node.PageObject, out var number);
                if (inside)
                {
                    outline.Add((level, node.Title, Point(number, node.Y)));
                }

                Walk(node.Children, inside ? level + 1 : level);
            }
        }

        Walk(PdfPageOperations.ReadOutlineTree(file), 1);

        using var package = new OpcPackageWriter(output, InvalidXmlCharacterBehavior.Replace, "XPS");
        package.AddDefault("fdseq", "application/vnd.ms-package.xps-fixeddocumentsequence+xml");
        package.AddDefault("fdoc", "application/vnd.ms-package.xps-fixeddocument+xml");
        package.AddDefault("fpage", "application/vnd.ms-package.xps-fixedpage+xml");
        package.AddDefault("png", "image/png");
        package.AddDefault("ttf", "application/vnd.ms-opentype");
        package.AddRelationship(string.Empty, new OpcRelationship("R1", FixedRepresentation, "/FixedDocumentSequence.fdseq"));
        WriteCoreProperties(package, metadata);

        package.WriteXmlPart("FixedDocumentSequence.fdseq", writer =>
        {
            writer.WriteStartElement("FixedDocumentSequence", XpsNamespace);
            writer.WriteStartElement("DocumentReference");
            writer.WriteAttributeString("Source", "/Documents/1/FixedDocument.fdoc");
            writer.WriteEndElement();
            writer.WriteEndElement();
        });

        var resources = new XpsResources(package);

        // The document's language where it is a language tag, else "und" (undetermined), which XPS asks for when unknown.
        var language = metadata.Language is { } tag && System.Text.RegularExpressions.Regex.IsMatch(tag, "^[A-Za-z]{1,8}(-[A-Za-z0-9]{1,8})*\\z") ? tag : "und";
        var sizes = new List<(double Width, double Height)>();
        for (var index = 0; index < pages.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var number = index + 1;
            var page = file.Dictionary(new PdfReference(pages[index].Page))
                ?? throw new DocumentValidationException("PDF: a page object is missing.");
            void Warn(string message) => warn(message.Replace("PDF raster:", "XPS:"));
            var size = PdfRasterizer.Frame(file, page, pages[index].Inherited, 1, _ => { });
            var scale = Math.Min(DeviceScale, Math.Sqrt(ResourceLimits.Default.MaxImagePixels / 2.0 / Math.Max(size.Points * size.PointsHigh, 1)));
            var frame = PdfRasterizer.Frame(file, page, pages[index].Inherited, scale, Warn);
            var xps = new XpsPage(resources, scale);
            var painter = new PdfPagePainter(file, frame.Width, frame.Height, fonts, Warn, cancellationToken, xps);
            painter.Run(PdfDocumentReader.ReadContents(file, page), file.Dictionary(page.Get("Resources") ?? pages[index].Inherited.Get("Resources")), frame.Device);
            painter.DrawAnnotations(page, frame.Device);
            painter.Finish();
            resources.EndPage();
            Links(file, page, frame.Device, xps, targets, warn);
            foreach (var target in points.Where(target => target.Page == number))
            {
                // A named point where the bookmark's line starts, at the page's left edge.
                var (_, y) = frame.Device.Apply(0, target.Y);
                xps.Target(target.Name, y);
            }

            var (width, height) = (frame.Points * 96 / 72, frame.PointsHigh * 96 / 72);
            sizes.Add((width, height));
            var partName = $"Documents/1/Pages/{number}.fpage";
            var markup = xps.Markup(width, height, language);
            package.AddBinaryPart(partName, Encoding.UTF8.GetBytes(markup));
            package.EnsureRelationshipsPart(partName);
            var id = 0;
            foreach (var part in xps.Parts.Order(StringComparer.Ordinal))
            {
                package.AddRelationship(partName, new OpcRelationship("R" + ++id, RequiredResource, part));
            }
        }

        resources.Complete();
        if (outline.Count > 0)
        {
            package.AddDefault("struct", "application/vnd.ms-package.xps-documentstructure+xml");
            package.AddRelationship("Documents/1/FixedDocument.fdoc", new OpcRelationship("R1", "http://schemas.microsoft.com/xps/2005/06/documentstructure", "/Documents/1/Structure/DocStructure.struct"));
            package.WriteXmlPart("Documents/1/Structure/DocStructure.struct", writer =>
            {
                const string Structure = "http://schemas.microsoft.com/xps/2005/06/documentstructure";
                writer.WriteStartElement("DocumentStructure", Structure);
                writer.WriteStartElement("DocumentStructure.Outline", Structure);
                writer.WriteStartElement("DocumentOutline", Structure);
                writer.WriteAttributeString("xml", "lang", null, "und");
                foreach (var (level, title, name) in outline)
                {
                    writer.WriteStartElement("OutlineEntry", Structure);
                    writer.WriteAttributeString("OutlineLevel", level.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    writer.WriteAttributeString("OutlineTarget", "/Documents/1/FixedDocument.fdoc#" + name);
                    writer.WriteAttributeString("Description", title);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();
            });
        }

        package.WriteXmlPart("Documents/1/FixedDocument.fdoc", writer =>
        {
            writer.WriteStartElement("FixedDocument", XpsNamespace);
            for (var index = 0; index < sizes.Count; index++)
            {
                writer.WriteStartElement("PageContent");
                writer.WriteAttributeString("Source", $"/Documents/1/Pages/{index + 1}.fpage");
                writer.WriteAttributeString("Width", XpsPage.Number(sizes[index].Width));
                writer.WriteAttributeString("Height", XpsPage.Number(sizes[index].Height));
                var names = points.Where(target => target.Page == index + 1).ToList();
                if (names.Count > 0)
                {
                    writer.WriteStartElement("PageContent.LinkTargets");
                    foreach (var target in names)
                    {
                        writer.WriteStartElement("LinkTarget");
                        writer.WriteAttributeString("Name", target.Name);
                        writer.WriteEndElement();
                    }

                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        });
    }

    /// <summary>Link annotations as transparent areas with the link's address: a web address, or the bookmark's named element.</summary>
    private static void Links(PdfFile file, PdfDictionary page, Affine device, XpsPage xps, Dictionary<string, (int Page, double Y, string Name)> targets, Action<string> warn)
    {
        if (file.Array(page.Get("Annots")) is not { } annotations)
        {
            return;
        }

        foreach (var item in annotations.Items)
        {
            if (file.Dictionary(item) is not { } annotation || file.Name(annotation.Get("Subtype")) != "Link"
                || file.Array(annotation.Get("Rect")) is not { Items.Count: 4 } rect
                || rect.Items.Select(file.Number).ToArray() is not [{ } x1, { } y1, { } x2, { } y2])
            {
                continue;
            }

            string? address = null;
            if (file.Dictionary(annotation.Get("A")) is { } action && file.Name(action.Get("S")) == "URI" && file.Resolve(action.Get("URI")) is PdfString uri)
            {
                address = Encoding.Latin1.GetString(uri.Bytes);
            }
            else if (file.Resolve(annotation.Get("Dest")) is PdfString name && targets.TryGetValue(PdfTextString.Decode(name.Bytes), out var target))
            {
                address = "/Documents/1/FixedDocument.fdoc#" + target.Name;
            }

            if (address is null || !Uri.TryCreate(address, UriKind.RelativeOrAbsolute, out _))
            {
                warn("XPS: a link whose target cannot be written is left out.");
                continue;
            }

            var (left, top) = device.Apply(Math.Min(x1, x2), Math.Max(y1, y2));
            var (right, bottom) = device.Apply(Math.Max(x1, x2), Math.Min(y1, y2));
            xps.Link(Math.Min(left, right), Math.Min(top, bottom), Math.Abs(right - left), Math.Abs(bottom - top), address);
        }
    }

    private static void WriteCoreProperties(OpcPackageWriter package, DocumentMetadata metadata)
    {
        const string Core = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        const string Dc = "http://purl.org/dc/elements/1.1/";
        if (metadata.Title is null && metadata.Author is null && metadata.Subject is null && metadata.Keywords is not { Count: > 0 })
        {
            return;
        }

        package.AddOverride("/docProps/core.xml", "application/vnd.openxmlformats-package.core-properties+xml");
        package.AddRelationship(string.Empty, new OpcRelationship("R2", "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties", "/docProps/core.xml"));
        package.WriteXmlPart("docProps/core.xml", writer =>
        {
            writer.WriteStartElement("cp", "coreProperties", Core);
            void Element(string prefix, string name, string ns, string? value)
            {
                if (value is not null)
                {
                    writer.WriteElementString(prefix, name, ns, value);
                }
            }

            Element("dc", "title", Dc, metadata.Title);
            Element("dc", "creator", Dc, metadata.Author);
            Element("dc", "subject", Dc, metadata.Subject);
            Element("cp", "keywords", Core, metadata.Keywords is { Count: > 0 } keywords ? string.Join(", ", keywords) : null);
            writer.WriteEndElement();
        });
    }
}

/// <summary>
/// The images and fonts of an XPS package, each written once as a part: every page reads its fonts and images anew, so they
/// are told apart by their content.
/// </summary>
internal sealed class XpsResources(OpcPackageWriter package)
{
    private readonly Dictionary<string, string> _images = new(StringComparer.Ordinal);
    private readonly Dictionary<object, (string Part, XpsFont Font, HashSet<ushort> Glyphs)> _fonts = [];

    /// <summary>The digests of the samples and programs a page shows, by their arrays (it shows the same ones many times); cleared after each page, so that the decoded arrays are not kept.</summary>
    private readonly Dictionary<byte[], string> _digests = new(ReferenceEqualityComparer.Instance);
    private int _count;

    public void EndPage() => _digests.Clear();

    private string Digest(byte[] bytes)
    {
        if (!_digests.TryGetValue(bytes, out var digest))
        {
            digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            _digests[bytes] = digest;
        }

        return digest;
    }

    /// <summary>An image of RGB samples and an alpha plane (a stencil when the samples are missing, in <paramref name="color"/>).</summary>
    public string Image(int width, int height, byte[]? rgb, byte[]? alpha, (double R, double G, double B)? color)
    {
        var key = $"{width} {height} {(rgb is null ? "-" : Digest(rgb))} {(alpha is null ? "-" : Digest(alpha))} {color}";
        if (!_images.TryGetValue(key, out var part))
        {
            byte[] png;
            if (rgb is null)
            {
                var (red, green, blue) = color ?? (0, 0, 0);
                var samples = new byte[(long)width * height * 3];
                for (long pixel = 0; pixel < (long)width * height; pixel++)
                {
                    (samples[pixel * 3], samples[pixel * 3 + 1], samples[pixel * 3 + 2]) = (Byte(red), Byte(green), Byte(blue));
                }

                png = PngEncoder.Encode(width, height, 3, samples, alpha ?? new byte[(long)width * height]);
            }
            else
            {
                png = PngEncoder.Encode(width, height, 3, rgb, alpha);
            }

            part = Add("Images", "png", png);
            _images[key] = part;
        }

        return part;
    }

    /// <summary>Pixels the painter drew, as RGBA; the same pixels on several pages (a shading in a header) are one part.</summary>
    public string Image(int width, int height, byte[] rgba)
    {
        var key = $"rgba {width} {height} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgba))}";
        if (!_images.TryGetValue(key, out var part))
        {
            part = Add("Images", "png", PngEncoder.Encode(width, height, rgba, alpha: true));
            _images[key] = part;
        }

        return part;
    }

    /// <summary>The part of a font whose <paramref name="glyphs"/> a page shows; the fonts are written by <see cref="Complete"/>.</summary>
    public string Font(XpsFont font, IEnumerable<int> glyphs)
    {
        // An installed font is the same object on every page; the PDF's programs are read anew for each page.
        object key = font.StandIn is { } standIn ? standIn : Digest(font.Data);
        if (!_fonts.TryGetValue(key, out var entry))
        {
            entry = ($"/Resources/Fonts/{++_count}.ttf", font, []);
            _fonts[key] = entry;
        }

        foreach (var glyph in glyphs)
        {
            entry.Glyphs.Add((ushort)glyph);
        }

        return entry.Part;
    }

    /// <summary>
    /// Writes the fonts: the PDF's own programs as they are (the PDF writer subset them already), installed fonts subset to
    /// the glyphs the pages show, with their numbers kept.
    /// </summary>
    public void Complete()
    {
        foreach (var (part, font, glyphs) in _fonts.Values)
        {
            // shortcut: a stand-in from a TrueType collection that the subsetter refuses is written whole and shows its first face;
            // fall back to outlines for it if such a font turns up.
            var data = font.StandIn is { } standIn ? TrueTypeSubsetter.TrySubset(standIn, glyphs) ?? font.Data : font.Data;
            package.AddBinaryPart(part[1..], data);
        }
    }

    private string Add(string folder, string extension, byte[] content)
    {
        var name = $"Resources/{folder}/{++_count}.{extension}";
        package.AddBinaryPart(name, content);
        return "/" + name;
    }

    private static byte Byte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
}
