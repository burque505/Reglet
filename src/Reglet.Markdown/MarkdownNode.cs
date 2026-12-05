using System.Text;

namespace Reglet;

internal enum MarkdownKind
{
    Document,
    BlockQuote,
    List,
    Item,
    Paragraph,
    Heading,
    ThematicBreak,
    CodeBlock,
    HtmlBlock,
    Table,
    TableRow,
    TableCell,
    Text,
    SoftBreak,
    LineBreak,
    Emphasis,
    Strong,
    Strikethrough,
    Code,
    HtmlInline,
    Link,
    Image,
}

internal enum MarkdownAlignment
{
    None,
    Left,
    Center,
    Right,
}

/// <summary>The list marker of a list or list item (CommonMark 5.2/5.3).</summary>
internal sealed class MarkdownListData
{
    internal bool Ordered { get; init; }

    internal char Marker { get; init; }

    internal int Start { get; init; } = 1;

    internal int MarkerOffset { get; set; }

    internal int Padding { get; set; }

    internal bool Tight { get; set; } = true;

    internal bool Matches(MarkdownListData other) => Ordered == other.Ordered && Marker == other.Marker;
}

/// <summary>A node of the Markdown syntax tree: blocks while parsing lines, inlines after.</summary>
internal sealed class MarkdownNode(MarkdownKind kind)
{
    internal MarkdownKind Kind { get; } = kind;

    internal MarkdownNode? Parent { get; private set; }

    internal MarkdownNode? FirstChild { get; private set; }

    internal MarkdownNode? LastChild { get; private set; }

    internal MarkdownNode? Previous { get; private set; }

    internal MarkdownNode? Next { get; private set; }

    internal bool Open { get; set; } = true;

    internal StringBuilder Content { get; } = new();

    internal string Literal { get; set; } = string.Empty;

    internal int StartLine { get; set; }

    internal int EndLine { get; set; }

    internal int Level { get; set; }

    internal bool Fenced { get; set; }

    internal char FenceChar { get; set; }

    internal int FenceLength { get; set; }

    internal int FenceOffset { get; set; }

    internal string Info { get; set; } = string.Empty;

    internal int HtmlBlockType { get; set; }

    internal MarkdownListData? ListData { get; set; }

    internal string Destination { get; set; } = string.Empty;

    internal string Title { get; set; } = string.Empty;

    internal List<MarkdownAlignment> Alignments { get; set; } = [];

    internal MarkdownAlignment Alignment { get; set; }

    internal bool Header { get; set; }

    /// <summary>A paragraph that starts a GFM task list item (decided on its source).</summary>
    internal bool Task { get; set; }

    /// <summary>Text from a backslash escape or a character reference: it is not part of an extended autolink.</summary>
    internal bool Escaped { get; init; }

    internal bool IsContainer => Kind is MarkdownKind.Document or MarkdownKind.BlockQuote or MarkdownKind.List or MarkdownKind.Item;

    internal void AppendChild(MarkdownNode child)
    {
        child.Unlink();
        child.Parent = this;
        if (LastChild is { } last)
        {
            last.Next = child;
            child.Previous = last;
            LastChild = child;
        }
        else
        {
            FirstChild = LastChild = child;
        }
    }

    internal void InsertAfter(MarkdownNode sibling)
    {
        sibling.Unlink();
        sibling.Next = Next;
        if (sibling.Next is { } next)
        {
            next.Previous = sibling;
        }

        sibling.Previous = this;
        Next = sibling;
        sibling.Parent = Parent;
        if (sibling.Next is null && Parent is { } parent)
        {
            parent.LastChild = sibling;
        }
    }

    internal void Unlink()
    {
        if (Previous is { } previous)
        {
            previous.Next = Next;
        }
        else if (Parent is { } parent)
        {
            parent.FirstChild = Next;
        }

        if (Next is { } next)
        {
            next.Previous = Previous;
        }
        else if (Parent is { } parent)
        {
            parent.LastChild = Previous;
        }

        Parent = null;
        Next = null;
        Previous = null;
    }

    internal IEnumerable<MarkdownNode> Children()
    {
        for (var child = FirstChild; child is not null; child = child.Next)
        {
            yield return child;
        }
    }
}
