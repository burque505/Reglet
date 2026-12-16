using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>
/// Reads HTML into the content model (ADR-0032): a tolerant subset reader. It maps text, headings, lists, tables, images
/// from <c>data:</c> URIs and links; it never fetches anything and drops scripts and styles.
/// </summary>
public sealed class HtmlDocumentReader : IDocumentReader
{
    /// <inheritdoc />
    public ReadResult Read(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReaderGuard.ReadAllBounded(input, "HTML");
        return ReaderGuard.Run("HTML", () =>
        {
            var warnings = new List<ReadWarning>();
            var html = HtmlEncoding.Decode(bytes, message => HtmlConverter.Warn(warnings, message));
            var root = HtmlParser.Parse(html);
            HtmlStylesheet.Apply(root, message => HtmlConverter.Warn(warnings, message), cancellationToken);
            var converter = new HtmlConverter(warnings, cancellationToken);
            return converter.Convert(root);
        });
    }

    /// <summary>
    /// Writes HTML as XHTML, so an XML parser reads it: the tree as a browser builds it (implied end tags, void elements
    /// such as <c>&lt;meta&gt;</c> or <c>&lt;br&gt;</c>, unquoted attributes, any case) in XML syntax with lowercase
    /// names, under <c>&lt;!DOCTYPE html&gt;</c>. Comments, scripts and processing instructions are left out, and so are
    /// tags and attributes whose names XML cannot take (their content stays). The text and the style sheets are kept.
    /// </summary>
    /// <param name="html">The HTML, for example HTML 4 written by a program.</param>
    /// <exception cref="DocumentValidationException">The HTML has too many elements.</exception>
    public static string ToXhtml(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        return HtmlXhtml.Write(html);
    }

    /// <summary>
    /// Writes HTML bytes as XHTML (see <see cref="ToXhtml(string)"/>), read in their character set as the reader reads
    /// them: a byte order mark, else the <c>charset</c> of a meta tag (Windows-1252, ISO-8859-1, UTF-16), else UTF-8. The
    /// XHTML is text, so its meta tags name UTF-8, the encoding it is saved in.
    /// </summary>
    /// <param name="html">The HTML file's bytes.</param>
    /// <exception cref="DocumentValidationException">The HTML has too many elements.</exception>
    public static string ToXhtml(byte[] html)
    {
        ArgumentNullException.ThrowIfNull(html);
        return HtmlXhtml.Write(HtmlEncoding.Decode(html, _ => { }), utf8: true);
    }
}

/// <summary>Finds the character set of an HTML byte stream: a byte order mark, then a meta tag in the first 1,024 bytes.</summary>
internal static class HtmlEncoding
{
    internal static string Decode(byte[] bytes, Action<string> warn)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        var head = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 1024));
        var index = head.IndexOf("charset", StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            var start = index + "charset".Length;
            while (start < head.Length && (head[start] is '=' or ' ' or '"' or '\''))
            {
                start++;
            }

            var end = start;
            while (end < head.Length && (char.IsLetterOrDigit(head[end]) || head[end] is '-' or '_'))
            {
                end++;
            }

            switch (head[start..end].ToLowerInvariant())
            {
                case "utf-8" or "utf8" or "":
                    break;
                case "iso-8859-1" or "latin1" or "windows-1252" or "cp1252" or "us-ascii" or "ascii":
                    return DecodeWindows1252(bytes);
                case "utf-16" or "utf-16le":
                    return Encoding.Unicode.GetString(bytes);
                case "utf-16be":
                    return Encoding.BigEndianUnicode.GetString(bytes);
                default:
                    warn("HTML: the character set the file names is not known; the file is read as UTF-8.");
                    break;
            }
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static readonly char[] Cp1252High =
    [
        '€', '\u0081', '‚', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', 'Š', '‹', 'Œ', '\u008D', 'Ž', '\u008F',
        '\u0090', '‘', '’', '“', '”', '•', '–', '—', '˜', '™', 'š', '›', 'œ', '\u009D', 'ž', 'Ÿ',
    ];

    internal static string DecodeWindows1252(byte[] bytes)
    {
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            chars[i] = bytes[i] is >= 0x80 and <= 0x9F ? Cp1252High[bytes[i] - 0x80] : (char)bytes[i];
        }

        return new string(chars);
    }
}

/// <summary>The character formatting while walking the tree.</summary>
internal sealed record HtmlFormat
{
    internal bool Bold { get; init; }

    internal bool Italic { get; init; }

    internal bool Underline { get; init; }

    internal bool Strike { get; init; }

    internal TextBaseline? Baseline { get; init; }

    internal Color? Color { get; init; }

    internal Color? Background { get; init; }

    internal string? Family { get; init; }

    internal double? Size { get; init; }

    internal bool Preformatted { get; init; }
}

/// <summary>Walks the parsed tree and builds the blocks.</summary>
internal sealed class HtmlConverter(List<ReadWarning> warnings, CancellationToken cancellationToken)
{
    private const string BulletList = "html-bullet";
    private const string NumberList = "html-number";
    private const double BaseSize = 11;
    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal)
    {
        "p", "div", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "table", "pre", "blockquote", "hr", "center", "section",
        "article", "aside", "header", "footer", "nav", "main", "figure", "figcaption", "address", "form", "fieldset", "dl", "dt", "dd",
        "details", "summary", "li", "body", "html",
    };

    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal)
    {
        "script", "style", "head", "noscript", "template", "meta", "link", "title",
    };

    private static readonly HashSet<string> Embedded = new(StringComparer.Ordinal)
    {
        "iframe", "object", "embed", "video", "audio", "canvas", "svg", "math", "map",
    };

    private static readonly HashSet<string> FormControls = new(StringComparer.Ordinal)
    {
        "input", "select", "textarea", "button", "datalist",
    };

    private readonly ReaderGuard.MediaBudget _media = new();

    /// <summary>The input types of HTML that are not form fields here.</summary>
    private static readonly HashSet<string> InputTypes = new(StringComparer.Ordinal)
    {
        "button", "color", "date", "datetime-local", "file", "hidden", "image", "month", "range", "reset", "submit", "time", "week",
    };
    private int _blocks;
    private bool _usesBullet;
    private bool _usesNumber;
    private string? _title;

    internal static void Warn(List<ReadWarning> list, string message) => ReaderGuard.Warn(list, message);

    private void Warn(string message) => Warn(warnings, message);

    internal ReadResult Convert(HtmlNode root)
    {
        _title = FindTitle(root);
        var output = new List<Block>();
        var builder = new Builder(null);
        Flow(root, new HtmlFormat(), builder, output, 0, 0);
        Flush(builder, output);
        if (output.Count == 0)
        {
            output.Add(new Paragraph(new TextRun(string.Empty)));
        }

        var numbering = new List<NumberingDefinition>();
        if (_usesBullet)
        {
            numbering.Add(new NumberingDefinition(BulletList, Enumerable.Range(0, NumberingDefinition.MaxLevels).Select(_ => new NumberingLevel { Kind = ListKind.Bullet })));
        }

        if (_usesNumber)
        {
            numbering.Add(new NumberingDefinition(NumberList, Enumerable.Range(0, NumberingDefinition.MaxLevels).Select(_ => new NumberingLevel { Kind = ListKind.Number })));
        }

        var document = new PortableDocument(new DocumentMetadata { Title = _title }, new Section(output)) { Numbering = numbering };
        return new ReadResult(document, warnings);
    }

    private static string? FindTitle(HtmlNode root)
    {
        var stack = new Stack<HtmlNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.Name == "title")
            {
                var title = Collapse(node.TextContent()).Trim();
                return title.Length == 0 ? null : title;
            }

            if (node.Name is "svg" or "math" or "template")
            {
                continue;
            }

            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(node.Children[i]);
            }
        }

        return null;
    }

    /// <summary>The paragraph that is being built: its inlines, the open run and the images that follow it.</summary>
    private sealed class Builder(ParagraphStyle? style)
    {
        internal ParagraphStyle? Style { get; } = style;

        internal List<Inline> Inlines { get; } = [];

        internal List<Block> Images { get; } = [];

        internal HtmlFormat? RunFormat { get; set; }

        internal StringBuilder Run { get; } = new();

        internal bool PendingSpace { get; set; }

        /// <summary>The format around the first page field; fields have no format of their own and take the paragraph's.</summary>
        internal HtmlFormat? FieldFormat { get; set; }

        /// <summary>How often the inlines were flushed into a paragraph (a block inside a link does that).</summary>
        internal int Flushes { get; set; }

        internal bool HasContent => Inlines.Count > 0 || Run.Length > 0;
    }

    private static string Collapse(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (c is ' ' or '\t' or '\n' or '\r' or '\f')
            {
                space = true;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
        }

        if (space)
        {
            builder.Append(' ');
        }

        return builder.ToString();
    }

    private static TextRun MakeRun(string text, HtmlFormat format) => new(text)
    {
        Bold = format.Bold ? true : null,
        Italic = format.Italic ? true : null,
        Underline = format.Underline ? true : null,
        Strikethrough = format.Strike ? TextStrikethrough.Single : null,
        Baseline = format.Baseline,
        Color = format.Color,
        Background = format.Background,
        FontFamily = format.Family,
        FontSize = format.Size is { } size ? Length.FromPoints(size) : null,
    };

    private static void CloseRun(Builder builder)
    {
        if (builder.Run.Length > 0 && builder.RunFormat is { } format)
        {
            builder.Inlines.Add(MakeRun(builder.Run.ToString(), format));
        }

        builder.Run.Clear();
        builder.RunFormat = null;
    }

    private static void Append(Builder builder, string text, HtmlFormat format)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (builder.RunFormat is not null && builder.RunFormat != format)
        {
            CloseRun(builder);
        }

        builder.RunFormat = format;
        builder.Run.Append(text);
    }

    private static void AppendText(Builder builder, string raw, HtmlFormat format)
    {
        if (format.Preformatted)
        {
            Append(builder, raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\f", string.Empty, StringComparison.Ordinal), format);
            return;
        }

        var text = new StringBuilder(raw.Length);
        var last = builder.PendingSpace || !builder.HasContent;
        foreach (var c in raw)
        {
            var isSpace = c is ' ' or '\t' or '\n' or '\r' or '\f';
            if (isSpace && last)
            {
                continue;
            }

            text.Append(isSpace ? ' ' : c);
            last = isSpace;
        }

        builder.PendingSpace = last;
        Append(builder, text.ToString(), format);
    }

    private void Flush(Builder builder, List<Block> output)
    {
        CloseRun(builder);
        if (builder.Inlines.Count > 0 && builder.Inlines[^1] is TextRun last && last.Text.EndsWith(' '))
        {
            var trimmed = last.Text.TrimEnd(' ');
            builder.Inlines.RemoveAt(builder.Inlines.Count - 1);
            if (trimmed.Length > 0)
            {
                builder.Inlines.Add(CopyWithText(last, trimmed));
            }
        }

        if (builder.Inlines.Count > 0)
        {
            Count();
            var style = builder.Style ?? ParagraphStyle.Default;
            if (builder.FieldFormat is { } field && style.FontSize is null && style.FontFamily is null)
            {
                style = style with
                {
                    FontSize = field.Size is { } size ? Length.FromPoints(size) : null,
                    FontFamily = field.Family,
                };

                // The field takes the paragraph's font; text without a size or font of its own keeps the default it had.
                var pinned = Pin(builder.Inlines, style.FontSize is not null, style.FontFamily is not null);
                builder.Inlines.Clear();
                builder.Inlines.AddRange(pinned);
            }

            // A browser puts a paragraph's top margin after a table; the model only has the space after paragraphs.
            if (output.Count > 0 && output[^1] is TableBlock && style.SpaceBefore is null)
            {
                style = style with { SpaceBefore = Typography.ParagraphSpaceAfter };
            }

            output.Add(new Paragraph(builder.Inlines.ToArray()) { Style = style });
        }

        output.AddRange(builder.Images);
        builder.Inlines.Clear();
        builder.Images.Clear();
        builder.PendingSpace = false;
        builder.FieldFormat = null;
        builder.Flushes++;
    }

    /// <summary>The inlines with the document's default size and font on text runs (also in links) that have none.</summary>
    private static List<Inline> Pin(IEnumerable<Inline> inlines, bool size, bool family)
        => inlines.Select(inline => inline switch
        {
            TextRun run when (size && run.FontSize is null) || (family && run.FontFamily is null) => CopyWithText(
                run,
                run.Text,
                run.FontSize ?? (size ? DocumentDefaults.Default.FontSize : null),
                run.FontFamily ?? (family ? DocumentDefaults.Default.FontFamily : null)),
            Hyperlink link => new Hyperlink(link.Target, Pin(link.Inlines, size, family)),
            _ => inline,
        }).ToList();

    private static TextRun CopyWithText(TextRun run, string text) => CopyWithText(run, text, run.FontSize, run.FontFamily);

    private static TextRun CopyWithText(TextRun run, string text, Length? fontSize, string? fontFamily) => new(text)
    {
        Bold = run.Bold, Italic = run.Italic, Underline = run.Underline, Strikethrough = run.Strikethrough, Baseline = run.Baseline,
        Color = run.Color, Background = run.Background, FontFamily = fontFamily, FontSize = fontSize,
    };

    private void Count()
    {
        if (++_blocks > ResourceLimits.Default.MaxBlocks)
        {
            throw new DocumentValidationException("The HTML document has too many blocks.", "input");
        }
    }

    private void Flow(HtmlNode node, HtmlFormat format, Builder builder, List<Block> output, int depth, int listDepth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReaderGuard.EnsureStack();
        foreach (var child in node.Children)
        {
            if (child.IsText)
            {
                AppendText(builder, child.Text, format);
                continue;
            }

            var name = child.Name!;
            if (Skipped.Contains(name))
            {
                continue;
            }

            if (Embedded.Contains(name))
            {
                Warn($"HTML: <{name}> is not mapped when reading.");
                continue;
            }

            if (FormControls.Contains(name))
            {
                // A field is a block (ADR-0051): the paragraph so far ends before it, as DOCX and ODT place a field.
                if (ReadField(child, format) is { } formField)
                {
                    Flush(builder, output);
                    Count();
                    output.Add(formField);
                }

                continue;
            }

            if (name == "br")
            {
                Append(builder, "\n", format);
                builder.PendingSpace = true;
                continue;
            }

            if (name == "img")
            {
                ReadImage(child, format, builder);
                continue;
            }

            if (BlockTags.Contains(name) || name == "table" || name == "caption")
            {
                Flush(builder, output);
                Block(child, format, output, depth, listDepth, builder.Style);
                continue;
            }

            var inner = HtmlStyles.Apply(format, child, BaseSize);
            if (child.Attribute("data-field") is { } field && PageField(field) is { } pageField)
            {
                // <span data-field="page"> and "pages": the content is only a placeholder for the browser.
                CloseRun(builder);
                builder.Inlines.Add(pageField);
                builder.FieldFormat ??= inner;
                builder.PendingSpace = false;
                continue;
            }

            if (name == "a" && child.Attribute("href") is { } href && !string.IsNullOrWhiteSpace(href))
            {
                CloseRun(builder);
                var start = builder.Inlines.Count;
                var flushes = builder.Flushes;
                Flow(child, inner, builder, output, depth + 1, listDepth);
                CloseRun(builder);

                // A block inside the link flushed the inlines before it: the link holds what follows the block.
                if (builder.Flushes != flushes)
                {
                    start = 0;
                }

                var linked = builder.Inlines.GetRange(start, builder.Inlines.Count - start);
                if (linked.Count > 0 && ReaderGuard.IsAllowedLinkTarget(href))
                {
                    builder.Inlines.RemoveRange(start, linked.Count);
                    builder.Inlines.Add(new Hyperlink(href.Trim(), linked));
                }
                else if (linked.Count > 0)
                {
                    Warn("HTML: a link with a disallowed target is read as text.");
                }

                continue;
            }

            Flow(child, inner, builder, output, depth + 1, listDepth);
        }
    }

    private static Inline? PageField(string name) => name.Trim().ToLowerInvariant() switch
    {
        "page" => new PageNumberField(),
        "pages" => new PageCountField(),
        _ => null,
    };

    private void Block(HtmlNode element, HtmlFormat format, List<Block> output, int depth, int listDepth, ParagraphStyle? outerStyle)
    {
        // A page break before or after a block (CSS page-break-* or break-*), as the HTML writer writes one.
        var css = HtmlStyles.Declarations(element.Attribute("style"));
        static bool Breaks(Dictionary<string, string> css, string side)
            => css.GetValueOrDefault("page-break-" + side)?.Equals("always", StringComparison.OrdinalIgnoreCase) == true
                || css.GetValueOrDefault("break-" + side)?.Equals("page", StringComparison.OrdinalIgnoreCase) == true;
        if (Breaks(css, "before"))
        {
            Count();
            output.Add(new PageBreak());
        }

        BlockContent(element, format, output, depth, listDepth, outerStyle);
        if (Breaks(css, "after"))
        {
            Count();
            output.Add(new PageBreak());
        }
    }

    private void BlockContent(HtmlNode element, HtmlFormat format, List<Block> output, int depth, int listDepth, ParagraphStyle? outerStyle)
    {
        var name = element.Name!;
        var inner = HtmlStyles.Apply(format, element, BaseSize);
        if (IsArea(element))
        {
            ReadArea(element, inner, output, depth, listDepth);
            return;
        }

        var style = HtmlStyles.ParagraphOf(element, outerStyle);
        if (name is "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
        {
            // Only the element's own paragraph takes its top and bottom margin (a div's would go to every paragraph in it).
            var (top, bottom, _) = HtmlStyles.Margins(element, inner.Size ?? BaseSize);
            var heading = name[0] == 'h';
            if (top is not null || bottom is not null)
            {
                style = (style ?? ParagraphStyle.Default) with
                {
                    // A heading with one margin keeps the default of the other (the PDF takes both defaults only when neither is set).
                    SpaceBefore = top is { } t ? Length.FromPoints(t) : heading ? Typography.HeadingSpaceBefore : null,
                    SpaceAfter = bottom is { } b ? Length.FromPoints(b) : heading ? Typography.HeadingSpaceAfter : null,
                };
            }
        }

        switch (name)
        {
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
            {
                var builder = new Builder(null);
                Flow(element, inner, builder, output, depth + 1, listDepth);
                CloseRun(builder);
                if (builder.Inlines.Count > 0 && builder.Inlines[^1] is TextRun last && last.Text.EndsWith(' '))
                {
                    var trimmed = last.Text.TrimEnd(' ');
                    builder.Inlines.RemoveAt(builder.Inlines.Count - 1);
                    if (trimmed.Length > 0)
                    {
                        builder.Inlines.Add(CopyWithText(last, trimmed));
                    }
                }

                if (builder.Inlines.Count > 0)
                {
                    Count();
                    // The heading keeps its style name (Heading1…), which DOCX and ODT write the heading as.
                    var level = (HeadingLevel)(name[1] - '0');
                    output.Add(new Heading(level, builder.Inlines.ToArray()) { Style = (style ?? ParagraphStyle.Default) with { StyleName = style?.StyleName ?? Heading.StyleNameFor(level) } });
                }

                output.AddRange(builder.Images);
                break;
            }

            case "ul" or "ol":
                ReadList(element, inner, output, depth, listDepth + 1);
                break;
            case "table":
                ReadTable(element, inner, output, depth);
                break;
            case "pre":
            {
                var builder = new Builder(style);
                var text = element.TextContent();
                if (text.StartsWith('\n'))
                {
                    text = text[1..];
                }

                var preformatted = inner with { Preformatted = true, Family = inner.Family ?? "Courier New" };
                Append(builder, text.TrimEnd('\n'), preformatted);
                Flush(builder, output);
                break;
            }

            case "hr":
                Warn("HTML: a horizontal rule is not mapped when reading.");
                break;
            case "blockquote":
            {
                var quote = (style ?? ParagraphStyle.Default) with { LeftIndent = Length.FromPoints((style?.LeftIndent?.Points ?? 0) + 36) };
                Container(element, inner, quote, output, depth, listDepth);
                break;
            }

            case "center":
                Container(element, inner, (style ?? ParagraphStyle.Default) with { Alignment = TextAlignment.Center }, output, depth, listDepth);
                break;
            case "dd":
                Container(element, inner, (style ?? ParagraphStyle.Default) with { LeftIndent = Length.FromPoints(36) }, output, depth, listDepth);
                break;
            default:
                Container(element, inner, style, output, depth, listDepth);
                break;
        }
    }

    private int _fields;

    /// <summary>
    /// A form control as a form field (ADR-0051): <c>input</c> of type text (and the other text types), checkbox or
    /// radio, <c>select</c> and <c>textarea</c>; the name from <c>name</c> (else <c>id</c>, else a number), the value,
    /// the checked state, the options, <c>maxlength</c>, <c>readonly</c> (or <c>disabled</c>), <c>required</c>,
    /// <c>title</c> as tool tip, and the size from the CSS <c>width</c> and <c>height</c>. Buttons, hidden and file
    /// inputs are reported and left out.
    /// </summary>
    private static string TrimFirstBreak(string text) => text.StartsWith("\r\n", StringComparison.Ordinal) ? text[2..] : text.StartsWith('\n') ? text[1..] : text;

    private static FormField Resized(FormField field, Length width, Length height) => new(field.Kind, field.Name, width, height, field.Options)
    {
        Value = field.Value,
        Checked = field.Checked,
        ExportValue = field.ExportValue,
        Multiline = field.Multiline,
        MaxLength = field.MaxLength,
        ReadOnly = field.ReadOnly,
        Required = field.Required,
        FontSize = field.FontSize,
        ToolTip = field.ToolTip,
    };

    private FormField? ReadField(HtmlNode element, HtmlFormat format)
    {
        var name = element.Name!;
        var type = name == "input" ? (element.Attribute("type") ?? "text").Trim().ToLowerInvariant() : name;
        FormFieldKind? kind = type switch
        {
            "text" or "email" or "tel" or "url" or "number" or "date" or "search" or "password" or "textarea" => FormFieldKind.Text,
            "checkbox" => FormFieldKind.CheckBox,
            "radio" => FormFieldKind.RadioButton,
            "select" => FormFieldKind.DropDown,
            _ => null,
        };
        if (kind is not { } fieldKind)
        {
            // Only a type HTML knows is named: the warnings carry no values of the file, and each other one would be its own.
            Warn($"HTML: a <{name}{(name == "input" && InputTypes.Contains(type) ? $" type=\"{type}\"" : string.Empty)}> is not a form field Reglet writes; it is left out.");
            return null;
        }

        // A field name has no period (it separates the levels of a PDF field name); empty names get a number.
        var fieldName = (element.Attribute("name") ?? element.Attribute("id") ?? string.Empty).Trim().Replace('.', '_');
        if (fieldName.Length == 0)
        {
            fieldName = "Field" + (++_fields).ToString(CultureInfo.InvariantCulture);
        }

        var style = HtmlStyles.Declarations(element.Attribute("style"));
        format = HtmlStyles.Apply(format, element, BaseSize); // the control's own font size
        var size = format.Size ?? BaseSize;
        Length? Size(string property) => HtmlStyles.ParseLength(style.GetValueOrDefault(property), size) is { } points && points is > 1 and < 5000
            && style[property].Trim().EndsWith('%') == false ? Length.FromPoints(points) : null;
        var entries = element.Children.SelectMany(child => child.Name == "optgroup" ? child.Children : [child]).Where(child => child.Name == "option").ToList();
        var options = fieldKind == FormFieldKind.DropDown
            ? entries
                .Select(option => Collapse(option.TextContent()).Trim()).Where(text => text.Length > 0).ToList()
            : null;
        if (options is [])
        {
            Warn("HTML: a <select> without options is left out.");
            return null;
        }

        try
        {
            var maxLength = int.TryParse(element.Attribute("maxlength"), NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                && limit > 0 && fieldKind == FormFieldKind.Text ? limit : (int?)null;
            var field = new FormField(fieldKind, fieldName, Size("width"), Size("height"), options)
            {
                Value = fieldKind switch
                {
                    // A text area drops one line break right after its start tag, as HTML does.
                    FormFieldKind.Text => name == "textarea" ? TrimFirstBreak(element.TextContent()) : element.Attribute("value"),
                    FormFieldKind.DropDown => entries.Where(option => option.Attribute("selected") is not null)
                        .Select(option => Collapse(option.TextContent()).Trim()).FirstOrDefault(text => text.Length > 0),
                    _ => null,
                },
                Checked = element.Attribute("checked") is not null,
                ExportValue = fieldKind == FormFieldKind.RadioButton ? element.Attribute("value") ?? "on" : null,
                Multiline = name == "textarea",
                MaxLength = maxLength,
                ReadOnly = element.Attribute("readonly") is not null || element.Attribute("disabled") is not null,
                Required = element.Attribute("required") is not null,
                ToolTip = element.Attribute("title") is { Length: > 0 } title ? title : null,
                FontSize = format.Size is { } fontSize ? Length.FromPoints(fontSize) : null,
            };
            if (type is "password" or "date" or "number")
            {
                Warn($"HTML: an <input type=\"{type}\"> is read as a plain text field.");
            }

            return field;
        }
        catch (ArgumentException exception)
        {
            Warn($"HTML: a form field is left out: {exception.Message}");
            return null;
        }
    }

    /// <summary>A box with a height and position:relative whose element children are placed absolutely (ADR-0048).</summary>
    private static bool IsArea(HtmlNode element)
    {
        var style = HtmlStyles.Declarations(element.Attribute("style"));
        return style.GetValueOrDefault("position")?.Trim() == "relative" && style.ContainsKey("height")
            && element.Children.Any(child => !child.IsText && Absolute(child));
    }

    private static bool Absolute(HtmlNode element) => HtmlStyles.Declarations(element.Attribute("style")).GetValueOrDefault("position")?.Trim() == "absolute";

    /// <summary>
    /// A positioned area (ADR-0048): each absolutely placed child becomes a text box at its left/top with its width and
    /// height (its text, border and background), a box without text a rectangle, a box of no height or width a line.
    /// The area is as wide as its width, else as its items reach.
    /// </summary>
    private void ReadArea(HtmlNode element, HtmlFormat format, List<Block> output, int depth, int listDepth)
    {
        var style = HtmlStyles.Declarations(element.Attribute("style"));
        var height = HtmlStyles.ParseLength(style["height"], BaseSize) ?? 0;
        var items = new List<DrawingShape>();
        foreach (var child in element.Children)
        {
            if (child.IsText)
            {
                if (!string.IsNullOrWhiteSpace(child.Text))
                {
                    Warn("HTML: text in a positioned area outside its placed boxes is not read.");
                }

                continue;
            }

            if (!Absolute(child))
            {
                Warn("HTML: an element in a positioned area that is not placed absolutely is not read.");
                continue;
            }

            if (Item(child, format, depth, listDepth, height) is { } item)
            {
                items.Add(item);
            }
        }

        var width = HtmlStyles.ParseLength(style.GetValueOrDefault("width"), 0) is { } given && !style["width"].Trim().EndsWith('%') ? given
            : items.Select(item => (item.OffsetX?.Points ?? 0) + item.Width.Points).DefaultIfEmpty(1).Max();
        if (height <= 0 || width <= 0 || !double.IsFinite(width) || !double.IsFinite(height) || items.Count > PositionedArea.MaxItems)
        {
            Warn("HTML: a positioned area without a height or with too many items is not read.");
            return;
        }

        Count();
        output.Add(new PositionedArea(Length.FromPoints(width), Length.FromPoints(height), items));
    }

    private DrawingShape? Item(HtmlNode child, HtmlFormat format, int depth, int listDepth, double areaHeight)
    {
        var style = HtmlStyles.Declarations(child.Attribute("style"));
        double? Size(string name) => HtmlStyles.ParseLength(style.GetValueOrDefault(name), BaseSize) is { } value && double.IsFinite(value) ? Math.Max(0, value) : null;
        var left = Size("left") ?? 0;
        var top = Size("top") ?? 0;
        var width = Size("width") ?? 0;
        var height = Size("height") ?? Math.Max(0, areaHeight - top);
        var (outline, outlineWidth) = Border(style.GetValueOrDefault("border") ?? style.GetValueOrDefault("border-top") ?? style.GetValueOrDefault("border-left"));
        var fill = HtmlStyles.ParseColor(style.GetValueOrDefault("background-color") ?? style.GetValueOrDefault("background"));
        var blocks = new List<Block>();
        Container(child, HtmlStyles.Apply(format, child, BaseSize), HtmlStyles.ParagraphOf(child, null), blocks, depth, listDepth);
        if (blocks.Any(block => block is not (Paragraph or Heading or FormField)))
        {
            Warn("HTML: a positioned box holds paragraphs, headings and form fields only; lists, tables and images in it are not read.");
            blocks.RemoveAll(block => block is not (Paragraph or Heading or FormField));
        }

        // A box that holds only a field is the field's frame (ADR-0051): the field takes the box's size.
        if (blocks is [FormField only] && width > 1 && height > 1)
        {
            blocks[0] = Resized(only, Length.FromPoints(width), Length.FromPoints(height));
        }

        var kind = blocks.Count > 0 ? ShapeKind.TextBox
            : width == 0 || height == 0 ? ShapeKind.Line
            : ShapeKind.Rectangle;
        if (kind == ShapeKind.Line && (outline is null || (width == 0 && height == 0)) || kind == ShapeKind.TextBox && (width == 0 || height == 0)
            || kind == ShapeKind.Rectangle && outline is null && fill is null)
        {
            return null;
        }

        return new DrawingShape(kind, Length.FromPoints(width), Length.FromPoints(height), kind == ShapeKind.TextBox ? blocks : null)
        {
            OffsetX = Length.FromPoints(left),
            OffsetY = Length.FromPoints(top),
            Outline = outline,
            Fill = fill,
            OutlineWidth = Length.FromPoints(outlineWidth is > 0 and var thickness ? thickness : 1),
        };
    }

    /// <summary>A CSS border shorthand ("0.5pt solid #000"): its colour (black when none is given) and width.</summary>
    private static (Color? Color, double? Width) Border(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains("none", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        double? width = null;
        Color? color = null;
        foreach (var part in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (char.IsDigit(part[0]) || part[0] == '.')
            {
                width = HtmlStyles.ParseLength(part, BaseSize);
            }
            else
            {
                color ??= HtmlStyles.ParseColor(part);
            }
        }

        return (color ?? new Color(0, 0, 0), width);
    }

    private void Container(HtmlNode element, HtmlFormat format, ParagraphStyle? style, List<Block> output, int depth, int listDepth)
    {
        var builder = new Builder(style);
        Flow(element, format, builder, output, depth + 1, listDepth);
        Flush(builder, output);
    }

    private void ReadList(HtmlNode list, HtmlFormat format, List<Block> output, int depth, int level)
    {
        var ordered = list.Name == "ol";
        _usesBullet |= !ordered;
        _usesNumber |= ordered;
        var items = new List<ListItem>();
        foreach (var li in list.Children.Where(child => child.Name == "li"))
        {
            var inner = HtmlStyles.Apply(format, li, BaseSize);
            var blocks = new List<Block>();
            var builder = new Builder(HtmlStyles.ParagraphOf(li, null));
            Flow(li, inner, builder, blocks, depth + 1, level);
            Flush(builder, blocks);
            if (blocks.Count == 0)
            {
                blocks.Add(new Paragraph(new TextRun(string.Empty)));
            }

            items.Add(new ListItem(blocks));
        }

        if (items.Count == 0)
        {
            return;
        }

        Count();
        output.Add(new ListBlock(ordered ? NumberList : BulletList, items) { NestingLevel = Math.Min(level, ListBlock.MaxNestingLevel) });
    }

    private void ReadTable(HtmlNode table, HtmlFormat format, List<Block> output, int depth)
    {
        var rows = new List<(HtmlNode Row, bool InHead)>();
        foreach (var child in table.Children)
        {
            if (child.Name == "tr")
            {
                rows.Add((child, false));
            }
            else if (child.Name is "thead" or "tbody" or "tfoot")
            {
                rows.AddRange(child.Children.Where(row => row.Name == "tr").Select(row => (row, child.Name == "thead")));
            }
            else if (child.Name == "caption")
            {
                var caption = new List<Block>();
                Container(child, format, null, caption, depth, 0);
                output.AddRange(caption);
            }
        }

        var cellCount = 0;
        var tableRows = new List<TableRow>();
        foreach (var (row, inHead) in rows)
        {
            var cells = new List<TableCell>();
            var allHeader = true;
            foreach (var cell in row.Children.Where(child => child.Name is "td" or "th"))
            {
                allHeader &= cell.Name == "th";
                if (++cellCount > ResourceLimits.Default.MaxTableCells)
                {
                    throw new DocumentValidationException("The HTML table has too many cells.", "input");
                }

                var inner = HtmlStyles.Apply(format, cell, BaseSize);
                var blocks = new List<Block>();
                var builder = new Builder(HtmlStyles.ParagraphOf(cell, null));
                Flow(cell, cell.Name == "th" ? inner with { Bold = true } : inner, builder, blocks, depth + 1, 0);
                Flush(builder, blocks);
                if (blocks.Count == 0)
                {
                    blocks.Add(new Paragraph(new TextRun(string.Empty)));
                }

                cells.Add(new TableCell(blocks)
                {
                    ColumnSpan = Span(cell.Attribute("colspan")),
                    RowSpan = Span(cell.Attribute("rowspan")),
                    Background = HtmlStyles.BackgroundOf(cell),
                    Alignment = HtmlStyles.AlignmentOf(cell) ?? TextAlignment.Left,
                });
            }

            if (cells.Count > 0)
            {
                tableRows.Add(new TableRow(cells) { IsHeader = inHead || allHeader });
            }
        }

        if (tableRows.Count == 0)
        {
            return;
        }

        try
        {
            Count();
            // As in a browser: no grid without a border attribute, columns sized by their content unless widths are given.
            var border = int.TryParse(table.Attribute("border"), NumberStyles.None, CultureInfo.InvariantCulture, out var width) && width > 0
                ? new ParagraphBorder()
                : ParagraphBorder.None;
            var percents = ColumnPercents(table, rows, tableRows);
            // table-layout:fixed as in a browser: the widths of the first row (or col elements), the rest shared equally,
            // whatever the content; a word wider than its column breaks inside.
            var fixedLayout = HtmlStyles.Declarations(table.Attribute("style")).GetValueOrDefault("table-layout")?.Trim().Equals("fixed", StringComparison.OrdinalIgnoreCase) == true;
            output.Add(new TableBlock(tableRows)
            {
                Border = border,
                ColumnWidthPercents = percents,
                AutoFit = percents is null && !fixedLayout,
                FixedColumnWidths = fixedLayout,
                WidthPercent = TableWidthPercent(table),
            });
        }
        catch (ArgumentException)
        {
            Warn("HTML: a table with inconsistent rows is read as text.");
            foreach (var cell in tableRows.SelectMany(row => row.Cells))
            {
                output.AddRange(cell.Blocks);
            }
        }
    }

    /// <summary>
    /// Column widths in percent from <c>col</c> elements or, without them, from the cells of the first row; columns
    /// without a width share the rest. Null when no column has a percent width or the widths do not fit the table.
    /// </summary>
    // shortcut: only percent widths are read (pixel widths are ignored); add pixels when templates need fixed widths.
    private IReadOnlyList<double>? ColumnPercents(HtmlNode table, List<(HtmlNode Row, bool InHead)> rows, List<TableRow> tableRows)
    {
        var cols = table.Children.SelectMany(child => child.Name == "colgroup" ? child.Children : [child]).Where(child => child.Name == "col").ToList();
        // The width of a col applies to each column it spans; the width of a cell to all its columns together.
        var sources = cols.Count > 0
            ? cols.Select(col => (Node: col, Span: Span(col.Attribute("span")), Share: 1))
            : rows.Count > 0
                ? rows[0].Row.Children.Where(cell => cell.Name is "td" or "th").Select(cell => (Node: cell, Span: Span(cell.Attribute("colspan")), Share: Span(cell.Attribute("colspan"))))
                : [];
        var columns = tableRows.Max(row => row.Cells.Sum(cell => cell.ColumnSpan));
        var declared = new List<double?>();
        foreach (var (node, span, share) in sources)
        {
            // More declared columns than the table has cannot fit; stop before many col spans grow the list.
            if (declared.Count > columns)
            {
                break;
            }

            declared.AddRange(Enumerable.Repeat(Percent(node) / share, span));
        }

        if (declared.All(percent => percent is null))
        {
            return null;
        }

        var known = declared.Sum(percent => percent ?? 0);
        var missing = declared.Count(percent => percent is null);
        if (declared.Count != columns || known > 100 + 1e-9 || (missing > 0 && known >= 100))
        {
            Warn("HTML: column widths that do not fit the table are ignored.");
            return null;
        }

        return declared.Select(percent => percent ?? (100 - known) / missing).ToArray();
    }

    /// <summary>
    /// The width of a table in percent of the text width: a percent width as it is, an absolute one (cm, mm, in, pt, px)
    /// against the text width of the default page, at most 100 % (a table wider than the text shrinks to it, as Reglet
    /// does with wide tables).
    /// </summary>
    // shortcut: an absolute width is measured against the default page (A4, 1 in margins), not the section's; a page set
    // later with other margins changes the result only for tables narrower than the text.
    private static double? TableWidthPercent(HtmlNode table)
    {
        if (Percent(table) is { } percent)
        {
            return percent <= TableBlock.MaxWidthPercent ? percent : null;
        }

        var value = (HtmlStyles.Declarations(table.Attribute("style")).GetValueOrDefault("width") ?? table.Attribute("width"))?.Trim();
        if (value is null || value.EndsWith('%') || value.EndsWith("em", StringComparison.OrdinalIgnoreCase) || HtmlStyles.ParseLength(value, BaseSize) is not { } points || points <= 0)
        {
            return null;
        }

        var textWidth = PageSize.A4.Width.Points - PageMargins.Normal.Left.Points - PageMargins.Normal.Right.Points;
        return Math.Min(100, Math.Max(1, points / textWidth * 100));
    }

    /// <summary>A width in percent from the <c>style</c> or the <c>width</c> attribute; null for other units.</summary>
    private static double? Percent(HtmlNode element)
    {
        var value = (HtmlStyles.Declarations(element.Attribute("style")).GetValueOrDefault("width") ?? element.Attribute("width"))?.Trim();
        return value is [.., '%'] && double.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent)
            // Below 0.1 % a browser keeps the content's width; the column is one without a width of its own.
            && double.IsFinite(percent) && percent >= 0.1
            ? percent
            : null;
    }

    private static int Span(string? value)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var span) ? Math.Clamp(span, 1, TableCell.MaxSpan) : 1;

    private void ReadImage(HtmlNode element, HtmlFormat format, Builder builder)
    {
        var alt = element.Attribute("alt") ?? string.Empty;
        var image = DataUri(element.Attribute("src"));
        if (image is null)
        {
            // A data: URI that cannot be read has been reported where it was decoded.
            if (element.Attribute("src")?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) != true)
            {
                Warn("HTML: an image that is not a data: URI is not read (nothing is fetched).");
            }

            if (alt.Length > 0)
            {
                AppendText(builder, alt, format);
            }

            return;
        }

        try
        {
            Count();
            var block = new ImageBlock(image.Value.Data, image.Value.Type)
            {
                AltText = alt.Length > 0 ? alt : null,
                Width = PixelLength(element.Attribute("width")),
                Height = PixelLength(element.Attribute("height")),
            };
            CloseRun(builder);
            builder.Images.Add(block);
        }
        catch (ArgumentException)
        {
            Warn("HTML: an image that cannot be decoded is not read.");
            if (alt.Length > 0)
            {
                AppendText(builder, alt, format);
            }
        }
    }

    private static Length? PixelLength(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var text = value.Trim();
        if (text.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^2];
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var pixels) && pixels is > 0 and < 100_000
            ? Length.FromPoints(pixels * 0.75)
            : null;
    }

    private (byte[] Data, ImageMediaType Type)? DataUri(string? source) => DecodeDataUri(source, Warn, _media);

    /// <summary>The picture of a <c>data:</c> URI (PNG, JPEG, SVG; GIF, BMP, TIFF and metafiles converted), charged against <paramref name="media"/>.</summary>
    internal static (byte[] Data, ImageMediaType Type)? DecodeDataUri(string? source, Action<string> warn, ReaderGuard.MediaBudget media)
    {
        if (source is null || !source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var comma = source.IndexOf(',', StringComparison.Ordinal);
        if (comma < 0)
        {
            warn("HTML: an image data: URI cannot be decoded.");
            return null;
        }

        var header = source[5..comma].ToLowerInvariant();
        var type = header.Split(';')[0] switch
        {
            "image/png" => ImageMediaType.Png,
            "image/jpeg" or "image/jpg" => ImageMediaType.Jpeg,
            "image/svg+xml" => ImageMediaType.Svg,

            // Converted to PNG below (ADR-0053).
            "image/gif" or "image/bmp" or "image/x-ms-bmp" or "image/tiff" => ImageMediaType.Png,
            _ => (ImageMediaType?)null,
        };
        if (type is null)
        {
            warn("HTML: an image of a type other than PNG, JPEG, SVG, GIF, BMP or TIFF is not read.");
            return null;
        }

        var payload = source[(comma + 1)..];
        if (payload.Length > ResourceLimits.Default.MaxImageBytes * 4 / 3 + 16)
        {
            warn("HTML: an image exceeds the size limit and is not read.");
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = header.Contains(";base64", StringComparison.Ordinal)
                ? System.Convert.FromBase64String(payload.Replace(" ", string.Empty, StringComparison.Ordinal))
                : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
        }
        catch (FormatException)
        {
            warn("HTML: an image data: URI cannot be decoded.");
            return null;
        }

        // The bytes decide the type: BMP, GIF and TIFF become PNG, a picture under another MIME type is taken as it is.
        return ImageConversion.ForReading(bytes, type.Value, "HTML", "data: URI", warn, media);
    }
}
