namespace Reglet;

/// <summary>A decoded JPEG: 8-bit samples, interleaved, in its own colour model (grey, RGB, or CMYK as stored).</summary>
internal sealed record JpegImage(int Width, int Height, int Components, byte[] Samples);

/// <summary>
/// A JPEG decoder for PDF images (DCTDecode, ADR-0053 phase 7c): baseline and progressive Huffman-coded JPEG with 8-bit
/// samples, any sampling factors, restart intervals, the Adobe and JFIF colour conventions. It decodes as libjpeg-turbo
/// does by default (the integer inverse DCT, triangle ("fancy") upsampling of 2:1 components, the integer YCbCr
/// conversion), so that pages match what poppler draws. Data cut short leaves the rest of the image mid-grey, as
/// libjpeg does; damaged headers, arithmetic coding, lossless and 12-bit JPEGs are refused.
/// </summary>
internal static class JpegDecoder
{
    private static readonly int[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21,
        28, 35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61,
        54, 47, 55, 62, 63,
    ];

    private sealed class Component
    {
        public int Id;
        public int H;
        public int V;
        public int QuantTable;
        public int BlocksPerLine;
        public int BlocksPerColumn;
        public short[] Coefficients = [];
        public int DcTable;
        public int AcTable;
        public int Predictor;
    }

    private sealed class Huffman
    {
        // Codes of up to eight bits are found in one step: the value and length by the next eight bits.
        public readonly byte[] FastLength = new byte[256];
        public readonly byte[] FastValue = new byte[256];
        public readonly int[] MaxCode = new int[18];
        public readonly int[] Offset = new int[17];
        public byte[] Values = [];
    }

    /// <param name="data">The JPEG.</param>
    /// <param name="colorTransform">The PDF's <c>/ColorTransform</c> (0 or 1), or null to follow the file's markers.</param>
    /// <param name="maxSamples">The most samples (pixels times components) the image may have.</param>
    /// <param name="maxPixels">The most pixels it may have.</param>
    /// <exception cref="ImageException">The JPEG cannot be decoded.</exception>
    public static JpegImage Decode(byte[] data, int? colorTransform, long maxSamples, long maxPixels = long.MaxValue)
    {
        try
        {
            return new Reader(data, maxSamples, maxPixels).Read(colorTransform);
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            throw new ImageException("JPEG: the image is damaged.", exception);
        }
    }

    private sealed class Reader(byte[] data, long maxSamples, long maxPixels)
    {
        /// <summary>The blocks all scans may decode: a progressive JPEG has about ten scans; thousands are an attack.</summary>
        private long _blockBudget;

        private readonly int[][] _quant = new int[4][];
        private readonly Huffman?[] _dc = new Huffman?[4];
        private readonly Huffman?[] _ac = new Huffman?[4];
        private Component[] _components = [];
        private int _width;
        private int _height;
        private int _maxH = 1;
        private int _maxV = 1;
        private int _mcusPerLine;
        private int _mcusPerColumn;
        private bool _progressive;
        private bool _jfif;
        private int _adobe = -1;
        private int _restartInterval;
        private int _at = 2;

        // The entropy-coded data.
        private int _bits;
        private int _bitCount;
        private bool _hitMarker;
        private int _eobRun;

        public JpegImage Read(int? colorTransform)
        {
            if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            {
                throw new ImageException("JPEG: the data does not start with a JPEG marker.");
            }

            var frame = false;
            while (true)
            {
                var marker = NextMarker();
                if (marker is < 0 or 0xD9)
                {
                    break;
                }

                if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
                {
                    continue;
                }

                var length = _at + 2 <= data.Length ? U16(_at) : 0;
                var start = _at + 2;
                var end = _at + length;
                if (length < 2 || end > data.Length)
                {
                    // A segment past the end: what came before is all there is.
                    break;
                }

                switch (marker)
                {
                    case 0xE0:
                        _jfif |= length >= 7 && data[start] == 'J' && data[start + 1] == 'F' && data[start + 2] == 'I' && data[start + 3] == 'F' && data[start + 4] == 0;
                        break;
                    case 0xEE when length >= 14 && data[start] == 'A' && data[start + 1] == 'd' && data[start + 2] == 'o' && data[start + 3] == 'b' && data[start + 4] == 'e':
                        _adobe = data[start + 11];
                        break;
                    case 0xDB:
                        ReadQuantTables(start, end);
                        break;
                    case 0xC4:
                        ReadHuffmanTables(start, end);
                        break;
                    case 0xDD:
                        _restartInterval = U16(start);
                        break;
                    case 0xC0 or 0xC1 or 0xC2:
                        if (frame)
                        {
                            throw new ImageException("JPEG: the image has more than one frame.");
                        }

                        ReadFrame(start, marker == 0xC2);
                        frame = true;
                        break;
                    case 0xC3 or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF):
                        throw new ImageException("JPEG: lossless, hierarchical and arithmetic-coded JPEG are not decoded.");
                    case 0xDA:
                        if (!frame)
                        {
                            throw new ImageException("JPEG: a scan comes before the frame.");
                        }

                        _at = end;
                        ReadScan(start);
                        continue;
                }

                _at = end;
            }

            if (!frame)
            {
                throw new ImageException("JPEG: the image has no frame.");
            }

            return Output(colorTransform);
        }

        private int U16(int at) => data[at] << 8 | data[at + 1];

        /// <summary>The next marker from <see cref="_at"/> on (fill bytes skipped), or -1 at the end.</summary>
        private int NextMarker()
        {
            while (_at + 1 < data.Length)
            {
                if (data[_at] == 0xFF && data[_at + 1] is not (0x00 or 0xFF))
                {
                    var marker = data[_at + 1];
                    _at += 2;
                    return marker;
                }

                _at++;
            }

            return -1;
        }

        private void ReadQuantTables(int at, int end)
        {
            while (at < end)
            {
                var precision = data[at] >> 4;
                var id = data[at] & 3;
                at++;
                var table = new int[64];
                for (var k = 0; k < 64; k++)
                {
                    table[ZigZag[k]] = precision == 0 ? data[at + k] : U16(at + 2 * k);
                }

                at += precision == 0 ? 64 : 128;
                _quant[id] = table;
            }
        }

        private void ReadHuffmanTables(int at, int end)
        {
            while (at + 17 <= end)
            {
                var kind = data[at] >> 4;
                var id = data[at] & 3;
                var counts = new int[17];
                var total = 0;
                for (var length = 1; length <= 16; length++)
                {
                    counts[length] = data[at + length];
                    total += counts[length];
                }

                at += 17;
                if (total > 256 || at + total > end)
                {
                    throw new ImageException("JPEG: a Huffman table is damaged.");
                }

                var table = new Huffman { Values = data.AsSpan(at, total).ToArray() };
                at += total;

                // Canonical codes: each length's codes follow the last of the shorter ones.
                var code = 0;
                var index = 0;
                for (var length = 1; length <= 16; length++)
                {
                    table.Offset[length] = index - code;
                    for (var count = 0; count < counts[length]; count++)
                    {
                        if (length <= 8)
                        {
                            var shift = 8 - length;
                            for (var fill = 0; fill < 1 << shift; fill++)
                            {
                                table.FastLength[(code << shift) | fill] = (byte)length;
                                table.FastValue[(code << shift) | fill] = table.Values[index];
                            }
                        }

                        code++;
                        index++;
                    }

                    table.MaxCode[length] = counts[length] > 0 ? code - 1 : -1;
                    code <<= 1;
                }

                table.MaxCode[17] = int.MaxValue;
                (kind == 0 ? _dc : _ac)[id] = table;
            }
        }

        private void ReadFrame(int at, bool progressive)
        {
            if (data[at] != 8)
            {
                throw new ImageException("JPEG: only 8-bit JPEG is decoded.");
            }

            _progressive = progressive;
            _height = U16(at + 1);
            _width = U16(at + 3);
            var count = data[at + 5];
            if (_width == 0 || _height == 0 || count is 0 or 2 or > 4)
            {
                throw new ImageException("JPEG: the frame's size or component count is not supported.");
            }

            if ((long)_width * _height * count > maxSamples || (long)_width * _height > maxPixels)
            {
                throw new ImageException("JPEG: the image has more pixels than the limit allows.");
            }

            _components = new Component[count];
            for (var index = 0; index < count; index++)
            {
                var spec = at + 6 + index * 3;
                var component = new Component { Id = data[spec], H = data[spec + 1] >> 4, V = data[spec + 1] & 15, QuantTable = data[spec + 2] & 3 };
                if (component.H is < 1 or > 4 || component.V is < 1 or > 4)
                {
                    throw new ImageException("JPEG: a sampling factor is out of range.");
                }

                _components[index] = component;
            }

            _maxH = _components.Max(component => component.H);
            _maxV = _components.Max(component => component.V);
            _mcusPerLine = (_width + 8 * _maxH - 1) / (8 * _maxH);
            _mcusPerColumn = (_height + 8 * _maxV - 1) / (8 * _maxV);
            foreach (var component in _components)
            {
                component.BlocksPerLine = _mcusPerLine * component.H;
                component.BlocksPerColumn = _mcusPerColumn * component.V;
                component.Coefficients = new short[(long)component.BlocksPerLine * component.BlocksPerColumn * 64];
                _blockBudget += 16L * component.BlocksPerLine * component.BlocksPerColumn;
            }

            _blockBudget += 1_000_000;
        }

        private void ReadScan(int at)
        {
            var count = data[at];
            if (count is < 1 or > 4 || count > _components.Length)
            {
                throw new ImageException("JPEG: a scan has no components or more than the frame.");
            }

            var scan = new Component[count];
            for (var index = 0; index < count; index++)
            {
                var id = data[at + 1 + index * 2];
                var tables = data[at + 2 + index * 2];
                var component = _components.FirstOrDefault(candidate => candidate.Id == id)
                    ?? throw new ImageException("JPEG: a scan names a component the frame does not have.");
                component.DcTable = tables >> 4 & 3;
                component.AcTable = tables & 3;
                scan[index] = component;
            }

            var parameters = at + 1 + count * 2;
            var spectralStart = data[parameters];
            var spectralEnd = Math.Min((int)data[parameters + 1], 63);
            var successiveHigh = data[parameters + 2] >> 4;
            var successiveLow = data[parameters + 2] & 15;
            if (!_progressive)
            {
                (spectralStart, spectralEnd, successiveHigh, successiveLow) = (0, 63, 0, 0);
            }

            foreach (var component in scan)
            {
                component.Predictor = 0;
            }

            _bits = 0;
            _bitCount = 0;
            _hitMarker = false;
            _eobRun = 0;

            // One component alone is coded block by block over its own extent; several are interleaved in MCUs.
            int units;
            int unitsPerLine;
            if (count == 1)
            {
                var component = scan[0];
                unitsPerLine = (int)Math.Ceiling(Math.Ceiling(_width * component.H / (double)_maxH) / 8);
                units = unitsPerLine * (int)Math.Ceiling(Math.Ceiling(_height * component.V / (double)_maxV) / 8);
            }
            else
            {
                unitsPerLine = _mcusPerLine;
                units = _mcusPerLine * _mcusPerColumn;
            }

            _blockBudget -= (long)units * scan.Sum(component => count == 1 ? 1 : component.H * component.V);
            if (_blockBudget < 0)
            {
                throw new ImageException("JPEG: the scans take more work than the limit allows.");
            }

            for (var unit = 0; unit < units; unit++)
            {
                if (_restartInterval > 0 && unit > 0 && unit % _restartInterval == 0)
                {
                    Restart(scan);
                }

                if (count == 1)
                {
                    DecodeBlock(scan[0], unit / unitsPerLine, unit % unitsPerLine, spectralStart, spectralEnd, successiveHigh, successiveLow);
                    continue;
                }

                var row = unit / unitsPerLine;
                var column = unit % unitsPerLine;
                foreach (var component in scan)
                {
                    for (var v = 0; v < component.V; v++)
                    {
                        for (var h = 0; h < component.H; h++)
                        {
                            DecodeBlock(component, row * component.V + v, column * component.H + h, spectralStart, spectralEnd, successiveHigh, successiveLow);
                        }
                    }
                }
            }

            // The scan ends at the next marker.
            while (_at + 1 < data.Length && !(data[_at] == 0xFF && data[_at + 1] is not (0x00 or 0xFF) and not (>= 0xD0 and <= 0xD7)))
            {
                _at++;
            }
        }

        /// <summary>At a restart marker the bits, predictions and end-of-band runs start over.</summary>
        private void Restart(Component[] scan)
        {
            _bits = 0;
            _bitCount = 0;
            _eobRun = 0;
            foreach (var component in scan)
            {
                component.Predictor = 0;
            }

            // Find the RSTn marker; data cut short or damaged goes on without it, as libjpeg resynchronizes.
            _hitMarker = false;
            while (_at + 1 < data.Length)
            {
                if (data[_at] == 0xFF && data[_at + 1] is >= 0xD0 and <= 0xD7)
                {
                    _at += 2;
                    return;
                }

                if (data[_at] == 0xFF && data[_at + 1] is not (0x00 or 0xFF))
                {
                    _hitMarker = true;
                    return;
                }

                _at++;
            }
        }

        private void DecodeBlock(Component component, int blockRow, int blockColumn, int start, int end, int high, int low)
        {
            if (blockRow >= component.BlocksPerColumn || blockColumn >= component.BlocksPerLine)
            {
                return;
            }

            var offset = ((long)blockRow * component.BlocksPerLine + blockColumn) * 64;
            var block = component.Coefficients.AsSpan((int)offset, 64);
            if (!_progressive)
            {
                DecodeBaseline(component, block);
            }
            else if (start == 0)
            {
                // A DC scan (progressive DC scans have no AC part).
                if (high == 0)
                {
                    var size = DcSize(component);
                    component.Predictor += size == 0 ? 0 : Extend(Receive(size), size);
                    block[0] = (short)(component.Predictor << low);
                }
                else if (Bit() == 1)
                {
                    block[0] |= (short)(1 << low);
                }
            }
            else if (high == 0)
            {
                DecodeAcFirst(component, block, start, end, low);
            }
            else
            {
                DecodeAcRefine(component, block, start, end, low);
            }
        }

        private void DecodeBaseline(Component component, Span<short> block)
        {
            var size = DcSize(component);
            component.Predictor += size == 0 ? 0 : Extend(Receive(size), size);
            block[0] = (short)component.Predictor;
            var table = _ac[component.AcTable];
            for (var k = 1; k < 64;)
            {
                var symbol = Decode(table);
                var run = symbol >> 4;
                var bits = symbol & 15;
                if (bits == 0)
                {
                    if (run < 15)
                    {
                        break;
                    }

                    k += 16;
                    continue;
                }

                k += run;
                if (k > 63)
                {
                    break;
                }

                block[ZigZag[k]] = (short)Extend(Receive(bits), bits);
                k++;
            }
        }

        /// <summary>A DC difference's size; beyond 16 bits it is damage and read as no difference.</summary>
        private int DcSize(Component component)
        {
            var size = Decode(_dc[component.DcTable]);
            return size <= 16 ? size : 0;
        }

        private void DecodeAcFirst(Component component, Span<short> block, int start, int end, int low)
        {
            if (_eobRun > 0)
            {
                _eobRun--;
                return;
            }

            var table = _ac[component.AcTable];
            for (var k = start; k <= end;)
            {
                var symbol = Decode(table);
                var run = symbol >> 4;
                var bits = symbol & 15;
                if (bits == 0)
                {
                    if (run < 15)
                    {
                        _eobRun = (1 << run) - 1;
                        if (run > 0)
                        {
                            _eobRun += Receive(run);
                        }

                        break;
                    }

                    k += 16;
                    continue;
                }

                k += run;
                if (k > 63)
                {
                    break;
                }

                block[ZigZag[k]] = (short)(Extend(Receive(bits), bits) * (1 << low));
                k++;
            }
        }

        /// <summary>A refinement scan of AC coefficients (ISO 10918-1, G.1.2.3), as libjpeg's decode_mcu_AC_refine.</summary>
        private void DecodeAcRefine(Component component, Span<short> block, int start, int end, int low)
        {
            var plus = 1 << low;
            var minus = -1 << low;
            var k = start;
            if (_eobRun == 0)
            {
                var table = _ac[component.AcTable];
                for (; k <= end; k++)
                {
                    var symbol = Decode(table);
                    var run = symbol >> 4;
                    var value = symbol & 15;
                    if (value != 0)
                    {
                        value = Bit() == 1 ? plus : minus;
                    }
                    else if (run != 15)
                    {
                        _eobRun = 1 << run;
                        if (run > 0)
                        {
                            _eobRun += Receive(run);
                        }

                        break;
                    }

                    do
                    {
                        var position = ZigZag[k];
                        if (block[position] != 0)
                        {
                            Refine(block, position, plus, minus);
                        }
                        else if (--run < 0)
                        {
                            break;
                        }

                        k++;
                    }
                    while (k <= end);

                    if (value != 0 && k <= 63)
                    {
                        block[ZigZag[k]] = (short)value;
                    }
                }
            }

            if (_eobRun > 0)
            {
                for (; k <= end; k++)
                {
                    var position = ZigZag[k];
                    if (block[position] != 0)
                    {
                        Refine(block, position, plus, minus);
                    }
                }

                _eobRun--;
            }
        }

        private void Refine(Span<short> block, int position, int plus, int minus)
        {
            if (Bit() == 1 && (block[position] & plus) == 0)
            {
                block[position] += (short)(block[position] >= 0 ? plus : minus);
            }
        }

        /// <summary>Fills the bit buffer to at least 16 bits; past a marker it reads zeros, as libjpeg does.</summary>
        private void Fill()
        {
            while (_bitCount <= 24)
            {
                var next = 0;
                if (!_hitMarker && _at < data.Length)
                {
                    if (data[_at] == 0xFF)
                    {
                        var following = _at + 1 < data.Length ? data[_at + 1] : 0xD9;
                        if (following == 0x00)
                        {
                            next = 0xFF;
                            _at += 2;
                        }
                        else if (following == 0xFF)
                        {
                            // Fill bytes before a marker.
                            _at++;
                            continue;
                        }
                        else
                        {
                            _hitMarker = true;
                        }
                    }
                    else
                    {
                        next = data[_at++];
                    }
                }
                else
                {
                    _hitMarker = true;
                }

                _bits |= next << (24 - _bitCount);
                _bitCount += 8;
            }
        }

        private int Bit()
        {
            if (_bitCount < 1)
            {
                Fill();
            }

            var bit = (int)((uint)_bits >> 31);
            _bits <<= 1;
            _bitCount--;
            return bit;
        }

        private int Receive(int count)
        {
            if (count == 0)
            {
                return 0;
            }

            if (_bitCount < count)
            {
                Fill();
            }

            var value = (int)((uint)_bits >> (32 - count));
            _bits <<= count;
            _bitCount -= count;
            return value;
        }

        private static int Extend(int value, int size) => value < 1 << (size - 1) ? value - (1 << size) + 1 : value;

        private int Decode(Huffman? table)
        {
            if (table is null)
            {
                throw new ImageException("JPEG: a scan uses a Huffman table that is not defined.");
            }

            if (_bitCount < 16)
            {
                Fill();
            }

            var peek = (int)((uint)_bits >> 24);
            int length = table.FastLength[peek];
            if (length > 0)
            {
                _bits <<= length;
                _bitCount -= length;
                return table.FastValue[peek];
            }

            // Longer codes bit by bit; a code no table holds (damage) decodes as 0.
            var code = (int)((uint)_bits >> 23);
            length = 9;
            while (length <= 16 && code > table.MaxCode[length])
            {
                length++;
                code = (int)((uint)_bits >> (32 - length));
            }

            _bits <<= Math.Min(length, 16);
            _bitCount -= Math.Min(length, 16);
            if (length > 16)
            {
                return 0;
            }

            var index = table.Offset[length] + code;
            return index >= 0 && index < table.Values.Length ? table.Values[index] : 0;
        }

        private JpegImage Output(int? colorTransform)
        {
            // The planes of each component, cut to its sampled size, then brought to the image size.
            var planes = new byte[_components.Length][];
            for (var index = 0; index < _components.Length; index++)
            {
                var component = _components[index];
                var quant = _quant[component.QuantTable] ?? throw new ImageException("JPEG: a quantization table is not defined.");
                var width = (int)Math.Ceiling(_width * component.H / (double)_maxH);
                var height = (int)Math.Ceiling(_height * component.V / (double)_maxV);
                var plane = Samples(component, quant, width, height);
                planes[index] = Upsample(plane, width, height, _maxH / component.H, _maxV / component.V, _maxH % component.H == 0 && _maxV % component.V == 0, component);
            }

            var count = _components.Length;
            var pixels = _width * _height;
            var samples = new byte[(long)pixels * count];
            var transform = Transform(colorTransform);
            for (var pixel = 0; pixel < pixels; pixel++)
            {
                var at = pixel * count;
                if (count == 1)
                {
                    samples[at] = planes[0][pixel];
                    continue;
                }

                if (!transform)
                {
                    for (var component = 0; component < count; component++)
                    {
                        samples[at + component] = planes[component][pixel];
                    }

                    continue;
                }

                // YCbCr to RGB as libjpeg computes it; YCCK to CMYK takes the complement of that RGB and keeps K.
                int y = planes[0][pixel], cb = planes[1][pixel], cr = planes[2][pixel];
                var red = Clamp(y + RedFromCr[cr]);
                var green = Clamp(y + ((BlueToGreen[cb] + RedToGreen[cr]) >> 16));
                var blue = Clamp(y + BlueFromCb[cb]);
                if (count == 3)
                {
                    (samples[at], samples[at + 1], samples[at + 2]) = (red, green, blue);
                }
                else
                {
                    (samples[at], samples[at + 1], samples[at + 2], samples[at + 3]) = ((byte)(255 - red), (byte)(255 - green), (byte)(255 - blue), planes[3][pixel]);
                }
            }

            return new JpegImage(_width, _height, count, samples);
        }

        /// <summary>Whether the components are YCbCr (or YCCK): the Adobe marker, then the PDF's parameter, then libjpeg's guess.</summary>
        private bool Transform(int? colorTransform)
        {
            if (_components.Length < 3)
            {
                return false;
            }

            if (_adobe >= 0)
            {
                return _adobe != 0;
            }

            if (colorTransform is { } value)
            {
                return value != 0;
            }

            if (_components.Length == 4)
            {
                return false;
            }

            if (_jfif)
            {
                return true;
            }

            return !(_components[0].Id == 'R' && _components[1].Id == 'G' && _components[2].Id == 'B');
        }

        /// <summary>The inverse DCT of each block, the component's samples cut to their sampled size.</summary>
        private static byte[] Samples(Component component, int[] quant, int width, int height)
        {
            var stride = component.BlocksPerLine * 8;
            var plane = new byte[(long)stride * component.BlocksPerColumn * 8];
            var work = new int[64];
            for (var row = 0; row < component.BlocksPerColumn; row++)
            {
                if (row * 8 >= height)
                {
                    break;
                }

                for (var column = 0; column < component.BlocksPerLine; column++)
                {
                    if (column * 8 >= width)
                    {
                        break;
                    }

                    InverseDct(component.Coefficients, (row * component.BlocksPerLine + column) * 64, quant, work, plane, row * 8 * stride + column * 8, stride);
                }
            }

            var cut = new byte[(long)width * height];
            for (var y = 0; y < height; y++)
            {
                Array.Copy(plane, (long)y * stride, cut, (long)y * width, width);
            }

            return cut;
        }

        /// <summary>A sampled component brought to the image size: libjpeg's triangle filter for 2:1, replication otherwise.</summary>
        private byte[] Upsample(byte[] plane, int width, int height, int factorX, int factorY, bool integral, Component component)
        {
            if (factorX == 1 && factorY == 1 && integral)
            {
                return plane;
            }

            // libjpeg smooths only planes more than two samples wide; narrower ones are replicated below.
            var output = new byte[(long)_width * _height];
            if (integral && factorX == 2 && factorY == 1 && width > 2)
            {
                var row = new byte[width * 2];
                for (var y = 0; y < _height; y++)
                {
                    Horizontal(plane.AsSpan(y * width, width), row);
                    Array.Copy(row, 0, output, (long)y * _width, _width);
                }

                return output;
            }

            if (integral && factorX == 2 && factorY == 2 && width > 2)
            {
                var row = new byte[width * 2];
                for (var y = 0; y < _height; y++)
                {
                    var source = y / 2;
                    var near = plane.AsSpan(source * width, width);
                    var neighbour = Math.Clamp(y % 2 == 0 ? source - 1 : source + 1, 0, height - 1);
                    var far = plane.AsSpan(neighbour * width, width);
                    Both(near, far, row);
                    Array.Copy(row, 0, output, (long)y * _width, _width);
                }

                return output;
            }

            if (integral && factorX == 1 && factorY == 2)
            {
                for (var y = 0; y < _height; y++)
                {
                    var source = y / 2;
                    var neighbour = Math.Clamp(y % 2 == 0 ? source - 1 : source + 1, 0, height - 1);
                    var bias = y % 2 == 0 ? 1 : 2;
                    for (var x = 0; x < _width; x++)
                    {
                        output[(long)y * _width + x] = (byte)((plane[source * width + x] * 3 + plane[neighbour * width + x] + bias) >> 2);
                    }
                }

                return output;
            }

            // Other factors: each sample repeated (libjpeg's int_upsample); uneven ones by the nearest sample.
            for (var y = 0; y < _height; y++)
            {
                var source = Math.Min(y * component.V / _maxV, height - 1);
                for (var x = 0; x < _width; x++)
                {
                    output[(long)y * _width + x] = plane[source * width + Math.Min(x * component.H / _maxH, width - 1)];
                }
            }

            return output;
        }

        /// <summary>libjpeg's h2v1_fancy_upsample: each sample makes two, weighted 3:1 toward its neighbours.</summary>
        private static void Horizontal(ReadOnlySpan<byte> input, byte[] output)
        {
            var width = input.Length;
            if (width == 1)
            {
                output[0] = output[1] = input[0];
                return;
            }

            output[0] = input[0];
            output[1] = (byte)((input[0] * 3 + input[1] + 2) >> 2);
            for (var x = 1; x < width - 1; x++)
            {
                var value = input[x] * 3;
                output[2 * x] = (byte)((value + input[x - 1] + 1) >> 2);
                output[2 * x + 1] = (byte)((value + input[x + 1] + 2) >> 2);
            }

            var last = width - 1;
            output[2 * last] = (byte)((input[last] * 3 + input[last - 1] + 1) >> 2);
            output[2 * last + 1] = input[last];
        }

        /// <summary>libjpeg's h2v2_fancy_upsample for one output row: 3:1 down the column, then 3:1 across.</summary>
        private static void Both(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, byte[] output)
        {
            var width = near.Length;
            var sum = near[0] * 3 + far[0];
            if (width == 1)
            {
                output[0] = (byte)((sum * 4 + 8) >> 4);
                output[1] = (byte)((sum * 4 + 7) >> 4);
                return;
            }

            var next = near[1] * 3 + far[1];
            output[0] = (byte)((sum * 4 + 8) >> 4);
            output[1] = (byte)((sum * 3 + next + 7) >> 4);
            var last = sum;
            sum = next;
            for (var x = 1; x < width - 1; x++)
            {
                next = near[x + 1] * 3 + far[x + 1];
                output[2 * x] = (byte)((sum * 3 + last + 8) >> 4);
                output[2 * x + 1] = (byte)((sum * 3 + next + 7) >> 4);
                last = sum;
                sum = next;
            }

            output[2 * (width - 1)] = (byte)((sum * 3 + last + 8) >> 4);
            output[2 * (width - 1) + 1] = (byte)((sum * 4 + 7) >> 4);
        }
    }

    private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    // libjpeg's YCbCr tables (jdcolor.c): 16 fraction bits, rounded once.
    private static readonly int[] RedFromCr = Table(index => (Fix(1.40200) * (index - 128) + (1 << 15)) >> 16);
    private static readonly int[] BlueFromCb = Table(index => (Fix(1.77200) * (index - 128) + (1 << 15)) >> 16);
    private static readonly int[] RedToGreen = Table(index => -Fix(0.71414) * (index - 128));
    private static readonly int[] BlueToGreen = Table(index => -Fix(0.34414) * (index - 128) + (1 << 15));

    private static int Fix(double value) => (int)(value * 65536 + 0.5);

    private static int[] Table(Func<int, int> value) => Enumerable.Range(0, 256).Select(value).ToArray();

    private const int ConstBits = 13;
    private const int Pass1Bits = 2;

    /// <summary>libjpeg's jpeg_idct_islow (jidctint.c): the integer inverse DCT with 13 fraction bits.</summary>
    private static void InverseDct(short[] block, int start, int[] quant, int[] work, byte[] output, int at, int stride)
    {
        for (var column = 0; column < 8; column++)
        {
            int Q(int row) => block[start + row * 8 + column] * quant[row * 8 + column];

            if (block[start + 8 + column] == 0 && block[start + 16 + column] == 0 && block[start + 24 + column] == 0 && block[start + 32 + column] == 0
                && block[start + 40 + column] == 0 && block[start + 48 + column] == 0 && block[start + 56 + column] == 0)
            {
                var dc = Q(0) << Pass1Bits;
                for (var row = 0; row < 8; row++)
                {
                    work[row * 8 + column] = dc;
                }

                continue;
            }

            var (tmp10, tmp11, tmp12, tmp13, tmp0, tmp1, tmp2, tmp3) = Butterfly(Q(0), Q(1), Q(2), Q(3), Q(4), Q(5), Q(6), Q(7));
            const int shift = ConstBits - Pass1Bits;
            work[column] = Descale(tmp10 + tmp3, shift);
            work[56 + column] = Descale(tmp10 - tmp3, shift);
            work[8 + column] = Descale(tmp11 + tmp2, shift);
            work[48 + column] = Descale(tmp11 - tmp2, shift);
            work[16 + column] = Descale(tmp12 + tmp1, shift);
            work[40 + column] = Descale(tmp12 - tmp1, shift);
            work[24 + column] = Descale(tmp13 + tmp0, shift);
            work[32 + column] = Descale(tmp13 - tmp0, shift);
        }

        for (var row = 0; row < 8; row++)
        {
            var w = row * 8;
            var (tmp10, tmp11, tmp12, tmp13, tmp0, tmp1, tmp2, tmp3) = Butterfly(work[w], work[w + 1], work[w + 2], work[w + 3], work[w + 4], work[w + 5], work[w + 6], work[w + 7]);
            const int shift = ConstBits + Pass1Bits + 3;
            var o = at + row * stride;
            output[o] = Sample(Descale(tmp10 + tmp3, shift));
            output[o + 7] = Sample(Descale(tmp10 - tmp3, shift));
            output[o + 1] = Sample(Descale(tmp11 + tmp2, shift));
            output[o + 6] = Sample(Descale(tmp11 - tmp2, shift));
            output[o + 2] = Sample(Descale(tmp12 + tmp1, shift));
            output[o + 5] = Sample(Descale(tmp12 - tmp1, shift));
            output[o + 3] = Sample(Descale(tmp13 + tmp0, shift));
            output[o + 4] = Sample(Descale(tmp13 - tmp0, shift));
        }
    }

    private static (int, int, int, int, int, int, int, int) Butterfly(int in0, int in1, int in2, int in3, int in4, int in5, int in6, int in7)
    {
        // Even part.
        var z1 = (in2 + in6) * 4433;
        var tmp2 = z1 + in6 * -15137;
        var tmp3 = z1 + in2 * 6270;
        var tmp0 = (in0 + in4) << ConstBits;
        var tmp1 = (in0 - in4) << ConstBits;
        var tmp10 = tmp0 + tmp3;
        var tmp13 = tmp0 - tmp3;
        var tmp11 = tmp1 + tmp2;
        var tmp12 = tmp1 - tmp2;

        // Odd part.
        tmp0 = in7;
        tmp1 = in5;
        tmp2 = in3;
        tmp3 = in1;
        z1 = tmp0 + tmp3;
        var z2 = tmp1 + tmp2;
        var z3 = tmp0 + tmp2;
        var z4 = tmp1 + tmp3;
        var z5 = (z3 + z4) * 9633;
        tmp0 *= 2446;
        tmp1 *= 16819;
        tmp2 *= 25172;
        tmp3 *= 12299;
        z1 *= -7373;
        z2 *= -20995;
        z3 = z3 * -16069 + z5;
        z4 = z4 * -3196 + z5;
        tmp0 += z1 + z3;
        tmp1 += z2 + z4;
        tmp2 += z2 + z3;
        tmp3 += z1 + z4;
        return (tmp10, tmp11, tmp12, tmp13, tmp0, tmp1, tmp2, tmp3);
    }

    private static int Descale(int value, int shift) => (value + (1 << (shift - 1))) >> shift;

    private static byte Sample(int value) => (byte)Math.Clamp(value + 128, 0, 255);
}
