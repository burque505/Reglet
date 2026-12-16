namespace Reglet;

/// <summary>
/// The box tree split before boxes that start a page of another area width (step 11c): each part is laid out in the
/// width of the page it starts on. The boxes around a split point come in both parts, as a box broken over a page is
/// (CSS Fragmentation, <c>box-decoration-break: slice</c>): the first part without its bottom edge, the second without
/// its top edge, its id, string assignments and list marker.
/// </summary>
internal static class CssSegments
{

    /// <summary>
    /// The roots of the parts in order, each with the name of the page it starts on (the name of the box it is split
    /// before; the first part's is not used); a box that is not in the flow below the root splits nothing.
    /// </summary>
    public static List<(CssBlock Root, string? Name)> Split(CssBlock root, IEnumerable<(CssBlock Box, string? Name)> before)
    {
        var parts = new List<(CssBlock Root, string? Name)> { (root, null) };
        foreach (var (box, name) in before)
        {
            if (Path(parts[^1].Root, box) is { } path)
            {
                var (head, tail) = SplitAt(path);
                parts[^1] = (head, parts[^1].Name);
                parts.Add((tail, name));
            }
        }

        return parts;
    }

    /// <summary>The boxes from the root down to the box through block children, or null when it is not among them or is the root.</summary>
    private static List<CssBlock>? Path(CssBlock root, CssBlock target)
    {
        var parents = new Dictionary<CssBlock, CssBlock>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<CssBlock>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node == target)
            {
                if (node == root)
                {
                    return null;
                }

                var path = new List<CssBlock> { node };
                while (path[^1] != root)
                {
                    path.Add(parents[path[^1]]);
                }

                path.Reverse();
                return path;
            }

            foreach (var child in node.Children)
            {
                parents[child] = node;
                stack.Push(child);
            }
        }

        return null;
    }

    /// <summary>The two parts of the boxes on the path: the children before the split point in the first, the rest in the second.</summary>
    private static (CssBlock Head, CssBlock Tail) SplitAt(List<CssBlock> path)
    {
        CssBlock? head = null;
        CssBlock? tail = null;
        for (var level = path.Count - 2; level >= 0; level--)
        {
            var node = path[level];
            var index = node.Children.IndexOf(path[level + 1]);
            var (first, second) = (Part(node, true), Part(node, false));
            first.Children.AddRange(node.Children.Take(index));
            if (head is null)
            {
                second.Children.AddRange(node.Children.Skip(index));
            }
            else
            {
                first.Children.Add(head);
                second.Children.Add(tail!);
                second.Children.AddRange(node.Children.Skip(index + 1));
            }

            (head, tail) = (first, second);
        }

        return (head!, tail!);
    }

    private static CssBlock Part(CssBlock box, bool first)
    {
        var style = box.Style.Copy();
        var side = first ? 2 : 0;
        (style.Margin[side], style.Padding[side], style.Border[side]) = (CssLength.Zero, CssLength.Zero, default);
        (style.Height, style.MinHeight, style.MaxHeight) = (CssLength.Auto, CssLength.Zero, CssLength.None);
        if (first)
        {
            style.BreakAfter = CssBreak.Auto;
        }
        else
        {
            style.BreakBefore = CssBreak.Auto;
        }

        return new CssBlock(style)
        {
            Id = first ? box.Id : null,
            Element = box.Element,
            Image = box.Image,
            Table = box.Table,
            Tag = box.Tag,
            Inlines = box.Inlines,
            Marker = first ? box.Marker : null,
            Strings = first ? box.Strings : null,
            Continued = !first || box.Continued,
        };
    }
}
