namespace Reglet;

/// <summary>
/// An item of a list. The indents of its paragraphs are relative to the list level's: a paragraph's
/// <see cref="ParagraphStyle.LeftIndent"/> adds to the level's <see cref="NumberingLevel.LeftIndent"/>, and the first
/// paragraph's <see cref="ParagraphStyle.FirstLineIndent"/>, where set, replaces the level's
/// <see cref="NumberingLevel.FirstLineIndent"/>. The DOCX, RTF, ODT and PDF writers all lay an item out so (up to 1.15
/// the DOCX writer took a numbered paragraph's own left indent as the whole indent).
/// </summary>
public sealed record ListItem
{
    /// <summary>Creates a list item with exactly one block.</summary>
    public ListItem(Block block)
        : this(new[] { block })
    {
    }

    /// <summary>Creates a list item with several blocks.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="blocks"/> is null.</exception>
    public ListItem(IEnumerable<Block> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        Blocks = ModelCollections.Snapshot(blocks, nameof(blocks));
    }

    /// <summary>The blocks of the item.</summary>
    public IReadOnlyList<Block> Blocks { get; }
}
