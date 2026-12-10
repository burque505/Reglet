using System.Text;

namespace Reglet;

/// <summary>
/// A PDF font as the rasterizer draws it (ADR-0053 phase 7b): how a string splits into codes, the width of each, and
/// the glyph outline a code shows, from the embedded program (TrueType, CFF, Type 1), from an installed font that
/// stands in for one that is not embedded, or from a Type 3 glyph procedure.
/// </summary>
internal sealed class RasterFont
{
    private const int MaxCidMappings = 65_536;

    /// <summary>Real CMaps have a handful of code space ranges; each code is matched against all of them.</summary>
    private const int MaxCodespaceRanges = 256;

    private static readonly string[] Sans = ["Helvetica", "Arial", "Liberation Sans", "Arimo", "Nimbus Sans", "Nimbus Sans L", "DejaVu Sans", "Noto Sans"];
    private static readonly string[] Serif = ["Times", "Times New Roman", "Liberation Serif", "Tinos", "Nimbus Roman", "DejaVu Serif", "Noto Serif"];
    private static readonly string[] Mono = ["Courier", "Courier New", "Liberation Mono", "Cousine", "Nimbus Mono PS", "DejaVu Sans Mono", "Noto Sans Mono"];

    private readonly List<(int Length, uint Low, uint High)> _codespace = [];
    private readonly List<(int Length, uint Low, uint High, int Cid)> _cidRanges = [];
    private readonly Dictionary<long, (RasterPath Outline, Affine Matrix)?> _glyphs = [];
    private (uint Low, uint High, int Cid)[][]? _cidsByLength;
    private (uint Low, uint High)[][]? _codespaceByLength;
    private readonly string?[] _names = new string?[256];
    private Func<int, double?> _widths = _ => null;
    private IPdfFontMetrics? _standard;
    private FontProgram? _program;
    private byte[]? _cidToGid;
    private bool _identityCids = true;
    private TrueTypeProgram? _substitute;
    private TrueTypeFont? _substituteFont;
    private bool _substituteEmbeddable;
    private bool _syntheticItalic;
    private PdfToUnicodeMap? _toUnicode;

    private RasterFont()
    {
    }

    public bool Composite { get; private set; }

    public bool Vertical { get; private set; }

    /// <summary>The vertical origin and advance of a vertical font (<c>/DW2</c>, glyph units).</summary>
    public (double OriginY, double Advance) VerticalMetrics { get; private set; } = (880, -1000);

    /// <summary>A Type 3 font: its glyph procedures, resources and matrix.</summary>
    public PdfDictionary? CharProcs { get; private set; }

    public PdfDictionary? Resources { get; private set; }

    public Affine FontMatrix { get; private set; } = new(0.001, 0, 0, 0.001, 0, 0);

    /// <summary>Why the font's text cannot be drawn, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>Whether a stand-in font lacked a character it was asked for.</summary>
    public bool Missing { get; private set; }

    /// <summary>A note on how the font is drawn (a stand-in for a damaged program), or null.</summary>
    public string? Note { get; private set; }

    public static RasterFont Broken(string problem) => new() { Problem = problem };

    /// <summary>The operators, points and components the font's programs have read: the page's work counts them.</summary>
    public long Effort => (_program?.Effort ?? 0) + (_substitute?.Effort ?? 0);

    public static RasterFont Load(PdfFile file, PdfDictionary font, FontCache cache)
    {
        var result = new RasterFont();
        var decode = cache.Decode;
        var subtype = file.Name(font.Get("Subtype"));
        var baseFont = file.Name(font.Get("BaseFont")) ?? string.Empty;
        var descriptor = file.Dictionary(font.Get("FontDescriptor"));
        if (file.GetStream(font.Get("ToUnicode")) is { } toUnicode)
        {
            result._toUnicode = PdfToUnicodeMap.Parse(Encoding.Latin1.GetString(decode(toUnicode)));
        }

        if (subtype == "Type3")
        {
            result.CharProcs = file.Dictionary(font.Get("CharProcs"));
            result.Resources = file.Dictionary(font.Get("Resources"));
            if (file.Array(font.Get("FontMatrix")) is { Items.Count: 6 } matrix
                && matrix.Items.Select(file.Number).ToArray() is var m && m.All(value => value is { } number && double.IsFinite(number))
                && Math.Abs(m[0]!.Value * m[3]!.Value - m[1]!.Value * m[2]!.Value) > 1e-12)
            {
                result.FontMatrix = new Affine(m[0]!.Value, m[1]!.Value, m[2]!.Value, m[3]!.Value, m[4]!.Value, m[5]!.Value);
            }

            result.ReadEncoding(file, font, symbolic: true, defaultTable: null);
            result._widths = PdfFontDecoder.SimpleWidths(file, font);
            return result;
        }

        if (subtype == "Type0")
        {
            result.Composite = true;
            var descendant = file.Array(font.Get("DescendantFonts")) is { Items.Count: > 0 } descendants ? file.Dictionary(descendants.Items[0]) : null;
            result.ReadCMap(file, font.Get("Encoding"), decode);
            result._widths = PdfFontDecoder.CidWidths(file, font);
            if (descendant is not null)
            {
                descriptor = file.Dictionary(descendant.Get("FontDescriptor"));
                if (file.Array(descendant.Get("DW2")) is { Items.Count: 2 } dw2 && file.Number(dw2.Items[0]) is { } originY && file.Number(dw2.Items[1]) is { } advance
                    && double.IsFinite(originY) && double.IsFinite(advance))
                {
                    result.VerticalMetrics = (originY, advance);
                }

                if (file.GetStream(descendant.Get("CIDToGIDMap")) is { } map)
                {
                    result._cidToGid = decode(map);
                    result._identityCids = false;
                }
            }
        }
        else
        {
            var flags = descriptor is null ? 0 : file.Integer(descriptor.Get("Flags")) ?? 0;
            var symbolic = (flags & 4) != 0 && (flags & 32) == 0;
            result.ReadEncoding(file, font, symbolic, symbolic ? null : FontEncodings.Standard);
            result._widths = PdfFontDecoder.SimpleWidths(file, font);
            var bold = baseFont.Contains("Bold", StringComparison.OrdinalIgnoreCase);
            var italic = baseFont.Contains("Italic", StringComparison.OrdinalIgnoreCase) || baseFont.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
            result._standard = new PdfStandardFontMetrics(PdfStandardFonts.Resolve(baseFont, bold, italic));
        }

        // The embedded program, else an installed font of the same family or class.
        var embedded = false;
        if (descriptor is not null)
        {
            foreach (var key in (string[])["FontFile2", "FontFile3", "FontFile"])
            {
                if (file.GetStream(descriptor.Get(key)) is { } stream)
                {
                    embedded = true;
                    var length1 = (int)Math.Clamp(file.Integer(stream.Dictionary.Get("Length1")) ?? 0, 0, int.MaxValue);
                    result._program = cache.Program(stream, length1);
                    break;
                }
            }
        }

        if (result._program is null)
        {
            result.ChooseStandIn(file, cache, baseFont, descriptor);
            if (result._substitute is null)
            {
                result.Problem = embedded
                    ? "PDF raster: text in an embedded font that cannot be read is left out; no installed font stands in."
                    : "PDF raster: text in a font that is not embedded is left out; no installed font stands in.";
            }
            else if (embedded)
            {
                result.Note = "PDF raster: an embedded font that cannot be read is drawn with an installed font.";
            }
        }

        return result;
    }

    /// <summary>The codes of a string: the code, its CID (composite fonts) and whether word spacing applies.</summary>
    public List<(int Code, int Cid, bool Space)> Codes(byte[] bytes)
    {
        var codes = new List<(int, int, bool)>(bytes.Length);
        if (!Composite)
        {
            foreach (var b in bytes)
            {
                codes.Add((b, b, b == 32));
            }

            return codes;
        }

        for (var at = 0; at < bytes.Length;)
        {
            var (length, code) = NextCode(bytes, at);
            at += length;
            codes.Add(((int)code, Cid(code, length), length == 1 && code == 32));
        }

        return codes;
    }

    /// <summary>The advance of a code in text space (1 = the font size).</summary>
    public double Width(int code, int cid)
    {
        if (CharProcs is not null)
        {
            return (_widths(code) ?? 0) * FontMatrix.A;
        }

        var width = _widths(Composite ? cid : code);
        if (width is null && _standard is not null && CodePoint(code) is { } point)
        {
            width = _standard.GetWidth(point);
        }

        return (width ?? 500) / 1000;
    }

    /// <summary>
    /// The TrueType program XPS text can embed (ADR-0053 phase 8): the PDF's own, or an installed font standing in that
    /// allows embedding (then subset when written); null for other fonts, which XPS draws as outlines.
    /// </summary>
    public XpsFont? Embeddable => _program is TrueTypeProgram program
        ? new XpsFont(program.Data, null, false)
        : _program is null && _substitute is { } substitute && _substituteFont is { } font && _substituteEmbeddable
            ? new XpsFont(font.Data, font, _syntheticItalic)
            : null;

    /// <summary>The glyph of <see cref="Embeddable"/> a code shows, or null when there is none to draw.</summary>
    public int? GlyphIndex(int code, int cid)
    {
        if (_program is TrueTypeProgram program)
        {
            return (Composite ? CompositeGlyph(program, cid) : SimpleGlyph(program, code)) is { } index && index >= 0 && index < program.GlyphCount ? index : null;
        }

        var point = CodePoint(code);
        var stand = point is { } character && _substituteFont is { } font ? font.GetGlyphId(character) : 0;
        if (stand == 0)
        {
            // As when drawn: a character the stand-in lacks is left out and reported.
            Missing |= point is not { } blank || !char.IsWhiteSpace((char)Math.Min(blank, 0xFFFF));
            return null;
        }

        return stand;
    }

    /// <summary>How much a glyph of <see cref="Embeddable"/> is stretched across: a stand-in to the width the PDF gives, as drawn.</summary>
    public double Stretch(int code, int cid, int glyph)
    {
        if (_program is not null || _substitute is not { } substitute || _substituteFont is not { } font)
        {
            return 1;
        }

        var advance = font.GetAdvanceWidth((ushort)glyph) * substitute.Matrix.A;
        var width = Width(code, cid);
        return advance > 0 && width > 0 ? Math.Clamp(width / advance, 0.25, 4) : 1;
    }

    /// <summary>The text a code stands for (ToUnicode, else its glyph name), empty when unknown.</summary>
    public string Text(int code)
    {
        if (_toUnicode is not null && _toUnicode.TryGet(code, out var text))
        {
            return text;
        }

        return CodePoint(code) is { } point && point is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF) ? char.ConvertFromUtf32(point) : string.Empty;
    }

    /// <summary>The glyph name a code has in a simple font (Type 3 procedures are found by it).</summary>
    public string? Name(int code) => code is >= 0 and < 256 ? _names[code] : null;

    /// <summary>The outline of a code and the matrix from its units to text space, or null for nothing to draw.</summary>
    public (RasterPath Outline, Affine Matrix)? Glyph(int code, int cid)
    {
        var key = ((long)code << 32) | (uint)cid;
        if (!_glyphs.TryGetValue(key, out var glyph))
        {
            glyph = FindGlyph(code, cid);
            _glyphs[key] = glyph;
        }

        return glyph;
    }

    private (RasterPath Outline, Affine Matrix)? FindGlyph(int code, int cid)
    {
        if (_program is { } program)
        {
            var glyph = Composite ? CompositeGlyph(program, cid) : SimpleGlyph(program, code);
            return glyph is { } index && program.Outline(index) is { } outline ? (outline, program.MatrixOf(index)) : null;
        }

        if (_substitute is not { } substitute || _substituteFont is not { } font)
        {
            return null;
        }

        // A character the stand-in lacks (or a CID with no known character) is left out and reported.
        var point = CodePoint(code);
        var stand = point is { } character ? font.GetGlyphId(character) : 0;
        if (stand == 0 || substitute.Outline(stand) is not { } shape)
        {
            Missing |= point is not { } blank || !char.IsWhiteSpace((char)Math.Min(blank, 0xFFFF));
            return null;
        }

        // The installed font is stretched to the widths the PDF gives (as poppler does), and slanted for a missing italic.
        var matrix = substitute.Matrix;
        var advance = font.GetAdvanceWidth((ushort)stand) * matrix.A;
        var width = Width(code, cid);
        var stretch = advance > 0 && width > 0 ? Math.Clamp(width / advance, 0.25, 4) : 1;
        matrix = new Affine(stretch, 0, 0, 1, 0, 0).After(matrix);
        if (_syntheticItalic)
        {
            matrix = new Affine(1, 0, 0.2, 1, 0, 0).After(matrix);
        }

        return (shape, matrix);
    }

    private int? CompositeGlyph(FontProgram program, int cid)
    {
        if (program is CffProgram)
        {
            return program.GlyphOfCid(cid);
        }

        if (_identityCids || _cidToGid is null)
        {
            return cid;
        }

        return 2L * cid + 1 < _cidToGid.Length ? (_cidToGid[2 * cid] << 8) | _cidToGid[2 * cid + 1] : 0;
    }

    private int? SimpleGlyph(FontProgram program, int code)
    {
        var name = Name(code);
        if (program is not TrueTypeProgram trueType)
        {
            return (name is null ? null : program.GlyphOfName(name)) ?? program.GlyphOfCode(code) ?? (program is CffProgram ? program.GlyphOfCid(code) : null);
        }

        // ISO 32000-1, 9.6.6.4, with the fallbacks viewers use for symbolic and cmap-less subsets.
        int? glyph = null;
        if (name is not null && CodePointOf(name) is { } point)
        {
            glyph = trueType.Lookup(3, 1, point) ?? trueType.Lookup(3, 10, point);
        }

        if (glyph is null && name is not null && trueType.HasCmap(1, 0) && Array.IndexOf(FontEncodings.MacRoman, name) is >= 0 and var mac)
        {
            glyph = trueType.Lookup(1, 0, mac);
        }

        if (glyph is null && name is not null)
        {
            glyph = trueType.GlyphOfName(name);
        }

        if (glyph is null && trueType.HasCmap(3, 0))
        {
            glyph = trueType.Lookup(3, 0, code) ?? trueType.Lookup(3, 0, 0xF000 + code) ?? trueType.Lookup(3, 0, 0xF100 + code) ?? trueType.Lookup(3, 0, 0xF200 + code);
        }

        glyph ??= trueType.Lookup(1, 0, code) ?? trueType.Lookup(3, 1, code) ?? trueType.Lookup(3, 10, code);
        if (glyph is null && !trueType.HasCmap(3, 0) && !trueType.HasCmap(3, 1) && !trueType.HasCmap(3, 10) && !trueType.HasCmap(1, 0))
        {
            glyph = code;
        }

        return glyph;
    }

    /// <summary>The character a code stands for: from ToUnicode, else from its glyph name.</summary>
    private int? CodePoint(int code)
    {
        if (_toUnicode is not null && _toUnicode.TryGet(code, out var text) && text.Length > 0)
        {
            return FirstCharacter(text) is { } point && point != 0xFFFD ? point : null;
        }

        return Name(code) is { } name ? CodePointOf(name) : null;
    }

    private static int? CodePointOf(string name)
    {
        if (FontEncodings.CodePoints.TryGetValue(name, out var point))
        {
            return point;
        }

        return PdfGlyphNames.ToUnicode(name) is { Length: > 0 } text ? FirstCharacter(text) : null;
    }

    /// <summary>The first character of a text; a lone surrogate (from a damaged map) is none.</summary>
    private static int? FirstCharacter(string text)
        => System.Text.Rune.DecodeFromUtf16(text, out var rune, out _) == System.Buffers.OperationStatus.Done ? rune.Value : null;

    /// <summary>The glyph names of a simple font: a base encoding (or the font's own) with <c>/Differences</c>.</summary>
    private void ReadEncoding(PdfFile file, PdfDictionary font, bool symbolic, string[]? defaultTable)
    {
        var encoding = font.Get("Encoding");
        var baseName = file.Name(encoding) ?? (file.Dictionary(encoding) is { } dictionary ? file.Name(dictionary.Get("BaseEncoding")) : null);
        var table = baseName switch
        {
            "WinAnsiEncoding" => FontEncodings.WinAnsi,
            "MacRomanEncoding" => FontEncodings.MacRoman,
            "StandardEncoding" => FontEncodings.Standard,
            _ => symbolic ? null : defaultTable,
        };

        if (table is not null)
        {
            for (var code = 0; code < 256; code++)
            {
                _names[code] = table[code] == ".notdef" ? null : table[code];
            }
        }

        if (file.Dictionary(encoding) is { } map && file.Array(map.Get("Differences")) is { } differences)
        {
            var code = 0;
            foreach (var item in differences.Items.Take(4096))
            {
                if (file.Integer(item) is { } number)
                {
                    code = (int)Math.Clamp(number, 0, 256);
                }
                else if (file.Name(item) is { } name && code < 256)
                {
                    _names[code++] = name;
                }
            }
        }
    }

    /// <summary>The CMap of a composite font: Identity-H/V, or an embedded CMap's code space and CID mappings.</summary>
    private void ReadCMap(PdfFile file, PdfValue? encoding, Func<PdfStreamValue, byte[]> decode)
    {
        if (file.Name(encoding) is { } name)
        {
            Vertical = name.EndsWith("-V", StringComparison.Ordinal);
            if (name is not ("Identity-H" or "Identity-V"))
            {
                Note = "PDF raster: text in a predefined CMap other than Identity is read as two-byte codes.";
            }

            return;
        }

        if (file.GetStream(encoding) is not { } stream)
        {
            return;
        }

        Vertical = file.Integer(stream.Dictionary.Get("WMode")) == 1;
        var parser = new PdfObjectParser(new PdfLexer(decode(stream)));
        var operands = new List<PdfValue>();
        while (parser.Peek(0).Kind != PdfTokenKind.EndOfFile && _cidRanges.Count < MaxCidMappings)
        {
            if (parser.Peek(0).Kind != PdfTokenKind.Keyword)
            {
                operands.Add(parser.ParseValue());
                if (operands.Count > 3 * MaxCidMappings)
                {
                    break;
                }

                continue;
            }

            switch (parser.Advance().Text)
            {
                case "endcodespacerange":
                    for (var index = 0; index + 1 < operands.Count; index += 2)
                    {
                        if (operands[index] is PdfString { Bytes: { Length: >= 1 and <= 4 } low } && operands[index + 1] is PdfString { Bytes: var high } && high.Length == low.Length
                            && _codespace.Count < MaxCodespaceRanges)
                        {
                            _codespace.Add((low.Length, Number(low), Number(high)));
                        }
                    }

                    break;
                case "endcidrange":
                    for (var index = 0; index + 2 < operands.Count; index += 3)
                    {
                        if (operands[index] is PdfString { Bytes: { Length: >= 1 and <= 4 } low } && operands[index + 1] is PdfString { Bytes: var high }
                            && operands[index + 2] is PdfInteger { Value: >= 0 and < 65_536 } cid)
                        {
                            _cidRanges.Add((low.Length, Number(low), Number(high), (int)cid.Value));
                        }
                    }

                    break;
                case "endcidchar":
                    for (var index = 0; index + 1 < operands.Count; index += 2)
                    {
                        if (operands[index] is PdfString { Bytes: { Length: >= 1 and <= 4 } code } && operands[index + 1] is PdfInteger { Value: >= 0 and < 65_536 } cid)
                        {
                            var value = Number(code);
                            _cidRanges.Add((code.Length, value, value, (int)cid.Value));
                        }
                    }

                    break;
            }

            operands.Clear();
        }
    }

    private static uint Number(byte[] bytes)
    {
        uint value = 0;
        foreach (var b in bytes)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    /// <summary>The next code: the shortest byte sequence that lies in a code space range (two bytes without one).</summary>
    private (int Length, uint Code) NextCode(byte[] bytes, int at)
    {
        if (_codespace.Count == 0)
        {
            return at + 1 < bytes.Length ? (2, (uint)(bytes[at] << 8 | bytes[at + 1])) : (1, bytes[at]);
        }

        // By length, sorted by the first code: a code is in the last range that starts at or before it.
        _codespaceByLength ??= Enumerable.Range(0, 5)
            .Select(size => _codespace.Where(range => range.Length == size).Select(range => (range.Low, range.High)).OrderBy(range => range.Low).ToArray())
            .ToArray();
        uint code = 0;
        for (var length = 1; length <= 4 && at + length <= bytes.Length; length++)
        {
            code = (code << 8) | bytes[at + length - 1];
            var ranges = _codespaceByLength[length];
            var (from, to) = (0, ranges.Length);
            while (from < to)
            {
                var middle = (from + to) / 2;
                if (ranges[middle].Low <= code)
                {
                    from = middle + 1;
                }
                else
                {
                    to = middle;
                }
            }

            if (from > 0 && code <= ranges[from - 1].High)
            {
                return (length, code);
            }
        }

        // Not in any range: as many bytes as the shortest range takes (ISO 32000-1, 9.7.6.3).
        var shortest = Math.Min(Array.FindIndex(_codespaceByLength, ranges => ranges.Length > 0), bytes.Length - at);
        code = 0;
        for (var index = 0; index < shortest; index++)
        {
            code = (code << 8) | bytes[at + index];
        }

        return (shortest, code);
    }

    /// <summary>The CID of a code; CIDs are 16-bit, anything beyond is CID 0.</summary>
    private int Cid(uint code, int length)
    {
        var cid = FindCid(code, length);
        return cid is >= 0 and <= 0xFFFF ? (int)cid : 0;
    }

    private long FindCid(uint code, int length)
    {
        if (_cidRanges.Count == 0)
        {
            return code;
        }

        // By code length, sorted by the first code: the last range that starts at or before the code.
        _cidsByLength ??= Enumerable.Range(0, 5)
            .Select(size => _cidRanges.Where(range => range.Length == size).Select(range => (range.Low, range.High, range.Cid)).OrderBy(range => range.Low).ToArray())
            .ToArray();
        var ranges = _cidsByLength[length];
        var (from, to) = (0, ranges.Length);
        while (from < to)
        {
            var middle = (from + to) / 2;
            if (ranges[middle].Low <= code)
            {
                from = middle + 1;
            }
            else
            {
                to = middle;
            }
        }

        return from > 0 && code <= ranges[from - 1].High ? ranges[from - 1].Cid + (long)(code - ranges[from - 1].Low) : 0;
    }

    /// <summary>An installed font for one that is not embedded: the same family, else one of its class.</summary>
    private void ChooseStandIn(PdfFile file, FontCache cache, string baseFont, PdfDictionary? descriptor)
    {
        var name = baseFont.Length > 7 && baseFont[6] == '+' ? baseFont[7..] : baseFont;
        var family = name.Split('-', ',')[0];
        var flags = descriptor is null ? 0 : file.Integer(descriptor.Get("Flags")) ?? 0;
        var weight = descriptor is null ? null : file.Number(descriptor.Get("FontWeight"));
        var angle = descriptor is null ? null : file.Number(descriptor.Get("ItalicAngle"));
        var bold = name.Contains("Bold", StringComparison.OrdinalIgnoreCase) || name.Contains("Black", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Heavy", StringComparison.OrdinalIgnoreCase) || weight >= 600 || (flags & 0x40000) != 0;
        var italic = name.Contains("Italic", StringComparison.OrdinalIgnoreCase) || name.Contains("Oblique", StringComparison.OrdinalIgnoreCase)
            || angle is < 0 or > 0 || (flags & 64) != 0;

        IEnumerable<string> candidates = [family, Spaced(family)];
        candidates = family.StartsWith("Helvetica", StringComparison.OrdinalIgnoreCase) || family.StartsWith("Arial", StringComparison.OrdinalIgnoreCase)
            ? candidates.Concat(Sans)
            : family.StartsWith("Times", StringComparison.OrdinalIgnoreCase) ? candidates.Concat(Serif)
            : family.StartsWith("Courier", StringComparison.OrdinalIgnoreCase) ? candidates.Concat(Mono)
            : family is "Symbol" ? candidates
            : family is "ZapfDingbats" ? candidates.Append("Zapf Dingbats")
            : (flags & 1) != 0 ? candidates.Concat(Mono)
            : (flags & 2) != 0 ? candidates.Concat(Serif)
            : candidates.Concat(Sans);

        foreach (var candidate in candidates)
        {
            if (candidate.Length > 0 && cache.Fonts.Match(candidate, bold, italic) is { } match
                && cache.StandIn(match.Face) is { } program)
            {
                _substitute = program;
                _substituteFont = match.Face.Font;
                _substituteEmbeddable = match.Face.CanEmbed;
                _syntheticItalic = match.SyntheticItalic;
                return;
            }
        }
    }

    /// <summary>"TimesNewRoman" as "Times New Roman".</summary>
    private static string Spaced(string name)
    {
        var builder = new StringBuilder(name.Length + 4);
        for (var index = 0; index < name.Length; index++)
        {
            if (index > 0 && char.IsUpper(name[index]) && char.IsLower(name[index - 1]))
            {
                builder.Append(' ');
            }

            builder.Append(name[index]);
        }

        return builder.ToString();
    }
}

/// <summary>The font programs of one page, each read once however many fonts share it, and the installed fonts.</summary>
internal sealed class FontCache(FontCollection fonts, Func<PdfStreamValue, byte[]> decode)
{
    private readonly Dictionary<PdfStreamValue, FontProgram?> _programs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FontFace, TrueTypeProgram?> _standIns = new(ReferenceEqualityComparer.Instance);

    public FontCollection Fonts => fonts;

    public byte[] Decode(PdfStreamValue stream) => decode(stream);

    public FontProgram? Program(PdfStreamValue stream, int length1)
    {
        if (!_programs.TryGetValue(stream, out var program))
        {
            program = FontProgram.Open(decode(stream), length1);
            _programs[stream] = program;
        }

        return program;
    }

    public TrueTypeProgram? StandIn(FontFace face)
    {
        if (!_standIns.TryGetValue(face, out var program))
        {
            program = TrueTypeProgram.Load(face.Data) as TrueTypeProgram;
            _standIns[face] = program;
        }

        return program;
    }
}

/// <summary>
/// A TrueType font XPS text embeds: its program's bytes, the installed font it stands in with (subset to the glyphs used when
/// written), and whether italic is simulated.
/// </summary>
internal sealed record XpsFont(byte[] Data, TrueTypeFont? StandIn, bool Italic);
