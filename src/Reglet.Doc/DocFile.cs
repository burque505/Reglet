using System.Buffers.Binary;
using System.Text;

namespace Reglet;

/// <summary>
/// The parts of a Word 97–2003 binary file (MS-DOC) the reader uses: the streams, the FIB's counts and table positions,
/// the piece table with the document's text, and the character and paragraph property pages (FKPs).
/// Every offset and count comes from the file and is checked against the stream it points into.
/// </summary>
internal sealed class DocFile
{
    /// <summary>The FIB's table entries the reader uses (indices into FibRgFcLcb97).</summary>
    internal const int Stshf = 1, PlcffndRef = 2, PlcffndTxt = 3, PlcfandRef = 4, PlcfandTxt = 5, PlcfSed = 6, PlcfHdd = 11,
        PlcfBteChpx = 12, PlcfBtePapx = 13, SttbfFfn = 15, SttbfBkmk = 21, PlcfBkf = 22, PlcfBkl = 23, Dop = 31, Clx = 33,
        GrpXstAtnOwners = 36, SttbfAtnBkmk = 37, PlcSpaMom = 40, PlcSpaHdr = 41, PlcfAtnBkf = 42, PlcfAtnBkl = 43, PlcfendRef = 46,
        PlcfendTxt = 47, DggInfo = 50, SttbfRMark = 51, PlfLst = 73, PlfLfo = 74;

    /// <summary>The isprm of a Prm0 (a piece's single property) to its sprm; 0 where none (MS-DOC 2.2.5.1).</summary>
    private static readonly ushort[] PrmSprms =
    [
        0x0000, 0x0000, 0x0000, 0x0000, 0x2402, 0x2403, 0x0000, 0x2405, 0x2406, 0x2407, 0x0000, 0x0000, 0x260A, 0x0000, 0x240C, 0x0000,
        0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x2416, 0x2417, 0x0000, 0x0000, 0x0000, 0x261B, 0x0000, 0x0000,
        0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x2423, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x242A, 0x0000, 0x0000, 0x0000,
        0x0000, 0x0000, 0x2430, 0x2431, 0x0000, 0x2433, 0x2434, 0x2435, 0x2436, 0x2437, 0x2438, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
        0x0000, 0x0800, 0x0801, 0x0802, 0x0000, 0x0000, 0x0000, 0x0806, 0x0000, 0x0000, 0x0000, 0x080A, 0x0000, 0x2A0C, 0x0858, 0x2859,
        0x0000, 0x0000, 0x0000, 0x2A33, 0x0000, 0x0835, 0x0836, 0x0837, 0x0838, 0x0839, 0x083A, 0x083B, 0x083C, 0x0000, 0x2A3E, 0x0000,
        0x0000, 0x0000, 0x2A42, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x2A48, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
        0x0000, 0x0000, 0x0000, 0x2A53, 0x0854, 0x0855, 0x0856, 0x0000, 0x2640, 0x2441, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
    ];

    private readonly int[] _fcLcb;
    private readonly int[] _pieceCps;
    private readonly Piece[] _pieces;
    private readonly List<byte[]> _prcs = [];
    private readonly Dictionary<int, byte[]> _pages = [];

    private DocFile(byte[] word, byte[] table, byte[]? data, byte[]? summary, int[] ccp, int[] fcLcb)
    {
        Summary = summary;
        Word = word;
        Table = table;
        Data = data;
        Ccp = ccp;
        _fcLcb = fcLcb;
        (_pieceCps, _pieces) = ReadPieceTable();
        Text = ReadText();
    }

    /// <summary>The WordDocument stream: the FIB, the text and the property pages.</summary>
    public byte[] Word { get; }

    /// <summary>The table stream (0Table or 1Table): styles, fonts, PLCs and the piece table.</summary>
    public byte[] Table { get; }

    /// <summary>The Data stream: pictures and large paragraph properties; null when the file has none.</summary>
    public byte[]? Data { get; }

    /// <summary>The summary information property set (title, author and the like); null when the file has none.</summary>
    public byte[]? Summary { get; }

    /// <summary>The character counts of the stories: main text, footnotes, headers, macros, comments, endnotes, text boxes, header text boxes.</summary>
    public int[] Ccp { get; }

    /// <summary>Whether odd and even pages have their own headers (the DOP's fFacingPages).</summary>
    public bool FacingPages => TableSlice(Dop) is { Length: > 0 } dop && (dop[0] & 0x01) != 0;

    /// <summary>The text of every story, one character a CP.</summary>
    public string Text { get; }

    /// <summary>The first CP of a story: 0 main text, 1 footnotes, 2 headers, 4 comments, 5 endnotes.</summary>
    public int StoryStart(int story) => Ccp.Take(story).Sum();

    /// <summary>Reads the streams of a DOC file and refuses what is not a Word 97–2003 document the reader can read.</summary>
    public static DocFile Load(byte[] bytes)
    {
        var word = CompoundFile.Read(bytes, "WordDocument") ?? throw new DocumentValidationException("DOC: the file has no WordDocument stream.");
        if (word.Length < 154 || U16(word, 0) != 0xA5EC)
        {
            throw new DocumentValidationException("DOC: the file is not a Word 97–2003 document.");
        }

        if (U16(word, 2) < 0x00C0)
        {
            throw new DocumentValidationException("DOC: Word 6.0 and Word 95 documents are not read; save them as a newer format.");
        }

        var flags = U16(word, 10);
        if ((flags & 0x0100) != 0)
        {
            throw new DocumentValidationException("DOC: the document is encrypted; encrypted DOC files are not read.");
        }

        var table = CompoundFile.Read(bytes, (flags & 0x0200) != 0 ? "1Table" : "0Table") ?? throw new DocumentValidationException("DOC: the file has no table stream.");

        // FibBase, then the counted arrays: FibRgW97, FibRgLw97 (the CP counts) and FibRgFcLcb (the table positions).
        var at = 32;
        var csw = U16(word, at);
        at += 2 + (csw * 2);
        var cslw = U16(word, at);
        if (cslw < 11 || at + 2 + (cslw * 4) + 2 > word.Length)
        {
            throw new DocumentValidationException("DOC: the file information block is truncated.");
        }

        var ccp = new int[8];
        for (var index = 0; index < 8; index++)
        {
            ccp[index] = Math.Max(0, I32(word, at + 2 + ((3 + index) * 4)));
        }

        at += 2 + (cslw * 4);
        var pairs = U16(word, at);
        at += 2;
        var fcLcb = new int[Math.Min(pairs, (word.Length - at) / 8) * 2];
        for (var index = 0; index < fcLcb.Length; index++)
        {
            fcLcb[index] = I32(word, at + (index * 4));
        }

        return new DocFile(word, table, CompoundFile.Read(bytes, "Data"), CompoundFile.Read(bytes, "\u0005SummaryInformation"), ccp, fcLcb);
    }

    /// <summary>The bytes of a FIB table entry in the table stream; empty when the file has none.</summary>
    public ReadOnlySpan<byte> TableSlice(int entry)
    {
        if ((entry * 2) + 1 >= _fcLcb.Length)
        {
            return [];
        }

        var (fc, lcb) = (_fcLcb[entry * 2], _fcLcb[(entry * 2) + 1]);
        if (lcb <= 0)
        {
            return [];
        }

        if (fc < 0 || (long)fc + lcb > Table.Length)
        {
            throw new DocumentValidationException("DOC: a table of the file lies outside its table stream.");
        }

        return Table.AsSpan(fc, lcb);
    }

    /// <summary>The offset of a FIB table entry in the table stream, for tables whose length the FIB does not give.</summary>
    public int TableOffset(int entry) => (entry * 2) + 1 < _fcLcb.Length ? _fcLcb[entry * 2] : 0;

    /// <summary>The grpprl of a piece's properties (its Prm): a Prc's sprms, or the single sprm of a Prm0.</summary>
    public byte[] PieceSprms(int cp)
    {
        var index = PieceAt(cp);
        if (index < 0)
        {
            return [];
        }

        var prm = _pieces[index].Prm;
        if ((prm & 1) != 0)
        {
            var igrpprl = prm >> 1;
            return igrpprl < _prcs.Count ? _prcs[igrpprl] : [];
        }

        var sprm = PrmSprms[(prm >> 1) & 0x7F];
        return sprm == 0 ? [] : [(byte)sprm, (byte)(sprm >> 8), (byte)(prm >> 8)];
    }

    /// <summary>The stream offset of the character at a CP.</summary>
    public int FcOf(int cp)
    {
        var index = PieceAt(cp);
        if (index < 0)
        {
            return -1;
        }

        var piece = _pieces[index];
        return piece.Fc + ((cp - _pieceCps[index]) * (piece.Compressed ? 1 : 2));
    }

    /// <summary>The character runs of a CP range, each with the grpprl of its CHPX and of its piece.</summary>
    public List<(int Start, int End, byte[] Chpx, byte[] Piece)> CharacterRuns(int start, int end)
    {
        var runs = new List<(int, int, byte[], byte[])>();
        var cp = start;
        while (cp < end)
        {
            var index = PieceAt(cp);
            if (index < 0)
            {
                break;
            }

            var piece = _pieces[index];
            var pieceEnd = Math.Min(end, _pieceCps[index + 1]);
            var width = piece.Compressed ? 1 : 2;
            var prm = PieceSprms(cp);
            while (cp < pieceEnd)
            {
                var fc = piece.Fc + ((cp - _pieceCps[index]) * width);
                var (chpx, runEnd) = ChpxAt(fc);
                var next = runEnd > fc ? Math.Min(pieceEnd, _pieceCps[index] + (int)Math.Min(((long)runEnd - piece.Fc + width - 1) / width, int.MaxValue)) : pieceEnd;
                next = Math.Max(next, cp + 1);
                runs.Add((cp, next, chpx, prm));
                cp = next;
            }
        }

        return runs;
    }

    /// <summary>The style and grpprl of the paragraph whose mark is at a CP, its piece's sprms added.</summary>
    public (int Istd, byte[] Grpprl) Paragraph(int markCp)
    {
        var fc = FcOf(markCp);
        var (istd, papx) = fc < 0 ? (0, []) : PapxAt(fc);
        papx = Huge(papx);
        var prm = PieceSprms(markCp);
        return (istd, prm.Length == 0 ? papx : [.. papx, .. prm]);
    }

    /// <summary>sprmPHugePapx, alone in a PAPX that did not fit its page: the real grpprl is in the Data stream at its offset.</summary>
    private byte[] Huge(byte[] papx)
    {
        if (papx.Length < 6 || U16(papx, 0) != 0x6646)
        {
            return papx;
        }

        var fc = I32(papx, 2);
        if (Data is not { } data || fc < 0 || fc + 2 > data.Length)
        {
            return [];
        }

        var size = U16(data, fc);
        return fc + 2 + size <= data.Length ? data.AsSpan(fc + 2, size).ToArray() : [];
    }

    private (byte[] Grpprl, int End) ChpxAt(int fc)
    {
        if (FkpPage(PlcfBteChpx, fc) is not { } page)
        {
            return ([], -1);
        }

        var count = page[511];
        for (var run = 0; run < count; run++)
        {
            var (from, to) = (I32(page, run * 4), I32(page, (run + 1) * 4));
            if (fc < from || fc >= to)
            {
                continue;
            }

            if (((count + 1) * 4) + run >= 511)
            {
                return ([], -1);
            }

            var offset = page[((count + 1) * 4) + run] * 2;
            if (offset == 0 || offset >= 511)
            {
                return ([], to);
            }

            var length = Math.Min(page[offset], 511 - offset - 1);
            return (page.AsSpan(offset + 1, length).ToArray(), to);
        }

        return ([], -1);
    }

    private (int Istd, byte[] Grpprl) PapxAt(int fc)
    {
        if (FkpPage(PlcfBtePapx, fc) is not { } page)
        {
            return (0, []);
        }

        var count = page[511];
        for (var run = 0; run < count; run++)
        {
            if (fc < I32(page, run * 4) || fc >= I32(page, (run + 1) * 4))
            {
                continue;
            }

            // A page has room for at most 29 paragraphs; a larger count points past it.
            if (((count + 1) * 4) + (run * 13) >= 511)
            {
                return (0, []);
            }

            var offset = page[((count + 1) * 4) + (run * 13)] * 2;
            if (offset == 0 || offset >= 510)
            {
                return (0, []);
            }

            // PapxInFkp: a count of words, or 0 and the count in the next byte (MS-DOC 2.9.175).
            var cb = page[offset];
            var (start, length) = cb != 0 ? (offset + 1, (cb * 2) - 1) : (offset + 2, page[offset + 1] * 2);
            length = Math.Min(length, 511 - start);
            if (length < 2)
            {
                return (0, []);
            }

            return (U16(page, start), page.AsSpan(start + 2, length - 2).ToArray());
        }

        return (0, []);
    }

    /// <summary>The FKP page a bin table (PlcBteChpx or PlcBtePapx) gives for a stream offset.</summary>
    private byte[]? FkpPage(int entry, int fc)
    {
        var plc = TableSlice(entry);
        var count = (plc.Length - 4) / 8;
        if (count <= 0 || fc < I32(plc, 0))
        {
            return null;
        }

        var (low, high) = (0, count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (I32(plc, middle * 4) <= fc)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        var pn = I32(plc, ((count + 1) * 4) + (low * 4)) & 0x3FFFFF;
        if (!_pages.TryGetValue(pn, out var page))
        {
            if ((long)(pn + 1) * 512 > Word.Length)
            {
                throw new DocumentValidationException("DOC: a property page lies outside the document stream.");
            }

            page = Word.AsSpan(pn * 512, 512).ToArray();
            if (page[511] > 101)
            {
                throw new DocumentValidationException("DOC: a property page holds more runs than fit.");
            }

            _pages[pn] = page;
        }

        return page;
    }

    private int PieceAt(int cp)
    {
        var index = Array.BinarySearch(_pieceCps, cp);
        index = index >= 0 ? index : ~index - 1;
        return index >= 0 && index < _pieces.Length ? index : -1;
    }

    private (int[] Cps, Piece[] Pieces) ReadPieceTable()
    {
        // The Clx: property groups (Prc, 0x01) and then the piece table (Pcdt, 0x02).
        var clx = TableSlice(Clx);
        var at = 0;
        while (at < clx.Length && clx[at] == 0x01)
        {
            var size = (short)U16(clx, at + 1);
            if (size < 0 || at + 3 + size > clx.Length)
            {
                throw new DocumentValidationException("DOC: the piece table's properties are truncated.");
            }

            _prcs.Add(clx.Slice(at + 3, size).ToArray());
            at += 3 + size;
        }

        if (at + 5 > clx.Length || clx[at] != 0x02)
        {
            throw new DocumentValidationException("DOC: the file has no piece table.");
        }

        var length = I32(clx, at + 1);
        if (length < 4 || at + 5 + length > clx.Length || (length - 4) % 12 != 0)
        {
            throw new DocumentValidationException("DOC: the piece table is truncated.");
        }

        var plc = clx.Slice(at + 5, length);
        var count = (length - 4) / 12;
        var cps = new int[count + 1];
        for (var index = 0; index <= count; index++)
        {
            cps[index] = I32(plc, index * 4);
            if (cps[index] < 0 || (index > 0 && cps[index] < cps[index - 1]))
            {
                throw new DocumentValidationException("DOC: the piece table's positions are out of order.");
            }
        }

        if (cps[count] > ReaderGuard.MaxTextLength)
        {
            throw new DocumentValidationException($"DOC: the document has more than {ReaderGuard.MaxTextLength} characters.");
        }

        var pieces = new Piece[count];
        for (var index = 0; index < count; index++)
        {
            var descriptor = ((count + 1) * 4) + (index * 8);
            var fc = (uint)I32(plc, descriptor + 2);
            var compressed = (fc & 0x40000000) != 0;
            var offset = (int)(fc & 0x3FFFFFFF);
            pieces[index] = new Piece(compressed ? offset / 2 : offset, compressed, U16(plc, descriptor + 6));
        }

        return (cps, pieces);
    }

    private string ReadText()
    {
        var text = new StringBuilder(_pieceCps[^1]);
        var latin = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        for (var index = 0; index < _pieces.Length; index++)
        {
            var piece = _pieces[index];
            var count = _pieceCps[index + 1] - _pieceCps[index];
            var bytes = (long)count * (piece.Compressed ? 1 : 2);
            if (piece.Fc < 0 || piece.Fc + bytes > Word.Length)
            {
                throw new DocumentValidationException("DOC: a piece of text lies outside the document stream.");
            }

            text.Append(piece.Compressed
                ? latin.GetString(Word, piece.Fc, count)
                : Encoding.Unicode.GetString(Word, piece.Fc, count * 2));
        }

        return text.ToString();
    }

    internal static ushort U16(ReadOnlySpan<byte> data, int offset)
        => offset >= 0 && offset + 2 <= data.Length ? BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]) : throw new DocumentValidationException("DOC: a structure is truncated.");

    internal static int I32(ReadOnlySpan<byte> data, int offset)
        => offset >= 0 && offset + 4 <= data.Length ? BinaryPrimitives.ReadInt32LittleEndian(data[offset..]) : throw new DocumentValidationException("DOC: a structure is truncated.");

    private readonly record struct Piece(int Fc, bool Compressed, int Prm);
}
