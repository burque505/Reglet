namespace Reglet;

/// <summary>Options of <see cref="HtmlPdfWriter"/>.</summary>
public sealed record HtmlPdfOptions
{
    /// <summary>The options with their defaults: A4, 10 mm margins, the default PDF options.</summary>
    public static HtmlPdfOptions Default { get; } = new();

    /// <summary>The paper when the document has no <c>@page</c> rule with a <c>size</c>; A4 by default.</summary>
    public PageSize PageSize { get; init; } = PageSize.A4;

    /// <summary>The page margins when the document's <c>@page</c> rule sets none; 10 mm on each side by default, as Chrome prints.</summary>
    public PageMargins Margins { get; init; } = new(Length.FromMillimeters(10));

    /// <summary>The PDF options: fonts (<see cref="PdfWriteOptions.FontCollection"/>), PDF/A, encryption and the others.</summary>
    public PdfWriteOptions Pdf { get; init; } = PdfWriteOptions.Default;
}

/// <summary>
/// Writes HTML as PDF with a CSS layout (ADR-0053, phase 10): the boxes of CSS 2.1 laid out on pages, not mapped to the
/// document model as <see cref="HtmlDocumentReader"/> does: blocks and inline text with the box model (margins that
/// collapse, padding, borders, backgrounds), lists, tables, floats, positioned boxes, images from <c>data:</c> URIs and
/// pages from <c>@page</c> with their margin boxes and named pages. Nothing is fetched: external style sheets and images
/// are left out.
/// </summary>
public sealed class HtmlPdfWriter
{
    /// <summary>Writes the HTML as PDF.</summary>
    /// <param name="html">The HTML document or fragment.</param>
    /// <param name="output">The stream the PDF is written to.</param>
    /// <param name="options">Paper, margins and PDF options; <see cref="HtmlPdfOptions.Default"/> when null.</param>
    /// <param name="cancellationToken">Cancels the layout and the writing.</param>
    /// <returns>The warnings: what the layout left out or laid out otherwise than CSS says.</returns>
    /// <exception cref="DocumentValidationException">The document is too large (elements, boxes or pages).</exception>
    public Task<WriteResult> WriteAsync(string html, Stream output, HtmlPdfOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(output);
        return WriteCoreAsync(html, output, options ?? HtmlPdfOptions.Default, [], cancellationToken);
    }

    private static async Task<WriteResult> WriteCoreAsync(string html, Stream output, HtmlPdfOptions options, List<string> warnings, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(warnings, StringComparer.Ordinal);
        void Warn(string message)
        {
            if (seen.Add(message))
            {
                warnings.Add(message);
            }
        }

        var canvas = Layout(html, options, Warn, cancellationToken);
        var result = await canvas.WriteAsync(output, cancellationToken).ConfigureAwait(false);
        return new WriteResult(warnings.Select(message => new WriteWarning(message)).Concat(result.Warnings));
    }

    /// <summary>Writes HTML given as bytes, its encoding taken from a byte order mark or <c>&lt;meta charset&gt;</c> (UTF-8 by default).</summary>
    /// <inheritdoc cref="WriteAsync(string, Stream, HtmlPdfOptions?, CancellationToken)"/>
    public Task<WriteResult> WriteAsync(byte[] html, Stream output, HtmlPdfOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(output);
        var warnings = new List<string>();
        var text = HtmlEncoding.Decode(html, message => warnings.Add(message.Replace("HTML: ", "HTML to PDF: ", StringComparison.Ordinal)));
        return WriteCoreAsync(text, output, options ?? HtmlPdfOptions.Default, warnings, cancellationToken);
    }

    // The parts a box tree is split into for pages of another width at most; the pages after keep the width (reported).
    private const int MaxSplits = 100;

    /// <summary>The laid out pages as a canvas.</summary>
    internal static PdfCanvas Layout(string html, HtmlPdfOptions options, Action<string> warn, CancellationToken cancellationToken)
    {
        var root = Normalize(HtmlParser.Parse(html));
        HtmlStylesheet.Apply(root, message => warn(message.Replace("HTML: ", "HTML to PDF: ", StringComparison.Ordinal)), cancellationToken);
        var setup = CssPage.Read(root, options.PageSize, options.Margins, warn);

        var canvas = new PdfCanvas(options.Pdf);
        var fonts = new CssFonts(canvas, options.Pdf.FontCollection);
        var builder = new CssBoxBuilder(warn, cancellationToken);
        var boxes = builder.Build(root);
        // The flow has the width of the first page's area, placed at each page's left margin. A named page of another area
        // width starts a part of the box tree laid out again in that width (step 11c); other pages of another width (a
        // :left page narrower than a :right one) keep the width of the part they are in.
        var first = setup.Box(0, CssLayout.StartName(boxes));
        var layout = new CssLayout(fonts, setup.Box, warn, cancellationToken);
        layout.Layout(boxes, first.Left, first.AreaWidth);
        var splits = new List<(CssBlock, string?)>();
        var width = first.AreaWidth;
        foreach (var (box, name, areaWidth) in layout.NameChanges)
        {
            if (Math.Abs(areaWidth - width) > 0.01 && splits.Count < MaxSplits)
            {
                splits.Add((box, name));
                width = areaWidth;
            }
        }

        if (splits.Count > 0)
        {
            layout = new CssLayout(fonts, setup.Box, warn, cancellationToken);
            layout.Layout(CssSegments.Split(boxes, splits), first.Left, first.AreaWidth);
        }
        if ((builder.RootStyle?.Background ?? builder.BodyStyle?.Background) is { } background)
        {
            layout.PaintCanvas(background);
        }

        // The language of the document (the tagged PDF's /Lang) from <html lang>.
        var language = root.Children.FirstOrDefault(child => child.Name == "html")?.Attribute("lang")?.Trim();
        canvas.Metadata = new DocumentMetadata { Title = Title(root), Language = string.IsNullOrEmpty(language) ? null : language };
        var pages = new List<PdfCanvasPage>();
        var shifts = new double[layout.PageCount];
        for (var i = 0; i < layout.PageCount; i++)
        {
            var paper = layout.PageBox(i);
            var flow = layout.Flow(i);
            pages.Add(canvas.AddPage(new PageSize(Length.FromPoints(paper.Width), Length.FromPoints(paper.Height))));
            shifts[i] = paper.Left - flow.Left;
            if (Math.Abs(paper.AreaWidth - flow.Width) > 0.01)
            {
                warn("HTML to PDF: a page whose area is wider or narrower than the page its content starts on is laid out at the width of that page.");
            }
        }

        foreach (var operation in layout.Operations)
        {
            var shift = shifts[operation.Page];
            pages[operation.Page].Draw(shift == 0 ? operation.Draw : (renderer, images) =>
            {
                renderer.BeginTranslation(shift, 0);
                operation.Draw(renderer, images);
                renderer.EndTranslation();
            });
        }

        foreach (var operation in new CssMarginBoxes(setup, fonts, warn, cancellationToken).Draw(layout.PageNames(), layout.Strings, layout.PageBox))
        {
            pages[operation.Page].Draw(operation.Draw);
        }

        // As in a browser, a link to an id goes to the first element that has it.
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (page, name, y) in layout.Bookmarks)
        {
            if (named.Add(name))
            {
                pages[page].AddBookmark(name, y);
            }
        }

        return canvas;
    }

    /// <summary>The tree with the <c>html</c> and <c>body</c> elements a browser implies when the document leaves them out.</summary>
    internal static HtmlNode Normalize(HtmlNode root)
    {
        var htmlElement = root.Children.FirstOrDefault(child => child.Name == "html");
        if (htmlElement is not null && htmlElement.Children.Any(child => child.Name == "body"))
        {
            return root;
        }

        var result = new HtmlNode { Name = "#root" };
        var newHtml = new HtmlNode { Name = "html", Parent = result };
        result.Children.Add(newHtml);
        if (htmlElement is not null)
        {
            foreach (var (name, value) in htmlElement.Attributes)
            {
                newHtml.Attributes[name] = value;
            }
        }

        var body = new HtmlNode { Name = "body", Parent = newHtml };
        foreach (var child in htmlElement?.Children ?? root.Children)
        {
            if (child.Name == "head")
            {
                newHtml.Children.Add(Clone(child, newHtml));
            }
            else
            {
                body.Children.Add(Clone(child, body));
            }
        }

        newHtml.Children.Add(body);
        return result;
    }

    /// <summary>A copy of a subtree under a new parent, without recursion.</summary>
    private static HtmlNode Clone(HtmlNode node, HtmlNode parent)
    {
        var copy = Copy(node, parent);
        var stack = new Stack<(HtmlNode Source, HtmlNode Target)>();
        stack.Push((node, copy));
        while (stack.Count > 0)
        {
            var (source, target) = stack.Pop();
            foreach (var child in source.Children)
            {
                var childCopy = Copy(child, target);
                target.Children.Add(childCopy);
                stack.Push((child, childCopy));
            }
        }

        return copy;

        static HtmlNode Copy(HtmlNode node, HtmlNode parent)
        {
            var copy = new HtmlNode { Name = node.Name, Text = node.Text, Parent = parent };
            foreach (var (name, value) in node.Attributes)
            {
                copy.Attributes[name] = value;
            }

            return copy;
        }
    }

    private static string? Title(HtmlNode root)
    {
        var stack = new Stack<HtmlNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Name == "title")
            {
                var title = string.Join(' ', node.TextContent().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                return title.Length > 0 ? title : null;
            }

            // The first title in tree order, also one the parser put into the body; titles of SVG, MathML and templates are no document title.
            if (node.Name is "svg" or "math" or "template")
            {
                continue;
            }

            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                if (!node.Children[i].IsText)
                {
                    stack.Push(node.Children[i]);
                }
            }
        }

        return null;
    }
}
