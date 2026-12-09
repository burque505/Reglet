namespace Reglet;

/// <summary>A component of a decoded JPEG 2000 image: its samples on its own grid, as OpenJPEG gives them.</summary>
internal sealed class JpxComponent(int width, int height, int dx, int dy, int precision, bool signed, int[] data)
{
    public int Width { get; } = width;

    public int Height { get; } = height;

    /// <summary>The horizontal subsampling on the reference grid.</summary>
    public int Dx { get; } = dx;

    /// <summary>The vertical subsampling on the reference grid.</summary>
    public int Dy { get; } = dy;

    public int Precision { get; set; } = precision;

    public bool Signed { get; set; } = signed;

    /// <summary>The samples, rows from the top, clamped to the precision's range.</summary>
    public int[] Data { get; set; } = data;
}

/// <summary>A decoded JPEG 2000 image: its components and the JP2 file's colour space.</summary>
internal sealed record JpxImage(JpxComponent[] Components, int ColorSpace);

/// <summary>
/// A JPEG 2000 decoder for PDF images (JPXDecode, ISO/IEC 15444-1, ADR-0053 phase 7d): JP2 files and bare codestreams,
/// tiles, any number of components with subsampling, the reversible 5/3 and irreversible 9/7 wavelets, every progression
/// order and progression changes, precincts, layers, all code-block styles (bypass, reset, termination, vertically causal,
/// segmentation symbols), SOP and EPH markers, packed packet headers (PPM, PPT), regions of interest (max-shift), the
/// reversible and irreversible component transforms, palettes and channel definitions. The numbers follow OpenJPEG 2.5,
/// which poppler decodes with: its reconstruction of truncated bit-planes, its 9/7 lifting in single precision (fused
/// multiply-adds, as clang builds it for arm64) and its rounding. High-throughput code-blocks (Part 15) are refused.
/// </summary>
internal static class JpxDecoder
{
    /// <summary>Decodes a JPXDecode stream.</summary>
    /// <param name="data">The stream: a JP2 file or a codestream.</param>
    /// <param name="palette">Whether to apply a JP2 palette and channel definitions (not for an Indexed colour space).</param>
    /// <param name="maxSamples">The most samples all components together may have.</param>
    /// <param name="maxWork">The most work decoding may take.</param>
    /// <param name="work">The work it took (up to the limit when it stopped there).</param>
    /// <param name="exceeded">Whether a limit was exceeded.</param>
    /// <returns>The image, or null when it is damaged or exceeds a limit.</returns>
    public static JpxImage? Decode(byte[] data, bool palette, long maxSamples, long maxWork, out long work, out bool exceeded)
    {
        var decoding = new Decoding(maxSamples, maxWork);
        JpxImage? image = null;
        try
        {
            image = decoding.Run(data, palette);
        }
        catch (Exception exception) when (exception is ImageException or IndexOutOfRangeException or ArgumentException or OverflowException or InvalidOperationException)
        {
        }

        work = decoding.Work;
        exceeded = decoding.Exceeded;
        return exceeded ? null : image;
    }

    private const int Lazy = 1;
    private const int Reset = 2;
    private const int TermAll = 4;
    private const int VerticallyCausal = 8;
    private const int SegmentationSymbols = 32;

    private static uint U32(byte[] data, int at) => (uint)data[at] << 24 | (uint)data[at + 1] << 16 | (uint)data[at + 2] << 8 | data[at + 3];

    private static int U16(byte[] data, int at) => data[at] << 8 | data[at + 1];

    private static long CeilDiv(long value, long divisor) => (value + divisor - 1) / divisor;

    private static long CeilDivPow2(long value, int exponent) => (value + (1L << exponent) - 1) >> exponent;

    private static ImageException Damaged(string what) => new("JPEG 2000: " + what);

    /// <summary>Coding style of a component (SPcod or SPcoc).</summary>
    private sealed class Coding
    {
        public int Levels;
        public int BlockWidth;
        public int BlockHeight;
        public int BlockStyle;
        public bool Reversible;
        public int[] PrecinctWidth = [];
        public int[] PrecinctHeight = [];
    }

    /// <summary>The tile-wide part of a COD segment and its default component coding.</summary>
    private sealed class Defaults
    {
        public int Order;
        public int Layers;
        public int Mct;
        public bool Sop;
        public bool Eph;
        public Coding Coding = new();
    }

    private sealed class Quantization
    {
        public int Style;
        public int Guard;
        public int[] Exponent = [];
        public int[] Mantissa = [];
    }

    private sealed record Progression(int ResolutionStart, int ComponentStart, int LayerEnd, int ResolutionEnd, int ComponentEnd, int Order);

    /// <summary>Settings from a main or tile-part header; those of single components by component, as many as given.</summary>
    private sealed class Header
    {
        public Defaults? Cod;
        public Quantization? Qcd;
        public readonly List<Progression> Progressions = [];
        private readonly Dictionary<int, Coding> _coc = [];
        private readonly Dictionary<int, Quantization> _qcc = [];
        private readonly Dictionary<int, int> _roi = [];

        public Coding? Coc(int component) => _coc.GetValueOrDefault(component);

        public Quantization? Qcc(int component) => _qcc.GetValueOrDefault(component);

        public int? Roi(int component) => _roi.TryGetValue(component, out var shift) ? shift : null;

        public void SetCoc(int component, Coding coding) => _coc[component] = coding;

        public void SetQcc(int component, Quantization quantization) => _qcc[component] = quantization;

        public void SetRoi(int component, int shift) => _roi[component] = shift;
    }

    private sealed class Tile(int index)
    {
        public readonly int Index = index;
        public readonly Header Header = new();
        public readonly List<byte> Body = [];
        public List<byte>? PacketHeaders;
    }

    private sealed class Segment
    {
        public int MaxPasses;
        public int Passes;
        public int Length;
        public int NewPasses;
        public int NewLength;
    }

    private sealed class CodeBlock
    {
        public long X0;
        public long Y0;
        public long X1;
        public long Y1;
        public int Style;
        public int Bitplanes;
        public int LengthBits = 3;
        public readonly List<Segment> Segments = [];
        public readonly List<byte> Data = [];
    }

    private sealed class Precinct
    {
        public int Wide;
        public int High;
        public CodeBlock[] Blocks = [];
        public TagTree? Inclusion;
        public TagTree? ZeroPlanes;
    }

    private sealed class Band
    {
        public int Orientation;
        public long X0;
        public long Y0;
        public long X1;
        public long Y1;
        public int Bitplanes;
        public float StepSize;
        public Precinct[] Precincts = [];

        public bool Empty => X0 >= X1 || Y0 >= Y1;
    }

    private sealed class Resolution
    {
        public long X0;
        public long Y0;
        public long X1;
        public long Y1;
        public int PrecinctWidth;
        public int PrecinctHeight;
        public int Wide;
        public int High;
        public Band[] Bands = [];
    }

    private sealed class TileComponent
    {
        public long X0;
        public long Y0;
        public long X1;
        public long Y1;
        public int Dx;
        public int Dy;
        public Coding Coding = new();
        public Quantization Quantization = new();
        public int RoiShift;
        public Resolution[] Resolutions = [];
        public int[] Integers = [];
        public float[] Floats = [];

        public int Width => (int)(X1 - X0);

        public int Height => (int)(Y1 - Y0);
    }

    /// <summary>A tag tree (B.10.2): the leaves' values coded as the minimum over ever smaller grids.</summary>
    private sealed class TagTree
    {
        private readonly int[] _parent;
        private readonly int[] _value;
        private readonly int[] _low;

        public TagTree(int width, int height)
        {
            var count = 0;
            var sizes = new List<(int Width, int Height)>();
            int w = width, h = height;
            while (true)
            {
                sizes.Add((w, h));
                count += w * h;
                if (w * h <= 1)
                {
                    break;
                }

                (w, h) = ((w + 1) / 2, (h + 1) / 2);
            }

            _parent = new int[count];
            _value = new int[count];
            _low = new int[count];
            Array.Fill(_value, int.MaxValue);
            var start = 0;
            for (var level = 0; level < sizes.Count; level++)
            {
                var (levelWidth, levelHeight) = sizes[level];
                var next = start + levelWidth * levelHeight;
                for (var y = 0; y < levelHeight; y++)
                {
                    for (var x = 0; x < levelWidth; x++)
                    {
                        _parent[start + y * levelWidth + x] = level + 1 < sizes.Count ? next + y / 2 * sizes[level + 1].Width + x / 2 : -1;
                    }
                }

                start = next;
            }
        }

        /// <summary>Whether the leaf's value is below the threshold, reading the bits that tell (as OpenJPEG's opj_tgt_decode).</summary>
        public bool Decode(HeaderBits bits, int leaf, int threshold, int[] path)
        {
            var depth = 0;
            var node = leaf;
            while (_parent[node] >= 0)
            {
                path[depth++] = node;
                node = _parent[node];
            }

            var low = 0;
            while (true)
            {
                if (low > _low[node])
                {
                    _low[node] = low;
                }
                else
                {
                    low = _low[node];
                }

                while (low < threshold && low < _value[node])
                {
                    if (bits.Bit() != 0)
                    {
                        _value[node] = low;
                    }
                    else
                    {
                        low++;
                    }
                }

                _low[node] = low;
                if (depth == 0)
                {
                    break;
                }

                node = path[--depth];
            }

            return _value[node] < threshold;
        }
    }

    /// <summary>Packet header bits (B.10.1): after a byte 0xFF the next byte gives only seven bits.</summary>
    private sealed class HeaderBits(byte[] data)
    {
        public int Position;
        public int End;
        private uint _buffer;
        private int _count;

        public void Start(int position, int end)
        {
            Position = position;
            End = end;
            _buffer = 0;
            _count = 0;
        }

        private void ByteIn()
        {
            _buffer = (_buffer << 8) & 0xFFFF;
            _count = _buffer == 0xFF00 ? 7 : 8;
            if (Position < End)
            {
                _buffer |= data[Position++];
            }
        }

        public int Bit()
        {
            if (_count == 0)
            {
                ByteIn();
            }

            _count--;
            return (int)(_buffer >> _count) & 1;
        }

        public int Bits(int count)
        {
            var value = 0;
            for (var index = 0; index < count; index++)
            {
                value = value << 1 | Bit();
            }

            return value;
        }

        public void Align()
        {
            if ((_buffer & 0xFF) == 0xFF)
            {
                ByteIn();
            }

            _count = 0;
        }
    }

    /// <summary>Raw (bypass) coding passes: bits as they are, with a stuffed bit after 0xFF.</summary>
    private sealed class RawBits(byte[] data, int start, int end)
    {
        private int _position = start;
        private int _c;
        private int _count;

        // Past the end the decoder reads 0xFF, as OpenJPEG's synthetic end marker gives it.
        private int Byte(int at) => at < end ? data[at] : 0xFF;

        public int Bit()
        {
            if (_count == 0)
            {
                if (_c == 0xFF)
                {
                    if (Byte(_position) > 0x8F)
                    {
                        _c = 0xFF;
                        _count = 8;
                    }
                    else
                    {
                        _c = Byte(_position++);
                        _count = 7;
                    }
                }
                else
                {
                    _c = Byte(_position++);
                    _count = 8;
                }
            }

            _count--;
            return (_c >> _count) & 1;
        }
    }

    private sealed class Decoding(long maxSamples, long maxWork)
    {
        public long Work;
        public bool Exceeded;

        private byte[] _data = [];
        private int _components;
        private long _x0, _y0, _x1, _y1, _tileX0, _tileY0, _tileWidth, _tileHeight;
        private int _tilesWide, _tilesHigh;
        private int[] _precision = [];
        private bool[] _signed = [];
        private int[] _dx = [];
        private int[] _dy = [];
        private Header _main = new();
        private readonly List<byte> _ppm = [];
        private int _ppmPosition;
        private bool _hasPpm;

        public void Spend(long units)
        {
            Work += units;
            if (Work > maxWork)
            {
                Exceeded = true;
                throw new ImageException("JPEG 2000: the image takes more work than the limit allows.");
            }
        }

        private ImageException TooLarge()
        {
            Exceeded = true;
            return new ImageException("JPEG 2000: the image is larger than the limit allows.");
        }

        public JpxImage Run(byte[] data, bool palette)
        {
            _data = data;
            if (data.Length >= 12 && U32(data, 0) == 12 && U32(data, 4) == 0x6A502020)
            {
                return File(palette);
            }

            return new JpxImage(Codestream(0, data.Length), 0);
        }

        /// <summary>The boxes between two offsets: type, start of the contents and end.</summary>
        private IEnumerable<(uint Type, int Start, int End)> Boxes(int start, int end)
        {
            var position = start;
            while (position + 8 <= end)
            {
                long length = U32(_data, position);
                var type = U32(_data, position + 4);
                var header = 8;
                if (length == 1)
                {
                    if (position + 16 > end)
                    {
                        yield break;
                    }

                    length = (long)((ulong)U32(_data, position + 8) << 32 | U32(_data, position + 12));
                    header = 16;
                }
                else if (length == 0)
                {
                    length = end - position;
                }

                if (length < header || length > end - position)
                {
                    // A box running past the end (a codestream cut short) is read to the end.
                    length = end - position;
                    if (length < header)
                    {
                        yield break;
                    }
                }

                yield return (type, position + header, (int)(position + length));
                position += (int)length;
            }
        }

        /// <summary>A JP2 file: the header box (colour, palette, component mapping, channel definitions) and the codestream.</summary>
        private JpxImage File(bool palette)
        {
            var colorSpace = 0;
            var hasColor = false;
            int[]? entries = null;
            int[] channelPrecision = [];
            bool[] channelSigned = [];
            (int Component, int Type, int Column)[]? mapping = null;
            (int Channel, int Type, int Association)[]? definitions = null;
            JpxComponent[]? components = null;
            foreach (var (type, start, end) in Boxes(0, _data.Length))
            {
                if (type == 0x6A703268)
                {
                    foreach (var (inner, from, to) in Boxes(start, end))
                    {
                        switch (inner)
                        {
                            case 0x636F6C72 when !hasColor && to - from >= 3:
                                // Only the first colour specification counts; an ICC profile (method 2) gives no enumerated space.
                                hasColor = true;
                                if (_data[from] == 1 && to - from >= 7)
                                {
                                    colorSpace = (int)Math.Min(U32(_data, from + 3), int.MaxValue);
                                }

                                break;
                            case 0x70636C72 when to - from >= 3:
                                var count = U16(_data, from);
                                var channels = _data[from + 2];
                                if (count < 1 || count > 1024 || channels < 1 || to - from < 3 + channels)
                                {
                                    throw Damaged("a palette is damaged.");
                                }

                                channelPrecision = new int[channels];
                                channelSigned = new bool[channels];
                                for (var channel = 0; channel < channels; channel++)
                                {
                                    channelPrecision[channel] = (_data[from + 3 + channel] & 0x7F) + 1;
                                    if (channelPrecision[channel] > 31)
                                    {
                                        throw Damaged("a palette is damaged.");
                                    }

                                    channelSigned[channel] = _data[from + 3 + channel] >> 7 != 0;
                                }

                                entries = new int[count * channels];
                                var at = from + 3 + channels;
                                for (var entry = 0; entry < count; entry++)
                                {
                                    for (var channel = 0; channel < channels; channel++)
                                    {
                                        var bytes = Math.Min((channelPrecision[channel] + 7) >> 3, 4);
                                        var value = 0u;
                                        for (var index = 0; index < bytes; index++)
                                        {
                                            value = value << 8 | (at < to ? _data[at] : 0u);
                                            at++;
                                        }

                                        entries[entry * channels + channel] = unchecked((int)value);
                                    }
                                }

                                break;
                            case 0x636D6170:
                                mapping = new (int, int, int)[(to - from) / 4];
                                for (var index = 0; index < mapping.Length; index++)
                                {
                                    var at4 = from + 4 * index;
                                    mapping[index] = (U16(_data, at4), _data[at4 + 2], _data[at4 + 3]);
                                }

                                break;
                            case 0x63646566 when to - from >= 2:
                                var number = Math.Min(U16(_data, from), (to - from - 2) / 6);
                                definitions = new (int, int, int)[number];
                                for (var index = 0; index < number; index++)
                                {
                                    var at6 = from + 2 + 6 * index;
                                    definitions[index] = (U16(_data, at6), U16(_data, at6 + 2), U16(_data, at6 + 4));
                                }

                                break;
                        }
                    }
                }
                else if (type == 0x6A703263)
                {
                    components = Codestream(start, end);
                    break;
                }
            }

            if (components is null)
            {
                throw Damaged("the file has no codestream.");
            }

            if (palette && entries is not null)
            {
                components = Palette(components, entries, channelPrecision, channelSigned, mapping);
            }

            if (palette && definitions is not null)
            {
                Define(components, definitions);
            }

            return new JpxImage(components, colorSpace);
        }

        /// <summary>Components mapped through the palette (as OpenJPEG's opj_jp2_apply_pclr).</summary>
        private JpxComponent[] Palette(JpxComponent[] components, int[] entries, int[] precision, bool[] signed, (int Component, int Type, int Column)[]? mapping)
        {
            var channels = precision.Length;
            if (mapping is null || mapping.Length < channels)
            {
                throw Damaged("a palette has no component mapping.");
            }

            var count = entries.Length / channels;
            long total = 0;
            var result = new JpxComponent[channels];
            for (var channel = 0; channel < channels; channel++)
            {
                var (component, type, column) = mapping[channel];
                if (component >= components.Length || (type != 0 && column != channel) || column >= channels)
                {
                    throw Damaged("a component mapping is damaged.");
                }

                // The component the channel maps to counts, not the first: they may differ in size.
                var source = components[component];
                total += source.Data.Length;
                if (total > maxSamples)
                {
                    throw TooLarge();
                }

                Spend(source.Data.Length);
                var samples = new int[source.Data.Length];
                for (var index = 0; index < samples.Length; index++)
                {
                    samples[index] = type == 0 ? source.Data[index] : entries[Math.Clamp(source.Data[index], 0, count - 1) * channels + column];
                }

                result[channel] = new JpxComponent(source.Width, source.Height, source.Dx, source.Dy, precision[channel], signed[channel], samples);
            }

            return result;
        }

        /// <summary>Colour channels put in the order the channel definitions give (as OpenJPEG's opj_jp2_apply_cdef).</summary>
        private void Define(JpxComponent[] components, (int Channel, int Type, int Association)[] definitions)
        {
            for (var index = 0; index < definitions.Length; index++)
            {
                var (channel, type, association) = definitions[index];
                if (channel >= components.Length || association is 0 or 65535)
                {
                    continue;
                }

                var target = association - 1;
                if (target >= components.Length || channel == target || type != 0)
                {
                    continue;
                }

                (components[channel], components[target]) = (components[target], components[channel]);
                Spend(definitions.Length - index);
                for (var later = index + 1; later < definitions.Length; later++)
                {
                    if (definitions[later].Channel == channel)
                    {
                        definitions[later].Channel = target;
                    }
                    else if (definitions[later].Channel == target)
                    {
                        definitions[later].Channel = channel;
                    }
                }
            }
        }

        /// <summary>A codestream: the main header, the tile-parts, then each tile decoded into the components.</summary>
        private JpxComponent[] Codestream(int start, int end)
        {
            if (end - start < 4 || U16(_data, start) != 0xFF4F)
            {
                throw Damaged("the codestream does not start with SOC.");
            }

            var position = start + 2;
            var sawSize = false;
            while (true)
            {
                if (position + 4 > end)
                {
                    throw Damaged("the main header ends early.");
                }

                var marker = U16(_data, position);
                if (marker == 0xFF90)
                {
                    break;
                }

                var length = U16(_data, position + 2);
                var from = position + 4;
                var to = position + 2 + length;
                if (length < 2 || to > end || (marker >> 8) != 0xFF)
                {
                    throw Damaged("a marker segment of the main header is damaged.");
                }

                if (marker == 0xFF51)
                {
                    Size(from, to);
                    sawSize = true;
                }
                else if (!sawSize)
                {
                    throw Damaged("the main header does not start with SIZ.");
                }
                else if (marker == 0xFF60)
                {
                    // Packed packet headers of the tile-parts, in the order of their Zppm (read in the order given).
                    _hasPpm = true;
                    for (var at = from + 1; at < to; at++)
                    {
                        _ppm.Add(_data[at]);
                    }
                }
                else
                {
                    MarkerSegment(_main, marker, from, to);
                }

                position = to;
            }

            if (_main.Cod is null || _main.Qcd is null)
            {
                throw Damaged("the main header has no COD or QCD.");
            }

            // The tile-parts, in order: each tile's bodies (and packed headers) joined.
            var tiles = new Dictionary<int, Tile>();
            var order = new List<Tile>();
            while (position + 12 <= end && U16(_data, position) == 0xFF90)
            {
                var index = U16(_data, position + 4);
                var partLength = U32(_data, position + 6);
                if (U16(_data, position + 2) != 10 || index >= _tilesWide * _tilesHigh || partLength is > 0 and < 14)
                {
                    throw Damaged("a tile-part header is damaged.");
                }

                var partEnd = partLength == 0
                    ? end >= position + 2 && U16(_data, end - 2) == 0xFFD9 ? end - 2 : end
                    : (int)Math.Min(position + (long)partLength, end);
                if (!tiles.TryGetValue(index, out var tile))
                {
                    tile = new Tile(index);
                    tiles[index] = tile;
                    order.Add(tile);
                }

                Spend(1);
                position += 12;
                while (position + 2 <= partEnd && U16(_data, position) != 0xFF93)
                {
                    if (position + 4 > partEnd)
                    {
                        throw Damaged("a tile-part header ends early.");
                    }

                    var marker = U16(_data, position);
                    var length = U16(_data, position + 2);
                    var to = position + 2 + length;
                    if (length < 2 || to > partEnd || (marker >> 8) != 0xFF)
                    {
                        throw Damaged("a marker segment of a tile-part header is damaged.");
                    }

                    if (marker == 0xFF61)
                    {
                        tile.PacketHeaders ??= [];
                        for (var at = position + 5; at < to; at++)
                        {
                            tile.PacketHeaders.Add(_data[at]);
                        }
                    }
                    else
                    {
                        MarkerSegment(tile.Header, marker, position + 4, to);
                    }

                    position = to;
                }

                position = Math.Min(position + 2, partEnd);
                for (var at = position; at < partEnd; at++)
                {
                    tile.Body.Add(_data[at]);
                }

                if (_hasPpm)
                {
                    // Each tile-part's packet headers, prefixed by their length.
                    if (_ppmPosition + 4 > _ppm.Count)
                    {
                        throw Damaged("the packed packet headers end early.");
                    }

                    var count = (long)((uint)_ppm[_ppmPosition] << 24 | (uint)_ppm[_ppmPosition + 1] << 16 | (uint)_ppm[_ppmPosition + 2] << 8 | _ppm[_ppmPosition + 3]);
                    _ppmPosition += 4;
                    count = Math.Min(count, _ppm.Count - _ppmPosition);
                    tile.PacketHeaders ??= [];
                    tile.PacketHeaders.AddRange(_ppm.GetRange(_ppmPosition, (int)count));
                    _ppmPosition += (int)count;
                }

                position = partEnd;
            }

            // The image's components; tiles without data stay 0, as OpenJPEG leaves them.
            var components = new JpxComponent[_components];
            for (var component = 0; component < _components; component++)
            {
                var width = (int)(CeilDiv(_x1, _dx[component]) - CeilDiv(_x0, _dx[component]));
                var height = (int)(CeilDiv(_y1, _dy[component]) - CeilDiv(_y0, _dy[component]));
                components[component] = new JpxComponent(width, height, _dx[component], _dy[component], _precision[component], _signed[component], new int[(long)width * height]);
            }

            foreach (var tile in order)
            {
                DecodeTile(tile, components);
            }

            return components;
        }

        /// <summary>The image and tile size (SIZ).</summary>
        private void Size(int from, int to)
        {
            if (to - from < 38)
            {
                throw Damaged("SIZ is damaged.");
            }

            var capabilities = U16(_data, from);
            if ((capabilities & 0x4000) != 0)
            {
                throw Damaged("high-throughput codestreams (Part 15) are not supported.");
            }

            _x1 = U32(_data, from + 2);
            _y1 = U32(_data, from + 6);
            _x0 = U32(_data, from + 10);
            _y0 = U32(_data, from + 14);
            _tileWidth = U32(_data, from + 18);
            _tileHeight = U32(_data, from + 22);
            _tileX0 = U32(_data, from + 26);
            _tileY0 = U32(_data, from + 30);
            _components = U16(_data, from + 34);
            if (_x0 >= _x1 || _y0 >= _y1 || _tileWidth == 0 || _tileHeight == 0 || _tileX0 > _x0 || _tileY0 > _y0
                || _tileX0 + _tileWidth <= _x0 || _tileY0 + _tileHeight <= _y0 || _components < 1 || to - from < 36 + 3 * _components)
            {
                throw Damaged("SIZ is damaged.");
            }

            var tilesWide = CeilDiv(_x1 - _tileX0, _tileWidth);
            var tilesHigh = CeilDiv(_y1 - _tileY0, _tileHeight);
            if (tilesWide > 65535 || tilesHigh > 65535 || tilesWide * tilesHigh > 65535)
            {
                throw Damaged("the image has more than 65,535 tiles.");
            }

            (_tilesWide, _tilesHigh) = ((int)tilesWide, (int)tilesHigh);
            _precision = new int[_components];
            _signed = new bool[_components];
            _dx = new int[_components];
            _dy = new int[_components];
            long samples = 0;
            for (var component = 0; component < _components; component++)
            {
                var at = from + 36 + 3 * component;
                _precision[component] = (_data[at] & 0x7F) + 1;
                _signed[component] = _data[at] >> 7 != 0;
                _dx[component] = _data[at + 1];
                _dy[component] = _data[at + 2];
                if (_precision[component] > 31 || _dx[component] == 0 || _dy[component] == 0)
                {
                    throw Damaged("SIZ is damaged.");
                }

                // Each side on its own first: their product could overflow.
                var width = CeilDiv(_x1, _dx[component]) - CeilDiv(_x0, _dx[component]);
                var height = CeilDiv(_y1, _dy[component]) - CeilDiv(_y0, _dy[component]);
                if (width > maxSamples || height > maxSamples || width * height > maxSamples - samples)
                {
                    throw TooLarge();
                }

                if (width == 0 || height == 0)
                {
                    throw Damaged("a component has no samples.");
                }

                samples += width * height;
            }

            Spend(samples);
            _main = new Header();
        }

        private int ComponentIndex(ref int at)
        {
            if (_components < 257)
            {
                return _data[at++];
            }

            at += 2;
            return U16(_data, at - 2);
        }

        /// <summary>A marker segment of a main or tile-part header; others (TLM, PLM, PLT, CRG, COM) are skipped.</summary>
        private void MarkerSegment(Header header, int marker, int from, int to)
        {
            var at = from;
            switch (marker)
            {
                case 0xFF50:
                    throw Damaged("high-throughput codestreams (Part 15) are not supported.");
                case 0xFF52:
                    if (to - from < 10)
                    {
                        throw Damaged("COD is damaged.");
                    }

                    var style = _data[at];
                    header.Cod = new Defaults
                    {
                        Order = _data[at + 1],
                        Layers = U16(_data, at + 2),
                        Mct = _data[at + 4],
                        Sop = (style & 2) != 0,
                        Eph = (style & 4) != 0,
                        Coding = ReadCoding(at + 5, to, (style & 1) != 0),
                    };
                    if (header.Cod.Layers == 0 || header.Cod.Order > 4)
                    {
                        throw Damaged("COD is damaged.");
                    }

                    break;
                case 0xFF53:
                    if (at + (_components < 257 ? 1 : 2) > to)
                    {
                        throw Damaged("COC is damaged.");
                    }

                    var coded = ComponentIndex(ref at);
                    if (coded >= _components || at >= to)
                    {
                        throw Damaged("COC is damaged.");
                    }

                    header.SetCoc(coded, ReadCoding(at + 1, to, (_data[at] & 1) != 0));
                    break;
                case 0xFF5C:
                    header.Qcd = ReadQuantization(at, to);
                    break;
                case 0xFF5D:
                    if (at + (_components < 257 ? 1 : 2) > to)
                    {
                        throw Damaged("QCC is damaged.");
                    }

                    var quantized = ComponentIndex(ref at);
                    if (quantized >= _components)
                    {
                        throw Damaged("QCC is damaged.");
                    }

                    header.SetQcc(quantized, ReadQuantization(at, to));
                    break;
                case 0xFF5E:
                    if (at + (_components < 257 ? 1 : 2) > to)
                    {
                        throw Damaged("RGN is damaged.");
                    }

                    var shifted = ComponentIndex(ref at);
                    if (shifted >= _components || at + 2 > to)
                    {
                        throw Damaged("RGN is damaged.");
                    }

                    header.SetRoi(shifted, _data[at + 1]);
                    break;
                case 0xFF5F:
                    var size = _components < 257 ? 7 : 9;
                    for (; at + size <= to; at += size)
                    {
                        var entry = at;
                        var resolutionStart = _data[entry++];
                        var componentStart = ComponentIndex(ref entry);
                        var layerEnd = U16(_data, entry);
                        entry += 2;
                        var resolutionEnd = _data[entry++];
                        var componentEnd = ComponentIndex(ref entry);
                        if (componentEnd == 0)
                        {
                            componentEnd = _components < 257 ? 256 : 16384;
                        }

                        // At most 32 changes, main and tile together, as OpenJPEG takes.
                        if ((header == _main ? 0 : _main.Progressions.Count) + header.Progressions.Count >= 32)
                        {
                            throw Damaged("more than 32 progression order changes.");
                        }

                        header.Progressions.Add(new Progression(resolutionStart, componentStart, layerEnd, resolutionEnd, componentEnd, _data[entry]));
                        Spend(1);
                    }

                    break;
            }
        }

        private Coding ReadCoding(int at, int to, bool precincts)
        {
            if (to - at < 5)
            {
                throw Damaged("a coding style is damaged.");
            }

            var coding = new Coding
            {
                Levels = _data[at],
                BlockWidth = (_data[at + 1] & 0xF) + 2,
                BlockHeight = (_data[at + 2] & 0xF) + 2,
                BlockStyle = _data[at + 3],
                Reversible = _data[at + 4] == 1,
            };
            if (coding.Levels > 32 || coding.BlockWidth > 10 || coding.BlockHeight > 10 || coding.BlockWidth + coding.BlockHeight > 12 || _data[at + 4] > 1)
            {
                throw Damaged("a coding style is damaged.");
            }

            if ((coding.BlockStyle & 0x40) != 0)
            {
                throw Damaged("high-throughput code-blocks (Part 15) are not supported.");
            }

            coding.PrecinctWidth = new int[coding.Levels + 1];
            coding.PrecinctHeight = new int[coding.Levels + 1];
            for (var resolution = 0; resolution <= coding.Levels; resolution++)
            {
                if (!precincts)
                {
                    (coding.PrecinctWidth[resolution], coding.PrecinctHeight[resolution]) = (15, 15);
                    continue;
                }

                if (at + 5 + resolution >= to)
                {
                    throw Damaged("a coding style is damaged.");
                }

                var size = _data[at + 5 + resolution];
                (coding.PrecinctWidth[resolution], coding.PrecinctHeight[resolution]) = (size & 0xF, size >> 4);
                if (resolution > 0 && (coding.PrecinctWidth[resolution] == 0 || coding.PrecinctHeight[resolution] == 0))
                {
                    throw Damaged("a coding style is damaged.");
                }
            }

            return coding;
        }

        private Quantization ReadQuantization(int at, int to)
        {
            if (at >= to)
            {
                throw Damaged("a quantization is damaged.");
            }

            var quantization = new Quantization { Style = _data[at] & 0x1F, Guard = _data[at] >> 5 };
            var count = quantization.Style switch
            {
                0 => to - at - 1,
                1 => to - at >= 3 ? 1 : 0,
                2 => (to - at - 1) / 2,
                _ => throw Damaged("a quantization is damaged."),
            };
            count = Math.Min(count, 97);
            if (count == 0)
            {
                throw Damaged("a quantization is damaged.");
            }

            quantization.Exponent = new int[count];
            quantization.Mantissa = new int[count];
            for (var band = 0; band < count; band++)
            {
                if (quantization.Style == 0)
                {
                    quantization.Exponent[band] = _data[at + 1 + band] >> 3;
                }
                else
                {
                    var value = U16(_data, at + 1 + 2 * band);
                    (quantization.Exponent[band], quantization.Mantissa[band]) = (value >> 11, value & 0x7FF);
                }
            }

            return quantization;
        }

        /// <summary>A band's step exponent and mantissa (derived ones as OpenJPEG computes them).</summary>
        private static (int Exponent, int Mantissa) Step(Quantization quantization, int band)
        {
            if (quantization.Style == 1)
            {
                var exponent = band == 0 ? quantization.Exponent[0] : Math.Max(quantization.Exponent[0] - (band - 1) / 3, 0);
                return (exponent, quantization.Mantissa[0]);
            }

            if (band >= quantization.Exponent.Length)
            {
                throw Damaged("a quantization has too few step sizes.");
            }

            return (quantization.Exponent[band], quantization.Mantissa[band]);
        }

        private void DecodeTile(Tile tile, JpxComponent[] components)
        {
            var column = tile.Index % _tilesWide;
            var row = tile.Index / _tilesWide;
            var tx0 = Math.Max(_tileX0 + column * _tileWidth, _x0);
            var ty0 = Math.Max(_tileY0 + row * _tileHeight, _y0);
            var tx1 = Math.Min(_tileX0 + (column + 1) * _tileWidth, _x1);
            var ty1 = Math.Min(_tileY0 + (row + 1) * _tileHeight, _y1);
            var defaults = tile.Header.Cod ?? _main.Cod!;
            var parts = new TileComponent[_components];
            for (var component = 0; component < _components; component++)
            {
                var part = new TileComponent
                {
                    X0 = CeilDiv(tx0, _dx[component]),
                    Y0 = CeilDiv(ty0, _dy[component]),
                    X1 = CeilDiv(tx1, _dx[component]),
                    Y1 = CeilDiv(ty1, _dy[component]),
                    Dx = _dx[component],
                    Dy = _dy[component],
                    Coding = tile.Header.Coc(component) ?? tile.Header.Cod?.Coding ?? _main.Coc(component) ?? _main.Cod!.Coding,
                    Quantization = tile.Header.Qcc(component) ?? tile.Header.Qcd ?? _main.Qcc(component) ?? _main.Qcd!,
                    RoiShift = tile.Header.Roi(component) ?? _main.Roi(component) ?? 0,
                };

                // A tile-component costs its structures even when it is tiny (many tiles of many components).
                Spend(1000);
                Layout(part, _precision[component]);
                parts[component] = part;
            }

            ReadPackets(tile, parts, defaults, tx0, ty0, tx1, ty1);

            var tier1 = new Tier1(this);
            for (var component = 0; component < _components; component++)
            {
                var part = parts[component];
                if (part.Coding.Reversible)
                {
                    part.Integers = new int[(long)part.Width * part.Height];
                }
                else
                {
                    part.Floats = new float[(long)part.Width * part.Height];
                }

                for (var resolution = 0; resolution < part.Resolutions.Length; resolution++)
                {
                    foreach (var band in part.Resolutions[resolution].Bands)
                    {
                        // Where the band starts in the tile-component (as OpenJPEG lays the sub-bands out).
                        var offsetX = 0;
                        var offsetY = 0;
                        if (resolution > 0)
                        {
                            var previous = part.Resolutions[resolution - 1];
                            offsetX = (band.Orientation & 1) != 0 ? (int)(previous.X1 - previous.X0) : 0;
                            offsetY = (band.Orientation & 2) != 0 ? (int)(previous.Y1 - previous.Y0) : 0;
                        }

                        foreach (var precinct in band.Precincts)
                        {
                            foreach (var block in precinct.Blocks)
                            {
                                tier1.Decode(block, band, part, offsetX + (int)(block.X0 - band.X0), offsetY + (int)(block.Y0 - band.Y0));
                            }
                        }
                    }
                }

                // Each level transforms its own resolution only: two passes over its rows and columns.
                Spend(part.Resolutions.Skip(1).Sum(resolution => 2 * (resolution.X1 - resolution.X0 + 1) * (resolution.Y1 - resolution.Y0 + 1)));
                if (part.Coding.Reversible)
                {
                    Wavelet.Inverse53(part);
                }
                else
                {
                    Wavelet.Inverse97(part);
                }
            }

            // The component transform of the first three components, when they have the same size and transform.
            if (defaults.Mct == 1 && _components >= 3 && parts[0].Width == parts[1].Width && parts[0].Width == parts[2].Width
                && parts[0].Height == parts[1].Height && parts[0].Height == parts[2].Height
                && parts[0].Coding.Reversible == parts[1].Coding.Reversible && parts[0].Coding.Reversible == parts[2].Coding.Reversible)
            {
                Spend((long)parts[0].Width * parts[0].Height);
                if (parts[0].Coding.Reversible)
                {
                    var (y, u, v) = (parts[0].Integers, parts[1].Integers, parts[2].Integers);
                    for (var index = 0; index < y.Length; index++)
                    {
                        var g = y[index] - ((u[index] + v[index]) >> 2);
                        (y[index], u[index], v[index]) = (v[index] + g, g, u[index] + g);
                    }
                }
                else
                {
                    var (y, u, v) = (parts[0].Floats, parts[1].Floats, parts[2].Floats);
                    for (var index = 0; index < y.Length; index++)
                    {
                        var (luma, cb, cr) = (y[index], u[index], v[index]);
                        y[index] = MathF.FusedMultiplyAdd(cr, 1.402f, luma);
                        u[index] = MathF.FusedMultiplyAdd(-cr, 0.71414f, MathF.FusedMultiplyAdd(-cb, 0.34413f, luma));
                        v[index] = MathF.FusedMultiplyAdd(cb, 1.772f, luma);
                    }
                }
            }

            // Level shift and clamp (rounding to even, as lrintf), into the image.
            for (var component = 0; component < _components; component++)
            {
                var part = parts[component];
                var target = components[component];
                var precision = _precision[component];
                var (min, max) = _signed[component] ? (-(1L << (precision - 1)), (1L << (precision - 1)) - 1) : (0L, (1L << precision) - 1);
                var shift = _signed[component] ? 0L : 1L << (precision - 1);
                var left = (int)(part.X0 - CeilDiv(_x0, _dx[component]));
                var top = (int)(part.Y0 - CeilDiv(_y0, _dy[component]));
                for (var y = 0; y < part.Height; y++)
                {
                    for (var x = 0; x < part.Width; x++)
                    {
                        var index = y * part.Width + x;
                        long value;
                        if (part.Coding.Reversible)
                        {
                            value = part.Integers[index];
                        }
                        else
                        {
                            var real = part.Floats[index];
                            value = real > int.MaxValue ? max - shift : real < int.MinValue ? min - shift : float.IsNaN(real) ? 0 : (long)MathF.Round(real);
                        }

                        target.Data[(top + y) * target.Width + left + x] = (int)Math.Clamp(value + shift, min, max);
                    }
                }
            }
        }

        /// <summary>The resolutions, sub-bands, precincts and code-blocks of a tile-component (as OpenJPEG's opj_tcd_init_tile).</summary>
        private void Layout(TileComponent part, int precision)
        {
            var coding = part.Coding;
            part.Resolutions = new Resolution[coding.Levels + 1];
            for (var r = 0; r <= coding.Levels; r++)
            {
                var level = coding.Levels - r;
                var resolution = new Resolution
                {
                    X0 = CeilDivPow2(part.X0, level),
                    Y0 = CeilDivPow2(part.Y0, level),
                    X1 = CeilDivPow2(part.X1, level),
                    Y1 = CeilDivPow2(part.Y1, level),
                    PrecinctWidth = coding.PrecinctWidth[r],
                    PrecinctHeight = coding.PrecinctHeight[r],
                };
                part.Resolutions[r] = resolution;
                var (pdx, pdy) = (resolution.PrecinctWidth, resolution.PrecinctHeight);
                var startX = resolution.X0 >> pdx << pdx;
                var startY = resolution.Y0 >> pdy << pdy;
                var endX = CeilDivPow2(resolution.X1, pdx) << pdx;
                var endY = CeilDivPow2(resolution.Y1, pdy) << pdy;
                var wide = resolution.X0 == resolution.X1 ? 0 : (endX - startX) >> pdx;
                var high = resolution.Y0 == resolution.Y1 ? 0 : (endY - startY) >> pdy;
                if (wide > maxSamples || high > maxSamples || wide * high > maxSamples)
                {
                    throw TooLarge();
                }

                (resolution.Wide, resolution.High) = ((int)wide, (int)high);
                Spend(128 * wide * high);

                long groupX, groupY;
                int groupWidth, groupHeight;
                if (r == 0)
                {
                    (groupX, groupY, groupWidth, groupHeight) = (startX, startY, pdx, pdy);
                }
                else
                {
                    (groupX, groupY, groupWidth, groupHeight) = (CeilDivPow2(startX, 1), CeilDivPow2(startY, 1), pdx - 1, pdy - 1);
                }

                var blockWidth = Math.Min(coding.BlockWidth, groupWidth);
                var blockHeight = Math.Min(coding.BlockHeight, groupHeight);
                resolution.Bands = new Band[r == 0 ? 1 : 3];
                for (var b = 0; b < resolution.Bands.Length; b++)
                {
                    var orientation = r == 0 ? 0 : b + 1;
                    var band = new Band { Orientation = orientation };
                    if (r == 0)
                    {
                        (band.X0, band.Y0, band.X1, band.Y1) = (resolution.X0, resolution.Y0, resolution.X1, resolution.Y1);
                    }
                    else
                    {
                        var (bx, by) = (orientation & 1, orientation >> 1);
                        band.X0 = CeilDivPow2(part.X0 - ((long)bx << level), level + 1);
                        band.Y0 = CeilDivPow2(part.Y0 - ((long)by << level), level + 1);
                        band.X1 = CeilDivPow2(part.X1 - ((long)bx << level), level + 1);
                        band.Y1 = CeilDivPow2(part.Y1 - ((long)by << level), level + 1);
                    }

                    // Steps: the decoder's gain is 0 for the 9/7 wavelet (OpenJPEG's BUG_WEIRD_TWO_INVK compensation).
                    var (exponent, mantissa) = Step(part.Quantization, r == 0 ? 0 : 3 * (r - 1) + orientation);
                    var gain = coding.Reversible ? orientation switch { 0 => 0, 3 => 2, _ => 1 } : 0;
                    band.StepSize = (float)((1.0 + mantissa / 2048.0) * Math.Pow(2.0, precision + gain - exponent));
                    band.Bitplanes = exponent + part.Quantization.Guard - 1;
                    resolution.Bands[b] = band;
                    band.Precincts = new Precinct[resolution.Wide * resolution.High];
                    for (var p = 0; p < band.Precincts.Length; p++)
                    {
                        var precinct = new Precinct();
                        band.Precincts[p] = precinct;
                        if (band.Empty)
                        {
                            continue;
                        }

                        var cellX = groupX + ((long)(p % resolution.Wide) << groupWidth);
                        var cellY = groupY + ((long)(p / resolution.Wide) << groupHeight);
                        var x0 = Math.Max(cellX, band.X0);
                        var y0 = Math.Max(cellY, band.Y0);
                        var x1 = Math.Min(cellX + (1L << groupWidth), band.X1);
                        var y1 = Math.Min(cellY + (1L << groupHeight), band.Y1);
                        if (x0 >= x1 || y0 >= y1)
                        {
                            continue;
                        }

                        var blockX = x0 >> blockWidth << blockWidth;
                        var blockY = y0 >> blockHeight << blockHeight;
                        precinct.Wide = (int)(((CeilDivPow2(x1, blockWidth) << blockWidth) - blockX) >> blockWidth);
                        precinct.High = (int)(((CeilDivPow2(y1, blockHeight) << blockHeight) - blockY) >> blockHeight);
                        Spend(128L * precinct.Wide * precinct.High);
                        precinct.Blocks = new CodeBlock[precinct.Wide * precinct.High];
                        for (var k = 0; k < precinct.Blocks.Length; k++)
                        {
                            var startBlockX = blockX + ((long)(k % precinct.Wide) << blockWidth);
                            var startBlockY = blockY + ((long)(k / precinct.Wide) << blockHeight);
                            precinct.Blocks[k] = new CodeBlock
                            {
                                X0 = Math.Max(startBlockX, x0),
                                Y0 = Math.Max(startBlockY, y0),
                                X1 = Math.Min(startBlockX + (1L << blockWidth), x1),
                                Y1 = Math.Min(startBlockY + (1L << blockHeight), y1),
                                Style = coding.BlockStyle,
                            };
                        }

                    }
                }
            }
        }

        /// <summary>The packets of a tile in its progression order or orders (B.12), each read once.</summary>
        private void ReadPackets(Tile tile, TileComponent[] parts, Defaults defaults, long tx0, long ty0, long tx1, long ty1)
        {
            var body = tile.Body.ToArray();
            var headers = tile.PacketHeaders?.ToArray();
            var reader = new PacketReader(this, body, headers, defaults.Sop, defaults.Eph);
            var resolutions = parts.Max(part => part.Resolutions.Length);
            // A tile's progression changes come after the main header's (as OpenJPEG reads them).
            List<Progression> progressions = [.. _main.Progressions, .. tile.Header.Progressions];
            HashSet<(int, int, int, int)>? read = null;
            if (progressions.Count == 0)
            {
                progressions = [new Progression(0, 0, defaults.Layers, resolutions, _components, defaults.Order)];
            }
            else
            {
                read = [];
            }

            // The smallest steps between precinct corners over all components and resolutions.
            long stepX = long.MaxValue, stepY = long.MaxValue;
            foreach (var part in parts)
            {
                for (var r = 0; r < part.Resolutions.Length; r++)
                {
                    var level = part.Resolutions.Length - 1 - r;
                    stepX = Math.Min(stepX, (long)part.Dx << Math.Min(part.Resolutions[r].PrecinctWidth + level, 40));
                    stepY = Math.Min(stepY, (long)part.Dy << Math.Min(part.Resolutions[r].PrecinctHeight + level, 40));
                }
            }

            foreach (var progression in progressions)
            {
                var layers = Math.Min(progression.LayerEnd, defaults.Layers);
                var resolutionEnd = Math.Min(progression.ResolutionEnd, resolutions);
                var componentEnd = Math.Min(progression.ComponentEnd, _components);
                if (layers <= 0 || progression.ResolutionStart >= resolutionEnd || progression.ComponentStart >= componentEnd)
                {
                    continue;
                }

                void Packet(int layer, int resolution, int component, int precinct)
                {
                    // A packet remembered for a progression change costs its entry in the set.
                    Spend(read is null ? 1 : 32);
                    if (read is null || read.Add((layer, resolution, component, precinct)))
                    {
                        reader.Read(parts[component].Resolutions[resolution], layer, precinct);
                    }
                }

                bool At(int component, int resolution, long x, long y, out int precinct)
                {
                    precinct = 0;
                    var part = parts[component];
                    if (resolution >= part.Resolutions.Length)
                    {
                        return false;
                    }

                    var res = part.Resolutions[resolution];
                    var level = part.Resolutions.Length - 1 - resolution;
                    var (scaleX, scaleY) = ((long)part.Dx << level, (long)part.Dy << level);
                    var (rx0, ry0) = (CeilDiv(tx0, scaleX), CeilDiv(ty0, scaleY));
                    var (rx1, ry1) = (CeilDiv(tx1, scaleX), CeilDiv(ty1, scaleY));
                    var (px, py) = (res.PrecinctWidth + level, res.PrecinctHeight + level);
                    if (px > 40 || py > 40)
                    {
                        return false;
                    }

                    if (!(y % ((long)part.Dy << py) == 0 || (y == ty0 && ((ry0 << level) % (1L << py)) != 0)))
                    {
                        return false;
                    }

                    if (!(x % ((long)part.Dx << px) == 0 || (x == tx0 && ((rx0 << level) % (1L << px)) != 0)))
                    {
                        return false;
                    }

                    if (res.Wide == 0 || res.High == 0 || rx0 == rx1 || ry0 == ry1)
                    {
                        return false;
                    }

                    var i = (CeilDiv(x, scaleX) >> res.PrecinctWidth) - (rx0 >> res.PrecinctWidth);
                    var j = (CeilDiv(y, scaleY) >> res.PrecinctHeight) - (ry0 >> res.PrecinctHeight);
                    if (i < 0 || j < 0 || i >= res.Wide || j >= res.High)
                    {
                        return false;
                    }

                    precinct = (int)(i + j * res.Wide);
                    return true;
                }

                IEnumerable<(long X, long Y)> Positions()
                {
                    for (var y = ty0; y < ty1; y += stepY - y % stepY)
                    {
                        for (var x = tx0; x < tx1; x += stepX - x % stepX)
                        {
                            Spend(1);
                            yield return (x, y);
                        }
                    }
                }

                switch (progression.Order)
                {
                    case 0:
                        for (var l = 0; l < layers; l++)
                        {
                            for (var r = progression.ResolutionStart; r < resolutionEnd; r++)
                            {
                                for (var c = progression.ComponentStart; c < componentEnd; c++)
                                {
                                    Spend(1);
                                    if (r < parts[c].Resolutions.Length)
                                    {
                                        var res = parts[c].Resolutions[r];
                                        for (var p = 0; p < res.Wide * res.High; p++)
                                        {
                                            Packet(l, r, c, p);
                                        }
                                    }
                                }
                            }
                        }

                        break;
                    case 1:
                        for (var r = progression.ResolutionStart; r < resolutionEnd; r++)
                        {
                            for (var l = 0; l < layers; l++)
                            {
                                for (var c = progression.ComponentStart; c < componentEnd; c++)
                                {
                                    Spend(1);
                                    if (r < parts[c].Resolutions.Length)
                                    {
                                        var res = parts[c].Resolutions[r];
                                        for (var p = 0; p < res.Wide * res.High; p++)
                                        {
                                            Packet(l, r, c, p);
                                        }
                                    }
                                }
                            }
                        }

                        break;
                    case 2:
                        for (var r = progression.ResolutionStart; r < resolutionEnd; r++)
                        {
                            foreach (var (x, y) in Positions())
                            {
                                for (var c = progression.ComponentStart; c < componentEnd; c++)
                                {
                                    Spend(1);
                                    if (At(c, r, x, y, out var p))
                                    {
                                        for (var l = 0; l < layers; l++)
                                        {
                                            Packet(l, r, c, p);
                                        }
                                    }
                                }
                            }
                        }

                        break;
                    case 3:
                        foreach (var (x, y) in Positions())
                        {
                            for (var c = progression.ComponentStart; c < componentEnd; c++)
                            {
                                for (var r = progression.ResolutionStart; r < resolutionEnd; r++)
                                {
                                    Spend(1);
                                    if (At(c, r, x, y, out var p))
                                    {
                                        for (var l = 0; l < layers; l++)
                                        {
                                            Packet(l, r, c, p);
                                        }
                                    }
                                }
                            }
                        }

                        break;
                    case 4:
                        for (var c = progression.ComponentStart; c < componentEnd; c++)
                        {
                            foreach (var (x, y) in Positions())
                            {
                                for (var r = progression.ResolutionStart; r < resolutionEnd; r++)
                                {
                                    Spend(1);
                                    if (At(c, r, x, y, out var p))
                                    {
                                        for (var l = 0; l < layers; l++)
                                        {
                                            Packet(l, r, c, p);
                                        }
                                    }
                                }
                            }
                        }

                        break;
                }
            }
        }
    }

    /// <summary>Packet headers and bodies (B.9, B.10): inclusion, zero bit-planes, passes and lengths, then the data.</summary>
    private sealed class PacketReader(Decoding decoding, byte[] body, byte[]? headers, bool sop, bool eph)
    {
        private int _body;
        private int _header;
        private readonly HeaderBits _bits = new(headers ?? body);
        private readonly List<(CodeBlock Block, Segment Segment)> _new = [];
        private readonly int[] _path = new int[64];

        public void Read(Resolution resolution, int layer, int precinctIndex)
        {
            if (sop && _body + 6 <= body.Length && body[_body] == 0xFF && body[_body + 1] == 0x91)
            {
                _body += 6;
            }

            var source = headers ?? body;
            _bits.Start(headers is null ? _body : _header, source.Length);
            _new.Clear();
            if (_bits.Bit() != 0)
            {
                foreach (var band in resolution.Bands)
                {
                    if (band.Empty)
                    {
                        continue;
                    }

                    // The tag trees, made when the precinct's first packet comes.
                    var precinct = band.Precincts[precinctIndex];
                    if (precinct.Blocks.Length > 0 && precinct.Inclusion is null)
                    {
                        precinct.Inclusion = new TagTree(precinct.Wide, precinct.High);
                        precinct.ZeroPlanes = new TagTree(precinct.Wide, precinct.High);
                    }

                    for (var index = 0; index < precinct.Blocks.Length; index++)
                    {
                        var block = precinct.Blocks[index];
                        decoding.Spend(1);
                        var first = block.Segments.Count == 0;
                        var included = first ? precinct.Inclusion!.Decode(_bits, index, layer + 1, _path) : _bits.Bit() != 0;
                        if (!included)
                        {
                            continue;
                        }

                        if (first)
                        {
                            var zero = 0;
                            while (!precinct.ZeroPlanes!.Decode(_bits, index, zero, _path))
                            {
                                if (++zero > 74)
                                {
                                    throw Damaged("a code-block has too many zero bit-planes.");
                                }
                            }

                            block.Bitplanes = band.Bitplanes + 1 - zero;
                            block.LengthBits = 3;
                        }

                        var passes = Passes();
                        while (_bits.Bit() != 0)
                        {
                            block.LengthBits++;
                        }

                        Segment segment;
                        if (first)
                        {
                            segment = NewSegment(block, decoding);
                        }
                        else
                        {
                            segment = block.Segments[^1];
                            if (segment.Passes + segment.NewPasses == segment.MaxPasses)
                            {
                                segment = NewSegment(block, decoding);
                            }
                        }

                        while (true)
                        {
                            var take = Math.Min(segment.MaxPasses - segment.Passes, passes);
                            var bits = block.LengthBits + Log2(take);
                            if (bits > 32)
                            {
                                throw Damaged("a code-block length takes more than 32 bits.");
                            }

                            segment.NewPasses = take;
                            segment.NewLength = _bits.Bits(bits);
                            if (segment.NewLength < 0)
                            {
                                throw Damaged("a code-block length is out of range.");
                            }

                            _new.Add((block, segment));
                            passes -= take;
                            if (passes <= 0)
                            {
                                break;
                            }

                            segment = NewSegment(block, decoding);
                        }
                    }
                }
            }

            _bits.Align();
            var position = _bits.Position;
            if (eph && position + 2 <= source.Length && source[position] == 0xFF && source[position + 1] == 0x92)
            {
                position += 2;
            }

            if (headers is null)
            {
                _body = position;
            }
            else
            {
                _header = position;
            }

            // The bodies: data cut short is taken as far as it goes.
            foreach (var (block, segment) in _new)
            {
                var length = Math.Min(segment.NewLength, body.Length - _body);
                for (var at = 0; at < length; at++)
                {
                    block.Data.Add(body[_body + at]);
                }

                decoding.Spend(length);
                _body += length;
                segment.Length += length;
                segment.Passes += segment.NewPasses;
                segment.NewPasses = 0;
            }
        }

        private static int Log2(int value) => value <= 1 ? 0 : 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)value);

        /// <summary>The number of new passes (Table B.4).</summary>
        private int Passes()
        {
            if (_bits.Bit() == 0)
            {
                return 1;
            }

            if (_bits.Bit() == 0)
            {
                return 2;
            }

            var two = _bits.Bits(2);
            if (two != 3)
            {
                return 3 + two;
            }

            var five = _bits.Bits(5);
            return five != 31 ? 6 + five : 37 + _bits.Bits(7);
        }

        /// <summary>A code-block's next codeword segment, as long as its style allows (as OpenJPEG's opj_t2_init_seg).</summary>
        private static Segment NewSegment(CodeBlock block, Decoding decoding)
        {
            if (block.Segments.Count > 255)
            {
                throw Damaged("a code-block has too many segments.");
            }

            decoding.Spend(1);
            var style = block.Style;
            int max;
            if ((style & TermAll) != 0)
            {
                max = 1;
            }
            else if ((style & Lazy) != 0)
            {
                max = block.Segments.Count == 0 ? 10 : block.Segments[^1].MaxPasses is 1 or 10 ? 2 : 1;
            }
            else
            {
                max = 109;
            }

            var segment = new Segment { MaxPasses = max };
            block.Segments.Add(segment);
            return segment;
        }
    }

    /// <summary>
    /// Tier-1 decoding of a code-block (annex D) as OpenJPEG's opj_t1_decode_cblk: values twice as large as the
    /// coefficients, a coded bit-plane reconstructed at half its next step; then the region of interest shifted down and
    /// the values dequantized into the tile-component.
    /// </summary>
    private sealed class Tier1(Decoding decoding)
    {
        private const int Significant = 1;
        private const int Negative = 2;
        private const int Visited = 4;
        private const int Refined = 8;
        private const int Aggregation = 17;
        private const int Uniform = 18;

        private int[] _values = new int[4096];
        private byte[] _flags = new byte[66 * 66];
        private readonly byte[] _contexts = new byte[19];
        private int _width;
        private int _height;
        private int _stride;

        public void Decode(CodeBlock block, Band band, TileComponent part, int x, int y)
        {
            var width = (int)(block.X1 - block.X0);
            var height = (int)(block.Y1 - block.Y0);
            if (width <= 0 || height <= 0 || block.Segments.Count == 0)
            {
                return;
            }

            (_width, _height, _stride) = (width, height, width + 2);
            if (_values.Length < width * height)
            {
                _values = new int[width * height];
            }

            if (_flags.Length < _stride * (height + 2))
            {
                _flags = new byte[_stride * (height + 2)];
            }

            Array.Clear(_values, 0, width * height);
            Array.Clear(_flags, 0, _stride * (height + 2));
            ResetContexts();
            var style = block.Style;
            var plane = part.RoiShift + block.Bitplanes;
            if (plane >= 31)
            {
                throw Damaged("a code-block has more than 30 bit-planes.");
            }

            var data = block.Data.ToArray();
            var passType = 2;
            var offset = 0;
            foreach (var segment in block.Segments)
            {
                var raw = plane <= block.Bitplanes - 4 && passType < 2 && (style & Lazy) != 0;
                var arithmetic = new Jbig2Decoder.Arithmetic(data, offset, offset + segment.Length);
                var bits = new RawBits(data, offset, offset + segment.Length);
                offset += segment.Length;
                for (var pass = 0; pass < segment.Passes && plane >= 1; pass++)
                {
                    decoding.Spend((long)width * height);
                    switch (passType)
                    {
                        case 0:
                            Significance(arithmetic, raw ? bits : null, plane, band.Orientation, style);
                            break;
                        case 1:
                            Refinement(arithmetic, raw ? bits : null, plane, style);
                            break;
                        default:
                            Cleanup(arithmetic, plane, band.Orientation, style);
                            break;
                    }

                    if ((style & Reset) != 0 && !raw)
                    {
                        ResetContexts();
                    }

                    if (++passType == 3)
                    {
                        passType = 0;
                        plane--;
                    }
                }
            }

            var roi = part.RoiShift;
            var half = 0.5f * band.StepSize;
            for (var row = 0; row < height; row++)
            {
                for (var column = 0; column < width; column++)
                {
                    var value = _values[row * width + column];
                    if (roi > 0)
                    {
                        var magnitude = Math.Abs(value);
                        if (roi >= 31)
                        {
                            value = 0;
                        }
                        else if (magnitude >= 1 << roi)
                        {
                            magnitude >>= roi;
                            value = value < 0 ? -magnitude : magnitude;
                        }
                    }

                    var target = (y + row) * part.Width + x + column;
                    if (part.Coding.Reversible)
                    {
                        part.Integers[target] = value / 2;
                    }
                    else
                    {
                        part.Floats[target] = value * half;
                    }
                }
            }
        }

        private void ResetContexts()
        {
            Array.Clear(_contexts);
            _contexts[Uniform] = 46 << 1;
            _contexts[Aggregation] = 3 << 1;
            _contexts[0] = 4 << 1;
        }

        private int Flag(int at) => _flags[at] & Significant;

        /// <summary>The zero coding context (Table D.1); vertically causal coding ignores the stripe below.</summary>
        private int ZeroContext(int at, int orientation, bool causal)
        {
            var stride = _stride;
            var h = Flag(at - 1) + Flag(at + 1);
            var v = Flag(at - stride) + (causal ? 0 : Flag(at + stride));
            var d = Flag(at - stride - 1) + Flag(at - stride + 1) + (causal ? 0 : Flag(at + stride - 1) + Flag(at + stride + 1));
            if (orientation == 3)
            {
                var hv = h + v;
                return d >= 3 ? 8 : d == 2 ? hv >= 1 ? 7 : 6 : d == 1 ? hv >= 2 ? 5 : hv == 1 ? 4 : 3 : hv >= 2 ? 2 : hv;
            }

            if (orientation == 1)
            {
                (h, v) = (v, h);
            }

            return h == 2 ? 8 : h == 1 ? v >= 1 ? 7 : d >= 1 ? 6 : 5 : v == 2 ? 4 : v == 1 ? 3 : d >= 2 ? 2 : d;
        }

        private int Contribution(int at) => (_flags[at] & Significant) == 0 ? 0 : (_flags[at] & Negative) != 0 ? -1 : 1;

        /// <summary>A sign (Table D.3): 1 for negative.</summary>
        private int Sign(Jbig2Decoder.Arithmetic arithmetic, int at, bool causal)
        {
            var h = Math.Clamp(Contribution(at - 1) + Contribution(at + 1), -1, 1);
            var v = Math.Clamp(Contribution(at - _stride) + (causal ? 0 : Contribution(at + _stride)), -1, 1);
            var (context, flip) = (h, v) switch
            {
                (1, 1) => (13, 0),
                (1, 0) => (12, 0),
                (1, -1) => (11, 0),
                (0, 1) => (10, 0),
                (0, 0) => (9, 0),
                (0, -1) => (10, 1),
                (-1, 1) => (11, 1),
                (-1, 0) => (12, 1),
                _ => (13, 1),
            };
            return arithmetic.Decode(_contexts, context) ^ flip;
        }

        private void Set(int at, int index, int negative, int value)
        {
            _flags[at] |= (byte)(Significant | (negative != 0 ? Negative : 0));
            _values[index] = negative != 0 ? -value : value;
        }

        private void Significance(Jbig2Decoder.Arithmetic arithmetic, RawBits? raw, int plane, int orientation, int style)
        {
            var one = 1 << plane;
            var value = one | one >> 1;
            var causalStyle = (style & VerticallyCausal) != 0;
            for (var top = 0; top < _height; top += 4)
            {
                for (var x = 0; x < _width; x++)
                {
                    for (var y = top; y < Math.Min(top + 4, _height); y++)
                    {
                        var at = (y + 1) * _stride + x + 1;
                        if ((_flags[at] & Significant) != 0)
                        {
                            continue;
                        }

                        var causal = causalStyle && (y & 3) == 3;
                        var context = ZeroContext(at, orientation, causal);
                        if (context == 0)
                        {
                            continue;
                        }

                        _flags[at] |= Visited;
                        if ((raw is null ? arithmetic.Decode(_contexts, context) : raw.Bit()) != 0)
                        {
                            Set(at, y * _width + x, raw is null ? Sign(arithmetic, at, causal) : raw.Bit(), value);
                        }
                    }
                }
            }
        }

        private void Refinement(Jbig2Decoder.Arithmetic arithmetic, RawBits? raw, int plane, int style)
        {
            var half = (1 << plane) >> 1;
            var causalStyle = (style & VerticallyCausal) != 0;
            for (var top = 0; top < _height; top += 4)
            {
                for (var x = 0; x < _width; x++)
                {
                    for (var y = top; y < Math.Min(top + 4, _height); y++)
                    {
                        var at = (y + 1) * _stride + x + 1;
                        if ((_flags[at] & (Significant | Visited)) != Significant)
                        {
                            continue;
                        }

                        int bit;
                        if (raw is not null)
                        {
                            bit = raw.Bit();
                        }
                        else
                        {
                            var causal = causalStyle && (y & 3) == 3;
                            var stride = _stride;
                            var neighbours = Flag(at - 1) | Flag(at + 1) | Flag(at - stride - 1) | Flag(at - stride) | Flag(at - stride + 1)
                                | (causal ? 0 : Flag(at + stride - 1) | Flag(at + stride) | Flag(at + stride + 1));
                            var context = (_flags[at] & Refined) != 0 ? 16 : neighbours != 0 ? 15 : 14;
                            bit = arithmetic.Decode(_contexts, context);
                        }

                        var index = y * _width + x;
                        _values[index] += (bit ^ (_values[index] < 0 ? 1 : 0)) != 0 ? half : -half;
                        _flags[at] |= Refined;
                    }
                }
            }
        }

        private void Cleanup(Jbig2Decoder.Arithmetic arithmetic, int plane, int orientation, int style)
        {
            var one = 1 << plane;
            var value = one | one >> 1;
            var causalStyle = (style & VerticallyCausal) != 0;
            for (var top = 0; top < _height; top += 4)
            {
                for (var x = 0; x < _width; x++)
                {
                    var y = top;
                    if (top + 4 <= _height)
                    {
                        // Run mode: four samples not yet coded, insignificant, with insignificant neighbours.
                        var run = true;
                        for (var k = 0; k < 4 && run; k++)
                        {
                            var at = (top + k + 1) * _stride + x + 1;
                            run = (_flags[at] & (Significant | Visited)) == 0 && ZeroContext(at, orientation, causalStyle && k == 3) == 0;
                        }

                        if (run)
                        {
                            if (arithmetic.Decode(_contexts, Aggregation) == 0)
                            {
                                continue;
                            }

                            var first = arithmetic.Decode(_contexts, Uniform) << 1;
                            first |= arithmetic.Decode(_contexts, Uniform);
                            y = top + first;
                            var at = (y + 1) * _stride + x + 1;
                            Set(at, y * _width + x, Sign(arithmetic, at, causalStyle && (y & 3) == 3), value);
                            y++;
                        }
                    }

                    for (; y < Math.Min(top + 4, _height); y++)
                    {
                        var at = (y + 1) * _stride + x + 1;
                        if ((_flags[at] & (Significant | Visited)) != 0)
                        {
                            continue;
                        }

                        var causal = causalStyle && (y & 3) == 3;
                        if (arithmetic.Decode(_contexts, ZeroContext(at, orientation, causal)) != 0)
                        {
                            Set(at, y * _width + x, Sign(arithmetic, at, causal), value);
                        }
                    }
                }
            }

            for (var index = 0; index < _stride * (_height + 2); index++)
            {
                _flags[index] &= unchecked((byte)~Visited);
            }

            if ((style & SegmentationSymbols) != 0)
            {
                for (var symbol = 0; symbol < 4; symbol++)
                {
                    arithmetic.Decode(_contexts, Uniform);
                }
            }
        }
    }

    /// <summary>
    /// The inverse wavelets (annex F), each resolution's rows then its columns: the 5/3 in integers, the 9/7 in single
    /// precision with OpenJPEG's steps (its scaling by K and 2/K, and fused multiply-adds as clang contracts them).
    /// </summary>
    private static class Wavelet
    {
        private const float Alpha = -1.586134342f;
        private const float Beta = -0.052980118f;
        private const float Gamma = 0.882911075f;
        private const float Delta = 0.443506852f;
        private const float K = 1.230174105f;
        private const float TwoInvK = 1.625732422f;

        public static void Inverse53(TileComponent part) => Inverse(part, (start, step, n, low, parity, buffer) => Lift53(part.Integers, start, step, n, low, parity, buffer), new int[2 * Math.Max(part.Width, part.Height) + 2]);

        public static void Inverse97(TileComponent part)
        {
            var buffer = new float[2 * Math.Max(part.Width, part.Height) + 2];
            Inverse(part, (start, step, n, low, parity, _) => Lift97(part.Floats, start, step, n, low, parity, buffer), []);
        }

        private delegate void Line(int start, int step, int n, int low, int parity, int[] buffer);

        private static void Inverse(TileComponent part, Line line, int[] buffer)
        {
            var resolutions = part.Resolutions;
            var width = (int)(resolutions[0].X1 - resolutions[0].X0);
            var height = (int)(resolutions[0].Y1 - resolutions[0].Y0);
            for (var r = 1; r < resolutions.Length; r++)
            {
                var (lowWidth, lowHeight) = (width, height);
                width = (int)(resolutions[r].X1 - resolutions[r].X0);
                height = (int)(resolutions[r].Y1 - resolutions[r].Y0);
                var parityX = (int)(resolutions[r].X0 & 1);
                var parityY = (int)(resolutions[r].Y0 & 1);
                for (var row = 0; row < height; row++)
                {
                    line(row * part.Width, 1, width, lowWidth, parityX, buffer);
                }

                for (var column = 0; column < width; column++)
                {
                    line(column, part.Width, height, lowHeight, parityY, buffer);
                }
            }
        }

        private static void Lift53(int[] data, int start, int step, int n, int low, int parity, int[] x)
        {
            if (n <= 1)
            {
                // A lone sample on an odd coordinate is halved (as OpenJPEG does it, towards 0).
                if (n == 1 && parity == 1)
                {
                    data[start] /= 2;
                }

                return;
            }

            var high = n - low;
            for (var i = 0; i < low; i++)
            {
                x[parity + 2 * i] = data[start + i * step];
            }

            for (var i = 0; i < high; i++)
            {
                x[1 - parity + 2 * i] = data[start + (low + i) * step];
            }

            for (var k = parity; k < n; k += 2)
            {
                var left = k == 0 ? 1 : k - 1;
                var right = k + 1 >= n ? k - 1 : k + 1;
                x[k] -= (x[left] + x[right] + 2) >> 2;
            }

            for (var k = 1 - parity; k < n; k += 2)
            {
                var left = k == 0 ? 1 : k - 1;
                var right = k + 1 >= n ? k - 1 : k + 1;
                x[k] += (x[left] + x[right]) >> 1;
            }

            for (var k = 0; k < n; k++)
            {
                data[start + k * step] = x[k];
            }
        }

        private static void Lift97(float[] data, int start, int step, int n, int low, int parity, float[] x)
        {
            if (n <= 1)
            {
                return;
            }

            var high = n - low;
            var (a, b) = (parity, 1 - parity);
            for (var i = 0; i < low; i++)
            {
                x[a + 2 * i] = data[start + i * step] * K;
            }

            for (var i = 0; i < high; i++)
            {
                x[b + 2 * i] = data[start + (low + i) * step] * TwoInvK;
            }

            Step(x, a, b, low, Math.Min(low, high - a), -Delta);
            Step(x, b, a, high, Math.Min(high, low - b), -Gamma);
            Step(x, a, b, low, Math.Min(low, high - a), -Beta);
            Step(x, b, a, high, Math.Min(high, low - b), -Alpha);
            for (var k = 0; k < n; k++)
            {
                data[start + k * step] = x[k];
            }
        }

        /// <summary>A lifting step on the samples of one parity from their neighbours (OpenJPEG's opj_v8dwt_decode_step2).</summary>
        private static void Step(float[] x, int target, int other, int count, int paired, float c)
        {
            var end = Math.Min(count, paired);
            for (var i = 0; i < end; i++)
            {
                var at = target + 2 * i;
                x[at] = MathF.FusedMultiplyAdd(x[i == 0 ? other : at - 1] + x[at + 1], c, x[at]);
            }

            if (paired < count)
            {
                var at = target + 2 * paired;
                x[at] = MathF.FusedMultiplyAdd(x[at - 1], c + c, x[at]);
            }
        }
    }
}
