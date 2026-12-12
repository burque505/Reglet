using System.Globalization;

namespace Reglet;

/// <summary>A block box: either block children or inline content (an anonymous block holds the inline runs between blocks).</summary>
internal sealed class CssBlock(CssStyle style)
{
    public CssStyle Style { get; } = style;

    public List<CssBlock> Children { get; } = [];

    /// <summary>The inline content when the box holds no block children.</summary>
    public List<CssInline>? Inlines { get; set; }

    /// <summary>The <c>id</c> of the element, a named destination for links to it.</summary>
    public string? Id { get; init; }

    public CssMarker? Marker { get; set; }

    /// <summary>A replaced element shown as a block (<c>img</c> with <c>display: block</c>).</summary>
    public CssImage? Image { get; init; }

    /// <summary>The element of the box, or null for an anonymous box.</summary>
    public string? Element { get; init; }
}

/// <summary>The marker of a list item.</summary>
internal sealed record CssMarker(string Type, int Ordinal, bool Inside, CssStyle Style);

/// <summary>An inline element's part in the boxes of its text: its link and its background.</summary>
internal sealed class CssSpan(CssStyle style, string? link, CssSpan? parent)
{
    public CssStyle Style { get; } = style;

    public string? Link { get; } = link ?? parent?.Link;

    public CssSpan? Parent { get; } = parent;

    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;
}

internal abstract record CssInline(CssStyle Style, CssSpan? Span);

internal sealed record CssText(string Text, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

internal sealed record CssLineBreak(CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

/// <summary>A named destination inside the text (an inline element with an <c>id</c>).</summary>
internal sealed record CssAnchor(string Name, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

internal sealed record CssImageInline(CssImage Image, CssStyle Style, CssSpan? Span) : CssInline(Style, Span);

/// <summary>A picture with its size in points before CSS sizes it.</summary>
internal sealed record CssImage(byte[] Data, ImageMediaType Type, double Width, double Height);

/// <summary>Builds the box tree of step 10a from the parsed and styled HTML.</summary>
internal sealed class CssBoxBuilder(Action<string> warn, CancellationToken cancellationToken)
{
    private readonly ReaderGuard.MediaBudget _media = new();
    private int _boxes;
    private double _rootFontSize = 12;

    /// <summary>The style of the <c>html</c> element, for the page background.</summary>
    public CssStyle? RootStyle { get; private set; }

    /// <summary>The style of the <c>body</c> element, for the page background.</summary>
    public CssStyle? BodyStyle { get; private set; }

    public CssBlock Build(HtmlNode root)
    {
        var top = CssCascade.Root();
        var block = new CssBlock(top);
        var inlines = new List<CssInline>();
        foreach (var child in root.Children)
        {
            Walk(child, top, null, block, inlines, 0);
        }

        Flush(block, inlines, last: true);
        return block;
    }

    private void Count()
    {
        if (++_boxes > ResourceLimits.Default.MaxBlocks)
        {
            throw new DocumentValidationException("The HTML document has too many boxes.", "html");
        }

        if ((_boxes & 1023) == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private CssBlock BuildBlock(HtmlNode element, CssStyle style, int depth, CssMarker? marker)
    {
        Count();
        var block = new CssBlock(style) { Id = element.Attribute("id"), Element = element.Name, Marker = marker };
        var inlines = new List<CssInline>();
        var ordinal = element.Name == "ol" && int.TryParse(element.Attribute("start"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var start) ? start - 1 : 0;
        foreach (var child in element.Children)
        {
            if (!child.IsText && child.Name == "li" && int.TryParse(child.Attribute("value"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            {
                ordinal = value - 1;
            }

            ordinal = Walk(child, style, null, block, inlines, depth + 1, ordinal);
        }

        Flush(block, inlines, last: true);
        return block;
    }

    /// <summary>Adds a node to the block: text and inline elements to the current inline run, blocks as children. Returns the list counter.</summary>
    private int Walk(HtmlNode node, CssStyle parentStyle, CssSpan? span, CssBlock block, List<CssInline> inlines, int depth, int ordinal = 0)
    {
        if (node.IsText)
        {
            if (node.Text.Length > 0)
            {
                inlines.Add(new CssText(node.Text, parentStyle, span));
            }

            return ordinal;
        }

        var style = CssCascade.Compute(node, parentStyle, _rootFontSize, warn);
        if (node.Name == "html")
        {
            _rootFontSize = style.FontSize;
            RootStyle = style;
        }
        else if (node.Name == "body")
        {
            BodyStyle = style;
        }

        if (style.Display == CssDisplay.None)
        {
            return ordinal;
        }

        Report(style);
        if (node.Name is "input" or "select" or "textarea" or "button" or "svg" or "math" or "iframe" or "object" or "embed"
            or "video" or "audio" or "canvas")
        {
            warn($"HTML to PDF: <{node.Name}> is not drawn in this step.");
            return ordinal;
        }

        if (node.Name == "img")
        {
            var image = Image(node);
            if (image is null)
            {
                if (node.Attribute("alt") is { Length: > 0 } alt)
                {
                    inlines.Add(new CssText(alt, style, span));
                }
            }
            else if (style.Display == CssDisplay.Inline)
            {
                inlines.Add(new CssImageInline(image, style, span));
            }
            else
            {
                Flush(block, inlines, last: false);
                Count();
                block.Children.Add(new CssBlock(style) { Image = image, Id = node.Attribute("id"), Element = "img" });
            }

            return ordinal;
        }

        if (style.Display is CssDisplay.Block or CssDisplay.ListItem)
        {
            Flush(block, inlines, last: false);
            CssMarker? marker = null;
            if (style.Display == CssDisplay.ListItem)
            {
                ordinal++;
                marker = style.ListStyleType == "none" ? null : new CssMarker(style.ListStyleType, ordinal, style.ListStyleInside, style);
            }

            block.Children.Add(BuildBlock(node, style, depth, marker));
            return ordinal;
        }

        if (node.Name == "br")
        {
            inlines.Add(new CssLineBreak(style, span));
            return ordinal;
        }

        Count();
        var link = node.Name == "a" ? Link(node.Attribute("href")) : null;
        var inner = new CssSpan(style, link, span);
        if (node.Attribute("id") is { Length: > 0 } id)
        {
            inlines.Add(new CssAnchor(id, style, inner));
        }
        else if (node.Name == "a" && node.Attribute("name") is { Length: > 0 } name)
        {
            inlines.Add(new CssAnchor(name, style, inner));
        }

        foreach (var child in node.Children)
        {
            ordinal = Walk(child, style, inner, block, inlines, depth + 1, ordinal);
        }

        return ordinal;
    }

    /// <summary>The inline run so far: the block's own content, or an anonymous block once the block has block children.</summary>
    private void Flush(CssBlock block, List<CssInline> inlines, bool last)
    {
        if (inlines.Count == 0)
        {
            return;
        }

        var collapsible = inlines.All(inline => inline is CssText text && !text.Style.PreservesSpaces && string.IsNullOrWhiteSpace(text.Text));
        if (last && block.Children.Count == 0)
        {
            if (!collapsible)
            {
                block.Inlines = [.. inlines];
            }
        }
        else if (!collapsible)
        {
            Count();
            var anonymous = block.Style.Inherit();
            anonymous.Display = CssDisplay.Block;
            block.Children.Add(new CssBlock(anonymous) { Inlines = [.. inlines] });
        }

        inlines.Clear();
    }

    private CssImage? Image(HtmlNode element)
    {
        var source = element.Attribute("src");
        if (source is null || !source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            warn("HTML to PDF: an image that is not a data: URI is not loaded.");
            return null;
        }

        if (HtmlConverter.DecodeDataUri(source, message => warn(message.Replace("HTML: ", "HTML to PDF: ", StringComparison.Ordinal)), _media) is not { } picture)
        {
            return null;
        }

        try
        {
            if (picture.Type == ImageMediaType.Svg)
            {
                var (width, height) = SvgMetadata.Read(picture.Data) ?? (300 * CssValues.Pixel, 150 * CssValues.Pixel);
                return new CssImage(picture.Data, picture.Type, width, height);
            }

            var info = ImageInfo.Read(picture.Data);
            if ((long)info.PixelWidth * info.PixelHeight > ResourceLimits.Default.MaxImagePixels)
            {
                warn("HTML to PDF: an image exceeds the pixel limit and is not drawn.");
                return null;
            }

            return new CssImage(picture.Data, picture.Type, info.PixelWidth * CssValues.Pixel, info.PixelHeight * CssValues.Pixel);
        }
        catch (ImageException exception)
        {
            warn($"HTML to PDF: an image cannot be read ({exception.Message}).");
            return null;
        }
    }

    /// <summary>A link target that is safe to write: an internal <c>#name</c> or an absolute URI of a known scheme.</summary>
    private static string? Link(string? href)
    {
        var target = href?.Trim();
        if (string.IsNullOrEmpty(target))
        {
            return null;
        }

        if (target.StartsWith('#'))
        {
            return target.Length > 1 ? target : null;
        }

        return Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "ftp" or "tel" ? target : null;
    }

    /// <summary>What step 10a lays out otherwise than CSS says, reported once per kind.</summary>
    private void Report(CssStyle style)
    {
        if (style.DisplayAsBlock is { } display)
        {
            warn(display.StartsWith("table", StringComparison.Ordinal) || display == "inline-table"
                ? "HTML to PDF: tables are laid out as blocks in this step."
                : $"HTML to PDF: display '{display}' is laid out as a block in this step.");
        }

        if (style.Float is "left" or "right")
        {
            warn("HTML to PDF: floats are laid out in the flow in this step.");
        }

        if (style.Position is "absolute" or "fixed" or "relative" or "sticky")
        {
            warn($"HTML to PDF: position '{style.Position}' is laid out as static in this step.");
        }
    }
}
