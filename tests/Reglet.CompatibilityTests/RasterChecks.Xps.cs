using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Reglet;

/// <summary>
/// XPS (ADR-0053 phase 8): a document laid out by the PDF writer and each page translated by the painter in vector mode;
/// the package's parts and relationships, text as glyphs of a subset font, links, the outline, and what XPS cannot draw as
/// images in their place.
/// </summary>
internal static partial class RasterChecks
{
    private static readonly XNamespace XpsNs = "http://schemas.microsoft.com/xps/2005/06";

    private static void Xps()
    {
        XpsDocuments();
        XpsPages();
    }

    private static void XpsDocuments()
    {
        var document = new PortableDocument(new DocumentMetadata { Title = "XPS check", Author = "Reglet" }, new Section(new Block[]
        {
            new Heading(HeadingLevel.Level1, new TextRun("AOA")),
            new Paragraph(new Inline[] { new TextRun("AOAOA OAOAO "), new Hyperlink("https://example.com/a?b=1&c=2", "CACA"), new TextRun(" "), new Hyperlink("#Far", "SASA") }),
            new ImageBlock(RenderFixtures.CreatePng(4, 2, 200, 10, 10), ImageMediaType.Png),
            new PageBreak(),
            new Paragraph(new Inline[] { new Bookmark("Far"), new TextRun("AAAA OOOO") }),
        }));

        // The standard fonts the layout leaves unembedded are drawn by the test font standing in for Helvetica.
        var options = new PdfWriteOptions { FontCollection = FontCollection.Empty.Add("Arimo", FontFace.Load(TestTrueType())) };
        using var output = new MemoryStream();
        var result = new XpsDocumentWriter().WriteAsync(document, output, options).GetAwaiter().GetResult();
        Require(result.Warnings.Count == 0, "XPS: no warnings: " + string.Join(" | ", result.Warnings.Select(warning => warning.Message)));
        var package = XpsPackage.Read(output.ToArray());

        Require(package.Pages.Count == 2, $"XPS: two pages, not {package.Pages.Count}");
        var text = string.Concat(package.Pages.SelectMany(page => page.Descendants(XpsNs + "Glyphs")).Select(glyphs => (string?)glyphs.Attribute("UnicodeString")));
        Require(text.Contains("AOAOA") && text.Contains("OAOAO") && text.Contains("AAAA") && text.Contains("CACA"), "XPS: the text as glyphs: " + text);
        Require(!package.Pages.SelectMany(page => page.Descendants(XpsNs + "Path")).Any(path => ((string?)path.Attribute("Data"))?.Length > 2000), "XPS: no text drawn as outlines");

        // One font part, subset to what is shown, its glyph numbers kept; and an image part.
        var fonts = package.Parts.Keys.Where(name => name.EndsWith(".ttf", StringComparison.Ordinal)).ToList();
        Require(fonts.Count == 1 && TrueTypeProgram.Load(package.Parts[fonts[0]]) is TrueTypeProgram font && font.Outline(1) is not null
            && font.GlyphCount == 8 && package.Parts[fonts[0]].Length < TestTrueType().Length / 4,
            "XPS: one font, subset with its glyph numbers kept: " + string.Join(", ", fonts.Select(name => $"{name} {package.Parts[name].Length} bytes")));
        Require(package.Parts.Keys.Any(name => name.EndsWith(".png", StringComparison.Ordinal)), "XPS: the image as a PNG part");

        // Each page names what it draws as required resources; every relationship's target is a part.
        foreach (var (page, index) in package.Pages.Select((page, index) => (page, index + 1)))
        {
            var used = page.Descendants().SelectMany(element => element.Attributes())
                .Where(attribute => attribute.Name.LocalName is "FontUri" or "ImageSource").Select(attribute => attribute.Value.TrimStart('/')).ToHashSet();
            var required = package.Targets($"Documents/1/Pages/{index}.fpage").ToHashSet();
            Require(used.IsSubsetOf(required), $"XPS: page {index} requires what it draws: {string.Join(", ", used.Except(required))}");
        }

        Require(package.Relationships.All(target => package.Parts.ContainsKey(target)), "XPS: every relationship has its part: " + string.Join(", ", package.Relationships.Where(target => !package.Parts.ContainsKey(target))));

        // Links: the web address as it is, the bookmark as a named element of page 2 listed in the fixed document.
        var links = package.Pages[0].Descendants(XpsNs + "Path").Select(path => (string?)path.Attribute("FixedPage.NavigateUri")).OfType<string>().ToList();
        Require(links.Contains("https://example.com/a?b=1&c=2") && links.Any(link => link.StartsWith("/Documents/1/FixedDocument.fdoc#", StringComparison.Ordinal)),
            "XPS: both links: " + string.Join(", ", links));
        var target = links.First(link => link.Contains('#'))[(links.First(link => link.Contains('#')).IndexOf('#') + 1)..];
        Require(package.Pages[1].Descendants().Any(element => (string?)element.Attribute("Name") == target)
            && package.Xml("Documents/1/FixedDocument.fdoc").Descendants(XpsNs + "LinkTarget").Any(link => (string?)link.Attribute("Name") == target),
            "XPS: the bookmark is a link target on page 2");

        // The outline of headings, and the metadata.
        var outline = package.Xml("Documents/1/Structure/DocStructure.struct").Descendants().Where(element => element.Name.LocalName == "OutlineEntry").ToList();
        Require(outline.Count == 1 && (string?)outline[0].Attribute("Description") == "AOA", "XPS: the outline holds the heading");
        Require(Encoding.UTF8.GetString(package.Parts["docProps/core.xml"]).Contains("XPS check"), "XPS: the title");

        Require(Throws<ArgumentNullException>(() => new XpsDocumentWriter().WriteAsync(null!, new MemoryStream()).GetAwaiter().GetResult()), "XPS: no document");
        Require(Throws<ArgumentNullException>(() => new XpsDocumentWriter().WriteAsync(document, null!).GetAwaiter().GetResult()), "XPS: no stream");
    }

    private static void XpsPages()
    {
        // A red rectangle, a dashed stroke, a clip, a shading (as an image, between the two shapes), then a blend mode.
        var shading = "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 100 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [1 0 0] /C1 [0 0 1] /N 1 >> >>";
        var (package, warnings) = TranslatedPage(
            "1 0 0 rg 10 10 20 20 re f 0 0 1 RG 2 w [4 2] 0 d 10 50 m 90 50 l S q 50 50 40 40 re W n /Sh sh 1 1 1 rg 55 55 5 5 re f Q 0 1 0 rg 60 10 20 20 re f /G gs 0 0 0 rg 0 0 5 5 re f",
            "/Resources << /Shading << /Sh 5 0 R >> /ExtGState << /G 6 0 R >> >>",
            [shading, "<< /BM /Multiply >>"]);
        var page = package.Pages[0];
        var elements = page.Descendants(XpsNs + "Path").ToList();
        Require(elements.FindIndex(path => (string?)path.Attribute("Fill") == "#FFFF0000") is var red and >= 0
            && elements.FindIndex(path => path.Descendants(XpsNs + "ImageBrush").Any()) is var picture and >= 0
            && elements.FindIndex(path => (string?)path.Attribute("Fill") == "#FF00FF00") is var green and >= 0
            && red < picture && picture < green,
            "XPS: the shading as an image between the shapes it lies between");
        var dashed = elements.Single(path => path.Attribute("Stroke") is not null);
        Require((string?)dashed.Attribute("StrokeDashArray") == "2 1" && (string?)dashed.Attribute("StrokeThickness") == "2", "XPS: dashes in line widths");
        Require(page.Descendants(XpsNs + "Canvas").Any(canvas => canvas.Attribute("Clip") is not null), "XPS: the clip as a canvas");
        Require(warnings.Any(warning => warning.Contains("blend mode", StringComparison.Ordinal)) && warnings.All(warning => warning.StartsWith("XPS:", StringComparison.Ordinal)),
            "XPS: a blend mode is reported: " + string.Join(" | ", warnings));

        // The same pixels drawn twice (as a shading in each page's header) are one image part, placed twice.
        (package, _) = TranslatedPage("q 0 0 50 50 re W n /Sh sh Q 0 0 0 rg 60 60 5 5 re f q 0 0 50 50 re W n /Sh sh Q",
            "/Resources << /Shading << /Sh 5 0 R >> >>", [shading]);
        var sources = package.Pages[0].Descendants(XpsNs + "ImageBrush").Select(brush => (string?)brush.Attribute("ImageSource")).ToList();
        Require(sources.Count == 2 && sources[0] == sources[1] && package.Parts.Keys.Count(name => name.EndsWith(".png", StringComparison.Ordinal)) == 1,
            "XPS: the same pixels are one image part: " + string.Join(" | ", sources));

        // Clips nested past 64 stop nesting, with a warning; the deepest becomes the box of them all (10 to 15 points here,
        // 8/3 device units a point, y from the top).
        (package, warnings) = TranslatedPage(string.Concat(Enumerable.Repeat("0 0 100 100 re W n ", 100)) + "10 10 5 5 re W n 0 0 100 100 re f");
        var clips = package.Pages[0].Descendants(XpsNs + "Canvas").Where(canvas => canvas.Attribute("Clip") is not null).ToList();
        Require(clips.Count == 64 && ((string)clips[^1].Attribute("Clip")!).StartsWith("F 1 M 26.6667,226.6667 L 40,226.6667", StringComparison.Ordinal)
            && warnings.Any(warning => warning.Contains("64 deep", StringComparison.Ordinal)), "XPS: clips nested 64 deep at most, the deepest their box: " + (string?)clips[^1].Attribute("Clip"));

        // An image on its unit square, its first row at the top.
        (package, _) = TranslatedPage("q 20 0 0 10 30 40 cm /Im Do Q", "/Resources << /XObject << /Im 5 0 R >> >>",
            [Stream("\u00ff\0\0\0\u00ff\0", "/Type /XObject /Subtype /Image /Width 2 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8")]);
        Require((string?)package.Pages[0].Descendants(XpsNs + "Path").Single().Attribute("RenderTransform") == "53.3333,0,0,26.6667,80,133.3333", "XPS: the image's placement");

        // TJ kerning moves the glyph after it: A at 10 points, O after A's width (667) and 1,000 units at 12 points.
        (package, _) = TranslatedPage("BT /F 12 Tf 10 50 Td [(A) -1000 (O)] TJ ET", "/Resources << /Font << /F 5 0 R >> >>",
            ["<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"], FontCollection.Empty.Add("Arimo", FontFace.Load(TestTrueType())));
        var origins = new List<double>();
        foreach (var element in package.Pages[0].Descendants(XpsNs + "Glyphs"))
        {
            var matrix = ((string)element.Attribute("RenderTransform")!).Split(',').Select(value => double.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            var x = matrix[4];
            foreach (var entry in ((string)element.Attribute("Indices")!).Split(';'))
            {
                origins.Add(x);
                var parts = entry.Split(',');
                x += parts.Length > 1 ? matrix[0] * double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
            }
        }

        Require(origins.Count == 2 && Math.Abs(origins[0] - 10 * 8 / 3.0) < 0.01 && Math.Abs(origins[1] - (10 + 1.667 * 12) * 8 / 3.0) < 0.01, "XPS: glyph origins with kerning: " + string.Join(", ", origins));

        // Invisible text (an OCR layer) stays findable as transparent glyphs.
        var fonts = FontCollection.Empty.Add("Arimo", FontFace.Load(TestTrueType()));
        (package, _) = TranslatedPage("BT /F 12 Tf 3 Tr 10 10 Td (AOA) Tj ET", "/Resources << /Font << /F 5 0 R >> >>",
            ["<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"], fonts);
        // The stand-in is stretched to Helvetica's widths, glyph by glyph: glyphs stretched alike share an element.
        var glyphs = package.Pages[0].Descendants(XpsNs + "Glyphs").ToList();
        Require(glyphs.Count > 0 && glyphs.All(element => (string?)element.Attribute("Fill") == "#00000000")
            && string.Concat(glyphs.Select(element => (string?)element.Attribute("UnicodeString"))) == "AOA", "XPS: invisible text as transparent glyphs");

        // Damaged copies of a written document: each gives a package that reads, or is refused as damaged.
        using var pdf = new MemoryStream();
        new PdfDocumentWriter().WriteAsync(PortableDocument.Create().Heading("AOA", level: 1).Paragraph("AOAOA OAOAO").Build(), pdf).GetAwaiter().GetResult();
        var source = pdf.ToArray();
        var random = new Random(8);
        var translated = 0;
        for (var copy = 0; copy < 300; copy++)
        {
            var damaged = (byte[])source.Clone();
            for (var flip = 0; flip < 8; flip++)
            {
                damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            }

            try
            {
                var file = ReaderGuard.Run("PDF", () => PdfFile.Load(damaged, null));
                using var output = new MemoryStream();
                XpsDocumentWriter.Translate(file, new DocumentMetadata(), output, fonts, _ => { }, CancellationToken.None);
                XpsPackage.Read(output.ToArray());
                translated++;
            }
            catch (Exception exception) when (exception is DocumentValidationException or UnsupportedFeatureException)
            {
            }
        }

        Require(translated > 30, $"XPS: damaged copies are translated where they can be read ({translated} of 300)");
    }

    private static (XpsPackage Package, List<string> Warnings) TranslatedPage(string content, string pageExtra = "", string[]? extra = null, FontCollection? fonts = null)
    {
        var warnings = new List<string>();
        using var output = new MemoryStream();
        XpsDocumentWriter.Translate(PdfFile.Load(Page(content, pageExtra, extra), null), new DocumentMetadata(), output, fonts ?? FontCollection.Empty, warnings.Add, CancellationToken.None);
        return (XpsPackage.Read(output.ToArray()), warnings);
    }

    /// <summary>An XPS package read back: its parts, its pages as XML and the targets of its relationships.</summary>
    private sealed class XpsPackage
    {
        public Dictionary<string, byte[]> Parts { get; } = new(StringComparer.Ordinal);

        public List<XDocument> Pages { get; } = [];

        public List<string> Relationships { get; } = [];

        public static XpsPackage Read(byte[] bytes)
        {
            var package = new XpsPackage();
            using (var zip = new ZipArchive(new MemoryStream(bytes)))
            {
                foreach (var entry in zip.Entries)
                {
                    using var stream = entry.Open();
                    using var copy = new MemoryStream();
                    stream.CopyTo(copy);
                    package.Parts[entry.FullName] = copy.ToArray();
                }
            }

            // Every part named by an extension or an override has a content type; every XML part parses.
            var types = package.Xml("[Content_Types].xml").Root!.Elements().ToList();
            foreach (var name in package.Parts.Keys)
            {
                var extension = Path.GetExtension(name).TrimStart('.');
                Require(types.Any(type => (string?)type.Attribute("Extension") == extension || (string?)type.Attribute("PartName") == "/" + name), "XPS: a content type for " + name);
                if (extension is "xml" or "rels" or "fdseq" or "fdoc" or "fpage" or "struct")
                {
                    package.Xml(name);
                }
            }

            foreach (var rels in package.Parts.Keys.Where(name => name.EndsWith(".rels", StringComparison.Ordinal)))
            {
                package.Relationships.AddRange(package.Xml(rels).Root!.Elements().Select(relationship => ((string)relationship.Attribute("Target")!).TrimStart('/')));
            }

            var start = ((string)package.Xml("_rels/.rels").Root!.Elements()
                .Single(relationship => ((string?)relationship.Attribute("Type"))?.EndsWith("/fixedrepresentation", StringComparison.Ordinal) == true)
                .Attribute("Target")!).TrimStart('/');
            var documents = package.Xml(start).Root!.Elements().Select(reference => ((string)reference.Attribute("Source")!).TrimStart('/'));
            foreach (var document in documents)
            {
                foreach (var content in package.Xml(document).Root!.Elements(XpsNs + "PageContent"))
                {
                    package.Pages.Add(package.Xml(((string)content.Attribute("Source")!).TrimStart('/')));
                }
            }

            return package;
        }

        public XDocument Xml(string name) => XDocument.Parse(Encoding.UTF8.GetString(Parts[name]));

        /// <summary>The targets of a part's relationships (the package's for an empty name).</summary>
        public IEnumerable<string> Targets(string source)
        {
            var rels = source.Length == 0 ? "_rels/.rels" : $"{Path.GetDirectoryName(source)!.Replace('\\', '/')}/_rels/{Path.GetFileName(source)}.rels";
            return Parts.ContainsKey(rels) ? Xml(rels).Root!.Elements().Select(relationship => ((string)relationship.Attribute("Target")!).TrimStart('/')) : [];
        }
    }
}
