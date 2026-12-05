using System.Text;

namespace Reglet;

/// <summary>
/// Writes the Markdown syntax tree as HTML, as the CommonMark reference renderer does; for reading
/// (<paramref name="forReading"/>) a thematic break is a page break and a GFM task list item starts with ☐ or ☑.
/// </summary>
internal sealed class MarkdownHtml(bool forReading)
{
    private readonly StringBuilder _out = new();
    private int _disableTags;

    internal static string Render(MarkdownNode document, bool forReading)
    {
        var renderer = new MarkdownHtml(forReading);
        renderer.Children(document);
        return renderer._out.ToString();
    }

    private void Cr()
    {
        if (_out.Length > 0 && _out[^1] != '\n')
        {
            _out.Append('\n');
        }
    }

    private void Tag(string tag)
    {
        if (_disableTags == 0)
        {
            _out.Append(tag);
        }
    }

    private void Escaped(string text)
    {
        foreach (var c in text)
        {
            _out.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                _ => c.ToString(),
            });
        }
    }

    private void Children(MarkdownNode node)
    {
        ReaderGuard.EnsureStack();
        for (var child = node.FirstChild; child is not null; child = child.Next)
        {
            Node(child);
        }
    }

    private void Node(MarkdownNode node)
    {
        switch (node.Kind)
        {
            case MarkdownKind.Paragraph:
                if (node.Parent?.Parent is { Kind: MarkdownKind.List, ListData.Tight: true })
                {
                    Children(node);
                    break;
                }

                Cr();
                Tag("<p>");
                Children(node);
                Tag("</p>");
                Cr();
                break;
            case MarkdownKind.Heading:
                Cr();
                Tag($"<h{node.Level}>");
                Children(node);
                Tag($"</h{node.Level}>");
                Cr();
                break;
            case MarkdownKind.BlockQuote:
                Cr();
                Tag("<blockquote>");
                Cr();
                Children(node);
                Cr();
                Tag("</blockquote>");
                Cr();
                break;
            case MarkdownKind.List:
                var data = node.ListData!;
                var tag = data.Ordered ? "ol" : "ul";
                Cr();
                Tag(data.Ordered && data.Start != 1 ? $"<ol start=\"{data.Start}\">" : $"<{tag}>");
                Cr();
                Children(node);
                Cr();
                Tag($"</{tag}>");
                Cr();
                break;
            case MarkdownKind.Item:
                Tag("<li>");
                if (forReading)
                {
                    MarkTask(node);
                }

                Children(node);
                Tag("</li>");
                Cr();
                break;
            case MarkdownKind.CodeBlock:
                Cr();
                var language = node.Info.Split([' ', '\t', '\n'], 2)[0];
                _out.Append("<pre><code");
                if (language.Length > 0)
                {
                    _out.Append(" class=\"language-");
                    Escaped(language);
                    _out.Append('"');
                }

                _out.Append('>');
                Escaped(node.Literal);
                _out.Append("</code></pre>");
                Cr();
                break;
            case MarkdownKind.HtmlBlock:
                Cr();
                _out.Append(node.Literal);
                Cr();
                break;
            case MarkdownKind.ThematicBreak:
                Cr();
                _out.Append(forReading ? "<div style=\"page-break-after:always\"></div>" : "<hr />");
                Cr();
                break;
            case MarkdownKind.Table:
                Cr();
                _out.Append("<table>\n");
                var body = false;
                for (var row = node.FirstChild; row is not null; row = row.Next)
                {
                    if (row.Header)
                    {
                        _out.Append("<thead>\n");
                    }
                    else if (!body)
                    {
                        _out.Append("<tbody>\n");
                        body = true;
                    }

                    _out.Append("<tr>\n");
                    for (var cell = row.FirstChild; cell is not null; cell = cell.Next)
                    {
                        var name = cell.Header ? "th" : "td";
                        _out.Append('<').Append(name);
                        if (cell.Alignment != MarkdownAlignment.None)
                        {
                            _out.Append(" style=\"text-align:").Append(cell.Alignment.ToString().ToLowerInvariant()).Append('"');
                        }

                        _out.Append('>');
                        Children(cell);
                        _out.Append("</").Append(name).Append(">\n");
                    }

                    _out.Append("</tr>\n");
                    if (row.Header)
                    {
                        _out.Append("</thead>\n");
                    }
                }

                _out.Append(body ? "</tbody>\n</table>" : "</table>");
                Cr();
                break;
            case MarkdownKind.Text:
                Escaped(node.Literal);
                break;
            case MarkdownKind.SoftBreak:
                _out.Append('\n');
                break;
            case MarkdownKind.LineBreak:
                Tag("<br />");
                _out.Append('\n');
                break;
            case MarkdownKind.Emphasis:
                Wrap(node, "em");
                break;
            case MarkdownKind.Strong:
                Wrap(node, "strong");
                break;
            case MarkdownKind.Strikethrough:
                Wrap(node, "del");
                break;
            case MarkdownKind.Code:
                Tag("<code>");
                Escaped(node.Literal);
                Tag("</code>");
                break;
            case MarkdownKind.HtmlInline:
                _out.Append(node.Literal);
                break;
            case MarkdownKind.Link:
                if (_disableTags == 0)
                {
                    _out.Append("<a href=\"");
                    Escaped(node.Destination);
                    _out.Append('"');
                    if (node.Title.Length > 0)
                    {
                        _out.Append(" title=\"");
                        Escaped(node.Title);
                        _out.Append('"');
                    }

                    _out.Append('>');
                }

                Children(node);
                Tag("</a>");
                break;
            case MarkdownKind.Image:
                if (_disableTags == 0)
                {
                    _out.Append("<img src=\"");
                    Escaped(node.Destination);
                    _out.Append("\" alt=\"");
                }

                _disableTags++;
                Children(node);
                _disableTags--;
                if (_disableTags == 0)
                {
                    if (node.Title.Length > 0)
                    {
                        _out.Append("\" title=\"");
                        Escaped(node.Title);
                    }

                    _out.Append("\" />");
                }

                break;
        }
    }

    private void Wrap(MarkdownNode node, string tag)
    {
        Tag($"<{tag}>");
        Children(node);
        Tag($"</{tag}>");
    }

    /// <summary>A GFM task list item: <c>[ ]</c> or <c>[x]</c> and a space at the start of its first paragraph.</summary>
    private static void MarkTask(MarkdownNode item)
    {
        if (item.FirstChild is { Kind: MarkdownKind.Paragraph, Task: true } paragraph && paragraph.FirstChild is { Kind: MarkdownKind.Text } text
            && text.Literal.Length >= 4 && text.Literal[0] == '[' && text.Literal[2] == ']' && text.Literal[3] is ' ' or '\t'
            && text.Literal[1] is ' ' or 'x' or 'X')
        {
            text.Literal = (text.Literal[1] == ' ' ? "☐" : "☑") + text.Literal[3..];
        }
    }
}
