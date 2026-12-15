namespace Reglet;

/// <summary>
/// The indents of a list level that every writer uses: the level's own (<see cref="NumberingLevel.LeftIndent"/>,
/// <see cref="NumberingLevel.FirstLineIndent"/>) or the defaults, 0.5 inch per level with the marker hanging 0.25 inch
/// (Word: <c>w:ind w:left="720" w:hanging="360"</c> for the first level).
/// </summary>
internal static class ListIndents
{
    /// <summary>The default text indent per level, in points.</summary>
    public const double PerLevel = 36;

    /// <summary>The default hanging of the marker, in points.</summary>
    public const double Hanging = 18;

    /// <summary>Where the text of the level (0 to 8) starts, in points from the left of the text area.</summary>
    public static double Left(NumberingLevel? level, int index)
        => level?.LeftIndent?.Points ?? ((index + 1) * PerLevel);

    /// <summary>Where the level's first line (and its marker) starts, in points relative to <see cref="Left"/>.</summary>
    public static double FirstLine(NumberingLevel? level)
        => level?.FirstLineIndent?.Points ?? -Hanging;

    /// <summary>
    /// whether a level's read indents (points; null = not stated) are both the defaults, so a reader leaves them null:
    /// our writers always state them.
    /// </summary>
    public static bool AreDefault(double? left, double? firstLine, int index)
        => left is { } l && firstLine is { } f && Math.Abs(l - ((index + 1) * PerLevel)) < 0.01 && Math.Abs(f + Hanging) < 0.01;

    /// <summary>
    /// The text indent of an item's paragraph at the level: the level's and the paragraph's own on top of it.
    /// </summary>
    public static double ItemLeft(NumberingLevel? level, int index, ParagraphStyle style)
        => Left(level, index) + (style.LeftIndent?.Points ?? 0);

    /// <summary>The first-line indent of an item's numbered paragraph: the paragraph's own, else the level's.</summary>
    public static double ItemFirstLine(NumberingLevel? level, ParagraphStyle style)
        => style.FirstLineIndent?.Points ?? FirstLine(level);

    /// <summary>
    /// The document with the indents of its list paragraphs stated whole, for a format whose paragraph indent replaces
    /// the list level's instead of adding to it (ODT): a paragraph of an item that has a left or first-line indent of its
    /// own, or tab stops (counted from that indent), gets <see cref="ItemLeft"/> and (the numbered one) <see cref="ItemFirstLine"/>. Lists in the body, headers,
    /// footers, list items and table cells; without such a paragraph the document is returned itself.
    /// </summary>
    public static PortableDocument Whole(PortableDocument document) => Restate(document, whole: true);

    /// <summary>
    /// The reverse of <see cref="Whole"/>, for a reader of such a format: a list paragraph's left indent becomes what it
    /// adds to its level's (none when that is nothing), a numbered one's first-line indent stays only where it differs
    /// from the level's.
    /// </summary>
    public static PortableDocument Relative(PortableDocument document) => Restate(document, whole: false);

    private static PortableDocument Restate(PortableDocument document, bool whole)
    {
        var numbering = new Restating(new NumberingLookup(document.Numbering), whole);
        var sections = new List<Section>(document.Sections.Count);
        var changed = false;
        foreach (var section in document.Sections)
        {
            var blocks = Blocks(section.Blocks, numbering, 0);
            var header = Band(section.Header, numbering);
            var footer = Band(section.Footer, numbering);
            var firstHeader = Band(section.FirstHeader, numbering);
            var firstFooter = Band(section.FirstFooter, numbering);
            var evenHeader = Band(section.EvenHeader, numbering);
            var evenFooter = Band(section.EvenFooter, numbering);
            var same = ReferenceEquals(blocks, section.Blocks) && ReferenceEquals(header, section.Header)
                && ReferenceEquals(footer, section.Footer) && ReferenceEquals(firstHeader, section.FirstHeader)
                && ReferenceEquals(firstFooter, section.FirstFooter) && ReferenceEquals(evenHeader, section.EvenHeader)
                && ReferenceEquals(evenFooter, section.EvenFooter);
            changed |= !same;
            sections.Add(same
                ? section
                : section with
                {
                    Blocks = blocks,
                    Header = header,
                    Footer = footer,
                    FirstHeader = firstHeader,
                    FirstFooter = firstFooter,
                    EvenHeader = evenHeader,
                    EvenFooter = evenFooter,
                });
        }

        return changed ? document with { Sections = sections } : document;
    }

    private static HeaderFooter? Band(HeaderFooter? band, Restating numbering)
    {
        if (band is null)
        {
            return null;
        }

        var blocks = Blocks(band.Blocks, numbering, 0);
        return ReferenceEquals(blocks, band.Blocks) ? band : new HeaderFooter(blocks);
    }

    private static IReadOnlyList<Block> Blocks(IReadOnlyList<Block> blocks, Restating numbering, int listLevel)
    {
        List<Block>? result = null;
        for (var index = 0; index < blocks.Count; index++)
        {
            var replaced = blocks[index] switch
            {
                ListBlock list => List(list, numbering, listLevel),
                TableBlock table => Table(table, numbering),
                var other => other,
            };
            if (!ReferenceEquals(replaced, blocks[index]) && result is null)
            {
                result = new List<Block>(blocks.Take(index));
            }

            result?.Add(replaced);
        }

        return (IReadOnlyList<Block>?)result ?? blocks;
    }

    private static Block List(ListBlock list, Restating numbering, int parentLevel)
    {
        // The level follows the actual nesting; NestingLevel can increase it (as in the writers).
        var level = Math.Max(list.NestingLevel, parentLevel + 1);
        var index = Math.Clamp(level, 1, NumberingDefinition.MaxLevels) - 1;
        var spec = numbering.Lookup.Level(list, level);
        var items = new List<ListItem>(list.Items.Count);
        var changed = false;
        foreach (var item in list.Items)
        {
            var blocks = new List<Block>(item.Blocks.Count);
            var itemChanged = false;
            var numbered = true;
            foreach (var block in item.Blocks)
            {
                var replaced = block;
                if (block is Paragraph paragraph)
                {
                    var style = paragraph.Style;
                    // (tab stops too: the format counts them from the paragraph's indent, so the indent the writer takes
                    // them from must be the whole one, not only what the item adds to its level's)
                    if (numbering.Whole && (style.LeftIndent is not null || (numbered && style.FirstLineIndent is not null) || style.TabStops is { Count: > 0 }))
                    {
                        style = style with
                        {
                            LeftIndent = Length.FromPoints(ItemLeft(spec, index, style)),
                            FirstLineIndent = numbered ? Length.FromPoints(ItemFirstLine(spec, style)) : style.FirstLineIndent,
                        };
                    }
                    else if (!numbering.Whole && (style.LeftIndent is not null || (numbered && style.FirstLineIndent is not null)))
                    {
                        var added = (style.LeftIndent?.Points ?? Left(spec, index)) - Left(spec, index);
                        style = style with
                        {
                            LeftIndent = Math.Abs(added) < 0.01 ? null : Length.FromPoints(added),
                            FirstLineIndent = numbered && style.FirstLineIndent is { } first && Math.Abs(first.Points - FirstLine(spec)) < 0.01
                                ? null
                                : style.FirstLineIndent,
                        };
                    }

                    if (!Equals(style, paragraph.Style))
                    {
                        replaced = new Paragraph(paragraph.Inlines) { Style = style, SourceStyleBase = paragraph.SourceStyleBase };
                    }

                    numbered = false;
                }
                else if (block is ListBlock nested)
                {
                    replaced = List(nested, numbering, level);
                }

                itemChanged |= !ReferenceEquals(replaced, block);
                blocks.Add(replaced);
            }

            changed |= itemChanged;
            items.Add(itemChanged ? new ListItem(blocks) : item);
        }

        return changed ? new ListBlock(list.NumberingName, items) { NestingLevel = list.NestingLevel } : list;
    }

    private static Block Table(TableBlock table, Restating numbering)
    {
        var changed = false;
        var rows = new List<TableRow>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            var rowChanged = false;
            var cells = new List<TableCell>(row.Cells.Count);
            foreach (var cell in row.Cells)
            {
                var blocks = Blocks(cell.Blocks, numbering, 0);
                rowChanged |= !ReferenceEquals(blocks, cell.Blocks);
                cells.Add(ReferenceEquals(blocks, cell.Blocks) ? cell : cell.WithBlocks(blocks));
            }

            changed |= rowChanged;
            rows.Add(rowChanged ? row.WithCells(cells) : row);
        }

        return changed ? table.WithRows(rows) : table;
    }

    /// <summary>The numbering of the document and the direction of <see cref="Restate"/>.</summary>
    private sealed record Restating(NumberingLookup Lookup, bool Whole);
}
