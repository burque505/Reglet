using System.Text;

namespace Reglet;

/// <summary>Rows and cells of a GFM table (the tables extension of the GitHub Flavored Markdown spec).</summary>
internal static class MarkdownTable
{
    /// <summary>The cells of a row: split at pipes that are not escaped, without the outer pipes; <c>\|</c> stays escaped.</summary>
    internal static List<string> SplitCells(string row)
    {
        var text = row.Trim(' ', '\t', '\n');
        if (text.StartsWith('|'))
        {
            text = text[1..];
        }

        if (text.EndsWith('|') && !(text.Length >= 2 && text[^2] == '\\'))
        {
            text = text[..^1];
        }

        var cells = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                cell.Append(text[i]).Append(text[i + 1]);
                i++;
            }
            else if (text[i] == '|')
            {
                cells.Add(cell.ToString());
                cell.Clear();
            }
            else
            {
                cell.Append(text[i]);
            }
        }

        cells.Add(cell.ToString());
        return cells;
    }

    /// <summary>Turns the collected lines of a table into rows and cells; a row has as many cells as the header.</summary>
    /// <param name="table">The table block.</param>
    /// <param name="cells">The cells of all tables of the document so far; this table's are added.</param>
    internal static void Build(MarkdownNode table, ref long cells)
    {
        // The delimiter row leaves an empty line behind; a blank line would have ended the table.
        var lines = table.Content.ToString().Split('\n').Where(line => line.Trim(' ', '\t').Length > 0).ToArray();
        var columns = table.Alignments.Count;

        // Short rows are filled up to the header: a wide header times many rows must stay within the cell limit.
        // Counted over the document: many tables of the allowed size would take as much memory as one far past it.
        cells += (long)columns * lines.Length;
        if (cells > ResourceLimits.Default.MaxTableCells)
        {
            throw new DocumentValidationException("The Markdown tables have too many cells.", "input");
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var row = new MarkdownNode(MarkdownKind.TableRow) { Header = index == 0 };
            var texts = SplitCells(lines[index]);
            for (var column = 0; column < columns; column++)
            {
                var cell = new MarkdownNode(MarkdownKind.TableCell) { Header = index == 0, Alignment = table.Alignments[column] };
                if (column < texts.Count)
                {
                    // An escaped pipe is a pipe in the cell, also inside code (GFM example 200).
                    cell.Content.Append(texts[column].Trim(' ', '\t').Replace("\\|", "|", StringComparison.Ordinal));
                }

                row.AppendChild(cell);
            }

            table.AppendChild(row);
        }

        table.Content.Clear();
    }
}
