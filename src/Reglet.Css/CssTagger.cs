namespace Reglet;

/// <summary>
/// The structure of the tagged PDF (ADR-0053 step 10e): a structure element for each box, in the order of the document,
/// by the HTML element it comes from (headings, paragraphs, lists with their labels and bodies, tables with their row
/// groups, rows and cells, figures with their alternate text, links); a box with only text and no element of its own
/// is a paragraph. The layout draws each piece of text inside its element; the structure tree orders the elements by
/// these keys, whatever order the drawings come in.
/// </summary>
internal sealed class CssTagger
{
    private long _key;

    /// <summary>Tags a box and what is inside it; <paramref name="parent"/> is the element it stands in, null for the document.</summary>
    /// <param name="box">The box.</param>
    /// <param name="parent">The element it stands in.</param>
    /// <param name="role">Its role when its place gives it (a caption, a cell); else from its element.</param>
    /// <param name="scope">The scope of a header cell: a column in the header, a row elsewhere.</param>
    public void Tag(CssBlock box, PdfTag? parent, string? role = null, string? scope = null)
    {
        role ??= Role(box);
        var own = role is null ? null : new PdfTag(parent, role, _key++, box.Image is not null ? box.Image.Alt : null, role == "TH" ? scope : null);
        box.Tag = own;
        var content = own ?? parent;
        if (role == "LI")
        {
            // A list item: its marker as the label, its content as the body.
            if (box.Marker is { } marker)
            {
                marker.Tag = new PdfTag(own, "Lbl", _key++);
            }

            content = new PdfTag(own, "LBody", _key++);
        }

        if (box.Inlines is { } inlines)
        {
            // A float or absolute box in the text of an anonymous block stands beside that text, not in its paragraph.
            Inlines(inlines, content, box.Element is null ? parent : content);
        }

        if (box.Table is { } table)
        {
            foreach (var caption in table.Captions)
            {
                Tag(caption, own, "Caption");
            }

            // The groups in the order the table lays them out: the first header, the bodies, the first footer.
            var header = table.Groups.FirstOrDefault(group => group.Kind == CssDisplay.TableHeaderGroup);
            var footer = table.Groups.FirstOrDefault(group => group.Kind == CssDisplay.TableFooterGroup);
            var groups = table.Groups.Where(group => group != header && group != footer).Prepend(header).Append(footer).OfType<CssRowGroup>();
            foreach (var group in groups)
            {
                var groupTag = new PdfTag(own, group == header ? "THead" : group == footer ? "TFoot" : "TBody", _key++);
                foreach (var row in group.Rows)
                {
                    var rowTag = new PdfTag(groupTag, "TR", _key++);
                    foreach (var cell in row.Cells)
                    {
                        Tag(cell.Block, rowTag, cell.Block.Element == "th" ? "TH" : "TD", group == header ? "Column" : "Row");
                    }
                }
            }
        }

        foreach (var child in box.Children)
        {
            Tag(child, content);
        }
    }

    private void Inlines(List<CssInline> inlines, PdfTag? content, PdfTag? beside)
    {
        foreach (var inline in inlines)
        {
            inline.Key = _key++;
            var tag = content;
            if (inline.Span is { Link: not null } span)
            {
                // The outermost span of the link is its element; a link split by a block has one element in each
                // block; a link inside another (invalid HTML the parser keeps) stands inside the outer one.
                while (span.Parent is { } outer && outer.Link == span.Link)
                {
                    span = outer;
                }

                var parentLink = Outer(span);
                var linkParent = parentLink?.LinkTag is { } outerTag && outerTag.Parent == content ? outerTag : content;
                if (span.LinkTag?.Parent != linkParent)
                {
                    span.LinkTag = new PdfTag(linkParent, "Link", inline.Key);
                }

                tag = span.LinkTag;
            }

            switch (inline)
            {
                case CssImageInline image:
                    // An empty alt marks a decoration: an artifact.
                    inline.Tag = image.Image.Alt is "" ? null : new PdfTag(tag, "Figure", _key++, image.Image.Alt);
                    break;
                case CssFloatInline floating:
                    Tag(floating.Box, tag == content ? beside : tag);
                    break;
                case CssOutOfFlowInline positioned:
                    Tag(positioned.Box, tag == content ? beside : tag);
                    break;
                case CssInlineBlock block:
                    Tag(block.Box, tag);
                    break;
                default:
                    inline.Tag = tag;
                    break;
            }
        }
    }

    /// <summary>The span of the link around a link's outermost span, if any.</summary>
    private static CssSpan? Outer(CssSpan span)
    {
        for (var current = span.Parent; current is not null; current = current.Parent)
        {
            if (current.Link is not null && (current.Parent is null || current.Parent.Link != current.Link))
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>The structure type of a box: by its element, a paragraph for a box with only text, none for the root.</summary>
    private static string? Role(CssBlock box)
    {
        if (box.Table is not null)
        {
            return "Table";
        }

        if (box.Image is { } image)
        {
            return image.Alt is "" ? null : "Figure";
        }

        var text = box.Inlines is not null && box.Children.Count == 0;
        return box.Element switch
        {
            null => "P",
            "html" or "body" => text ? "P" : null,
            "h1" or "h2" or "h3" or "h4" or "h5" or "h6" => "H" + box.Element[1],
            "p" => "P",
            "li" => "LI",
            "ul" or "ol" => "L",
            "blockquote" => "BlockQuote",
            "caption" or "figcaption" => "Caption",
            "section" or "article" => "Sect",
            _ => text ? "P" : "Div",
        };
    }
}
