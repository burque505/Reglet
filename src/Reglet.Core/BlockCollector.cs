namespace Reglet;

/// <summary>
/// collects blocks and combines consecutive list items of the same numbering into one
/// list together without rebuilding the list for each item. The level of an item
/// (<c>w:ilvl</c>) opens a nested list inside the item of the level above.
/// </summary>
internal sealed class BlockCollector
{
    private readonly List<Block> _blocks = [];

    /// <summary>The open lists by nesting position.</summary>
    private readonly List<OpenList> _open = [];

    /// <summary>An open list: its items, its nesting position and its level in the numbering.</summary>
    private sealed class OpenList
    {
        public OpenList(NumberingDefinition definition, int level, int sourceLevel)
        {
            Definition = definition;
            Level = level;
            SourceLevel = sourceLevel;
        }

        public NumberingDefinition Definition { get; }

        /// <summary>The nesting position (0 = outermost open list).</summary>
        public int Level { get; }

        /// <summary>The level from <c>w:ilvl</c>, which selects the numbering definition.</summary>
        public int SourceLevel { get; }

        /// <summary>The items of the list; the blocks of an item grow while the nested lists are read.</summary>
        public List<OpenItem> Items { get; } = [];
    }

    /// <summary>An item of an open list; its blocks grow while the nested lists are read.</summary>
    private sealed class OpenItem
    {
        public OpenItem(IReadOnlyList<Block> blocks)
        {
            Blocks = [.. blocks];
        }

        public List<Block> Blocks { get; }
    }

    public void Add(Block block)
    {
        CloseLevels(0);
        _blocks.Add(block);
    }

    /// <summary>
    /// Adds a list item. The level is the depth of the item inside the numbering; the items of
    /// a deeper level become a nested list inside the last item of the level above.
    /// </summary>
    public void AddListItem(NumberingDefinition definition, int level, ListItem item)
    {
        // The item's place is the open list of its level (by w:ilvl, not by how many lists are open: a list may start
        // at a deeper level, and then each later level is one fewer open lists down); a level deeper than the open ones
        // becomes the next nesting position, one shallower than an open list ends that list.
        var target = _open.FindIndex(open => open.SourceLevel >= level);
        if (target < 0)
        {
            target = _open.Count;
        }

        // The levels below the item end here.
        CloseLevels(target + 1);

        if (_open.Count > target
            && _open[target] is { } open
            && open.SourceLevel == level
            && open.Definition.Name == definition.Name)
        {
            open.Items.Add(new OpenItem(item.Blocks));
            return;
        }

        // A different numbering at the level: the list of the level ends here.
        CloseLevels(target);

        var list = new OpenList(definition, target, level);
        list.Items.Add(new OpenItem(item.Blocks));
        _open.Add(list);
    }

    /// <summary>Adds a block to the last item of the innermost open list (a further paragraph of the item), or as a block of its own.</summary>
    public void AddToLastItem(Block block)
    {
        if (_open.Count > 0 && _open[^1].Items.Count > 0)
        {
            _open[^1].Items[^1].Blocks.Add(block);
            return;
        }

        _blocks.Add(block);
    }

    /// <summary>
    /// Replaces the last <paramref name="count"/> blocks with the block <paramref name="make"/> gives for them, when they
    /// are all paragraphs of their own (no list open): a field result over several paragraphs, such as a table of
    /// contents with its entries. False, and nothing changed, otherwise.
    /// </summary>
    public bool TryGroupParagraphs(int count, Func<IReadOnlyList<Paragraph>, Block> make)
    {
        if (_open.Count > 0 || count <= 0 || count > _blocks.Count)
        {
            return false;
        }

        var tail = _blocks.GetRange(_blocks.Count - count, count);
        if (tail.Any(block => block is not Paragraph))
        {
            return false;
        }

        _blocks.RemoveRange(_blocks.Count - count, count);
        _blocks.Add(make(tail.Cast<Paragraph>().ToList()));
        return true;
    }

    /// <summary>Whether nothing has been added.</summary>
    public bool IsEmpty => _blocks.Count == 0 && _open.Count == 0;

    /// <summary>Whether a list is open.</summary>
    public bool InList => _open.Count > 0;

    public List<Block> ToList()
    {
        CloseLevels(0);
        return _blocks;
    }

    /// <summary>
    /// Closes the levels from the given one on: their lists become nested lists inside the
    /// last item of the level above, the outermost one a block of its own.
    /// </summary>
    private void CloseLevels(int from)
    {
        while (_open.Count > from)
        {
            var list = _open[^1];
            _open.RemoveAt(_open.Count - 1);

            var items = list.Items.Select(item => new ListItem(item.Blocks)).ToList();
            var block = new ListBlock(list.Definition.Name, items)
            {
                // w:ilvl selects the level; keep it as the minimum nesting depth.
                NestingLevel = Math.Clamp(list.SourceLevel + 1, 1, ListBlock.MaxNestingLevel),
            };

            if (list.Level == 0 || _open.Count == 0)
            {
                _blocks.Add(block);
                continue;
            }

            // The nested list belongs to the last item of the list above.
            var parent = _open[^1];
            if (parent.Items.Count == 0)
            {
                _blocks.Add(block);
                continue;
            }

            parent.Items[^1].Blocks.Add(block);
        }
    }
}
