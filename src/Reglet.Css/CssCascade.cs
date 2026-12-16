using System.Globalization;

namespace Reglet;

/// <summary>
/// The cascade of step 10a: the default style sheet of a browser, the presentational attributes of HTML and the
/// author's declarations (the rules of <c>&lt;style&gt;</c> already merged into each element's <c>style</c> by
/// <see cref="HtmlStylesheet"/>), in that order, over the properties inherited from the parent.
/// </summary>
internal static class CssCascade
{
    private const string Hidden = "display:none";

    private const string Block = "display:block";

    // The default style sheet, after the one of the HTML standard and as Chrome prints it.
    private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal)
    {
        ["html"] = Block,
        ["body"] = "display:block;margin:8px",
        ["head"] = Hidden, ["title"] = Hidden, ["style"] = Hidden, ["script"] = Hidden, ["meta"] = Hidden, ["link"] = Hidden,
        ["template"] = Hidden, ["noscript"] = Hidden, ["base"] = Hidden, ["area"] = Hidden, ["map"] = Hidden, ["param"] = Hidden,
        ["datalist"] = Hidden, ["dialog"] = Hidden,
        ["address"] = Block + ";font-style:italic", ["article"] = Block, ["aside"] = Block, ["details"] = Block,
        ["div"] = Block, ["footer"] = Block, ["header"] = Block, ["hgroup"] = Block, ["main"] = Block, ["nav"] = Block,
        ["section"] = Block, ["summary"] = Block, ["form"] = Block, ["figcaption"] = Block, ["legend"] = Block,
        ["center"] = Block + ";text-align:center",
        ["p"] = Block + ";margin:1em 0",
        ["blockquote"] = Block + ";margin:1em 40px",
        ["figure"] = Block + ";margin:1em 40px",
        ["dl"] = Block + ";margin:1em 0", ["dt"] = Block, ["dd"] = Block + ";margin-left:40px",
        ["fieldset"] = Block + ";margin:0 2px;padding:0.35em 0.75em 0.625em;border:2px groove #c0c0c0",
        ["pre"] = Block + ";font-family:monospace;white-space:pre;margin:1em 0",
        ["listing"] = Block + ";font-family:monospace;white-space:pre;margin:1em 0",
        ["xmp"] = Block + ";font-family:monospace;white-space:pre;margin:1em 0",
        ["plaintext"] = Block + ";font-family:monospace;white-space:pre",
        ["hr"] = Block + ";margin:0.5em auto;border:1px inset #808080",
        ["h1"] = Block + ";font-size:2em;font-weight:bold;margin:0.67em 0",
        ["h2"] = Block + ";font-size:1.5em;font-weight:bold;margin:0.83em 0",
        ["h3"] = Block + ";font-size:1.17em;font-weight:bold;margin:1em 0",
        ["h4"] = Block + ";font-weight:bold;margin:1.33em 0",
        ["h5"] = Block + ";font-size:0.83em;font-weight:bold;margin:1.67em 0",
        ["h6"] = Block + ";font-size:0.67em;font-weight:bold;margin:2.33em 0",
        ["ul"] = Block + ";margin:1em 0;padding-left:40px;list-style-type:disc",
        ["menu"] = Block + ";margin:1em 0;padding-left:40px;list-style-type:disc",
        ["dir"] = Block + ";margin:1em 0;padding-left:40px;list-style-type:disc",
        ["ol"] = Block + ";margin:1em 0;padding-left:40px;list-style-type:decimal",
        ["li"] = "display:list-item",
        ["table"] = "display:table;border-collapse:separate;border-spacing:2px;text-indent:0", ["caption"] = "display:table-caption;text-align:center",
        ["thead"] = "display:table-header-group;vertical-align:middle", ["tbody"] = "display:table-row-group;vertical-align:middle",
        ["tfoot"] = "display:table-footer-group;vertical-align:middle", ["tr"] = "display:table-row;vertical-align:middle",
        ["td"] = "display:table-cell;padding:1px;vertical-align:inherit",
        ["th"] = "display:table-cell;padding:1px;vertical-align:inherit;font-weight:bold;text-align:center",
        ["col"] = "display:table-column", ["colgroup"] = "display:table-column-group",
        ["b"] = "font-weight:bold", ["strong"] = "font-weight:bold",
        ["i"] = "font-style:italic", ["em"] = "font-style:italic", ["cite"] = "font-style:italic", ["var"] = "font-style:italic", ["dfn"] = "font-style:italic",
        ["u"] = "text-decoration:underline", ["ins"] = "text-decoration:underline",
        ["s"] = "text-decoration:line-through", ["strike"] = "text-decoration:line-through", ["del"] = "text-decoration:line-through",
        ["code"] = "font-family:monospace", ["kbd"] = "font-family:monospace", ["samp"] = "font-family:monospace", ["tt"] = "font-family:monospace",
        ["small"] = "font-size:smaller", ["big"] = "font-size:larger",
        ["sub"] = "vertical-align:sub;font-size:smaller", ["sup"] = "vertical-align:super;font-size:smaller",
        ["mark"] = "background-color:yellow;color:black",
        ["a"] = "",
        ["nobr"] = "white-space:nowrap",
    };

    private static readonly CssStyle Initial = new();

    /// <summary>The style of an element, from its parent's.</summary>
    public static CssStyle Compute(HtmlNode element, CssStyle parent, double rootFontSize, Action<string> warn)
    {
        var name = element.Name!;
        var declarations = new List<KeyValuePair<string, string>>();
        if (Defaults.TryGetValue(name, out var defaults))
        {
            declarations.AddRange(HtmlStyles.Declarations(defaults));
        }

        Contextual(element, declarations);
        Presentational(element, declarations);
        declarations.AddRange(HtmlStyles.Declarations(element.Attribute("style")));
        if (element.Attributes.ContainsKey("hidden"))
        {
            declarations.Add(new("display", "none"));
        }

        var style = parent.Inherit();

        // The font size first: the em of every other value of the element is its own font size.
        foreach (var (property, value) in declarations)
        {
            if (property is "font-size" or "font")
            {
                Apply(style, parent, property, value, rootFontSize, warn, sizeOnly: true);
            }
        }

        foreach (var (property, value) in declarations)
        {
            if (property != "font-size")
            {
                Apply(style, parent, property, value, rootFontSize, warn, sizeOnly: false);
            }
        }

        for (var side = 0; side < 4; side++)
        {
            if (style.Border[side].Color is null && !style.Border[side].Transparent)
            {
                style.Border[side] = style.Border[side] with { Color = style.Color };
            }
        }

        // An inline box sits on the baseline its parent's box was moved to (a link inside <sup>).
        if (style.Display == CssDisplay.Inline)
        {
            style.BaselineShift += parent.BaselineShift;
        }

        if (element.Name == "a" && element.Attribute("href") is not null && !declarations.Any(pair => pair.Key is "color"))
        {
            style.Color = new Color(0, 0, 0xEE);
        }

        if (element.Name == "a" && element.Attribute("href") is not null
            && !declarations.Any(pair => pair.Key is "text-decoration" or "text-decoration-line"))
        {
            style.Decorations |= CssDecoration.Underline;
        }

        return style;
    }

    /// <summary>The style of the root above <c>html</c>: the initial values, a 16 px serif font.</summary>
    public static CssStyle Root() => new() { Display = CssDisplay.Block };

    /// <summary>The rules of the default style sheet that depend on the ancestors: nested lists.</summary>
    private static void Contextual(HtmlNode element, List<KeyValuePair<string, string>> declarations)
    {
        if (element.Name is "td" or "th")
        {
            CellAttributes(element, declarations);
            return;
        }

        if (element.Name is not ("ul" or "ol" or "menu" or "dir"))
        {
            return;
        }

        var bulletDepth = 0;
        var nested = false;
        for (var ancestor = element.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.Name is "ul" or "ol" or "menu" or "dir")
            {
                nested = true;
                bulletDepth++;
            }
        }

        if (nested)
        {
            declarations.Add(new("margin-top", "0"));
            declarations.Add(new("margin-bottom", "0"));
        }

        // As Chrome's default style sheet: a bullet list inside any list takes circles, inside two lists squares.
        if (element.Name != "ol" && bulletDepth > 0)
        {
            declarations.Add(new("list-style-type", bulletDepth == 1 ? "circle" : "square"));
        }
    }

    /// <summary>The presentational attributes of HTML 4, below the author's declarations.</summary>
    /// <summary>The attributes of the table a cell belongs to that style the cell: <c>border</c> and <c>cellpadding</c>.</summary>
    private static void CellAttributes(HtmlNode cell, List<KeyValuePair<string, string>> declarations)
    {
        var table = cell.Parent;
        while (table is not null && table.Name != "table")
        {
            table = table.Parent;
        }

        if (table is null)
        {
            return;
        }

        if (table.Attribute("border") is { } border && (border.Trim().Length == 0 || TableBorder(border) > 0))
        {
            declarations.Add(new("border", "1px inset gray"));
        }

        if (Pixels(table.Attribute("cellpadding")) is { } padding)
        {
            declarations.Add(new("padding", padding));
        }
    }

    /// <summary>The width of a table's <c>border</c> attribute in pixels (an empty value is 1).</summary>
    private static int TableBorder(string value)
        => int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var width) ? Math.Min(width, 1000) : value.Trim().Length == 0 ? 1 : 0;

    private static string? Pixels(string? value)
        => value is not null && double.TryParse(value.Trim().TrimEnd('x').TrimEnd('p'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number.ToString(CultureInfo.InvariantCulture) + "px"
            : value?.Trim().EndsWith('%') == true ? value.Trim() : null;

    private static void Presentational(HtmlNode element, List<KeyValuePair<string, string>> declarations)
    {
        void Add(string property, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                declarations.Add(new(property, value.Trim()));
            }
        }

        if (element.Name is "p" or "div" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" && element.Attribute("align") is { } align)
        {
            Add("text-align", align);
        }

        Add("background-color", element.Attribute("bgcolor"));
        if (element.Name == "table")
        {
            if (element.Attribute("border") is { } border && TableBorder(border) is var width && width > 0)
            {
                Add("border", width.ToString(CultureInfo.InvariantCulture) + "px outset gray");
            }

            Add("border-spacing", Pixels(element.Attribute("cellspacing")));
            switch (element.Attribute("align")?.Trim().ToLowerInvariant())
            {
                case "center":
                    Add("margin-left", "auto");
                    Add("margin-right", "auto");
                    break;
            }
        }

        if (element.Name is "tr" or "td" or "th" or "thead" or "tbody" or "tfoot" or "col" or "colgroup")
        {
            if (element.Name is not ("col" or "colgroup"))
            {
                Add("text-align", element.Attribute("align"));
            }

            Add("vertical-align", element.Attribute("valign"));
        }

        if (element.Name is "td" or "th" && element.Attributes.ContainsKey("nowrap"))
        {
            Add("white-space", "nowrap");
        }

        if (element.Name is "img" or "hr" or "table" or "td" or "th" or "col" or "colgroup" or "tr")
        {
            if (element.Name != "tr")
            {
                Add("width", Pixels(element.Attribute("width")));
            }

            if (element.Name is not ("col" or "colgroup"))
            {
                Add("height", Pixels(element.Attribute("height")));
            }
        }

        if (element.Name == "font")
        {
            Add("color", element.Attribute("color"));
            Add("font-family", element.Attribute("face"));
            if (int.TryParse(element.Attribute("size")?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var size))
            {
                var level = element.Attribute("size")!.Trim()[0] is '+' or '-' ? 3 + size : size;
                Add("font-size", Math.Clamp(level, 1, 7) switch
                {
                    1 => "x-small",
                    2 => "small",
                    3 => "medium",
                    4 => "large",
                    5 => "x-large",
                    6 => "xx-large",
                    _ => "xxx-large",
                });
            }
        }

        if (element.Name is "ol" or "ul" or "li" && element.Attribute("type") is { } type)
        {
            Add("list-style-type", type switch
            {
                "1" => "decimal",
                "a" => "lower-alpha",
                "A" => "upper-alpha",
                "i" => "lower-roman",
                "I" => "upper-roman",
                _ => type.ToLowerInvariant(),
            });
        }

        // align left or right makes a picture or table float; br clear moves below the floats.
        if (element.Name is "img" or "table" && element.Attribute("align")?.Trim().ToLowerInvariant() is "left" or "right")
        {
            Add("float", element.Attribute("align")!.Trim().ToLowerInvariant());
        }

        if (element.Name == "img")
        {
            if (Pixels(element.Attribute("hspace")) is { } hspace)
            {
                Add("margin-left", hspace);
                Add("margin-right", hspace);
            }

            if (Pixels(element.Attribute("vspace")) is { } vspace)
            {
                Add("margin-top", vspace);
                Add("margin-bottom", vspace);
            }
        }

        if (element.Name == "br" && element.Attribute("clear")?.Trim().ToLowerInvariant() is { } clear)
        {
            Add("clear", clear is "all" ? "both" : clear);
        }

        if (element.Name == "body" && element.Attribute("text") is { } text)
        {
            Add("color", text);
        }
    }

    /// <summary>Applies one declaration; an invalid value is left out, as in a browser.</summary>
    private static void Apply(CssStyle style, CssStyle parent, string property, string value, double rootFontSize, Action<string> warn, bool sizeOnly)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            return;
        }

        var keyword = text.ToLowerInvariant();
        if (keyword is "inherit" or "initial" or "unset")
        {
            var source = keyword == "inherit" || (keyword == "unset" && IsInherited(property)) ? parent : Initial;
            Copy(style, source, property);
            return;
        }

        CssLength? Length(string word) => CssValues.Length(word, style.FontSize, rootFontSize);

        if (sizeOnly)
        {
            if (property == "font-size")
            {
                FontSize(style, parent, keyword, rootFontSize);
            }
            else if (property == "font")
            {
                Font(style, parent, text, rootFontSize, sizeOnly: true);
            }

            return;
        }

        switch (property)
        {
            case "display":
                Display(style, keyword, warn);
                break;
            case "color":
                if (CssValues.TryColor(text, out var color))
                {
                    style.Color = color ?? style.Color;
                }

                break;
            case "font-family":
                style.FontFamily = text;
                break;
            case "font-weight":
                FontWeight(style, parent, keyword);
                break;
            case "font-style":
                if (keyword is "italic" or "oblique" or "normal")
                {
                    style.Italic = keyword != "normal";
                }

                break;
            case "font":
                Font(style, parent, text, rootFontSize, sizeOnly: false);
                break;
            case "line-height":
                LineHeight(style, keyword, rootFontSize);
                break;
            case "text-align":
                style.TextAlign = keyword switch
                {
                    "right" or "end" or "-webkit-right" => CssTextAlign.Right,
                    "center" or "-webkit-center" => CssTextAlign.Center,
                    "justify" => CssTextAlign.Justify,
                    "left" or "start" or "-webkit-left" => CssTextAlign.Left,
                    _ => style.TextAlign,
                };
                break;
            case "text-indent":
                style.TextIndent = Length(keyword) is { IsAuto: false, IsNone: false } indent ? indent : style.TextIndent;
                break;
            case "text-transform":
                if (keyword is "none" or "uppercase" or "lowercase" or "capitalize")
                {
                    style.TextTransform = keyword;
                }

                break;
            case "text-decoration" or "text-decoration-line":
                Decoration(style, parent, keyword);
                break;
            case "white-space":
                style.WhiteSpace = keyword switch
                {
                    "pre" => CssWhiteSpace.Pre,
                    "nowrap" => CssWhiteSpace.NoWrap,
                    "pre-wrap" or "break-spaces" => CssWhiteSpace.PreWrap,
                    "pre-line" => CssWhiteSpace.PreLine,
                    "normal" => CssWhiteSpace.Normal,
                    _ => style.WhiteSpace,
                };
                break;
            case "letter-spacing":
                style.LetterSpacing = keyword == "normal" ? 0 : Length(keyword) is { Kind: CssLengthKind.Points } spacing ? spacing.Value : style.LetterSpacing;
                break;
            case "word-spacing":
                style.WordSpacing = keyword == "normal" ? 0 : Length(keyword) is { Kind: CssLengthKind.Points } spacing2 ? spacing2.Value : style.WordSpacing;
                break;
            case "visibility":
                if (keyword is "hidden" or "collapse" or "visible")
                {
                    style.Hidden = keyword != "visible";
                }

                break;
            case "list-style-type":
                ListStyleType(style, keyword);
                break;
            case "list-style-position":
                style.ListStyleInside = keyword == "inside" || (keyword != "outside" && style.ListStyleInside);
                break;
            case "list-style":
                foreach (var word in CssValues.Words(keyword))
                {
                    if (word is "inside" or "outside")
                    {
                        style.ListStyleInside = word == "inside";
                    }
                    else
                    {
                        ListStyleType(style, word);
                    }
                }

                break;
            case "orphans" or "widows":
                if (int.TryParse(keyword, NumberStyles.None, CultureInfo.InvariantCulture, out var lines) && lines >= 1)
                {
                    if (property == "orphans")
                    {
                        style.Orphans = Math.Min(lines, 100);
                    }
                    else
                    {
                        style.Widows = Math.Min(lines, 100);
                    }
                }

                break;
            case "margin":
                Sides(style.Margin, keyword, Length, allowAuto: true);
                break;
            case "padding":
                Sides(style.Padding, keyword, Length, allowAuto: false);
                break;
            case "margin-top" or "margin-right" or "margin-bottom" or "margin-left":
                if (Length(keyword) is { IsNone: false } margin)
                {
                    style.Margin[Side(property)] = margin;
                }

                break;
            case "padding-top" or "padding-right" or "padding-bottom" or "padding-left":
                if (Length(keyword) is { IsNone: false, IsAuto: false } padding && padding.Value >= 0)
                {
                    style.Padding[Side(property)] = padding;
                }

                break;
            case "border":
                for (var side = 0; side < 4; side++)
                {
                    style.Border[side] = Border(keyword, style.FontSize, rootFontSize);
                }

                break;
            case "border-top" or "border-right" or "border-bottom" or "border-left":
                style.Border[Side(property)] = Border(keyword, style.FontSize, rootFontSize);
                break;
            case "border-width" or "border-style" or "border-color":
                BorderPart(style, property[7..], CssValues.Words(text), rootFontSize, Enumerable.Range(0, 4).ToArray());
                break;
            case "border-top-width" or "border-right-width" or "border-bottom-width" or "border-left-width"
                or "border-top-style" or "border-right-style" or "border-bottom-style" or "border-left-style"
                or "border-top-color" or "border-right-color" or "border-bottom-color" or "border-left-color":
                BorderPart(style, property[(property.LastIndexOf('-') + 1)..], [text], rootFontSize, [Side(property)]);
                break;
            case "border-radius":
                if (CssValues.Words(keyword).FirstOrDefault() is { } radiusWord && Length(radiusWord.Split('/')[0]) is { Kind: CssLengthKind.Points } radius)
                {
                    style.BorderRadius = Math.Max(0, radius.Value);
                }

                break;
            case "background-color":
                if (CssValues.TryColor(text, out var background))
                {
                    style.Background = background;
                }

                break;
            case "background":
                Background(style, text, warn);
                break;
            case "background-image":
                if (keyword != "none")
                {
                    warn("HTML to PDF: background images are not drawn.");
                }

                break;
            case "width":
                style.Width = Size(Length(keyword), style.Width, allowAuto: true);
                break;
            case "height":
                style.Height = Size(Length(keyword), style.Height, allowAuto: true);
                break;
            case "min-width":
                style.MinWidth = Size(Length(keyword), style.MinWidth, allowAuto: true);
                break;
            case "min-height":
                style.MinHeight = Size(Length(keyword), style.MinHeight, allowAuto: true);
                break;
            case "max-width":
                style.MaxWidth = keyword == "none" ? CssLength.None : Size(Length(keyword), style.MaxWidth, allowAuto: false);
                break;
            case "max-height":
                style.MaxHeight = keyword == "none" ? CssLength.None : Size(Length(keyword), style.MaxHeight, allowAuto: false);
                break;
            case "box-sizing":
                style.BorderBox = keyword == "border-box" || (keyword != "content-box" && style.BorderBox);
                break;
            case "vertical-align":
                VerticalAlign(style, parent, keyword, rootFontSize);
                style.VerticalAlign = keyword;
                break;
            case "border-collapse":
                style.BorderCollapse = keyword == "collapse" || (keyword != "separate" && style.BorderCollapse);
                break;
            case "border-spacing":
                var spacings = CssValues.Words(keyword).Select(Length).ToList();
                if (spacings.Count is 1 or 2 && spacings.All(length => length is { Kind: CssLengthKind.Points, Value: >= 0 }))
                {
                    style.BorderSpacingX = spacings[0]!.Value.Value;
                    style.BorderSpacingY = spacings[^1]!.Value.Value;
                }

                break;
            case "empty-cells":
                style.EmptyCellsHidden = keyword == "hide" || (keyword != "show" && style.EmptyCellsHidden);
                break;
            case "caption-side":
                style.CaptionBottom = keyword == "bottom" || (keyword != "top" && style.CaptionBottom);
                break;
            case "table-layout":
                style.FixedTableLayout = keyword == "fixed" || (keyword != "auto" && style.FixedTableLayout);
                break;
            case "page-break-before" or "break-before":
                style.BreakBefore = Break(keyword, style.BreakBefore);
                break;
            case "page-break-after" or "break-after":
                style.BreakAfter = Break(keyword, style.BreakAfter);
                break;
            case "page-break-inside" or "break-inside":
                style.AvoidBreakInside = keyword is "avoid" or "avoid-page" || (keyword != "auto" && style.AvoidBreakInside);
                break;
            case "float":
                style.Float = keyword;
                break;
            case "clear":
                if (keyword is "none" or "left" or "right" or "both")
                {
                    style.Clear = keyword;
                }

                break;
            case "overflow" or "overflow-x" or "overflow-y":
                if (keyword is "visible" or "hidden" or "clip" or "scroll" or "auto")
                {
                    style.Overflow = keyword == "visible" && property != "overflow" ? style.Overflow : keyword;
                }

                break;
            case "flex-direction" or "flex-wrap" or "flex-flow":
                foreach (var word in CssValues.Words(keyword))
                {
                    if (word is "row" or "row-reverse" or "column" or "column-reverse" && property != "flex-wrap")
                    {
                        style.FlexDirection = word;
                    }
                    else if (word is "nowrap" or "wrap" or "wrap-reverse" && property != "flex-direction")
                    {
                        style.FlexWrap = word;
                    }
                }

                break;
            case "justify-content":
                style.JustifyContent = keyword switch
                {
                    "flex-start" or "normal" or "stretch" => "flex-start",

                    // start, end, left and right are physical: the layout turns them for a reversed direction.
                    "flex-end" or "start" or "end" or "left" or "right" or "center" or "space-between" or "space-around" or "space-evenly" => keyword,
                    _ => style.JustifyContent,
                };
                break;
            case "align-items":
                style.AlignItems = Alignment(keyword) ?? style.AlignItems;
                break;
            case "align-content":
                style.AlignContent = keyword switch
                {
                    "normal" or "stretch" => "stretch",
                    "baseline" or "first baseline" => "start",
                    "last baseline" => "end",

                    // start and end do not turn with wrap-reverse, flex-start and flex-end do: the layout tells them apart.
                    "flex-start" or "flex-end" or "start" or "end" or "center" or "space-between" or "space-around" or "space-evenly" => keyword,
                    _ => style.AlignContent,
                };
                break;
            case "align-self":
                style.AlignSelf = keyword == "auto" ? "auto" : Alignment(keyword) ?? style.AlignSelf;
                break;
            case "flex-grow" or "flex-shrink":
                if (Factor(keyword) is { } factor)
                {
                    (style.FlexGrow, style.FlexShrink) = property == "flex-grow" ? (factor, style.FlexShrink) : (style.FlexGrow, factor);
                }

                break;
            case "flex-basis":
                (style.FlexBasis, style.FlexBasisContent) = keyword == "content" ? (CssLength.Auto, true) : (Size(Length(keyword), style.FlexBasis, allowAuto: true), false);
                break;
            case "flex":
                Flex(style, keyword, Length);
                break;
            case "order":
                if (int.TryParse(keyword, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var order))
                {
                    style.Order = order;
                }

                break;
            case "gap" or "row-gap" or "column-gap" or "grid-gap" or "grid-row-gap" or "grid-column-gap":
                var gaps = CssValues.Words(keyword).Select(word => word == "normal" ? CssLength.Zero : Size(Length(word), CssLength.None, allowAuto: false)).ToList();
                if (gaps.Count is 1 or 2 && gaps.All(gap => !gap.IsNone))
                {
                    if (!property.EndsWith("column-gap", StringComparison.Ordinal))
                    {
                        style.RowGap = gaps[0];
                    }

                    if (!property.EndsWith("row-gap", StringComparison.Ordinal))
                    {
                        style.ColumnGap = gaps[^1];
                    }
                }

                break;
            case "position":
                if (keyword is "static" or "relative" or "absolute" or "fixed" or "sticky")
                {
                    style.Position = keyword;
                }

                break;
            case "top" or "right" or "bottom" or "left":
                if (Length(keyword) is { IsNone: false } inset)
                {
                    style.Inset[Side("-" + property)] = inset;
                }

                break;
            case "string-set":
                style.StringSet = keyword == "none" ? null : text;
                break;
            case "page":
                if (keyword == "auto")
                {
                    style.Page = null;
                }
                else if (CssPage.IsName(keyword))
                {
                    style.Page = keyword;
                }

                break;
            case "z-index":
                if (keyword == "auto")
                {
                    style.ZIndex = null;
                }
                else if (int.TryParse(keyword, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var z))
                {
                    style.ZIndex = Math.Clamp(z, -1_000_000, 1_000_000);
                }

                break;
        }
    }

    internal static bool IsInherited(string property)
        => property.StartsWith("font", StringComparison.Ordinal) || property.StartsWith("list-style", StringComparison.Ordinal)
            || property is "color" or "line-height" or "text-align" or "text-indent" or "text-transform" or "white-space"
                or "letter-spacing" or "word-spacing" or "visibility" or "orphans" or "widows" or "border-collapse" or "border-spacing"
                or "empty-cells" or "caption-side";

    /// <summary>The property of <paramref name="source"/> taken over, for <c>inherit</c>, <c>initial</c> and <c>unset</c>.</summary>
    private static void Copy(CssStyle style, CssStyle source, string property)
    {
        switch (property)
        {
            case "color": style.Color = source.Color; break;
            case "font-size": style.FontSize = source.FontSize; break;
            case "font-family": style.FontFamily = source.FontFamily; break;
            case "font-weight": style.FontWeight = source.FontWeight; break;
            case "font-style": style.Italic = source.Italic; break;
            case "line-height": (style.LineHeightFactor, style.LineHeightPoints) = (source.LineHeightFactor, source.LineHeightPoints); break;
            case "text-align": style.TextAlign = source.TextAlign; break;
            case "text-indent": style.TextIndent = source.TextIndent; break;
            case "white-space": style.WhiteSpace = source.WhiteSpace; break;
            case "background-color" or "background": style.Background = source.Background; break;
            case "width": style.Width = source.Width; break;
            case "height": style.Height = source.Height; break;
            case "margin": Array.Copy(source.Margin, style.Margin, 4); break;
            case "padding": Array.Copy(source.Padding, style.Padding, 4); break;
            case "border": Array.Copy(source.Border, style.Border, 4); break;
            case "margin-top" or "margin-right" or "margin-bottom" or "margin-left": style.Margin[Side(property)] = source.Margin[Side(property)]; break;
            case "padding-top" or "padding-right" or "padding-bottom" or "padding-left": style.Padding[Side(property)] = source.Padding[Side(property)]; break;
            case "list-style-type": style.ListStyleType = source.ListStyleType; break;
            case "display": (style.Display, style.FlowRoot, style.InlineTable, style.FlexContainer) = (source.Display, source.FlowRoot, source.InlineTable, source.FlexContainer); break;
            case "float": style.Float = source.Float; break;
            case "position": style.Position = source.Position; break;
            case "top" or "right" or "bottom" or "left": style.Inset[Side("-" + property)] = source.Inset[Side("-" + property)]; break;
            case "z-index": style.ZIndex = source.ZIndex; break;
            case "clear": style.Clear = source.Clear; break;
            case "page": style.Page = source.Page; break;
            case "string-set": style.StringSet = source.StringSet; break;
            case "overflow" or "overflow-x" or "overflow-y": style.Overflow = source.Overflow; break;
            case "visibility": style.Hidden = source.Hidden; break;
            case "text-transform": style.TextTransform = source.TextTransform; break;
            case "vertical-align": (style.VerticalAlign, style.BaselineShift) = (source.VerticalAlign, source.BaselineShift); break;
            case "border-collapse": style.BorderCollapse = source.BorderCollapse; break;
            case "border-spacing": (style.BorderSpacingX, style.BorderSpacingY) = (source.BorderSpacingX, source.BorderSpacingY); break;
            case "empty-cells": style.EmptyCellsHidden = source.EmptyCellsHidden; break;
            case "caption-side": style.CaptionBottom = source.CaptionBottom; break;
            case "table-layout": style.FixedTableLayout = source.FixedTableLayout; break;
            case "min-width": style.MinWidth = source.MinWidth; break;
            case "min-height": style.MinHeight = source.MinHeight; break;
            case "flex-direction": style.FlexDirection = source.FlexDirection; break;
            case "flex-wrap": style.FlexWrap = source.FlexWrap; break;
            case "flex-flow": (style.FlexDirection, style.FlexWrap) = (source.FlexDirection, source.FlexWrap); break;
            case "justify-content": style.JustifyContent = source.JustifyContent; break;
            case "align-items": style.AlignItems = source.AlignItems; break;
            case "align-content": style.AlignContent = source.AlignContent; break;
            case "align-self": style.AlignSelf = source.AlignSelf; break;
            case "flex-grow": style.FlexGrow = source.FlexGrow; break;
            case "flex-shrink": style.FlexShrink = source.FlexShrink; break;
            case "flex-basis": (style.FlexBasis, style.FlexBasisContent) = (source.FlexBasis, source.FlexBasisContent); break;
            case "flex": (style.FlexGrow, style.FlexShrink, style.FlexBasis, style.FlexBasisContent) = (source.FlexGrow, source.FlexShrink, source.FlexBasis, source.FlexBasisContent); break;
            case "order": style.Order = source.Order; break;
            case "gap": (style.RowGap, style.ColumnGap) = (source.RowGap, source.ColumnGap); break;
            case "row-gap": style.RowGap = source.RowGap; break;
            case "column-gap": style.ColumnGap = source.ColumnGap; break;
        }
    }

    private static int Side(string property) => property switch
    {
        _ when property.Contains("-top", StringComparison.Ordinal) => 0,
        _ when property.Contains("-right", StringComparison.Ordinal) => 1,
        _ when property.Contains("-bottom", StringComparison.Ordinal) => 2,
        _ => 3,
    };

    private static void Display(CssStyle style, string keyword, Action<string> warn)
    {
        style.DisplayAsBlock = null;
        style.FlowRoot = false;
        style.InlineTable = false;
        style.FlexContainer = false;
        switch (keyword)
        {
            case "none":
                style.Display = CssDisplay.None;
                break;
            case "block":
                style.Display = CssDisplay.Block;
                break;
            case "flow-root":
                style.Display = CssDisplay.Block;
                style.FlowRoot = true;
                break;
            case "inline" or "contents":
                style.Display = CssDisplay.Inline;
                break;
            case "list-item":
                style.Display = CssDisplay.ListItem;
                break;
            case "table":
                style.Display = CssDisplay.Table;
                break;
            case "inline-table":
                style.Display = CssDisplay.Table;
                style.InlineTable = true;
                break;
            case "table-row-group":
                style.Display = CssDisplay.TableRowGroup;
                break;
            case "table-header-group":
                style.Display = CssDisplay.TableHeaderGroup;
                break;
            case "table-footer-group":
                style.Display = CssDisplay.TableFooterGroup;
                break;
            case "table-row":
                style.Display = CssDisplay.TableRow;
                break;
            case "table-cell":
                style.Display = CssDisplay.TableCell;
                break;
            case "table-caption":
                style.Display = CssDisplay.TableCaption;
                break;
            case "table-column":
                style.Display = CssDisplay.TableColumn;
                break;
            case "table-column-group":
                style.Display = CssDisplay.TableColumnGroup;
                break;
            case "inline-block":
                style.Display = CssDisplay.InlineBlock;
                break;
            case "flex":
                style.Display = CssDisplay.Block;
                style.FlexContainer = true;
                break;
            case "inline-flex":
                style.Display = CssDisplay.InlineBlock;
                style.FlexContainer = true;
                break;
            case "grid" or "inline-grid":
                // shortcut: grid containers are laid out as blocks.
                style.Display = CssDisplay.Block;
                style.DisplayAsBlock = keyword;
                break;
            default:
                warn($"HTML to PDF: display '{keyword}' is not known; the box keeps its display.");
                break;
        }
    }

    private static void FontSize(CssStyle style, CssStyle parent, string keyword, double rootFontSize)
    {
        double? size = keyword switch
        {
            "xx-small" => 9 * CssValues.Pixel,
            "x-small" => 10 * CssValues.Pixel,
            "small" => 13 * CssValues.Pixel,
            "medium" => 16 * CssValues.Pixel,
            "large" => 18 * CssValues.Pixel,
            "x-large" => 24 * CssValues.Pixel,
            "xx-large" => 32 * CssValues.Pixel,
            "xxx-large" => 48 * CssValues.Pixel,
            "smaller" => parent.FontSize / 1.2,
            "larger" => parent.FontSize * 1.2,
            _ => CssValues.Length(keyword, parent.FontSize, rootFontSize) switch
            {
                { Kind: CssLengthKind.Points, Value: >= 0 } length => length.Value,
                { Kind: CssLengthKind.Percent, Value: >= 0 } percent => percent.Value * parent.FontSize / 100,
                _ => null,
            },
        };
        if (size is { } points)
        {
            style.FontSize = Math.Clamp(points, 0.1, 10_000);
        }
    }

    private static void FontWeight(CssStyle style, CssStyle parent, string keyword)
    {
        style.FontWeight = keyword switch
        {
            "normal" => 400,
            "bold" => 700,
            "bolder" => parent.FontWeight < 350 ? 400 : parent.FontWeight < 550 ? 700 : 900,
            "lighter" => parent.FontWeight < 550 ? 100 : parent.FontWeight < 750 ? 400 : 700,
            _ => CssValues.Number(keyword) is { } weight and >= 1 and <= 1000 ? (int)weight : style.FontWeight,
        };
    }

    /// <summary>The <c>font</c> shorthand: style, variant and weight, then size with an optional line height, then the family.</summary>
    private static void Font(CssStyle style, CssStyle parent, string value, double rootFontSize, bool sizeOnly)
    {
        var words = CssValues.Words(value);
        var sizeIndex = words.FindIndex(word =>
        {
            var size = word.Split('/')[0].ToLowerInvariant();

            // A plain number before the size is a weight (font: 700 14px Arial).
            if (CssValues.Number(size) is not null && size != "0")
            {
                return false;
            }

            return size.Length > 0 && (char.IsAsciiDigit(size[0]) || size[0] == '.' || size.EndsWith("small", StringComparison.Ordinal)
                || size.EndsWith("large", StringComparison.Ordinal) || size is "medium" or "smaller" or "larger");
        });
        if (sizeIndex < 0 || sizeIndex == words.Count - 1)
        {
            return;
        }

        var parts = words[sizeIndex].Split('/', 2);
        if (sizeOnly)
        {
            FontSize(style, parent, parts[0].ToLowerInvariant(), rootFontSize);
            return;
        }

        style.Italic = false;
        style.FontWeight = 400;
        style.LineHeightFactor = double.NaN;
        style.LineHeightPoints = null;
        foreach (var word in words.Take(sizeIndex).Select(word => word.ToLowerInvariant()))
        {
            if (word is "italic" or "oblique")
            {
                style.Italic = true;
            }
            else if (word is "bold" or "bolder" or "lighter" || CssValues.Number(word) is not null)
            {
                FontWeight(style, parent, word);
            }
        }

        if (parts.Length == 2)
        {
            LineHeight(style, parts[1].ToLowerInvariant(), rootFontSize);
        }

        style.FontFamily = string.Join(' ', words.Skip(sizeIndex + 1));
    }

    private static void LineHeight(CssStyle style, string keyword, double rootFontSize)
    {
        if (keyword == "normal")
        {
            (style.LineHeightFactor, style.LineHeightPoints) = (double.NaN, null);
        }
        else if (CssValues.Number(keyword) is { } factor && factor >= 0)
        {
            (style.LineHeightFactor, style.LineHeightPoints) = (Math.Min(factor, 100), null);
        }
        else if (CssValues.Length(keyword, style.FontSize, rootFontSize) is { } length && length.Value >= 0)
        {
            if (length.Kind == CssLengthKind.Points)
            {
                style.LineHeightPoints = length.Value;
            }
            else if (length.Kind == CssLengthKind.Percent)
            {
                style.LineHeightPoints = length.Value * style.FontSize / 100;
            }
        }
    }

    private static void Decoration(CssStyle style, CssStyle parent, string keyword)
    {
        var own = CssDecoration.None;
        foreach (var word in CssValues.Words(keyword))
        {
            own |= word switch
            {
                "underline" => CssDecoration.Underline,
                "overline" => CssDecoration.Overline,
                "line-through" => CssDecoration.LineThrough,
                _ => CssDecoration.None,
            };
        }

        // Decorations propagate to the descendants; none on a child does not take away its parent's.
        style.Decorations = parent.Decorations | own;
    }

    private static readonly HashSet<string> ListStyles = new(StringComparer.Ordinal)
    {
        "disc", "circle", "square", "decimal", "decimal-leading-zero", "lower-alpha", "lower-latin", "upper-alpha",
        "upper-latin", "lower-roman", "upper-roman", "lower-greek", "none",
    };

    private static void ListStyleType(CssStyle style, string keyword)
    {
        if (ListStyles.Contains(keyword))
        {
            style.ListStyleType = keyword;
        }
    }

    private static void Sides(CssLength[] sides, string value, Func<string, CssLength?> length, bool allowAuto)
    {
        var values = CssValues.Words(value).Select(length).ToList();
        if (values.Count is < 1 or > 4 || values.Any(item => item is null || item.Value.IsNone || (!allowAuto && item.Value.IsAuto) || (!allowAuto && item.Value.Value < 0)))
        {
            return;
        }

        var (top, right, bottom, left) = values.Count switch
        {
            1 => (values[0], values[0], values[0], values[0]),
            2 => (values[0], values[1], values[0], values[1]),
            3 => (values[0], values[1], values[2], values[1]),
            _ => (values[0], values[1], values[2], values[3]),
        };
        (sides[0], sides[1], sides[2], sides[3]) = (top!.Value, right!.Value, bottom!.Value, left!.Value);
    }

    private static CssBorder Border(string value, double fontSize, double rootFontSize)
    {
        var border = new CssBorder(3 * CssValues.Pixel, CssBorderStyle.None, null);
        foreach (var word in CssValues.Words(value))
        {
            if (BorderStyle(word) is { } style)
            {
                border = border with { Style = style };
            }
            else if (BorderWidth(word, fontSize, rootFontSize) is { } width)
            {
                border = border with { Width = width };
            }
            else if (CssValues.TryColor(word, out var color))
            {
                border = border with { Color = color, Transparent = color is null };
            }
        }

        return border;
    }

    private static void BorderPart(CssStyle style, string part, List<string> words, double rootFontSize, int[] sides)
    {
        if (words.Count is < 1 or > 4)
        {
            return;
        }

        // The four-value order of margin: top, right, bottom, left.
        string Word(int side) => sides.Length == 1 ? words[0] : words.Count switch
        {
            1 => words[0],
            2 => words[side % 2],
            3 => words[side == 3 ? 1 : side],
            _ => words[side],
        };

        foreach (var side in sides)
        {
            var word = Word(side).ToLowerInvariant();
            var border = style.Border[side];
            switch (part)
            {
                case "width" when BorderWidth(word, style.FontSize, rootFontSize) is { } width:
                    style.Border[side] = border with { Width = width };
                    break;
                case "style" when BorderStyle(word) is { } borderStyle:
                    style.Border[side] = border with { Style = borderStyle };
                    break;
                case "color" when CssValues.TryColor(word, out var color):
                    style.Border[side] = border with { Color = color, Transparent = color is null };
                    break;
            }
        }
    }

    private static CssBorderStyle? BorderStyle(string word) => word.ToLowerInvariant() switch
    {
        "none" => CssBorderStyle.None,
        "hidden" => CssBorderStyle.Hidden,
        "solid" or "groove" or "ridge" or "inset" or "outset" => CssBorderStyle.Solid,
        "dashed" => CssBorderStyle.Dashed,
        "dotted" => CssBorderStyle.Dotted,
        "double" => CssBorderStyle.Double,
        _ => null,
    };

    private static double? BorderWidth(string word, double fontSize, double rootFontSize) => word.ToLowerInvariant() switch
    {
        "thin" => 1 * CssValues.Pixel,
        "medium" => 3 * CssValues.Pixel,
        "thick" => 5 * CssValues.Pixel,
        _ => CssValues.Length(word, fontSize, rootFontSize) is { Kind: CssLengthKind.Points, Value: >= 0 } length ? length.Value : null,
    };

    private static void Background(CssStyle style, string value, Action<string> warn)
    {
        style.Background = null;
        foreach (var word in CssValues.Words(value))
        {
            if (word.StartsWith("url(", StringComparison.OrdinalIgnoreCase) || word.Contains("gradient(", StringComparison.OrdinalIgnoreCase))
            {
                warn("HTML to PDF: background images are not drawn.");
            }
            else if (CssValues.TryColor(word, out var color))
            {
                style.Background = color;
            }
        }
    }

    /// <summary>A box alignment keyword of <c>align-items</c> or <c>align-self</c> as the layout knows it; null for an unknown one.</summary>
    private static string? Alignment(string keyword) => keyword switch
    {
        "stretch" or "normal" => "stretch",
        "flex-start" => "flex-start",
        "flex-end" => "flex-end",

        // start and end are the container's own sides: they do not turn with wrap-reverse (the layout tells them apart).
        "start" or "self-start" => "start",
        "end" or "self-end" => "end",
        "center" => "center",
        "baseline" or "first baseline" or "last baseline" => "baseline",
        _ => null,
    };

    /// <summary>A flex factor: a number not below 0, cut at 10^6 so a hostile factor gives a big box, not an overflow.</summary>
    private static double? Factor(string word)
        => double.TryParse(word, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            && value >= 0 && double.IsFinite(value) ? Math.Min(value, 1_000_000) : null;

    /// <summary>The <c>flex</c> shorthand: none, auto, initial, or up to two factors and a basis (a lone factor sets the basis to 0).</summary>
    private static void Flex(CssStyle style, string keyword, Func<string, CssLength?> length)
    {
        (double Grow, double Shrink, CssLength Basis, bool Content)? value = keyword switch
        {
            "none" => (0, 0, CssLength.Auto, false),
            "auto" => (1, 1, CssLength.Auto, false),
            _ => null,
        };
        if (value is null)
        {
            var factors = new List<double>();
            CssLength? basis = null;
            var content = false;
            var afterFactor = false;
            foreach (var word in CssValues.Words(keyword))
            {
                // <grow> <shrink>? || <basis>: the factors stand together, the basis before or after them.
                if (Factor(word) is { } factor && (factors.Count == 0 || (factors.Count == 1 && afterFactor)))
                {
                    factors.Add(factor);
                    afterFactor = true;
                    continue;
                }

                afterFactor = false;
                if (basis is not null || content)
                {
                    return;
                }

                if (word == "content")
                {
                    content = true;
                }
                else if (length(word) is { } given && !given.IsNone && (given.IsAuto || given.Value >= 0))
                {
                    basis = given;
                }
                else
                {
                    return;
                }
            }

            if (factors.Count == 0 && basis is null && !content)
            {
                return;
            }

            value = (factors.Count > 0 ? factors[0] : 1, factors.Count > 1 ? factors[1] : 1, basis ?? (factors.Count > 0 && !content ? CssLength.Zero : CssLength.Auto), content);
        }

        (style.FlexGrow, style.FlexShrink, style.FlexBasis, style.FlexBasisContent) = value.Value;
    }

    private static CssLength Size(CssLength? length, CssLength current, bool allowAuto)
        => length is { } value && !value.IsNone && (allowAuto || !value.IsAuto) && value.Value >= 0 ? value : current;

    private static void VerticalAlign(CssStyle style, CssStyle parent, string keyword, double rootFontSize)
    {
        style.BaselineShift = keyword switch
        {
            "sub" => -parent.FontSize / 5,
            "super" => parent.FontSize / 3,
            _ => CssValues.Length(keyword, style.FontSize, rootFontSize) switch
            {
                { Kind: CssLengthKind.Points } length => length.Value,
                { Kind: CssLengthKind.Percent } percent => percent.Value * style.LineHeight(1.15) / 100,

                // shortcut: top, middle, bottom, text-top and text-bottom stay on the baseline.
                _ => 0,
            },
        };
    }

    private static CssBreak Break(string keyword, CssBreak current) => keyword switch
    {
        "always" or "page" or "left" or "right" or "recto" or "verso" => CssBreak.Page,
        "avoid" or "avoid-page" => CssBreak.Avoid,
        "auto" => CssBreak.Auto,
        _ => current,
    };
}
