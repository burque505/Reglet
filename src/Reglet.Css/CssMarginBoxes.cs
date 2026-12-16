using System.Text;

namespace Reglet;

/// <summary>
/// The margin boxes of step 10e (CSS Paged Media §5): the boxes of the <c>@page</c> rules that apply to a page, each laid
/// out by the CSS layout in its place in the page margins, with <c>counter(page)</c> and <c>counter(pages)</c> in its
/// <c>content</c>. The widths of the top and bottom boxes and the heights of the side boxes follow §5.3.2 from their
/// content's widths; a box is aligned by <c>text-align</c> and <c>vertical-align</c> (top, middle, bottom) with the
/// defaults of §5.3. Their text is drawn as an artifact: a pagination of the page, not content of the document.
/// </summary>
internal sealed class CssMarginBoxes(CssPageSetup setup, CssFonts fonts, Action<string> warn, CancellationToken cancellationToken)
{
    private readonly Dictionary<string, (double Min, double Max)> _intrinsic = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _heights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CssOperation>> _laidOut = new(StringComparer.Ordinal);

    /// <summary>A generated margin box: its name, its declarations and the text of its <c>content</c>.</summary>
    private readonly record struct Box(string Name, string Context, string Declarations, string Text);

    /// <summary>The drawings of the margin boxes of every page.</summary>
    /// <param name="names">The name of each page.</param>
    /// <param name="strings">The string-set assignments with their page and y on the paper.</param>
    /// <param name="pageBox">The paper and margins of each page.</param>
    public List<CssOperation> Draw(string?[] names, IEnumerable<(int Page, double Y, CssStringSet Set)> strings, Func<int, CssPageBox> pageBox)
    {
        var result = new List<CssOperation>();
        if (!setup.Rules.Any(rule => rule.Boxes.Count > 0))
        {
            return result;
        }

        // Per page the assignments in document order; the entry value of a name is its last value on the pages before.
        var byPage = strings.ToLookup(item => item.Page);
        var entry = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var page = 0; page < names.Length; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (width, height, top, right, bottom, left) = pageBox(page);
            var areaTop = top;
            var onPage = byPage[page].OrderBy(item => item.Set.Order).ToList();
            var span = new Dictionary<string, (int First, int Last)>(StringComparer.Ordinal);
            for (var i = 0; i < onPage.Count; i++)
            {
                span[onPage[i].Set.Name] = span.TryGetValue(onPage[i].Set.Name, out var known) ? (known.First, i) : (i, i);
            }

            string String(string name, string policy)
            {
                var start = entry.GetValueOrDefault(name, string.Empty);
                if (!span.TryGetValue(name, out var found))
                {
                    return start;
                }

                var first = onPage[found.First];
                return policy switch
                {
                    "start" => first.Y <= areaTop + 0.01 ? first.Set.Value : start,
                    "last" => onPage[found.Last].Set.Value,
                    "first-except" => string.Empty,
                    _ => first.Set.Value,
                };
            }

            var boxes = Boxes(page, names[page], names.Length, String);
            foreach (var item in onPage)
            {
                entry[item.Set.Name] = item.Set.Value;
            }

            if (boxes.Count == 0)
            {
                continue;
            }

            var placed = new List<(Box Box, double X, double Y, double Width, double Height)>();
            void Corner(string name, double x, double y, double w, double h)
            {
                if (boxes.TryGetValue(name, out var box))
                {
                    placed.Add((box, x, y, w, h));
                }
            }

            Corner("top-left-corner", 0, 0, left, top);
            Corner("top-right-corner", width - right, 0, right, top);
            Corner("bottom-left-corner", 0, height - bottom, left, bottom);
            Corner("bottom-right-corner", width - right, height - bottom, right, bottom);
            foreach (var (side, y, h) in new[] { ("top", 0.0, top), ("bottom", height - bottom, bottom) })
            {
                var row = new[] { $"{side}-left", $"{side}-center", $"{side}-right" }.Select(name => boxes.TryGetValue(name, out var box) ? box : (Box?)null).ToArray();
                var sizes = Variable(row, width - left - right, box => Intrinsic(box));
                for (var i = 0; i < 3; i++)
                {
                    if (row[i] is { } box)
                    {
                        placed.Add((box, left + sizes[i].Start, y, sizes[i].Size, h));
                    }
                }
            }

            foreach (var (side, x, w) in new[] { ("left", 0.0, left), ("right", width - right, right) })
            {
                var column = new[] { $"{side}-top", $"{side}-middle", $"{side}-bottom" }.Select(name => boxes.TryGetValue(name, out var box) ? box : (Box?)null).ToArray();
                var sizes = Variable(column, height - top - bottom, box => (HeightAt(box, w), HeightAt(box, w)));
                for (var i = 0; i < 3; i++)
                {
                    if (column[i] is { } box)
                    {
                        placed.Add((box, x, top + sizes[i].Start, w, sizes[i].Size));
                    }
                }
            }

            foreach (var (box, x, y, w, h) in placed)
            {
                if (w > 0 && h > 0)
                {
                    foreach (var operation in LayOut(box, x, y, w, h, height))
                    {
                        result.Add(operation with { Page = page });
                    }
                }
            }
        }

        return result;
    }

    /// <summary>The generated margin boxes of a page: the declarations of the rules that apply, by specificity and then in document order.</summary>
    private Dictionary<string, Box> Boxes(int page, string? name, int pages, Func<string, string, string> strings)
    {
        var rules = setup.Rules.Where(rule => rule.Matches(page, name)).OrderBy(rule => rule.Specificity).ToList();
        var context = Cascade(rules.Select(rule => rule.Context));
        var declarations = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            foreach (var (box, body) in rule.Boxes)
            {
                (declarations.TryGetValue(box, out var bodies) ? bodies : declarations[box] = []).Add(body);
            }
        }

        var boxes = new Dictionary<string, Box>(StringComparer.Ordinal);
        foreach (var (box, bodies) in declarations)
        {
            var text = Cascade(bodies);
            if (Content(HtmlStyles.Declarations(text).GetValueOrDefault("content"), page + 1, pages, strings) is { } content)
            {
                boxes[box] = new Box(box, context, text, content);
            }
        }

        return boxes;
    }

    /// <summary>Declarations in cascade order: the normal ones, then those marked <c>!important</c> (without the mark).</summary>
    private static string Cascade(IEnumerable<string> bodies)
    {
        var normal = new StringBuilder();
        var important = new StringBuilder();
        foreach (var part in bodies.SelectMany(body => body.Split(';')))
        {
            var mark = part.IndexOf("!important", StringComparison.OrdinalIgnoreCase);
            (mark < 0 ? normal.Append(part) : important.Append(part, 0, mark)).Append(';');
        }

        return normal.Append(important).ToString();
    }

    /// <summary>
    /// The text of a <c>content</c> value: strings, <c>counter(page)</c> and <c>counter(pages)</c> with a list style and
    /// <c>string(name, first | start | last | first-except)</c> from <paramref name="strings"/>; null when the box is not
    /// generated (no value, <c>none</c>, <c>normal</c>).
    /// </summary>
    internal string? Content(string? value, int page, int pages, Func<string, string, string>? strings = null)
    {
        value = value?.Trim();
        if (value is null or "" or "none" or "normal")
        {
            return null;
        }

        var text = new StringBuilder();
        var i = 0;
        while (i < value.Length)
        {
            var c = value[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c is '"' or '\'')
            {
                i = String(value, i, text);
            }
            else if (value.AsSpan(i).StartsWith("counter(", StringComparison.OrdinalIgnoreCase))
            {
                var close = value.IndexOf(')', i);
                close = close < 0 ? value.Length : close;
                var arguments = value[(i + 8)..close].Split(',').Select(part => part.Trim().ToLowerInvariant()).ToArray();
                var number = arguments[0] switch
                {
                    "page" => page,
                    "pages" => pages,
                    _ => (int?)null,
                };
                if (number is { } known)
                {
                    text.Append(Counter(known, arguments.Length > 1 ? arguments[1] : "decimal"));
                }
                else
                {
                    // shortcut: only the page counters, no counters of the document.
                    warn($"HTML to PDF: counter({arguments[0]}) in a margin box is not known and left out.");
                }

                i = close + 1;
            }
            else if (value.AsSpan(i).StartsWith("string(", StringComparison.OrdinalIgnoreCase))
            {
                var close = value.IndexOf(')', i);
                close = close < 0 ? value.Length : close;
                var arguments = value[(i + 7)..close].Split(',').Select(part => part.Trim()).ToArray();
                var policy = arguments.Length > 1 ? arguments[1].ToLowerInvariant() : "first";
                if (policy is "first" or "start" or "last" or "first-except")
                {
                    text.Append(strings?.Invoke(arguments[0], policy) ?? string.Empty);
                }
                else
                {
                    warn($"HTML to PDF: string({value[(i + 7)..close]}) in a margin box has an unknown keyword and is left out.");
                }

                i = close + 1;
            }
            else
            {
                // attr(), counters() and the others: left out.
                var end = value.IndexOfAny([' ', '"', '\''], i);
                end = end < 0 ? value.Length : end;
                var close = value.IndexOf(')', i);
                end = close >= 0 && close >= end - 1 && value.IndexOf('(', i) is var open && open >= 0 && open < end ? close + 1 : end;
                warn($"HTML to PDF: {value[i..end]} in the content of a margin box is not supported and left out.");
                i = Math.Max(end, i + 1);
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The assignments of a <c>string-set</c> value (CSS GCPM §1.1): per name the strings, <c>content()</c> (the text of the
    /// element, white space collapsed) and <c>attr()</c> joined. Other parts are reported and left out.
    /// </summary>
    /// <summary>The longest value of a named string: a running header, not the text of a whole document drawn on every page.</summary>
    private const int MaxStringValue = 1000;

    internal static List<(string Name, string Value)> StringSets(string value, HtmlNode element, Action<string> warn)
    {
        var result = new List<(string Name, string Value)>();
        foreach (var assignment in TopLevel(value, ','))
        {
            var parts = TopLevel(assignment, ' ');
            if (parts.Count == 0 || !CssPage.IsName(parts[0].ToLowerInvariant()))
            {
                warn($"HTML to PDF: string-set: {assignment.Trim()} is not a valid assignment and left out.");
                continue;
            }

            var text = new StringBuilder();
            foreach (var part in parts.Skip(1))
            {
                if (text.Length >= MaxStringValue)
                {
                    break;
                }

                var lower = part.ToLowerInvariant().Replace(" ", string.Empty, StringComparison.Ordinal);
                if (part[0] is '"' or '\'')
                {
                    String(part, 0, text);
                }
                else if (lower is "content()" or "content(text)")
                {
                    text.Append(string.Join(' ', element.TextContent().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
                }
                else if (lower.StartsWith("attr(", StringComparison.Ordinal) && lower.EndsWith(')'))
                {
                    text.Append(element.Attribute(part[5..^1].Trim()) ?? string.Empty);
                }
                else
                {
                    // shortcut: content(before|after|marker|first-letter) and counters are not evaluated.
                    warn($"HTML to PDF: {part} in string-set is not supported and left out.");
                }
            }

            if (text.Length > MaxStringValue)
            {
                warn($"HTML to PDF: the value of string-set {parts[0]} is cut to {MaxStringValue} characters.");
                text.Length = MaxStringValue;
            }

            result.Add((parts[0], text.ToString()));
        }

        return result;
    }

    /// <summary>The parts of a value split at <paramref name="separator"/> outside strings and parentheses, empty ones dropped.</summary>
    private static List<string> TopLevel(string value, char separator)
    {
        var parts = new List<string>();
        var (start, depth) = (0, 0);
        char? quote = null;
        for (var i = 0; i <= value.Length; i++)
        {
            var c = i < value.Length ? value[i] : separator;
            if (quote is { } open)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == open)
                {
                    quote = null;
                }

                if (i < value.Length)
                {
                    continue;
                }
            }

            if (c is '"' or '\'' && i < value.Length)
            {
                quote = c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if ((c == separator || (separator == ' ' && char.IsWhiteSpace(c))) && depth == 0 || i == value.Length)
            {
                var part = value[start..Math.Min(i, value.Length)].Trim();
                if (part.Length > 0)
                {
                    parts.Add(part);
                }

                start = i + 1;
            }
        }

        return parts;
    }

    /// <summary>A CSS string from its opening quote, its escapes resolved; returns the index after it.</summary>
    private static int String(string value, int start, StringBuilder text)
    {
        var quote = value[start];
        var i = start + 1;
        while (i < value.Length && value[i] != quote)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var hex = 0;
                while (hex < 6 && i + 1 + hex < value.Length && char.IsAsciiHexDigit(value[i + 1 + hex]))
                {
                    hex++;
                }

                if (hex > 0)
                {
                    var code = Convert.ToInt32(value.Substring(i + 1, hex), 16);
                    text.Append(code is > 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF) ? char.ConvertFromUtf32(code) : "�");
                    i += 1 + hex;
                    if (i < value.Length && value[i] == ' ')
                    {
                        i++;
                    }

                    continue;
                }

                text.Append(value[i + 1]);
                i += 2;
                continue;
            }

            if (value[i] == '\\')
            {
                // A backslash at the end of the input is dropped.
                i++;
                continue;
            }

            text.Append(value[i++]);
        }

        return i + 1;
    }

    /// <summary>A page number in a list style.</summary>
    private static string Counter(int number, string style) => style switch
    {
        "none" => "",
        "decimal-leading-zero" => number.ToString("00", System.Globalization.CultureInfo.InvariantCulture),
        "lower-roman" when number is > 0 and < 4000 => ListNumbers.Format(number, ListNumberFormat.LowerRoman),
        "upper-roman" when number is > 0 and < 4000 => ListNumbers.Format(number, ListNumberFormat.UpperRoman),
        "lower-alpha" or "lower-latin" when number > 0 => ListNumbers.Format(number, ListNumberFormat.LowerLetter),
        "upper-alpha" or "upper-latin" when number > 0 => ListNumbers.Format(number, ListNumberFormat.UpperLetter),
        _ => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// The sizes of three boxes in a row (or column) of the margin (§5.3.2): without a middle box the two at the ends share
    /// the room by their content; with one, the middle box is centred and the two others take what is left on each side.
    /// </summary>
    private static (double Start, double Size)[] Variable(Box?[] boxes, double room, Func<Box, (double Min, double Max)> measure)
    {
        var sizes = boxes.Select(box => box is { } generated ? measure(generated) : (0.0, 0.0)).ToArray();
        var result = new (double Start, double Size)[3];
        if (boxes[1] is null)
        {
            var (first, last) = Share(sizes[0], sizes[2], room, boxes[0] is not null, boxes[2] is not null);
            result[0] = (0, first);
            result[2] = (room - last, last);
            return result;
        }

        // The middle box against an imagined box twice as wide as the wider of the other two.
        var side = (Math.Max(sizes[0].Item1, sizes[2].Item1) * 2, Math.Max(sizes[0].Item2, sizes[2].Item2) * 2);
        var (middle, _) = Share(sizes[1], side, room, true, boxes[0] is not null || boxes[2] is not null);
        var rest = (room - middle) / 2;
        result[0] = (0, rest);
        result[1] = (rest, middle);
        result[2] = (room - rest, rest);
        return result;
    }

    /// <summary>Two boxes sharing a room (§5.3.2.2): by their max-content widths when both fit, else by the room between min and max, else by their min-content widths.</summary>
    private static (double First, double Last) Share((double Min, double Max) first, (double Min, double Max) last, double room, bool hasFirst, bool hasLast)
    {
        if (!hasLast)
        {
            return (room, 0);
        }

        if (!hasFirst)
        {
            return (0, room);
        }

        double Part(double a, double b, double extra, double weightA, double weightB)
            => a + (weightA + weightB > 0 ? extra * weightA / (weightA + weightB) : extra / 2);

        if (first.Max + last.Max <= room)
        {
            var size = Part(first.Max, last.Max, room - first.Max - last.Max, first.Max, last.Max);
            return (size, room - size);
        }

        if (first.Min + last.Min <= room)
        {
            var size = Part(first.Min, last.Min, room - first.Min - last.Min, first.Max - first.Min, last.Max - last.Min);
            return (size, room - size);
        }

        var shrunk = first.Min + last.Min > 0 ? room * first.Min / (first.Min + last.Min) : room / 2;
        return (shrunk, room - shrunk);
    }

    /// <summary>The default alignments of a margin box (§5.3, table of the margin boxes).</summary>
    private static (string TextAlign, string VerticalAlign) Defaults(string name) => name switch
    {
        "top-left-corner" or "bottom-left-corner" => ("right", "middle"),
        "top-right-corner" or "bottom-right-corner" => ("left", "middle"),
        "top-left" or "bottom-left" => ("left", "middle"),
        "top-center" or "bottom-center" => ("center", "middle"),
        "top-right" or "bottom-right" => ("right", "middle"),
        "left-top" or "right-top" => ("center", "top"),
        "left-bottom" or "right-bottom" => ("center", "bottom"),
        _ => ("center", "middle"),
    };

    /// <summary>The box tree of a margin box: its own block inside a page context without margins.</summary>
    private (CssBlock Root, CssBlock Box) Build(Box box)
    {
        var (textAlign, _) = Defaults(box.Name);
        var root = new HtmlNode { Name = "#root" };
        var html = Element(root, "html", "margin:0;padding:0;border:0");
        var body = Element(html, "body", "margin:0;padding:0;border:0;" + box.Context);

        // A margin box is a block of its own in the page context.
        var div = Element(body, "div", $"text-align:{textAlign};{box.Declarations};display:block;position:static;float:none;width:auto;height:auto;min-height:0;max-height:none");
        div.Children.Add(new HtmlNode { Text = box.Text, Parent = div });
        var block = new CssBoxBuilder(warn, cancellationToken).Build(root);
        var stack = new Stack<CssBlock>();
        stack.Push(block);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.Element == "div")
            {
                return (block, current);
            }

            foreach (var child in current.Children)
            {
                stack.Push(child);
            }
        }

        return (block, block);

        static HtmlNode Element(HtmlNode parent, string name, string style)
        {
            var node = new HtmlNode { Name = name, Parent = parent };
            node.Attributes["style"] = style;
            parent.Children.Add(node);
            return node;
        }
    }

    private CssLayout NewLayout(double top, double paperHeight)
        => new(fonts, (_, _) => new CssPageBox(1, paperHeight, top, 0, paperHeight - top - 1_000_000, 0), warn, cancellationToken);

    /// <summary>The min-content and max-content widths of a margin box with its margins, borders and padding.</summary>
    private (double Min, double Max) Intrinsic(Box box)
    {
        var key = $"{box.Name}\n{box.Context}\n{box.Declarations}\n{box.Text}";
        if (!_intrinsic.TryGetValue(key, out var widths))
        {
            widths = NewLayout(0, 0).Intrinsic(Build(box).Box);
            _intrinsic[key] = widths;
        }

        return widths;
    }

    /// <summary>The height a margin box's content takes at a width, with its margins, borders and padding.</summary>
    private double HeightAt(Box box, double width)
    {
        var key = $"{box.Name}\n{box.Context}\n{box.Declarations}\n{box.Text}\n{width}";
        if (!_heights.TryGetValue(key, out var height))
        {
            var layout = NewLayout(0, 0);
            layout.Layout(Build(box).Root, 0, width);
            height = layout.Height;
            _heights[key] = height;
        }

        return height;
    }

    /// <summary>The drawings of a margin box in its place: its height filled, its content aligned by <c>vertical-align</c>.</summary>
    private List<CssOperation> LayOut(Box box, double x, double y, double width, double height, double paperHeight)
    {
        var key = $"{box.Name}\n{box.Context}\n{box.Declarations}\n{box.Text}\n{x},{y},{width},{height},{paperHeight}";
        if (_laidOut.TryGetValue(key, out var known))
        {
            return known;
        }

        var align = HtmlStyles.Declarations(box.Declarations).GetValueOrDefault("vertical-align")?.Trim().ToLowerInvariant() switch
        {
            var keyword when keyword is "top" or "middle" or "bottom" => keyword,
            _ => Defaults(box.Name).VerticalAlign,
        };
        var (root, block) = Build(box);
        var style = block.Style;
        var edges = style.Margin[0].Resolve(width) + style.Margin[2].Resolve(width) + style.Border[0].Used + style.Border[2].Used
            + style.Padding[0].Resolve(width) + style.Padding[2].Resolve(width);
        var content = HeightAt(box, width) - edges;
        var inner = Math.Max(0, height - edges);
        var offset = align switch
        {
            "middle" => Math.Max(0, (inner - content) / 2),
            "bottom" => Math.Max(0, inner - content),
            _ => 0,
        };

        // The box fills the height of its place; the content moves down by the padding it gains above.
        style.BorderBox = false;
        style.Padding[0] = CssLength.Points(style.Padding[0].Resolve(width) + offset);
        style.Height = CssLength.Points(Math.Max(0, inner - offset));
        var layout = NewLayout(y, paperHeight);
        layout.Layout(root, x, width);
        var operations = layout.Operations.Select(operation => operation.Page == 0 ? operation with
        {
            Draw = (renderer, images) =>
            {
                renderer.BeginArtifact();
                operation.Draw(renderer, images);
                renderer.EndArtifact();
            },
        } : operation).Where(operation => operation.Page == 0).ToList();
        _laidOut[key] = operations;
        return operations;
    }
}
