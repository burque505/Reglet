namespace Reglet;

/// <summary>
/// The JBIG2Decode filter (ITU-T T.88, ADR-0053 phase 7d): generic regions (arithmetic with typical prediction and
/// adaptive template pixels, or MMR), refinement regions, symbol dictionaries and text regions (arithmetic or Huffman,
/// with refinement and aggregation, standard and custom tables), pattern dictionaries and halftone regions, striped pages
/// of unknown height and global segments (<c>/JBIG2Globals</c>). The output is one bit a pixel, rows of whole bytes, 0
/// for black as PDF wants it. Damaged or unsupported data ends decoding there: the page as decoded so far is kept.
/// </summary>
internal static class Jbig2Decoder
{
    /// <summary>Decodes an embedded JBIG2 stream (and its global segments) into an image of the given size.</summary>
    /// <param name="data">The segments of the image's stream.</param>
    /// <param name="globals">The segments of its <c>/JBIG2Globals</c> stream, if it has one.</param>
    /// <param name="width">The image's width: the page is cut or widened to it.</param>
    /// <param name="height">The image's height.</param>
    /// <param name="maxPixels">The most pixels a bitmap (page, region, symbol) may have.</param>
    /// <param name="maxWork">The most pixel operations decoding may take.</param>
    /// <param name="work">The pixel operations it took (up to the limit when it stopped there).</param>
    /// <returns>The image, or null when a limit was exceeded.</returns>
    public static byte[]? Decode(byte[] data, byte[]? globals, int width, int height, long maxPixels, long maxWork, out long work)
    {
        var decoder = new Decoding(maxPixels, maxWork);
        try
        {
            if (globals is not null)
            {
                decoder.Read(globals);
            }

            decoder.Read(data);
        }
        catch (Exception exception) when (exception is ImageException or IndexOutOfRangeException or ArgumentException or OverflowException or InvalidOperationException)
        {
            // Data cut short or damaged: what was decoded stays. A limit exceeded leaves the image out.
        }

        work = decoder.Work;
        return decoder.Exceeded ? null : decoder.Output(width, height);
    }

    /// <summary>A bilevel bitmap, a byte a pixel (1 for black); pixels outside read as 0.</summary>
    private sealed class Bitmap
    {
        public readonly int Width;
        public int Height;
        public byte[] Pixels;

        public Bitmap(int width, int height, Decoding owner, byte fill = 0)
        {
            // A bitmap of no width still costs its rows (they are walked).
            if (width < 0 || height < 0 || (long)Math.Max(width, 1) * Math.Max(height, 1) > owner.MaxPixels)
            {
                throw owner.TooLarge();
            }

            // 256 for the bitmap itself: millions of bitmaps of one pixel take memory their pixels do not pay for.
            owner.Spend(256 + (long)Math.Max(width, 1) * Math.Max(height, 1));
            Width = width;
            Height = height;
            Pixels = new byte[(long)width * height];
            if (fill != 0)
            {
                Array.Fill(Pixels, fill);
            }
        }

        public int Get(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height ? Pixels[y * Width + x] : 0;

        /// <summary>Draws <paramref name="source"/> with its top left at (x, y): 0 OR, 1 AND, 2 XOR, 3 XNOR, 4 REPLACE.</summary>
        public void Combine(Bitmap source, int x, int y, int op)
        {
            var left = Math.Max(0, -x);
            var right = Math.Min(source.Width, Width - x);
            for (var row = Math.Max(0, -y); row < source.Height && row + y < Height; row++)
            {
                var from = row * source.Width;
                var to = (row + y) * Width + x;
                for (var column = left; column < right; column++)
                {
                    var value = source.Pixels[from + column];
                    ref var pixel = ref Pixels[to + column];
                    pixel = op switch
                    {
                        0 => (byte)(pixel | value),
                        1 => (byte)(pixel & value),
                        2 => (byte)(pixel ^ value),
                        3 => (byte)(1 - (pixel ^ value)),
                        _ => value,
                    };
                }
            }
        }

        /// <summary>Grows the bitmap to <paramref name="height"/> rows (a striped page of unknown height).</summary>
        public void Grow(int height, byte fill, Decoding owner)
        {
            if (height <= Height)
            {
                return;
            }

            if ((long)Width * height > owner.MaxPixels)
            {
                throw owner.TooLarge();
            }

            owner.Spend((long)Width * (height - Height));
            var pixels = new byte[(long)Width * height];
            Array.Copy(Pixels, pixels, Pixels.Length);
            if (fill != 0)
            {
                Array.Fill(pixels, fill, Pixels.Length, pixels.Length - Pixels.Length);
            }

            Pixels = pixels;
            Height = height;
        }

        public Bitmap Part(int x, int y, int width, int height, Decoding owner)
        {
            var part = new Bitmap(width, height, owner);
            for (var row = 0; row < height; row++)
            {
                for (var column = 0; column < width; column++)
                {
                    part.Pixels[row * width + column] = (byte)Get(x + column, y + row);
                }
            }

            return part;
        }
    }

    /// <summary>
    /// The MQ arithmetic decoder (T.88 annex E, also JPEG 2000's in T.800 annex C); a context is a byte: its state index
    /// times 2 plus its MPS.
    /// </summary>
    internal sealed class Arithmetic
    {
        private static readonly ushort[] Qe =
        [
            0x5601, 0x3401, 0x1801, 0x0AC1, 0x0521, 0x0221, 0x5601, 0x5401, 0x4801, 0x3801, 0x3001, 0x2401, 0x1C01, 0x1601,
            0x5601, 0x5401, 0x5101, 0x4801, 0x3801, 0x3401, 0x3001, 0x2801, 0x2401, 0x2201, 0x1C01, 0x1801, 0x1601, 0x1401,
            0x1201, 0x1101, 0x0AC1, 0x09C1, 0x08A1, 0x0521, 0x0441, 0x02A1, 0x0221, 0x0141, 0x0111, 0x0085, 0x0049, 0x0025,
            0x0015, 0x0009, 0x0005, 0x0001, 0x5601,
        ];

        private static readonly byte[] NextMps =
        [
            1, 2, 3, 4, 5, 38, 7, 8, 9, 10, 11, 12, 13, 29, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31,
            32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 45, 46,
        ];

        private static readonly byte[] NextLps =
        [
            1, 6, 9, 12, 29, 33, 6, 14, 14, 14, 17, 18, 20, 21, 14, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 23, 24, 25, 26, 27,
            28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 46,
        ];

        private readonly byte[] _data;
        private readonly int _end;
        private int _position;
        private uint _c;
        private uint _a;
        private int _ct;

        public Arithmetic(byte[] data, int start, int end)
        {
            _data = data;
            _position = start;
            _end = end;
            _c = (uint)(Byte(_position) ^ 0xFF) << 16;
            ByteIn();
            _c <<= 7;
            _ct -= 7;
            _a = 0x8000;
        }

        // Past the end of the data the decoder reads 0xFF, as T.88 asks.
        private int Byte(int position) => position < _end ? _data[position] : 0xFF;

        private void ByteIn()
        {
            if (Byte(_position) == 0xFF)
            {
                if (Byte(_position + 1) > 0x8F)
                {
                    _ct = 8;
                }
                else
                {
                    _position++;
                    _c += 0xFE00u - ((uint)Byte(_position) << 9);
                    _ct = 7;
                }
            }
            else
            {
                _position++;
                _c += 0xFF00u - ((uint)Byte(_position) << 8);
                _ct = 8;
            }
        }

        public int Decode(byte[] contexts, int cx)
        {
            var state = contexts[cx];
            var index = state >> 1;
            var mps = state & 1;
            var qe = Qe[index];
            int bit;
            _a -= qe;
            if (_c >> 16 < _a)
            {
                if ((_a & 0x8000) != 0)
                {
                    return mps;
                }

                // MPS exchange.
                if (_a < qe)
                {
                    bit = 1 - mps;
                    contexts[cx] = (byte)(NextLps[index] << 1 | (index is 0 or 6 or 14 ? 1 - mps : mps));
                }
                else
                {
                    bit = mps;
                    contexts[cx] = (byte)(NextMps[index] << 1 | mps);
                }
            }
            else
            {
                // LPS exchange.
                _c -= _a << 16;
                if (_a < qe)
                {
                    bit = mps;
                    contexts[cx] = (byte)(NextMps[index] << 1 | mps);
                }
                else
                {
                    bit = 1 - mps;
                    contexts[cx] = (byte)(NextLps[index] << 1 | (index is 0 or 6 or 14 ? 1 - mps : mps));
                }

                _a = qe;
            }

            do
            {
                if (_ct == 0)
                {
                    ByteIn();
                }

                _a <<= 1;
                _c <<= 1;
                _ct--;
            }
            while ((_a & 0x8000) == 0);

            return bit;
        }

        /// <summary>The integer decoding procedure (annex A.2); <see cref="long.MinValue"/> for OOB.</summary>
        public long Integer(byte[] contexts)
        {
            var previous = 1;
            int Bit()
            {
                var bit = Decode(contexts, previous);
                previous = previous < 256 ? previous << 1 | bit : ((previous << 1 | bit) & 511) | 256;
                return bit;
            }

            long Bits(int count)
            {
                long value = 0;
                for (var index = 0; index < count; index++)
                {
                    value = value << 1 | (long)Bit();
                }

                return value;
            }

            var sign = Bit();
            long value = Bit() == 0 ? Bits(2)
                : Bit() == 0 ? Bits(4) + 4
                : Bit() == 0 ? Bits(6) + 20
                : Bit() == 0 ? Bits(8) + 84
                : Bit() == 0 ? Bits(12) + 340
                : Bits(32) + 4436;
            return sign == 0 ? value : value == 0 ? long.MinValue : -value;
        }

        /// <summary>The symbol ID decoding procedure (annex A.3).</summary>
        public int Id(byte[] contexts, int length)
        {
            var previous = 1;
            for (var index = 0; index < length; index++)
            {
                previous = previous << 1 | Decode(contexts, previous);
            }

            return previous - (1 << length);
        }
    }

    /// <summary>A Huffman table (T.88 annex B): lines of prefix length, range length and range low.</summary>
    private sealed class Huffman
    {
        private const int Normal = 0;
        private const int Lower = 1;
        private const int OutOfBand = 2;

        // By prefix length and code: the line's range length, low value and kind.
        private readonly Dictionary<(int Length, uint Code), (int RangeLength, long Low, int Kind)> _codes = [];
        private readonly int _longest;

        /// <summary>A table from its lines in table order: prefix length, range length, low (or kind for OOB and lower).</summary>
        public Huffman(IReadOnlyList<(int PrefixLength, int RangeLength, long Low, int Kind)> lines)
        {
            // Codes by prefix length, in table order within a length (B.3).
            var longest = lines.Max(line => line.PrefixLength);
            if (longest > 32)
            {
                throw new ImageException("JBIG2: a Huffman table has codes longer than 32 bits.");
            }

            uint first = 0;
            var counts = new int[longest + 1];
            foreach (var line in lines)
            {
                counts[line.PrefixLength]++;
            }

            for (var length = 1; length <= longest; length++)
            {
                first = (first + (uint)(length > 1 ? counts[length - 1] : 0)) << 1;
                var code = first;
                foreach (var line in lines.Where(line => line.PrefixLength == length))
                {
                    _codes[(length, code++)] = (line.RangeLength, line.Low, line.Kind);
                }
            }

            _longest = longest;
        }

        /// <summary>A value; <see cref="long.MinValue"/> for OOB.</summary>
        public long Decode(BitReader reader)
        {
            uint code = 0;
            for (var length = 1; length <= _longest; length++)
            {
                code = code << 1 | (uint)reader.Bit();
                if (_codes.TryGetValue((length, code), out var line))
                {
                    return line.Kind switch
                    {
                        OutOfBand => long.MinValue,
                        Lower => line.Low - reader.Bits(32),
                        _ => line.Low + reader.Bits(line.RangeLength),
                    };
                }
            }

            throw new ImageException("JBIG2: a Huffman code is not in its table.");
        }

        // The standard tables B.1 to B.15 (T.88 annex B), in table order; the lower range lines are marked, the upper
        // range lines are ordinary lines with 32 range bits.
        private static Huffman Standard(params (int Prefix, int Range, long Low)[] lines) => new([.. lines.Select(line => (line.Prefix, line.Range, line.Low, Normal))]);

        private static Huffman Standard((int Prefix, int Range, long Low)[] lines, int lowerPrefix = 0, long lowerLow = 0, int outOfBandPrefix = 0)
        {
            // The lower range line comes before the upper one (the last line given): where their prefixes are as long, B.3
            // gives the lower the smaller code.
            var all = lines.Select(line => (line.Prefix, line.Range, line.Low, Normal)).ToList();
            if (lowerPrefix > 0)
            {
                all.Insert(all.Count - 1, (lowerPrefix, 32, lowerLow, Lower));
            }

            if (outOfBandPrefix > 0)
            {
                all.Add((outOfBandPrefix, 0, 0, OutOfBand));
            }

            return new Huffman(all);
        }

        public static readonly Huffman B1 = Standard((1, 4, 0), (2, 8, 16), (3, 16, 272), (3, 32, 65808));
        public static readonly Huffman B2 = Standard([(1, 0, 0), (2, 0, 1), (3, 0, 2), (4, 3, 3), (5, 6, 11), (6, 32, 75)], outOfBandPrefix: 6);
        public static readonly Huffman B3 = Standard([(8, 8, -256), (1, 0, 0), (2, 0, 1), (3, 0, 2), (4, 3, 3), (5, 6, 11), (7, 32, 75)], 8, -257, 6);
        public static readonly Huffman B4 = Standard((1, 0, 1), (2, 0, 2), (3, 0, 3), (4, 3, 4), (5, 6, 12), (5, 32, 76));
        public static readonly Huffman B5 = Standard([(7, 8, -255), (1, 0, 1), (2, 0, 2), (3, 0, 3), (4, 3, 4), (5, 6, 12), (6, 32, 76)], 7, -256);
        public static readonly Huffman B6 = Standard(
            [(5, 10, -2048), (4, 9, -1024), (4, 8, -512), (4, 7, -256), (5, 6, -128), (5, 5, -64), (4, 5, -32), (2, 7, 0), (3, 7, 128), (3, 8, 256), (4, 9, 512), (4, 10, 1024), (6, 32, 2048)],
            6,
            -2049);
        public static readonly Huffman B7 = Standard(
            [(4, 9, -1024), (3, 8, -512), (4, 7, -256), (5, 6, -128), (5, 5, -64), (4, 5, -32), (4, 5, 0), (5, 5, 32), (5, 6, 64), (4, 7, 128), (3, 8, 256), (3, 9, 512), (3, 10, 1024), (5, 32, 2048)],
            5,
            -1025);
        public static readonly Huffman B8 = Standard(
            [(8, 3, -15), (9, 1, -7), (8, 1, -5), (9, 0, -3), (7, 0, -2), (4, 0, -1), (2, 1, 0), (5, 0, 2), (6, 0, 3), (3, 4, 4), (6, 1, 20), (4, 4, 22), (4, 5, 38), (5, 6, 70), (5, 7, 134), (6, 7, 262), (7, 8, 390), (6, 10, 646), (9, 32, 1670)],
            9,
            -16,
            2);
        public static readonly Huffman B9 = Standard(
            [(8, 4, -31), (9, 2, -15), (8, 2, -11), (9, 1, -7), (7, 1, -5), (4, 1, -3), (3, 1, -1), (3, 1, 1), (5, 1, 3), (6, 1, 5), (3, 5, 7), (6, 2, 39), (4, 5, 43), (4, 6, 75), (5, 7, 139), (5, 8, 267), (6, 8, 523), (7, 9, 779), (6, 11, 1291), (9, 32, 3339)],
            9,
            -32,
            2);
        public static readonly Huffman B10 = Standard(
            [(7, 4, -21), (8, 0, -5), (7, 0, -4), (5, 0, -3), (2, 2, -2), (5, 0, 2), (6, 0, 3), (7, 0, 4), (8, 0, 5), (2, 6, 6), (5, 5, 70), (6, 5, 102), (6, 6, 134), (6, 7, 198), (6, 8, 326), (6, 9, 582), (6, 10, 1094), (7, 11, 2118), (8, 32, 4166)],
            8,
            -22,
            2);
        public static readonly Huffman B11 = Standard((1, 0, 1), (2, 1, 2), (4, 0, 4), (4, 1, 5), (5, 1, 7), (5, 2, 9), (6, 2, 13), (7, 2, 17), (7, 3, 21), (7, 4, 29), (7, 5, 45), (7, 6, 77), (7, 32, 141));
        public static readonly Huffman B12 = Standard((1, 0, 1), (2, 0, 2), (3, 1, 3), (5, 0, 5), (5, 1, 6), (6, 1, 8), (7, 0, 10), (7, 1, 11), (7, 2, 13), (7, 3, 17), (7, 4, 25), (8, 5, 41), (8, 32, 73));
        public static readonly Huffman B13 = Standard((1, 0, 1), (3, 0, 2), (4, 0, 3), (5, 0, 4), (4, 1, 5), (3, 3, 7), (6, 1, 15), (6, 2, 17), (6, 3, 21), (6, 4, 29), (6, 5, 45), (7, 6, 77), (7, 32, 141));
        public static readonly Huffman B14 = Standard((3, 0, -2), (3, 0, -1), (1, 0, 0), (3, 0, 1), (3, 0, 2));
        public static readonly Huffman B15 = Standard(
            [(7, 4, -24), (6, 2, -8), (5, 1, -4), (4, 0, -2), (3, 0, -1), (1, 0, 0), (3, 0, 1), (4, 0, 2), (5, 1, 3), (6, 2, 5), (7, 4, 9), (7, 32, 25)],
            7,
            -25);

        /// <summary>A table from a code table segment (B.2).</summary>
        public static Huffman Custom(byte[] data, int start, int end)
        {
            var reader = new BitReader(data, start, end);
            var flags = reader.Bits(8);
            var outOfBand = (flags & 1) != 0;
            var prefixBits = (int)((flags >> 1) & 7) + 1;
            var rangeBits = (int)((flags >> 4) & 7) + 1;
            var low = (int)reader.Bits(32);
            var high = (int)reader.Bits(32);
            var lines = new List<(int, int, long, int)>();
            long current = low;
            while (current < high)
            {
                var prefix = (int)reader.Bits(prefixBits);
                var range = (int)reader.Bits(rangeBits);
                if (range > 32 || lines.Count > 65536)
                {
                    throw new ImageException("JBIG2: a Huffman table is damaged.");
                }

                lines.Add((prefix, range, current, Normal));
                current += 1L << range;
            }

            lines.Add(((int)reader.Bits(prefixBits), 32, low - 1L, Lower));
            lines.Add(((int)reader.Bits(prefixBits), 32, high, Normal));
            if (outOfBand)
            {
                lines.Add(((int)reader.Bits(prefixBits), 0, 0, OutOfBand));
            }

            return new Huffman([.. lines.Where(line => line.Item1 > 0)]);
        }

        /// <summary>A table of symbol ID codes from their lengths (7.4.3.1.7), each line one ID.</summary>
        public static Huffman Ids(int[] lengths) => new([.. lengths.Select((length, id) => (length, 0, (long)id, Normal)).Where(line => line.length > 0)]);
    }

    /// <summary>Reads bits, most significant first; past the end it reads 0.</summary>
    private sealed class BitReader(byte[] data, int start, int end)
    {
        private long _bit = start * 8L;

        public int Position => (int)((_bit + 7) / 8);

        public int Bit()
        {
            var at = _bit++;
            if (at / 8 >= end)
            {
                throw new ImageException("JBIG2: the data ends early.");
            }

            return (data[at / 8] >> (7 - (int)(at % 8))) & 1;
        }

        public long Bits(int count)
        {
            long value = 0;
            for (var index = 0; index < count; index++)
            {
                value = value << 1 | (long)Bit();
            }

            return value;
        }

        public void Align() => _bit = (_bit + 7) / 8 * 8;

        public void Skip(int bytes) => _bit = (Position + (long)bytes) * 8;
    }

    /// <summary>The arithmetic integer contexts a text region uses (shared with a symbol dictionary's refinement).</summary>
    private sealed class IntegerContexts
    {
        public readonly byte[] Dh = new byte[512];
        public readonly byte[] Dw = new byte[512];
        public readonly byte[] Ex = new byte[512];
        public readonly byte[] Ai = new byte[512];
        public readonly byte[] Dt = new byte[512];
        public readonly byte[] Fs = new byte[512];
        public readonly byte[] Ds = new byte[512];
        public readonly byte[] It = new byte[512];
        public readonly byte[] Ri = new byte[512];
        public readonly byte[] Rdw = new byte[512];
        public readonly byte[] Rdh = new byte[512];
        public readonly byte[] Rdx = new byte[512];
        public readonly byte[] Rdy = new byte[512];
        public byte[] Id = [];
    }

    private sealed class SymbolDictionary(List<Bitmap> symbols, byte[]? generic, byte[]? refinement)
    {
        public readonly List<Bitmap> Symbols = symbols;
        public readonly byte[]? GenericContexts = generic;
        public readonly byte[]? RefinementContexts = refinement;
    }

    /// <summary>The parameters of the text region decoding procedure (6.4).</summary>
    private sealed class TextRegion
    {
        public bool UsesHuffman;
        public bool Refine;
        public int Width;
        public int Height;
        public long Instances;
        public int Strips = 1;
        public int LogStrips;
        public List<Bitmap> Symbols = [];
        public int SymbolCodeLength;
        public Huffman? SymbolCodes;
        public int DefaultPixel;
        public int CombinationOperator;
        public bool Transposed;
        public int ReferenceCorner;
        public int DsOffset;
        public Huffman Fs = Huffman.B6;
        public Huffman Ds = Huffman.B8;
        public Huffman Dt = Huffman.B11;
        public Huffman Rdw = Huffman.B15;
        public Huffman Rdh = Huffman.B15;
        public Huffman Rdx = Huffman.B15;
        public Huffman Rdy = Huffman.B15;
        public Huffman RSize = Huffman.B1;
        public int RefinementTemplate;
        public int[] RefinementAt = [-1, -1, -1, -1];
    }

    private sealed class Decoding(long maxPixels, long maxWork)
    {
        /// <summary>The most symbols one segment may refer to (a reference is eight bytes).</summary>
        private const int MaxSymbols = 4_000_000;

        public readonly long MaxPixels = maxPixels;
        public long Work;
        public bool Exceeded;
        private readonly Dictionary<long, object> _segments = [];
        private Bitmap? _page;
        private byte _pageDefault;
        private bool _unknownHeight;
        private bool _ended;

        public ImageException TooLarge()
        {
            Exceeded = true;
            return new ImageException("JBIG2: a bitmap is larger than the limit allows.");
        }

        public void Spend(long units)
        {
            Work += units;
            if (Work > maxWork)
            {
                Exceeded = true;
                throw new ImageException("JBIG2: the image takes more work than the limit allows.");
            }
        }

        /// <summary>The page cut or widened to the image's size: 1 bit a pixel, 0 for black.</summary>
        public byte[] Output(int width, int height)
        {
            var rowBytes = (width + 7) / 8;
            var output = new byte[(long)rowBytes * height];
            Array.Fill(output, (byte)0xFF);
            if (_page is null)
            {
                return output;
            }

            for (var y = 0; y < Math.Min(height, _page.Height); y++)
            {
                for (var x = 0; x < Math.Min(width, _page.Width); x++)
                {
                    if (_page.Pixels[y * _page.Width + x] != 0)
                    {
                        output[y * rowBytes + x / 8] &= (byte)~(0x80 >> (x % 8));
                    }
                }
            }

            return output;
        }

        /// <summary>Reads the segments of an embedded stream (7.2), headers and data in turn.</summary>
        public void Read(byte[] data)
        {
            var position = 0;
            while (position + 11 <= data.Length && !_ended)
            {
                var number = U32(data, position);
                var flags = data[position + 4];
                var type = flags & 63;
                position += 5;
                var countByte = data[position];
                long count;
                if (countByte >> 5 == 7)
                {
                    count = U32(data, position) & 0x1FFFFFFF;
                    position += 4 + (int)((count + 8) / 8);
                }
                else
                {
                    count = countByte >> 5;
                    position++;
                }

                var size = number <= 256 ? 1 : number <= 65536 ? 2 : 4;
                if (count > data.Length)
                {
                    return;
                }

                var referred = new List<long>((int)count);
                for (var index = 0; index < count; index++)
                {
                    referred.Add(size == 1 ? data[position] : size == 2 ? data[position] << 8 | data[position + 1] : U32(data, position));
                    position += size;
                }

                position += (flags & 64) != 0 ? 4 : 1;
                var length = U32(data, position);
                position += 4;
                if (length == 0xFFFFFFFF)
                {
                    // An immediate generic region of unknown length: up to its end marker and the row count (7.2.7).
                    if (type != 38 || position + 18 > data.Length)
                    {
                        return;
                    }

                    var mmr = (data[position + 17] & 1) != 0;
                    var end = position + 18;
                    while (end + 1 < data.Length && !(mmr ? data[end] == 0 && data[end + 1] == 0 : data[end] == 0xFF && data[end + 1] == 0xAC))
                    {
                        end++;
                    }

                    length = end + 6 - position;
                }

                var stop = (int)Math.Min(position + length, data.Length);
                Segment(number, type, referred, data, position, stop, U32(data, position - 4) == 0xFFFFFFFF);
                position = stop;
            }
        }

        private static long U32(byte[] data, int at) => (long)data[at] << 24 | (long)data[at + 1] << 16 | (long)data[at + 2] << 8 | data[at + 3];

        private static int S32(byte[] data, int at) => (int)U32(data, at);

        private void Segment(long number, int type, List<long> referred, byte[] data, int start, int end, bool unknownLength)
        {
            switch (type)
            {
                case 0:
                    _segments[number] = SymbolDictionarySegment(referred, data, start, end);
                    break;
                case 4 or 6 or 7:
                    Region(number, type == 4, TextRegionSegment(referred, data, start, end), data, start);
                    break;
                case 16:
                    _segments[number] = PatternDictionarySegment(data, start, end);
                    break;
                case 20 or 22 or 23:
                    Region(number, type == 20, HalftoneRegionSegment(referred, data, start, end), data, start);
                    break;
                case 36 or 38 or 39:
                    Region(number, type == 36, GenericRegionSegment(data, start, end, unknownLength), data, start);
                    break;
                case 40 or 42 or 43:
                    Region(number, type == 40, RefinementRegionSegment(referred, data, start, end), data, start);
                    break;
                case 48:
                    PageInformation(data, start);
                    break;
                case 49 or 51:
                    _ended = true;
                    break;
                case 50:
                    // The end of a stripe: a page of unknown height reaches at least that far.
                    if (_unknownHeight && _page is not null)
                    {
                        _page.Grow((int)Math.Min(U32(data, start) + 1, int.MaxValue), _pageDefault, this);
                    }

                    break;
                case 53:
                    _segments[number] = Huffman.Custom(data, start, end);
                    break;
            }
        }

        private void PageInformation(byte[] data, int start)
        {
            var width = U32(data, start);
            var height = U32(data, start + 4);
            var flags = data[start + 16];
            _pageDefault = (byte)((flags >> 2) & 1);
            _unknownHeight = height == 0xFFFFFFFF;
            if (_unknownHeight)
            {
                height = 0;
            }

            if (width > int.MaxValue || height > int.MaxValue)
            {
                throw TooLarge();
            }

            _page = new Bitmap((int)width, (int)height, this, _pageDefault);
        }

        /// <summary>An intermediate region is kept for refinement; an immediate one is drawn on the page.</summary>
        private void Region(long number, bool intermediate, Bitmap bitmap, byte[] data, int start)
        {
            if (intermediate)
            {
                _segments[number] = bitmap;
                return;
            }

            if (_page is null)
            {
                return;
            }

            // Far outside the page is as good as outside (and keeps the arithmetic of combining in range).
            var x = Math.Clamp(S32(data, start + 8), int.MinValue / 2, int.MaxValue / 2);
            var y = Math.Clamp(S32(data, start + 12), int.MinValue / 2, int.MaxValue / 2);
            var op = data[start + 16] & 7;
            if (_unknownHeight && (long)y + bitmap.Height > _page.Height)
            {
                _page.Grow((int)Math.Min((long)y + bitmap.Height, int.MaxValue), _pageDefault, this);
            }

            Spend((long)bitmap.Width * bitmap.Height);
            _page.Combine(bitmap, x, y, op);
        }

        private (int Width, int Height) RegionSize(byte[] data, int start)
        {
            var width = U32(data, start);
            var height = U32(data, start + 4);
            // Each side on its own first: the product of two 32-bit lengths can overflow.
            if (width > MaxPixels || height > MaxPixels || Math.Max(width, 1) * Math.Max(height, 1) > MaxPixels)
            {
                throw TooLarge();
            }

            return ((int)width, (int)height);
        }

        private static int[] AtPixels(byte[] data, int at, int count)
        {
            var pixels = new int[2 * count];
            for (var index = 0; index < 2 * count; index++)
            {
                pixels[index] = (sbyte)data[at + index];
            }

            return pixels;
        }

        private Bitmap GenericRegionSegment(byte[] data, int start, int end, bool unknownLength)
        {
            var (width, height) = RegionSize(data, start);
            var flags = data[start + 17];
            var mmr = (flags & 1) != 0;
            var template = (flags >> 1) & 3;
            var typical = (flags & 8) != 0;
            var position = start + 18;
            var at = mmr ? [] : AtPixels(data, position, template == 0 ? 4 : 1);
            position += at.Length;

            // A region of unknown length gives its rows at the end (7.4.6.4).
            var rows = unknownLength && end - position >= 4 ? U32(data, end - 4) : height;
            Bitmap bitmap;
            if (mmr)
            {
                var next = position;
                bitmap = Mmr(data, ref next, end, width, height);
            }
            else
            {
                bitmap = Generic(new Arithmetic(data, position, end), new byte[65536], width, height, template, typical, at, null);
            }

            if (rows < height)
            {
                bitmap.Height = (int)rows;
            }

            return bitmap;
        }

        private Bitmap RefinementRegionSegment(List<long> referred, byte[] data, int start, int end)
        {
            var (width, height) = RegionSize(data, start);
            var x = S32(data, start + 8);
            var y = S32(data, start + 12);
            var flags = data[start + 17];
            var template = flags & 1;
            var typical = (flags & 2) != 0;
            var position = start + 18;
            var at = template == 0 ? AtPixels(data, position, 2) : [];
            position += at.Length;

            // The reference: the region referred to, or else the page where this region lies.
            var reference = referred.Select(segment => _segments.GetValueOrDefault(segment)).OfType<Bitmap>().FirstOrDefault()
                ?? _page?.Part(x, y, width, height, this)
                ?? throw new ImageException("JBIG2: a refinement region has no reference.");
            return Refinement(new Arithmetic(data, position, end), new byte[8192], width, height, template, reference, 0, 0, typical, at);
        }

        /// <summary>The generic region decoding procedure (6.2), arithmetic: contexts numbered as in T.88 figures 3 to 6.</summary>
        private Bitmap Generic(Arithmetic decoder, byte[] contexts, int width, int height, int template, bool typical, int[] at, Bitmap? skip)
        {
            var bitmap = new Bitmap(width, height, this);
            Spend((long)Math.Max(width, 1) * height * 4);

            // The pixels of the context, most significant first; the adaptive ones at their fixed places.
            var pixels = template switch
            {
                0 => new[] { at[6], at[7], -1, -2, 0, -2, 1, -2, at[4], at[5], at[2], at[3], -2, -1, -1, -1, 0, -1, 1, -1, 2, -1, at[0], at[1], -4, 0, -3, 0, -2, 0, -1, 0 },
                1 => new[] { -1, -2, 0, -2, 1, -2, 2, -2, -2, -1, -1, -1, 0, -1, 1, -1, 2, -1, at[0], at[1], -3, 0, -2, 0, -1, 0 },
                2 => new[] { -1, -2, 0, -2, 1, -2, -2, -1, -1, -1, 0, -1, 1, -1, at[0], at[1], -2, 0, -1, 0 },
                _ => new[] { -3, -1, -2, -1, -1, -1, 0, -1, 1, -1, at[0], at[1], -4, 0, -3, 0, -2, 0, -1, 0 },
            };
            var typicalContext = template switch { 0 => 0x9B25, 1 => 0x0795, 2 => 0x00E5, _ => 0x0195 };
            var typicalRow = false;
            for (var y = 0; y < height; y++)
            {
                if (typical)
                {
                    typicalRow ^= decoder.Decode(contexts, typicalContext) != 0;
                    if (typicalRow)
                    {
                        if (y > 0)
                        {
                            Array.Copy(bitmap.Pixels, (y - 1) * width, bitmap.Pixels, y * width, width);
                        }

                        continue;
                    }
                }

                for (var x = 0; x < width; x++)
                {
                    if (skip is not null && skip.Get(x, y) != 0)
                    {
                        continue;
                    }

                    var context = 0;
                    for (var index = 0; index < pixels.Length; index += 2)
                    {
                        context = context << 1 | bitmap.Get(x + pixels[index], y + pixels[index + 1]);
                    }

                    bitmap.Pixels[y * width + x] = (byte)decoder.Decode(contexts, context);
                }
            }

            return bitmap;
        }

        /// <summary>The generic refinement region decoding procedure (6.3), with the reference offset by (dx, dy).</summary>
        private Bitmap Refinement(Arithmetic decoder, byte[] contexts, int width, int height, int template, Bitmap reference, int dx, int dy, bool typical, int[] at)
        {
            var bitmap = new Bitmap(width, height, this);
            Spend((long)Math.Max(width, 1) * height * 4);

            // Pixels of the region being decoded, then of the reference, most significant first.
            var coding = template == 0 ? new[] { 0, -1, 1, -1, -1, 0, at[0], at[1] } : new[] { -1, -1, 0, -1, 1, -1, -1, 0 };
            var referencing = template == 0
                ? new[] { 0, -1, 1, -1, -1, 0, 0, 0, 1, 0, -1, 1, 0, 1, 1, 1, at[2], at[3] }
                : new[] { 0, -1, -1, 0, 0, 0, 1, 0, 0, 1, 1, 1 };

            // The typical prediction context: only the reference pixel at the one being decoded is 1.
            var typicalContext = template == 0 ? 0x0020 : 0x0008;
            var typicalRow = false;
            for (var y = 0; y < height; y++)
            {
                if (typical)
                {
                    typicalRow ^= decoder.Decode(contexts, typicalContext) != 0;
                }

                for (var x = 0; x < width; x++)
                {
                    var rx = x - dx;
                    var ry = y - dy;
                    if (typicalRow)
                    {
                        // Where the reference's 3 × 3 neighbourhood is all one colour, the pixel is that colour.
                        var value = reference.Get(rx, ry);
                        var same = true;
                        for (var j = -1; j <= 1 && same; j++)
                        {
                            for (var i = -1; i <= 1 && same; i++)
                            {
                                same = reference.Get(rx + i, ry + j) == value;
                            }
                        }

                        if (same)
                        {
                            bitmap.Pixels[y * width + x] = (byte)value;
                            continue;
                        }
                    }

                    var context = 0;
                    for (var index = 0; index < coding.Length; index += 2)
                    {
                        context = context << 1 | bitmap.Get(x + coding[index], y + coding[index + 1]);
                    }

                    for (var index = 0; index < referencing.Length; index += 2)
                    {
                        context = context << 1 | reference.Get(rx + referencing[index], ry + referencing[index + 1]);
                    }

                    bitmap.Pixels[y * width + x] = (byte)decoder.Decode(contexts, context);
                }
            }

            return bitmap;
        }

        /// <summary>An MMR-coded bitmap (T.6 without EOLs); an EOFB after it is skipped, and the next data starts on a byte.</summary>
        private Bitmap Mmr(byte[] data, ref int position, int end, int width, int height)
        {
            var bitmap = new Bitmap(width, height, this);
            Spend((long)Math.Max(width, 1) * height * 4);
            var rows = CcittDecoder.DecodeMmr(data, ref position, end, width, height);
            var rowBytes = (width + 7) / 8;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    bitmap.Pixels[y * width + x] = (byte)((rows[y * rowBytes + x / 8] >> (7 - x % 8)) & 1);
                }
            }

            return bitmap;
        }

        private List<Huffman> ReferredTables(List<long> referred) => [.. referred.Select(segment => _segments.GetValueOrDefault(segment)).OfType<Huffman>()];

        private static Huffman Custom(List<Huffman> tables, ref int next)
            => next < tables.Count ? tables[next++] : throw new ImageException("JBIG2: a custom Huffman table is missing.");

        private static int CodeLength(long symbols)
        {
            var length = 0;
            while (1L << length < symbols)
            {
                length++;
            }

            return length;
        }

        /// <summary>A symbol dictionary segment (7.4.2) and its decoding procedure (6.5).</summary>
        private SymbolDictionary SymbolDictionarySegment(List<long> referred, byte[] data, int start, int end)
        {
            var flags = data[start] << 8 | data[start + 1];
            var huffman = (flags & 1) != 0;
            var refineAggregate = (flags & 2) != 0;
            var template = (flags >> 10) & 3;
            var refinementTemplate = (flags >> 12) & 1;
            var position = start + 2;
            var at = huffman ? [] : AtPixels(data, position, template == 0 ? 4 : 1);
            position += at.Length;
            var refinementAt = refineAggregate && refinementTemplate == 0 ? AtPixels(data, position, 2) : [];
            position += refinementAt.Length;
            var exported = U32(data, position);
            var newSymbols = U32(data, position + 4);
            position += 8;

            var dictionaries = referred.Select(segment => _segments.GetValueOrDefault(segment)).OfType<SymbolDictionary>().ToList();
            var input = Symbols(dictionaries);
            var tables = ReferredTables(referred);
            var nextTable = 0;
            var heights = ((flags >> 2) & 3) switch { 0 => Huffman.B4, 1 => Huffman.B5, _ => Custom(tables, ref nextTable) };
            var widths = ((flags >> 4) & 3) switch { 0 => Huffman.B2, 1 => Huffman.B3, _ => Custom(tables, ref nextTable) };
            var sizes = (flags & 64) == 0 ? Huffman.B1 : Custom(tables, ref nextTable);
            var instances = (flags & 128) == 0 ? Huffman.B1 : Custom(tables, ref nextTable);

            // Bitmap coding contexts carried over from the last dictionary referred to (7.4.2.2).
            var last = dictionaries.LastOrDefault();
            var reuse = (flags & 256) != 0 && last is not null;
            var generic = reuse && last!.GenericContexts is not null ? (byte[])last.GenericContexts.Clone() : new byte[65536];
            var refinement = reuse && last!.RefinementContexts is not null ? (byte[])last.RefinementContexts.Clone() : new byte[8192];
            var integers = new IntegerContexts();
            var arithmetic = huffman ? null : new Arithmetic(data, position, end);
            var reader = new BitReader(data, position, end);
            if (input.Count + newSymbols > MaxPixels)
            {
                throw new ImageException("JBIG2: a symbol dictionary has too many symbols.");
            }

            Spend(input.Count + newSymbols);
            var symbolCodeLength = CodeLength(input.Count + newSymbols);
            if (!huffman)
            {
                integers.Id = new byte[1 << symbolCodeLength];
            }

            long Decode(Huffman table, byte[] contexts) => huffman ? table.Decode(reader) : arithmetic!.Integer(contexts);

            var symbols = new List<Bitmap>();
            var all = new List<Bitmap>(input);
            long height = 0;
            while (symbols.Count < newSymbols)
            {
                Spend(1);
                var deltaHeight = Decode(heights, integers.Dh);
                height += deltaHeight;
                if (deltaHeight == long.MinValue || height < 0 || height > int.MaxValue)
                {
                    throw new ImageException("JBIG2: a symbol height is out of range.");
                }

                long width = 0;
                long totalWidth = 0;
                var first = symbols.Count;
                var classWidths = new List<int>();
                while (true)
                {
                    var deltaWidth = Decode(widths, integers.Dw);
                    if (deltaWidth == long.MinValue)
                    {
                        break;
                    }

                    width += deltaWidth;
                    totalWidth += width;
                    if (symbols.Count >= newSymbols || width < 0 || width > int.MaxValue || width * height > MaxPixels)
                    {
                        throw new ImageException("JBIG2: a symbol is out of range.");
                    }

                    Spend(1);
                    if (!refineAggregate && huffman)
                    {
                        // Its bitmap comes with the class's collective bitmap.
                        classWidths.Add((int)width);
                        symbols.Add(null!);
                        continue;
                    }

                    Bitmap symbol;
                    if (!refineAggregate)
                    {
                        symbol = Generic(arithmetic!, generic, (int)width, (int)height, template, false, at, null);
                    }
                    else
                    {
                        var count = Decode(instances, integers.Ai);
                        if (count == long.MinValue || count < 1)
                        {
                            throw new ImageException("JBIG2: a symbol's aggregation is damaged.");
                        }

                        if (count > 1)
                        {
                            var text = new TextRegion
                            {
                                UsesHuffman = huffman,
                                Refine = true,
                                Width = (int)width,
                                Height = (int)height,
                                Instances = count,
                                Symbols = all,
                                SymbolCodeLength = huffman ? Math.Max(symbolCodeLength, 1) : symbolCodeLength,
                                ReferenceCorner = 1,
                                RefinementTemplate = refinementTemplate,
                                RefinementAt = refinementAt.Length > 0 ? refinementAt : [-1, -1, -1, -1],
                            };
                            symbol = Text(text, arithmetic, reader, integers, refinement, data, end);
                        }
                        else
                        {
                            // One refinement of a symbol (6.5.8.2.2).
                            int id;
                            long dx, dy;
                            if (huffman)
                            {
                                id = (int)reader.Bits(Math.Max(symbolCodeLength, 1));
                                dx = Huffman.B15.Decode(reader);
                                dy = Huffman.B15.Decode(reader);
                                var size = Huffman.B1.Decode(reader);
                                reader.Align();
                                var from = reader.Position;
                                if (id >= all.Count || size > end - from)
                                {
                                    throw new ImageException("JBIG2: a symbol refers to one that does not exist.");
                                }

                                symbol = Refinement(new Arithmetic(data, from, end), refinement, (int)width, (int)height, refinementTemplate, all[id], (int)dx, (int)dy, false, refinementAt);
                                reader.Skip((int)size);
                            }
                            else
                            {
                                id = arithmetic!.Id(integers.Id, symbolCodeLength);
                                dx = arithmetic.Integer(integers.Rdx);
                                dy = arithmetic.Integer(integers.Rdy);
                                if (id >= all.Count || dx == long.MinValue || dy == long.MinValue)
                                {
                                    throw new ImageException("JBIG2: a symbol refers to one that does not exist.");
                                }

                                symbol = Refinement(arithmetic, refinement, (int)width, (int)height, refinementTemplate, all[id], (int)dx, (int)dy, false, refinementAt);
                            }
                        }
                    }

                    symbols.Add(symbol);
                    all.Add(symbol);
                }

                if (!refineAggregate && huffman)
                {
                    // The class's collective bitmap: uncompressed or MMR, then cut into its symbols.
                    var size = sizes.Decode(reader);
                    reader.Align();
                    var from = reader.Position;
                    if (size < 0 || size > end - from)
                    {
                        throw new ImageException("JBIG2: a collective bitmap is damaged.");
                    }

                    if (totalWidth > int.MaxValue || Math.Max(totalWidth, 1) * Math.Max(height, 1) > MaxPixels)
                    {
                        throw TooLarge();
                    }

                    Bitmap collective;
                    if (size == 0)
                    {
                        collective = new Bitmap((int)totalWidth, (int)height, this);
                        var rowBytes = (int)((totalWidth + 7) / 8);
                        for (var y = 0; y < height; y++)
                        {
                            for (var x = 0; x < totalWidth; x++)
                            {
                                var at2 = from + y * rowBytes + x / 8;
                                collective.Pixels[y * totalWidth + x] = (byte)(at2 < end ? (data[at2] >> (7 - (int)(x % 8))) & 1 : 0);
                            }
                        }

                        reader.Skip(rowBytes * (int)height);
                    }
                    else
                    {
                        var next = from;
                        collective = Mmr(data, ref next, (int)Math.Min(from + size, end), (int)totalWidth, (int)height);
                        reader.Skip((int)size);
                    }

                    var x0 = 0;
                    for (var index = 0; index < classWidths.Count; index++)
                    {
                        var symbol = collective.Part(x0, 0, classWidths[index], (int)height, this);
                        symbols[first + index] = symbol;
                        all.Add(symbol);
                        x0 += classWidths[index];
                    }
                }
            }

            // Which of the input and new symbols are exported: runs alternately not exported and exported (6.5.10).
            var result = new List<Bitmap>();
            var exporting = false;
            var index2 = 0;
            for (var runs = 0; index2 < all.Count; runs++)
            {
                // Runs alternate, so more than two a symbol (and one to start) is damage.
                if (runs > 2 * all.Count + 2)
                {
                    throw new ImageException("JBIG2: a symbol dictionary's exports are damaged.");
                }

                Spend(1);
                var run = huffman ? Huffman.B1.Decode(reader) : arithmetic!.Integer(integers.Ex);
                if (run < 0 || run > all.Count - index2)
                {
                    throw new ImageException("JBIG2: a symbol dictionary's exports are damaged.");
                }

                if (exporting)
                {
                    result.AddRange(all.Skip(index2).Take((int)run));
                }

                index2 += (int)run;
                exporting = !exporting;
            }

            var retain = (flags & 512) != 0;
            return new SymbolDictionary(result, retain ? generic : null, retain ? refinement : null);
        }

        /// <summary>
        /// The symbols of the dictionaries a segment refers to, counted and paid for before the list is built: a segment
        /// may name one dictionary a million times.
        /// </summary>
        private List<Bitmap> Symbols(IEnumerable<SymbolDictionary> dictionaries)
        {
            long total = 0;
            foreach (var dictionary in dictionaries)
            {
                total += dictionary.Symbols.Count;
                if (total > MaxSymbols)
                {
                    throw new ImageException("JBIG2: a segment refers to too many symbols.");
                }
            }

            Spend(1 + 8 * total);
            var symbols = new List<Bitmap>((int)total);
            foreach (var dictionary in dictionaries)
            {
                symbols.AddRange(dictionary.Symbols);
            }

            return symbols;
        }

        /// <summary>A text region segment (7.4.3).</summary>
        private Bitmap TextRegionSegment(List<long> referred, byte[] data, int start, int end)
        {
            var (width, height) = RegionSize(data, start);
            var flags = data[start + 17] << 8 | data[start + 18];
            var position = start + 19;
            var text = new TextRegion
            {
                UsesHuffman = (flags & 1) != 0,
                Refine = (flags & 2) != 0,
                Width = width,
                Height = height,
                LogStrips = (flags >> 2) & 3,
                ReferenceCorner = (flags >> 4) & 3,
                Transposed = (flags & 64) != 0,
                CombinationOperator = (flags >> 7) & 3,
                DefaultPixel = (flags >> 9) & 1,
                DsOffset = ((flags >> 10) & 31) is var offset && offset > 15 ? offset - 32 : offset,
                RefinementTemplate = (flags >> 15) & 1,
            };
            text.Strips = 1 << text.LogStrips;
            var huffmanFlags = 0;
            if (text.UsesHuffman)
            {
                huffmanFlags = data[position] << 8 | data[position + 1];
                position += 2;
            }

            if (text.Refine && text.RefinementTemplate == 0)
            {
                text.RefinementAt = AtPixels(data, position, 2);
                position += 4;
            }

            text.Instances = U32(data, position);
            position += 4;
            text.Symbols = Symbols(referred.Select(segment => _segments.GetValueOrDefault(segment)).OfType<SymbolDictionary>());
            var tables = ReferredTables(referred);
            var nextTable = 0;
            var reader = new BitReader(data, position, end);
            Arithmetic? arithmetic = null;
            var integers = new IntegerContexts();
            if (text.UsesHuffman)
            {
                text.Fs = (huffmanFlags & 3) switch { 0 => Huffman.B6, 1 => Huffman.B7, _ => Custom(tables, ref nextTable) };
                text.Ds = ((huffmanFlags >> 2) & 3) switch { 0 => Huffman.B8, 1 => Huffman.B9, 2 => Huffman.B10, _ => Custom(tables, ref nextTable) };
                text.Dt = ((huffmanFlags >> 4) & 3) switch { 0 => Huffman.B11, 1 => Huffman.B12, 2 => Huffman.B13, _ => Custom(tables, ref nextTable) };
                text.Rdw = ((huffmanFlags >> 6) & 3) switch { 0 => Huffman.B14, 1 => Huffman.B15, _ => Custom(tables, ref nextTable) };
                text.Rdh = ((huffmanFlags >> 8) & 3) switch { 0 => Huffman.B14, 1 => Huffman.B15, _ => Custom(tables, ref nextTable) };
                text.Rdx = ((huffmanFlags >> 10) & 3) switch { 0 => Huffman.B14, 1 => Huffman.B15, _ => Custom(tables, ref nextTable) };
                text.Rdy = ((huffmanFlags >> 12) & 3) switch { 0 => Huffman.B14, 1 => Huffman.B15, _ => Custom(tables, ref nextTable) };
                text.RSize = (huffmanFlags & 0x4000) == 0 ? Huffman.B1 : Custom(tables, ref nextTable);
                text.SymbolCodes = SymbolCodeTable(reader, text.Symbols.Count);
            }
            else
            {
                text.SymbolCodeLength = CodeLength(text.Symbols.Count);
                integers.Id = new byte[1 << text.SymbolCodeLength];
                arithmetic = new Arithmetic(data, position, end);
            }

            return Text(text, arithmetic, reader, integers, new byte[8192], data, end);
        }

        /// <summary>The symbol ID Huffman table of a text region (7.4.3.1.7), then aligned to a byte.</summary>
        private Huffman SymbolCodeTable(BitReader reader, int symbols)
        {
            var runLengths = new int[35];
            for (var index = 0; index < 35; index++)
            {
                runLengths[index] = (int)reader.Bits(4);
            }

            var runCodes = Huffman.Ids(runLengths);
            var lengths = new int[symbols];
            var filled = 0;
            while (filled < symbols)
            {
                var code = runCodes.Decode(reader);
                var (repeat, value) = code switch
                {
                    < 32 => (1, (int)code),
                    32 when filled > 0 => ((int)reader.Bits(2) + 3, lengths[filled - 1]),
                    33 => ((int)reader.Bits(3) + 3, 0),
                    34 => ((int)reader.Bits(7) + 11, 0),
                    _ => throw new ImageException("JBIG2: a symbol code table is damaged."),
                };
                if (repeat > symbols - filled)
                {
                    throw new ImageException("JBIG2: a symbol code table is damaged.");
                }

                for (var index = 0; index < repeat; index++)
                {
                    lengths[filled++] = value;
                }
            }

            reader.Align();
            Spend(symbols);
            return Huffman.Ids(lengths);
        }

        /// <summary>The text region decoding procedure (6.4).</summary>
        private Bitmap Text(TextRegion text, Arithmetic? arithmetic, BitReader reader, IntegerContexts integers, byte[] refinementContexts, byte[] data, int end)
        {
            var region = new Bitmap(text.Width, text.Height, this, (byte)text.DefaultPixel);
            var huffman = text.UsesHuffman;
            long Decode(Huffman table, byte[] contexts) => huffman ? table.Decode(reader) : arithmetic!.Integer(contexts);
            long Checked(long value) => value == long.MinValue || Math.Abs(value) > int.MaxValue / 4
                ? throw new ImageException("JBIG2: a text region is damaged.")
                : value;

            var stripT = -Checked(Decode(text.Dt, integers.Dt)) * text.Strips;
            long firstS = 0;
            long instances = 0;
            while (instances < text.Instances)
            {
                stripT += Checked(Decode(text.Dt, integers.Dt)) * text.Strips;
                var firstInStrip = true;
                long s = 0;
                while (true)
                {
                    if (firstInStrip)
                    {
                        firstS += Checked(Decode(text.Fs, integers.Fs));
                        s = firstS;
                        firstInStrip = false;
                    }
                    else
                    {
                        // A strip ends with OOB, after its last instance too (in a symbol dictionary more data follows).
                        var ds = Decode(text.Ds, integers.Ds);
                        if (ds == long.MinValue || instances >= text.Instances)
                        {
                            break;
                        }

                        s += Checked(ds) + text.DsOffset;
                    }

                    var t = text.Strips == 1 ? 0 : huffman ? reader.Bits(text.LogStrips) : Checked(arithmetic!.Integer(integers.It));
                    var tt = stripT + t;
                    // With Huffman a dictionary's aggregation reads IDs of a fixed length, a text region by its table.
                    var id = !huffman ? arithmetic!.Id(integers.Id, text.SymbolCodeLength)
                        : text.SymbolCodes is { } codes ? (int)codes.Decode(reader) : (int)reader.Bits(text.SymbolCodeLength);
                    if ((uint)id >= (uint)text.Symbols.Count)
                    {
                        throw new ImageException("JBIG2: a text region refers to a symbol that does not exist.");
                    }

                    var symbol = text.Symbols[id];
                    var refine = text.Refine && (huffman ? reader.Bit() : Checked(arithmetic!.Integer(integers.Ri))) != 0;
                    if (refine)
                    {
                        var dw = Checked(Decode(text.Rdw, integers.Rdw));
                        var dh = Checked(Decode(text.Rdh, integers.Rdh));
                        var dx = Checked(Decode(text.Rdx, integers.Rdx));
                        var dy = Checked(Decode(text.Rdy, integers.Rdy));
                        var width = symbol.Width + dw;
                        var height = symbol.Height + dh;
                        if (width < 0 || height < 0 || width * height > MaxPixels)
                        {
                            throw new ImageException("JBIG2: a refined symbol is out of range.");
                        }

                        var referenceX = (int)(Math.Floor(dw / 2.0) + dx);
                        var referenceY = (int)(Math.Floor(dh / 2.0) + dy);
                        if (huffman)
                        {
                            var size = text.RSize.Decode(reader);
                            reader.Align();
                            var from = reader.Position;
                            if (size < 0 || size > end - from)
                            {
                                throw new ImageException("JBIG2: a refinement's size is damaged.");
                            }

                            symbol = Refinement(new Arithmetic(data, from, end), refinementContexts, (int)width, (int)height, text.RefinementTemplate, symbol, referenceX, referenceY, false, text.RefinementAt);
                            reader.Skip((int)size);
                        }
                        else
                        {
                            symbol = Refinement(arithmetic!, refinementContexts, (int)width, (int)height, text.RefinementTemplate, symbol, referenceX, referenceY, false, text.RefinementAt);
                        }
                    }

                    // Placing the symbol by its reference corner (0 bottom left, 1 top left, 2 bottom right, 3 top right).
                    var corner = text.ReferenceCorner;
                    var (wi, hi) = (symbol.Width, symbol.Height);
                    if (!text.Transposed && corner is 2 or 3)
                    {
                        s += wi - 1;
                    }
                    else if (text.Transposed && corner is 0 or 2)
                    {
                        s += hi - 1;
                    }

                    long x, y;
                    if (!text.Transposed)
                    {
                        x = corner is 2 or 3 ? s - wi + 1 : s;
                        y = corner is 0 or 2 ? tt - hi + 1 : tt;
                    }
                    else
                    {
                        x = corner is 2 or 3 ? tt - wi + 1 : tt;
                        y = corner is 0 or 2 ? s - hi + 1 : s;
                    }

                    Spend(1 + (long)wi * hi);
                    region.Combine(symbol, (int)Math.Clamp(x, int.MinValue / 2, int.MaxValue / 2), (int)Math.Clamp(y, int.MinValue / 2, int.MaxValue / 2), text.CombinationOperator);
                    if (!text.Transposed && corner is 0 or 1)
                    {
                        s += wi - 1;
                    }
                    else if (text.Transposed && corner is 1 or 3)
                    {
                        s += hi - 1;
                    }

                    instances++;
                }
            }

            return region;
        }

        /// <summary>A pattern dictionary segment (7.4.4, 6.7): the patterns cut from one collective bitmap.</summary>
        private List<Bitmap> PatternDictionarySegment(byte[] data, int start, int end)
        {
            var flags = data[start];
            var mmr = (flags & 1) != 0;
            var template = (flags >> 1) & 3;
            int width = data[start + 1];
            int height = data[start + 2];
            var grayMax = U32(data, start + 3);
            if (width == 0 || height == 0 || (grayMax + 1) * width > int.MaxValue || (grayMax + 1) * width * height > MaxPixels)
            {
                throw new ImageException("JBIG2: a pattern dictionary is out of range.");
            }

            var totalWidth = (int)((grayMax + 1) * width);
            var position = start + 7;
            Bitmap collective;
            if (mmr)
            {
                collective = Mmr(data, ref position, end, totalWidth, height);
            }
            else
            {
                int[] at = template == 0 ? [-width, 0, -3, -1, 2, -2, -2, -2] : [-width, 0];
                collective = Generic(new Arithmetic(data, position, end), new byte[65536], totalWidth, height, template, false, at, null);
            }

            var patterns = new List<Bitmap>();
            for (var index = 0; index <= grayMax; index++)
            {
                patterns.Add(collective.Part(index * width, 0, width, height, this));
            }

            return patterns;
        }

        /// <summary>A halftone region segment (7.4.5, 6.6).</summary>
        private Bitmap HalftoneRegionSegment(List<long> referred, byte[] data, int start, int end)
        {
            var (width, height) = RegionSize(data, start);
            var flags = data[start + 17];
            var mmr = (flags & 1) != 0;
            var template = (flags >> 1) & 3;
            var enableSkip = (flags & 8) != 0;
            var op = (flags >> 4) & 7;
            var defaultPixel = (byte)(flags >> 7);
            var gridWidth = U32(data, start + 18);
            var gridHeight = U32(data, start + 22);
            var gridX = S32(data, start + 26);
            var gridY = S32(data, start + 30);
            int vectorX = data[start + 34] << 8 | data[start + 35];
            int vectorY = data[start + 36] << 8 | data[start + 37];
            var position = start + 38;
            var patterns = referred.Select(segment => _segments.GetValueOrDefault(segment)).OfType<List<Bitmap>>().FirstOrDefault()
                ?? throw new ImageException("JBIG2: a halftone region has no patterns.");
            if (patterns.Count == 0)
            {
                throw new ImageException("JBIG2: a halftone region has no patterns.");
            }

            if (gridWidth > MaxPixels || gridHeight > MaxPixels || Math.Max(gridWidth, 1) * Math.Max(gridHeight, 1) > MaxPixels)
            {
                throw TooLarge();
            }

            // Each cell is visited, whether it is drawn or not.
            Spend(gridWidth * gridHeight);

            var region = new Bitmap(width, height, this, defaultPixel);
            var (gw, gh) = ((int)gridWidth, (int)gridHeight);
            var (patternWidth, patternHeight) = (patterns[0].Width, patterns[0].Height);
            var bits = CodeLength(patterns.Count);

            // Grid cells whose pattern would lie wholly outside the region are skipped (6.6.5.1).
            (long X, long Y) Cell(int m, int n) => ((gridX + (long)m * vectorY + (long)n * vectorX) >> 8, (gridY + (long)m * vectorX - (long)n * vectorY) >> 8);
            Bitmap? skip = null;
            if (enableSkip)
            {
                skip = new Bitmap(gw, gh, this);
                for (var m = 0; m < gh; m++)
                {
                    for (var n = 0; n < gw; n++)
                    {
                        var (x, y) = Cell(m, n);
                        if (x + patternWidth <= 0 || x >= width || y + patternHeight <= 0 || y >= height)
                        {
                            skip.Pixels[m * gw + n] = 1;
                        }
                    }
                }
            }

            // The grey-scale image (annex C.5): its bit planes from the most significant, each Gray-coded on the one above.
            var values = new int[gw * gh];
            Bitmap? above = null;
            var arithmetic = mmr ? null : new Arithmetic(data, position, end);
            var contexts = new byte[65536];
            int[] at = template switch { 0 => [3, -1, -3, -1, 2, -2, -2, -2], 1 => [3, -1], _ => [2, -1] };
            for (var plane = bits - 1; plane >= 0; plane--)
            {
                var bitmap = mmr ? Mmr(data, ref position, end, gw, gh) : Generic(arithmetic!, contexts, gw, gh, template, false, at, skip);
                if (above is not null)
                {
                    for (var index = 0; index < bitmap.Pixels.Length; index++)
                    {
                        bitmap.Pixels[index] ^= above.Pixels[index];
                    }
                }

                for (var index = 0; index < values.Length; index++)
                {
                    values[index] |= bitmap.Pixels[index] << plane;
                }

                above = bitmap;
            }

            for (var m = 0; m < gh; m++)
            {
                for (var n = 0; n < gw; n++)
                {
                    var (x, y) = Cell(m, n);
                    if (x + patternWidth <= 0 || x >= width || y + patternHeight <= 0 || y >= height)
                    {
                        continue;
                    }

                    Spend(1 + (long)patternWidth * patternHeight);
                    region.Combine(patterns[Math.Min(values[m * gw + n], patterns.Count - 1)], (int)x, (int)y, op);
                }
            }

            return region;
        }
    }
}
