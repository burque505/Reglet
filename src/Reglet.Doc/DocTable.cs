using System.Text;

namespace Reglet;

/// <summary>
/// A table row's properties (TAP), read from the grpprl of the row's end mark: the cell edges, merges, alignment,
/// borders and shading, and the row's header flag and height. <see cref="WriteRtf"/> gives them as a Word RTF row definition.
/// </summary>
internal sealed class Tap
{
    private const int MaxCells = 63;

    private readonly List<Cell> _cells = [];
    private readonly DocBorder?[] _table = new DocBorder?[6];
    private int[] _edges = [];
    private int _gap, _left, _height, _alignment;
    private bool _header, _cantSplit;

    public static Tap Read(byte[] grpprl)
    {
        var tap = new Tap();
        foreach (var (sprm, at, length) in Sprms.Read(grpprl))
        {
            tap.Apply(grpprl, sprm, at, length);
        }

        return tap;
    }

    private void Apply(byte[] grpprl, ushort sprm, int at, int length)
    {
        switch (sprm)
        {
            case 0xD608:
                DefineCells(grpprl.AsSpan(at + 2, length - 2));
                break;
            case 0x3404: _header = grpprl[at] != 0; break;
            case 0x3403 or 0x3466: _cantSplit = grpprl[at] != 0; break;
            case 0x9407: _height = Sprms.Short(grpprl, at); break;
            case 0x5400 or 0x548A: _alignment = DocFile.U16(grpprl, at); break;
            case 0x9601: _left = Sprms.Short(grpprl, at); break;
            case 0x9602: _gap = Sprms.Short(grpprl, at); break;
            case 0xD613:
                var borders = Sprms.Variable(grpprl, at, length);
                for (var side = 0; side < 6 && (side + 1) * 8 <= borders.Length; side++)
                {
                    _table[side] = DocBorder.From(borders.Slice(side * 8, 8));
                }

                break;
            case 0xD605:
                var borders80 = Sprms.Variable(grpprl, at, length);
                for (var side = 0; side < 6 && (side + 1) * 4 <= borders80.Length; side++)
                {
                    _table[side] ??= DocBorder.From80(borders80.Slice(side * 4, 4));
                }

                break;
            case 0xD612 or 0xD670: Shade(Sprms.Variable(grpprl, at, length), 0, 10); break;
            case 0xD616 or 0xD671: Shade(Sprms.Variable(grpprl, at, length), 22, 10); break;
            case 0xD60C or 0xD672: Shade(Sprms.Variable(grpprl, at, length), 44, 10); break;
            case 0xD609: Shade(Sprms.Variable(grpprl, at, length), 0, 2); break;
            case 0xD62B:
                var merge = Sprms.Variable(grpprl, at, length);
                if (merge.Length >= 2 && merge[0] < _cells.Count)
                {
                    _cells[merge[0]].VerticalMerge = merge[1];
                }

                break;
            case 0xD62F or 0xD620:
                SetBorders(Sprms.Variable(grpprl, at, length), sprm == 0xD62F);
                break;
            case 0x5624:
                var (first, limit) = (grpprl[at], grpprl[at + 1]);
                for (var cell = first; cell < limit && cell < _cells.Count; cell++)
                {
                    _cells[cell].HorizontalMerge = cell == first ? 1 : 2;
                }

                break;
        }
    }

    /// <summary>sprmTDefTable: the cell count, the edges and a TC80 per cell (flags, width, four BRC80).</summary>
    private void DefineCells(ReadOnlySpan<byte> operand)
    {
        if (operand.Length < 1)
        {
            return;
        }

        var count = Math.Min((int)operand[0], MaxCells);
        if (operand.Length < 1 + ((count + 1) * 2))
        {
            return;
        }

        _edges = new int[count + 1];
        for (var index = 0; index <= count; index++)
        {
            _edges[index] = (short)DocFile.U16(operand, 1 + (index * 2));
        }

        _cells.Clear();
        var at = 1 + ((count + 1) * 2);
        for (var index = 0; index < count; index++, at += 20)
        {
            var cell = new Cell();
            if (at + 20 <= operand.Length)
            {
                var flags = DocFile.U16(operand, at);
                cell.HorizontalMerge = flags & 0x03;
                cell.VerticalMerge = (flags >> 5) & 0x03;
                cell.VerticalAlignment = (flags >> 7) & 0x03;
                cell.Borders[0] = DocBorder.From80(operand.Slice(at + 4, 4));
                cell.Borders[1] = DocBorder.From80(operand.Slice(at + 8, 4));
                cell.Borders[2] = DocBorder.From80(operand.Slice(at + 12, 4));
                cell.Borders[3] = DocBorder.From80(operand.Slice(at + 16, 4));
            }

            _cells.Add(cell);
        }
    }

    private void Shade(ReadOnlySpan<byte> operand, int first, int size)
    {
        for (var index = 0; (index + 1) * size <= operand.Length && first + index < _cells.Count; index++)
        {
            var shd = operand.Slice(index * size, size);
            _cells[first + index].Background = size == 10 ? DocColors.FromShd(shd) : DocColors.FromShd80(DocFile.U16(shd, 0));
        }
    }

    /// <summary>sprmTSetBrc(80): a border for some sides of a range of cells.</summary>
    private void SetBorders(ReadOnlySpan<byte> operand, bool wide)
    {
        if (operand.Length < (wide ? 11 : 7))
        {
            return;
        }

        var border = wide ? DocBorder.From(operand.Slice(3, 8)) : DocBorder.From80(operand.Slice(3, 4));
        for (var cell = operand[0]; cell < operand[1] && cell < _cells.Count; cell++)
        {
            for (var side = 0; side < 4; side++)
            {
                if ((operand[2] & (1 << side)) != 0)
                {
                    _cells[cell].Borders[side] = border;
                }
            }
        }
    }

    /// <summary>The row definition in Word's RTF: \trowd and its properties, then each cell's and its right edge.</summary>
    public string WriteRtf(bool firstRow, bool lastRow, Func<int?, int> color)
    {
        var rtf = new StringBuilder(@"\trowd");
        rtf.Append(@"\trgaph").Append(_gap).Append(@"\trleft").Append(_edges.Length > 0 ? _edges[0] : _left);
        if (_header)
        {
            rtf.Append(@"\trhdr");
        }

        if (_cantSplit)
        {
            rtf.Append(@"\trkeep");
        }

        if (_height != 0)
        {
            rtf.Append(@"\trrh").Append(_height);
        }

        rtf.Append(_alignment switch { 1 => @"\trqc", 2 => @"\trqr", _ => string.Empty });
        for (var index = 0; index < _cells.Count; index++)
        {
            var cell = _cells[index];
            rtf.Append(cell.VerticalMerge switch { 3 => @"\clvmgf", 1 or 2 => @"\clvmrg", _ => string.Empty });
            rtf.Append(cell.HorizontalMerge switch { 1 => @"\clmgf", 2 => @"\clmrg", _ => string.Empty });
            rtf.Append(cell.VerticalAlignment switch { 1 => @"\clvertalc", 2 => @"\clvertalb", _ => @"\clvertalt" });

            // A cell without a border of its own takes the table's: the outer edge, or the inside one between cells.
            string[] sides = [@"\clbrdrt", @"\clbrdrl", @"\clbrdrb", @"\clbrdrr"];
            DocBorder?[] fallback = [firstRow ? _table[0] : _table[4], index == 0 ? _table[1] : _table[5], lastRow ? _table[2] : _table[4] ?? _table[2], index == _cells.Count - 1 ? _table[3] : _table[5]];
            for (var side = 0; side < 4; side++)
            {
                if ((cell.Borders[side] is { Type: not 0 } own ? own : fallback[side]) is { IsVisible: true } border)
                {
                    rtf.Append(sides[side]).Append(DocRtf.Border(border, color));
                }
            }

            if (cell.Background is { } background)
            {
                rtf.Append(@"\clcbpat").Append(color(background));
            }

            rtf.Append(@"\cellx").Append(index + 1 < _edges.Length ? _edges[index + 1] : (index + 1) * 1440);
        }

        return rtf.ToString();
    }

    private sealed class Cell
    {
        public int HorizontalMerge, VerticalMerge, VerticalAlignment;
        public int? Background;
        public DocBorder?[] Borders { get; } = new DocBorder?[4];
    }
}
