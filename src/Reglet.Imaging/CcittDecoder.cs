namespace Reglet;

/// <summary>
/// The CCITTFaxDecode filter (ADR-0053 phase 7c): Group 3 one-dimensional (with or without EOLs, byte-aligned or not),
/// Group 3 two-dimensional and Group 4 (ITU-T T.4 and T.6), as fax machines and scanners write black-and-white pages.
/// The output is one bit a pixel, rows of whole bytes, 0 for black unless <c>/BlackIs1</c>. Damaged data ends the
/// image there; the rows not decoded stay white.
/// </summary>
internal static class CcittDecoder
{
    // The 2D modes other than vertical (whose values are their offsets, −3 to 3).
    private const int Pass = 100;
    private const int Horizontal = 101;
    private const int Extension = 102;

    // ITU-T T.4, tables 1 to 3 and T.6, table 1: run lengths by colour (terminating and make-up codes) and the 2D modes.
    private static readonly string[] WhiteTerminating =
    [
        "00110101", "000111", "0111", "1000", "1011", "1100", "1110", "1111", "10011", "10100", "00111", "01000", "001000",
        "000011", "110100", "110101", "101010", "101011", "0100111", "0001100", "0001000", "0010111", "0000011", "0000100",
        "0101000", "0101011", "0010011", "0100100", "0011000", "00000010", "00000011", "00011010", "00011011", "00010010",
        "00010011", "00010100", "00010101", "00010110", "00010111", "00101000", "00101001", "00101010", "00101011",
        "00101100", "00101101", "00000100", "00000101", "00001010", "00001011", "01010010", "01010011", "01010100",
        "01010101", "00100100", "00100101", "01011000", "01011001", "01011010", "01011011", "01001010", "01001011",
        "00110010", "00110011", "00110100",
    ];

    private static readonly string[] WhiteMakeUp =
    [
        "11011", "10010", "010111", "0110111", "00110110", "00110111", "01100100", "01100101", "01101000", "01100111",
        "011001100", "011001101", "011010010", "011010011", "011010100", "011010101", "011010110", "011010111",
        "011011000", "011011001", "011011010", "011011011", "010011000", "010011001", "010011010", "011000", "010011011",
    ];

    private static readonly string[] BlackTerminating =
    [
        "0000110111", "010", "11", "10", "011", "0011", "0010", "00011", "000101", "000100", "0000100", "0000101",
        "0000111", "00000100", "00000111", "000011000", "0000010111", "0000011000", "0000001000", "00001100111",
        "00001101000", "00001101100", "00000110111", "00000101000", "00000010111", "00000011000", "000011001010",
        "000011001011", "000011001100", "000011001101", "000001101000", "000001101001", "000001101010", "000001101011",
        "000011010010", "000011010011", "000011010100", "000011010101", "000011010110", "000011010111", "000001101100",
        "000001101101", "000011011010", "000011011011", "000001010100", "000001010101", "000001010110", "000001010111",
        "000001100100", "000001100101", "000001010010", "000001010011", "000000100100", "000000110111", "000000111000",
        "000000100111", "000000101000", "000001011000", "000001011001", "000000101011", "000000101100", "000001011010",
        "000001100110", "000001100111",
    ];

    private static readonly string[] BlackMakeUp =
    [
        "0000001111", "000011001000", "000011001001", "000001011011", "000000110011", "000000110100", "000000110101",
        "0000001101100", "0000001101101", "0000001001010", "0000001001011", "0000001001100", "0000001001101",
        "0000001110010", "0000001110011", "0000001110100", "0000001110101", "0000001110110", "0000001110111",
        "0000001010010", "0000001010011", "0000001010100", "0000001010101", "0000001011010", "0000001011011",
        "0000001100100", "0000001100101",
    ];

    /// <summary>Make-up codes for runs from 1792 to 2560, the same for both colours.</summary>
    private static readonly string[] ExtendedMakeUp =
    [
        "00000001000", "00000001100", "00000001101", "000000010010", "000000010011", "000000010100", "000000010101",
        "000000010110", "000000010111", "000000011100", "000000011101", "000000011110", "000000011111",
    ];

    private static readonly CodeTable White = RunTable(WhiteTerminating, WhiteMakeUp);
    private static readonly CodeTable Black = RunTable(BlackTerminating, BlackMakeUp);

    /// <summary>The 2D modes: the vertical ones by their offset (−3 to 3), pass, horizontal and extension.</summary>
    private static readonly CodeTable Modes = new(
    [
        ("1", 0), ("011", 1), ("000011", 2), ("0000011", 3), ("010", -1), ("000010", -2), ("0000010", -3),
        ("0001", Pass), ("001", Horizontal), ("0000001", Extension),
    ]);

    /// <summary>Codes by length: for each length up to 13 bits, the value of each code or <c>int.MinValue</c>.</summary>
    private sealed class CodeTable
    {
        public readonly int[][] ByLength = new int[14][];

        public CodeTable(IEnumerable<(string Code, int Value)> codes)
        {
            for (var length = 1; length <= 13; length++)
            {
                ByLength[length] = Enumerable.Repeat(int.MinValue, 1 << length).ToArray();
            }

            foreach (var (code, value) in codes)
            {
                ByLength[code.Length][Convert.ToInt32(code, 2)] = value;
            }
        }
    }

    private static CodeTable RunTable(string[] terminating, string[] makeUp)
        => new(terminating.Select((code, run) => (code, run))
            .Concat(makeUp.Select((code, index) => (code, (index + 1) * 64)))
            .Concat(ExtendedMakeUp.Select((code, index) => (code, 1792 + index * 64))));

    /// <param name="data">The encoded data.</param>
    /// <param name="k">&lt; 0: Group 4; 0: Group 3 one-dimensional; &gt; 0: Group 3 mixed one- and two-dimensional.</param>
    /// <param name="columns">The pixels a row.</param>
    /// <param name="rows">The rows to decode.</param>
    /// <param name="endOfLine">Whether rows begin with an EOL (one is skipped where it is anyway).</param>
    /// <param name="byteAlign">Whether each row begins on a byte boundary.</param>
    /// <param name="blackIs1">Whether black is 1 (the image of a scanner's 0 for black is the default).</param>
    /// <returns>The rows, <paramref name="columns"/> bits each padded to whole bytes.</returns>
    public static byte[] Decode(byte[] data, int k, int columns, int rows, bool endOfLine, bool byteAlign, bool blackIs1)
        => Decode(new BitReader(data, 0, data.Length), k, columns, rows, endOfLine, byteAlign, blackIs1);

    /// <summary>
    /// A JBIG2 MMR bitmap (Group 4 without EOLs, 1 for black) from byte <paramref name="position"/>; an EOFB after it is
    /// skipped, and <paramref name="position"/> moves to the byte after it.
    /// </summary>
    public static byte[] DecodeMmr(byte[] data, ref int position, int end, int columns, int rows)
    {
        var reader = new BitReader(data, position, Math.Min(end, data.Length));
        var output = Decode(reader, -1, columns, rows, false, false, true);
        reader.SkipEndOfBlock();
        reader.Align();
        position = reader.Byte;
        return output;
    }

    private static byte[] Decode(BitReader reader, int k, int columns, int rows, bool endOfLine, bool byteAlign, bool blackIs1)
    {
        var rowBytes = (columns + 7) / 8;
        var output = new byte[(long)rowBytes * rows];
        var reference = new List<int> { columns, columns };
        var coding = new List<int>();
        for (var row = 0; row < rows; row++)
        {
            var twoDimensional = k < 0;
            if (k >= 0)
            {
                // Rows may begin with an EOL (zeros before it are fill, which byte-aligned data puts there so that the
                // EOL ends on a byte boundary); without one, aligned rows begin on the next byte. K > 0 then tags the row.
                if (!reader.SkipEndOfLine(endOfLine) && byteAlign)
                {
                    reader.Align();
                }

                if (k > 0)
                {
                    twoDimensional = reader.Read(1) == 0;
                }
            }
            else if (byteAlign)
            {
                reader.Align();
            }

            coding.Clear();
            var complete = twoDimensional ? DecodeTwoDimensional(reader, reference, coding, columns) : DecodeOneDimensional(reader, coding, columns);
            if (!complete)
            {
                // Damaged data or the end of block: the rest of the image stays white.
                for (var rest = row; rest < rows; rest++)
                {
                    Fill(output, rest * (long)rowBytes, [], columns, blackIs1);
                }

                break;
            }

            Fill(output, row * (long)rowBytes, coding, columns, blackIs1);
            reference.Clear();
            reference.AddRange(coding);
            reference.Add(columns);
            reference.Add(columns);
        }

        return output;
    }

    /// <summary>A row from its changing elements (white first): white bits 1 and black 0, or the other way with BlackIs1.</summary>
    private static void Fill(byte[] output, long at, List<int> changes, int columns, bool blackIs1)
    {
        var white = blackIs1 ? 0 : 1;
        var position = 0;
        var black = false;
        foreach (var change in changes.Append(columns))
        {
            var end = Math.Min(change, columns);
            if ((black ? 1 - white : white) == 1)
            {
                for (var x = position; x < end; x++)
                {
                    output[at + x / 8] |= (byte)(0x80 >> (x % 8));
                }
            }

            position = Math.Max(position, end);
            black = !black;
        }
    }

    private static bool DecodeOneDimensional(BitReader reader, List<int> coding, int columns)
    {
        var position = 0;
        var black = false;
        while (position < columns)
        {
            var run = ReadRun(reader, black ? Black : White);
            if (run < 0)
            {
                return false;
            }

            position = Math.Min(position + run, columns);
            coding.Add(position);
            black = !black;
        }

        return true;
    }

    private static bool DecodeTwoDimensional(BitReader reader, List<int> reference, List<int> coding, int columns)
    {
        // a0 starts before the row; the reference line's changes alternate black, white, … from its first.
        var a0 = -1;
        var black = false;
        var steps = 0;
        var index = 0;
        while (a0 < columns)
        {
            // A row has at most a change a pixel; more is damage (and would make the next row slow).
            if (++steps > 4 * columns + 16 || coding.Count > columns + 2)
            {
                return false;
            }

            var mode = reader.Decode(Modes);
            if (mode == int.MinValue || mode == Extension)
            {
                return false;
            }

            // b1: the first change on the reference line right of a0 to the colour opposite a0's; b2 the next one.
            // a0 only moves right, and the changes alternate in colour, so the search goes on from one before the last
            // b1 (the change before it may now have the colour sought): linear in the row, not quadratic.
            index = Math.Max(index - 1, 0);
            while (index < reference.Count && (reference[index] <= a0 || (index % 2 == 0) == black))
            {
                index++;
            }

            var b1 = index < reference.Count ? reference[index] : columns;
            var b2 = index + 1 < reference.Count ? reference[index + 1] : columns;
            switch (mode)
            {
                case Pass:
                    a0 = b2;
                    break;
                case Horizontal:
                    var first = ReadRun(reader, black ? Black : White);
                    var second = ReadRun(reader, black ? White : Black);
                    if (first < 0 || second < 0)
                    {
                        return false;
                    }

                    var a1 = Math.Min(Math.Max(a0, 0) + first, columns);
                    var a2 = Math.Min(a1 + second, columns);
                    coding.Add(a1);
                    coding.Add(a2);
                    a0 = a2;
                    break;
                default:
                    // Vertical: a1 lies the mode's offset from b1 (never left of a0).
                    var vertical = Math.Clamp(b1 + mode, Math.Max(a0, 0), columns);
                    coding.Add(vertical);
                    a0 = vertical;
                    black = !black;
                    break;
            }
        }

        return true;
    }

    /// <summary>A run: make-up codes and a terminating code; -1 when no code matches.</summary>
    private static int ReadRun(BitReader reader, CodeTable table)
    {
        var total = 0;
        while (true)
        {
            var run = reader.Decode(table);
            if (run == int.MinValue)
            {
                return -1;
            }

            total += run;
            if (run < 64)
            {
                return total;
            }
        }
    }

    private sealed class BitReader(byte[] data, int start, int end)
    {
        private long _position = start * 8L;

        public int Byte => (int)(_position / 8);

        /// <summary>Skips an EOFB (two EOLs) if one is next.</summary>
        public void SkipEndOfBlock()
        {
            if (Peek(24) == 0x001001)
            {
                _position += 24;
            }
        }

        private int Peek(int count)
        {
            var value = 0;
            for (var bit = 0; bit < count; bit++)
            {
                var at = _position + bit;
                var set = at / 8 < end && (data[at / 8] & (0x80 >> (int)(at % 8))) != 0;
                value = value << 1 | (set ? 1 : 0);
            }

            return value;
        }

        public int Read(int count)
        {
            var value = Peek(count);
            _position += count;
            return value;
        }

        public void Align() => _position = (_position + 7) / 8 * 8;

        /// <summary>Skips fill bits and an EOL (000000000001) if there is one; whether there was.</summary>
        public bool SkipEndOfLine(bool required)
        {
            var start = _position;
            while (_position < end * 8L && Peek(12) == 0)
            {
                _position++;
            }

            if (Peek(12) == 1)
            {
                _position += 12;
                return true;
            }

            if (!required || _position >= end * 8L)
            {
                _position = start;
            }

            return false;
        }

        public int Decode(CodeTable table)
        {
            if (_position >= end * 8L)
            {
                return int.MinValue;
            }

            for (var length = 1; length <= 13; length++)
            {
                var value = table.ByLength[length][Peek(length)];
                if (value != int.MinValue)
                {
                    _position += length;
                    return value;
                }
            }

            return int.MinValue;
        }
    }
}
