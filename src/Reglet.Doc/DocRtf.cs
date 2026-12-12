using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>
/// Translates a DOC file into the RTF Word itself would write for it (ADR-0053 phase 9): the same properties under their
/// RTF names, so that <see cref="RtfReader"/> maps them to the model as it maps Word's RTF. Paragraphs and runs carry
/// their properties fully resolved (style, character style and direct formatting), as Word's RTF does.
/// </summary>
internal sealed class DocRtf
{
    private readonly DocFile _file;
    private readonly DocStyles _styles;
    private readonly CancellationToken _cancellationToken;
    private readonly List<string> _warnings;
    private readonly StringBuilder _rtf = new();
    private readonly List<int> _colors = [];
    private readonly Dictionary<int, int> _colorIndex = [];
    private readonly Dictionary<int, (int Kind, int Index)> _notes = [];
    private readonly List<(int Start, int End)>[] _noteTexts = [[], []];
    private readonly Dictionary<int, int> _comments = [];
    private readonly List<(int Start, int End, string Initials, string Author, string? Range)> _commentTexts = [];
    private readonly Dictionary<int, List<string>> _marksBefore = [];
    private readonly Dictionary<int, (Pap Pap, Chp Chp, byte[] Grpprl)> _paragraphs = [];
    private readonly HashSet<int> _sectionEnds = [];
    private readonly Stack<bool> _fields = new();
    private readonly DocPictures _pictures;
    private bool _groupOpen;
    private int _rowIndex = -1;

    private DocRtf(DocFile file, List<string> warnings, CancellationToken cancellationToken)
    {
        _file = file;
        _styles = new DocStyles(file);
        _warnings = warnings;
        _cancellationToken = cancellationToken;
        _pictures = new DocPictures(file, warnings);
    }

    /// <summary>The RTF of a DOC file, and the warnings about what it leaves out.</summary>
    public static byte[] Translate(DocFile file, List<string> warnings, CancellationToken cancellationToken)
        => new DocRtf(file, warnings, cancellationToken).Write();

    private byte[] Write()
    {
        ReadNotes();
        ReadComments();
        ReadBookmarks();
        var sections = ReadSections();
        var headers = ReadHeaders();

        var start = 0;
        for (var index = 0; index < sections.Count; index++)
        {
            var (end, sep) = sections[index];
            if (index > 0)
            {
                _rtf.Append(@"\sect");
            }

            _rtf.Append(@"\sectd").Append(SectionRtf(sep));
            WriteHeaders(headers, index, sep);
            _rtf.Append('\n');
            WriteRange(start, Math.Min(end, _file.Ccp[0]));
            start = end;
        }

        CloseFields(0);

        var head = new StringBuilder(@"{\rtf1\ansi\ansicpg1252\deff0\uc0");
        if (_file.FacingPages)
        {
            head.Append(@"\facingp");
        }

        head.Append(Fonts()).Append(@"{\colortbl;");
        foreach (var color in _colors)
        {
            head.Append(@"\red").Append(color >> 16).Append(@"\green").Append((color >> 8) & 0xFF).Append(@"\blue").Append(color & 0xFF).Append(';');
        }

        head.Append('}').Append(StyleSheet()).Append(DocLists.WriteRtf(_file)).Append(RevisionTable()).Append(DocMetadata.InfoRtf(_file)).Append('\n');

        // The RTF is ASCII: its parts go straight into the bytes, without a string of the whole.
        var bytes = new byte[head.Length + _rtf.Length + 1];
        var at = Encoding.ASCII.GetBytes(head.ToString(), bytes);
        foreach (var chunk in _rtf.GetChunks())
        {
            at += Encoding.ASCII.GetBytes(chunk.Span, bytes.AsSpan(at));
        }

        bytes[at] = (byte)'}';
        return bytes;
    }

    /// <summary>Writes the paragraphs of a CP range: a section of the main text, a note, a comment or a header.</summary>
    private void WriteRange(int start, int limit)
    {
        // The FIB's counts may claim more text than the piece table holds.
        var end = Math.Min(limit, _file.Text.Length);
        var cp = Math.Max(start, 0);
        while (cp < end)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            CheckSize();

            var mark = cp;
            while (mark < end && !IsMark(mark))
            {
                mark++;
            }

            var (pap, chp, _) = mark < end ? ParagraphAt(mark) : (new Pap(), _styles.Paragraph(0).Chp, []);
            var depth = pap.InTable ? Math.Max(pap.Depth, 1) : 0;
            if (depth >= 1 && !_inRow)
            {
                StartRow(mark, end);
            }
            else if (depth == 0)
            {
                (_rowIndex, _inRow) = (-1, false);
            }

            // As the DOCX reader does: an empty paragraph that only ends a section is no paragraph, and one that only
            // holds a page break is the break.
            if (depth == 0 && mark < end && !_marksBefore.ContainsKey(mark) && !_marksBefore.ContainsKey(cp)
                && ((mark == cp && _file.Text[mark] == '\x0C') || (mark == cp + 1 && _file.Text[cp] == '\x0C' && _file.Text[mark] == '\r')))
            {
                _rtf.Append(mark == cp ? string.Empty : "\\pard\\plain\\page\n");
                cp = mark + 1;
                continue;
            }

            _rtf.Append(@"\pard\plain").Append(ParagraphRtf(pap, depth));
            WriteRuns(cp, Math.Min(mark, end), chp);
            CloseGroup();
            if (mark >= end)
            {
                _rtf.Append(@"\par").Append('\n');
                break;
            }

            WriteMarksAt(mark);
            CloseGroup();
            var character = _file.Text[mark];
            if (character == '\x07' && depth <= 1)
            {
                if (pap.RowEnd)
                {
                    _rtf.Append(@"\row");
                    _inRow = false;
                }
                else
                {
                    _rtf.Append(@"\cell");
                }
            }
            else if (depth >= 2 && pap.InnerRowEnd)
            {
                _rtf.Append(@"{\*\nesttableprops ").Append(Tap.Read(ParagraphAt(mark).Grpprl).WriteRtf(false, false, Color)).Append(@"\nestrow}{\nonesttables\par}");
            }
            else if (depth >= 2 && (pap.InnerCell || character == '\x07'))
            {
                _rtf.Append(@"\nestcell");
            }
            else
            {
                _rtf.Append(@"\par");
            }

            _rtf.Append('\n');
            cp = mark + 1;
        }
    }

    private bool _inRow;

    /// <summary>A row of the outermost table starts: its definition comes from the row's end mark further on.</summary>
    private void StartRow(int from, int end)
    {
        var rowEnd = RowEnd(from, end);
        if (rowEnd < end)
        {
            // The last row of a table takes the table's bottom border: no row of the same table follows its end.
            var next = rowEnd + 1;
            while (next < end && !IsMark(next))
            {
                next++;
            }

            var last = next >= end || ParagraphAt(next).Pap is not { InTable: true } following || Math.Max(following.Depth, 1) != 1;
            _rowIndex++;
            _rtf.Append(Tap.Read(ParagraphAt(rowEnd).Grpprl).WriteRtf(_rowIndex == 0, last, Color)).Append('\n');
            _inRow = true;
            return;
        }

        // A row without its end mark: its cells are read as paragraphs.
        _rowIndex = 0;
        _inRow = true;
    }

    private (int From, int End, int Found) _rowScan = (-1, -1, -1);

    /// <summary>The mark that ends the outermost table row at or after <paramref name="from"/>, or <paramref name="end"/>.</summary>
    /// <remarks>The last scan is kept: table paragraphs without a row end would otherwise each scan to the end again.</remarks>
    private int RowEnd(int from, int end)
    {
        if (_rowScan.End == end && from >= _rowScan.From && from <= _rowScan.Found)
        {
            return _rowScan.Found;
        }

        var found = end;
        for (var mark = from; mark < end; mark++)
        {
            if (IsMark(mark) && ParagraphAt(mark).Pap is { InTable: true, RowEnd: true } pap && Math.Max(pap.Depth, 1) == 1)
            {
                found = mark;
                break;
            }
        }

        _rowScan = (from, end, found);
        return found;
    }

    private void CheckSize()
    {
        if (_rtf.Length > ReaderGuard.MaxDecodedBytes)
        {
            throw new DocumentValidationException("DOC: the document is too large to read.");
        }
    }

    /// <summary>Closes the fields still open above <paramref name="depth"/>: a story's fields end with the story.</summary>
    private void CloseFields(int depth)
    {
        while (_fields.Count > depth)
        {
            CloseGroup();
            _rtf.Append(_fields.Pop() ? @"}{\fldrslt }}" : "}}");
        }
    }

    private bool IsMark(int cp)
    {
        var character = _file.Text[cp];
        return character is '\r' or '\x07' || (character == '\x0C' && _sectionEnds.Contains(cp + 1));
    }

    private (Pap Pap, Chp Chp, byte[] Grpprl) ParagraphAt(int mark)
    {
        if (!_paragraphs.TryGetValue(mark, out var paragraph))
        {
            var (istd, grpprl) = _file.Paragraph(mark);
            var (stylePap, styleChp) = _styles.Paragraph(istd);
            var pap = stylePap.Clone();
            pap.Apply(grpprl);
            pap.Style = _styles.IsParagraph(istd) ? istd : 0;
            paragraph = (pap, styleChp, grpprl);
            _paragraphs[mark] = paragraph;
        }

        return paragraph;
    }

    private void WriteRuns(int start, int end, Chp paragraph)
    {
        if (start >= end)
        {
            WriteMarksAt(start);
            return;
        }

        foreach (var (runStart, runEnd, chpx, piece) in _file.CharacterRuns(start, end))
        {
            var chp = paragraph.Clone();
            chp.Apply(chpx, paragraph, istd => _styles.Character(istd, paragraph));
            if (piece.Length > 0)
            {
                chp.Apply(piece, paragraph, istd => _styles.Character(istd, paragraph));
            }

            var properties = CharacterRtf(chp);
            for (var cp = Math.Max(runStart, start); cp < Math.Min(runEnd, end); cp++)
            {
                WriteMarksAt(cp);
                WriteCharacter(cp, chp, properties);
            }
        }
    }

    private void WriteCharacter(int cp, Chp chp, string properties)
    {
        var character = _file.Text[cp];
        var inInstruction = _fields.Count > 0 && _fields.Peek();
        switch (character)
        {
            case '\x13':
                CloseGroup();
                _rtf.Append(@"{\field{\*\fldinst ");
                _fields.Push(true);
                return;
            case '\x14' when inInstruction:
                CloseGroup();
                _rtf.Append(@"}{\fldrslt ");
                _fields.Pop();
                _fields.Push(false);
                return;
            case '\x15' when _fields.Count > 0:
                CloseGroup();
                _rtf.Append(_fields.Pop() ? @"}{\fldrslt }}" : "}}");
                return;
            case '\x13' or '\x14' or '\x15':
                return;
        }

        // A note or comment holds no other: a damaged file whose story reaches its own reference would repeat it forever.
        if (!_inStory && _notes.TryGetValue(cp, out var note))
        {
            CloseGroup();
            if (character == '\x02' || !chp.Special)
            {
                _rtf.Append('{').Append(properties).Append(character == '\x02' ? @"\chftn" : string.Empty);
                if (character != '\x02')
                {
                    Escape(character, _rtf);
                }

                _rtf.Append('}');
            }

            var (noteStart, noteEnd) = _noteTexts[note.Kind][note.Index];
            _rtf.Append(@"{\footnote").Append(note.Kind == 1 ? @"\ftnalt" : string.Empty).Append(' ');
            WriteStory(noteStart, noteEnd);
            _rtf.Append('}');
            return;
        }

        if (!_inStory && character == '\x05' && chp.Special && _comments.TryGetValue(cp, out var comment))
        {
            CloseGroup();
            var (start, end, initials, author, range) = _commentTexts[comment];
            if (initials.Length > 0)
            {
                _rtf.Append(@"{\*\atnid ").Append(Escaped(initials)).Append('}');
            }

            _rtf.Append(@"{\*\atnauthor ").Append(Escaped(author)).Append(@"}\chatn{\*\annotation");
            if (range is not null)
            {
                _rtf.Append(@"{\*\atnref ").Append(range).Append('}');
            }

            WriteStory(start, end);
            _rtf.Append('}');
            return;
        }

        if (chp.Special && character is '\x01' or '\x08')
        {
            CloseGroup();
            if (!inInstruction && !chp.FieldData)
            {
                _rtf.Append(character == '\x01' ? _pictures.Inline(chp.PictureFc) : _pictures.Floating(cp));
                CheckSize();
            }

            return;
        }

        var control = character switch
        {
            '\t' => @"\tab ",
            '\x0B' => @"\line ",
            '\x0C' => @"\page ",
            '\x0E' => @"\column ",
            '\x1E' => @"\_",
            '\x1F' => @"\-",
            '\xA0' => @"\~",
            _ => null,
        };
        if (control is null && (character < ' ' || (chp.Special && character != '\x28')))
        {
            return;
        }

        if (control is null && chp.Symbol is { } symbol && chp.Special)
        {
            // A symbol (Insert > Symbol) is shown in its own font, not the run's.
            CloseGroup();
            _rtf.Append('{').Append(properties).Append(@"\f").Append(symbol.Font).Append(' ');
            Escape(symbol.Character, _rtf);
            _rtf.Append('}');
            return;
        }

        if (!_groupOpen)
        {
            _rtf.Append('{').Append(properties).Append(' ');
            _groupOpen = true;
            _groupProperties = properties;
        }
        else if (!ReferenceEquals(_groupProperties, properties) && _groupProperties != properties)
        {
            _rtf.Append('}').Append('{').Append(properties).Append(' ');
            _groupProperties = properties;
        }

        if (control is not null)
        {
            _rtf.Append(control);
        }
        else
        {
            Escape(character, _rtf);
        }
    }

    private string? _groupProperties;
    private bool _inStory;

    /// A note's or comment's text, outside the table the reference stands in.
    private void WriteStory(int start, int end)
    {
        var row = (_rowIndex, _inRow);
        var fields = _fields.Count;
        (_rowIndex, _inRow, _inStory) = (-1, false, true);
        try
        {
            WriteRange(start, end);
            CloseFields(fields);
        }
        finally
        {
            (_rowIndex, _inRow, _inStory) = (row._rowIndex, row._inRow, false);
        }
    }

    private void CloseGroup()
    {
        if (_groupOpen)
        {
            _rtf.Append('}');
            _groupOpen = false;
            _groupProperties = null;
        }
    }

    private void WriteMarksAt(int cp)
    {
        if (_marksBefore.TryGetValue(cp, out var marks))
        {
            CloseGroup();
            foreach (var mark in marks)
            {
                _rtf.Append(mark);
            }

            _marksBefore.Remove(cp);
        }
    }

    private string CharacterRtf(Chp chp)
    {
        var rtf = new StringBuilder();
        rtf.Append(@"\f").Append(chp.Font).Append(@"\fs").Append(chp.HalfPoints);
        if (chp.Bold) rtf.Append(@"\b");
        if (chp.Italic) rtf.Append(@"\i");
        if (chp.Strike) rtf.Append(@"\strike");
        if (chp.DoubleStrike) rtf.Append(@"\striked1");
        if (chp.Outline) rtf.Append(@"\outl");
        if (chp.Shadow) rtf.Append(@"\shad");
        if (chp.SmallCaps) rtf.Append(@"\scaps");
        if (chp.Caps) rtf.Append(@"\caps");
        if (chp.Hidden) rtf.Append(@"\v");
        if (chp.Emboss) rtf.Append(@"\embo");
        if (chp.Imprint) rtf.Append(@"\impr");
        rtf.Append(chp.Underline switch
        {
            0 => string.Empty,
            2 => @"\ulw",
            3 => @"\uldb",
            4 => @"\uld",
            7 or 39 or 23 or 55 => @"\uldash",
            11 or 27 or 43 => @"\ulwave",
            _ => @"\ul",
        });
        rtf.Append(chp.Super switch { 1 => @"\super", 2 => @"\sub", _ => string.Empty });
        if (chp.Position != 0)
        {
            rtf.Append(chp.Position > 0 ? @"\up" : @"\dn").Append(Math.Abs(chp.Position));
        }

        if (chp.Spacing != 0)
        {
            rtf.Append(@"\expndtw").Append(chp.Spacing);
        }

        if (chp.Scale != 100)
        {
            rtf.Append(@"\charscalex").Append(chp.Scale);
        }

        if (chp.Color is { } color)
        {
            rtf.Append(@"\cf").Append(Color(color));
        }

        if (chp.Background is { } background)
        {
            rtf.Append(@"\chcbpat").Append(Color(background));
        }

        if (DocColors.FromIco(chp.Highlight) is { } highlight)
        {
            rtf.Append(@"\highlight").Append(Color(highlight));
        }

        if (chp.Inserted)
        {
            rtf.Append(@"\revised\revauth").Append(chp.InsertAuthor).Append(@"\revdttm").Append(chp.InsertDate);
        }

        if (chp.Deleted)
        {
            rtf.Append(@"\deleted\revauthdel").Append(chp.DeleteAuthor).Append(@"\revdttmdel").Append(chp.DeleteDate);
        }

        return rtf.ToString();
    }

    private string ParagraphRtf(Pap pap, int depth)
    {
        var rtf = new StringBuilder();
        rtf.Append(@"\s").Append(pap.Style).Append(pap.Alignment switch { 1 => @"\qc", 2 => @"\qr", 3 or 4 or 5 => @"\qj", _ => @"\ql" });
        rtf.Append(@"\li").Append(pap.Left).Append(@"\ri").Append(pap.Right).Append(@"\fi").Append(pap.FirstLine);
        rtf.Append(@"\sb").Append(pap.Before).Append(@"\sa").Append(pap.After);
        if (pap.Line != 240 || !pap.MultipleLines)
        {
            rtf.Append(@"\sl").Append(pap.Line).Append(@"\slmult").Append(pap.MultipleLines ? 1 : 0);
        }

        if (pap.Keep) rtf.Append(@"\keep");
        if (pap.KeepNext) rtf.Append(@"\keepn");
        if (pap.PageBreakBefore) rtf.Append(@"\pagebb");
        rtf.Append(pap.WidowControl ? @"\widctlpar" : @"\nowidctlpar");
        if (pap.Outline < 9)
        {
            rtf.Append(@"\outlinelevel").Append(pap.Outline);
        }

        if (pap.RightToLeft) rtf.Append(@"\rtlpar");
        (DocBorder? Border, string Word)[] borders = [(pap.Top, @"\brdrt"), (pap.LeftBorder, @"\brdrl"), (pap.Bottom, @"\brdrb"), (pap.RightBorder, @"\brdrr")];
        foreach (var (border, word) in borders)
        {
            if (border is { IsVisible: true } visible)
            {
                rtf.Append(word).Append(Border(visible, Color));
            }
        }

        if (pap.Background is { } background)
        {
            rtf.Append(@"\cbpat").Append(Color(background));
        }

        foreach (var (position, kind, leader) in pap.Tabs)
        {
            rtf.Append(leader switch { 1 => @"\tldot", 2 => @"\tlhyph", 3 or 4 => @"\tlul", _ => string.Empty });
            rtf.Append(kind switch { 1 => @"\tqc", 2 => @"\tqr", 3 => @"\tqdec", _ => string.Empty }).Append(@"\tx").Append(position);
        }

        if (pap.List > 0)
        {
            rtf.Append(@"\ls").Append(pap.List).Append(@"\ilvl").Append(pap.Level);
        }

        if (depth > 0)
        {
            rtf.Append(@"\intbl\itap").Append(depth);
        }

        return rtf.Append(' ').ToString();
    }

    private static string SectionRtf(Sep sep)
    {
        var rtf = new StringBuilder();
        rtf.Append(sep.Break switch { 0 => @"\sbknone", 1 => @"\sbkcol", 3 => @"\sbkeven", 4 => @"\sbkodd", _ => @"\sbkpage" });
        rtf.Append(@"\pgwsxn").Append(sep.Width).Append(@"\pghsxn").Append(sep.Height);
        if (sep.Landscape)
        {
            rtf.Append(@"\lndscpsxn");
        }

        rtf.Append(@"\marglsxn").Append(sep.Left).Append(@"\margrsxn").Append(sep.Right).Append(@"\margtsxn").Append(sep.Top).Append(@"\margbsxn").Append(sep.Bottom);
        rtf.Append(@"\headery").Append(sep.Header).Append(@"\footery").Append(sep.Footer);
        if (sep.Columns > 1)
        {
            rtf.Append(@"\cols").Append(sep.Columns).Append(@"\colsx").Append(sep.ColumnSpace);
        }

        if (sep.TitlePage)
        {
            rtf.Append(@"\titlepg");
        }

        if (sep.RestartPages)
        {
            rtf.Append(@"\pgnrestart\pgnstarts").Append(sep.PageStart);
        }

        if (sep.LineModulus > 0)
        {
            rtf.Append(@"\linemod").Append(sep.LineModulus).Append(@"\linex").Append(sep.LineDistance).Append(@"\linestarts").Append(sep.LineStart);
            rtf.Append(sep.LineRestart switch { 0 => @"\lineppage", 1 => @"\linerestart", _ => @"\linecont" });
        }

        return rtf.ToString();
    }

    /// <summary>A border's line, width (eighths of a point as twips) and colour after a border word.</summary>
    public static string Border(DocBorder border, Func<int?, int> color)
    {
        var rtf = new StringBuilder(border.Type switch { 3 => @"\brdrdb", 6 => @"\brdrdot", 7 or 8 or 9 or 22 => @"\brdrdash", _ => @"\brdrs" });
        rtf.Append(@"\brdrw").Append(Math.Max(border.Eighths * 5 / 2, 1));
        if (border.Color is { } value)
        {
            rtf.Append(@"\brdrcf").Append(color(value));
        }

        return rtf.ToString();
    }

    private int Color(int? color)
    {
        if (color is not { } value)
        {
            return 0;
        }

        if (!_colorIndex.TryGetValue(value, out var index))
        {
            _colors.Add(value);
            index = _colors.Count;
            _colorIndex[value] = index;
        }

        return index;
    }

    /// <summary>A character as RTF: plain ASCII as itself, the rest as \u with no substitute (\uc0).</summary>
    public static void Escape(char character, StringBuilder rtf)
    {
        switch (character)
        {
            case '\\' or '{' or '}':
                rtf.Append('\\').Append(character);
                break;
            case >= ' ' and < '\x7F':
                rtf.Append(character);
                break;
            default:
                rtf.Append(@"\u").Append(((short)character).ToString(CultureInfo.InvariantCulture)).Append(' ');
                break;
        }
    }

    public static string Escaped(string text)
    {
        var rtf = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (character >= ' ')
            {
                Escape(character, rtf);
            }
        }

        return rtf.ToString();
    }

    private string Fonts()
    {
        var rtf = new StringBuilder(@"{\fonttbl");
        var table = _file.TableSlice(DocFile.SttbfFfn);
        if (table.Length >= 4)
        {
            var count = DocFile.U16(table, 0);
            var at = 4;
            for (var index = 0; index < count && at < table.Length; index++)
            {
                var size = table[at] + 1;
                if (at + size > table.Length)
                {
                    break;
                }

                var ffn = table.Slice(at + 1, size - 1);
                var name = string.Empty;
                if (ffn.Length > 39)
                {
                    var characters = ffn[39..];
                    var length = 0;
                    while ((length * 2) + 1 < characters.Length && (characters[length * 2] | characters[(length * 2) + 1]) != 0)
                    {
                        length++;
                    }

                    name = Encoding.Unicode.GetString(characters[..(length * 2)]);
                }

                rtf.Append(@"{\f").Append(index).Append(@"\fnil\fcharset").Append(ffn.Length > 3 ? ffn[3] : 0).Append(' ').Append(Escaped(name.Replace(';', ','))).Append(";}");
                at += size;
            }
        }

        return rtf.Append('}').ToString();
    }

    private string StyleSheet()
    {
        var rtf = new StringBuilder(@"{\stylesheet");
        for (var istd = 0; istd < _styles.Count; istd++)
        {
            if (_styles.IsParagraph(istd) && _styles.Name(istd) is { Length: > 0 } name)
            {
                var pap = _styles.Paragraph(istd).Pap;
                rtf.Append(@"{\s").Append(istd);
                if (pap.Outline < 9)
                {
                    rtf.Append(@"\outlinelevel").Append(pap.Outline);
                }

                rtf.Append(' ').Append(Escaped(name.Replace(';', ','))).Append(";}");
            }
        }

        return rtf.Append('}').ToString();
    }

    private string RevisionTable()
    {
        var authors = DocStrings.Read(_file.TableSlice(DocFile.SttbfRMark));
        if (authors.Count == 0)
        {
            return string.Empty;
        }

        var rtf = new StringBuilder(@"{\*\revtbl");
        foreach (var (author, _) in authors)
        {
            rtf.Append('{').Append(Escaped(author.Replace(';', ','))).Append(";}");
        }

        return rtf.Append('}').ToString();
    }

    private List<(int End, Sep Sep)> ReadSections()
    {
        var sections = new List<(int, Sep)>();
        var plc = _file.TableSlice(DocFile.PlcfSed);
        var count = plc.Length >= 4 ? (plc.Length - 4) / 16 : 0;
        for (var index = 0; index < count; index++)
        {
            var end = DocFile.I32(plc, (index + 1) * 4);
            var fcSepx = DocFile.I32(plc, ((count + 1) * 4) + (index * 12) + 2);
            var sep = new Sep();
            if (fcSepx >= 0 && fcSepx + 2 <= _file.Word.Length)
            {
                var size = (short)DocFile.U16(_file.Word, fcSepx);
                if (size > 0 && fcSepx + 2 + size <= _file.Word.Length)
                {
                    sep.Apply(_file.Word.AsSpan(fcSepx + 2, size).ToArray());
                }
            }

            sections.Add((end, sep));
            _sectionEnds.Add(end);
        }

        if (sections.Count == 0 || sections[^1].Item1 < _file.Ccp[0])
        {
            sections.Add((_file.Ccp[0], sections.Count > 0 ? sections[^1].Item2 : new Sep()));
        }

        return sections;
    }

    private List<(int Start, int End)> ReadHeaders()
    {
        var stories = new List<(int, int)>();
        var plc = _file.TableSlice(DocFile.PlcfHdd);
        var start = _file.StoryStart(2);
        for (var index = 0; index + 1 < plc.Length / 4; index++)
        {
            stories.Add((start + DocFile.I32(plc, index * 4), start + DocFile.I32(plc, (index + 1) * 4)));
        }

        return stories;
    }

    private void WriteHeaders(List<(int Start, int End)> stories, int section, Sep sep)
    {
        string[] words = [@"\headerl", @"\header", @"\footerl", @"\footer", @"\headerf", @"\footerf"];
        for (var kind = 0; kind < 6; kind++)
        {
            var index = 6 + (section * 6) + kind;
            if (index >= stories.Count || (kind < 4 && kind % 2 == 0 && !_file.FacingPages) || (kind >= 4 && !sep.TitlePage))
            {
                continue;
            }

            var (start, end) = stories[index];
            if (end <= start || end > _file.Text.Length)
            {
                continue;
            }

            // Each story ends with an extra guard paragraph mark (LibreOffice reads it the same way); a story of
            // the guard alone is an empty header, while one of length zero inherits the previous section's.
            _rtf.Append('{').Append(words[kind]).Append(' ');
            (_rowIndex, _inRow) = (-1, false);
            var fields = _fields.Count;
            WriteRange(start, end - 1);
            CloseFields(fields);
            _rtf.Append('}');
        }

        (_rowIndex, _inRow) = (-1, false);
    }

    private void ReadNotes()
    {
        (int Ref, int Text, int Story)[] kinds = [(DocFile.PlcffndRef, DocFile.PlcffndTxt, 1), (DocFile.PlcfendRef, DocFile.PlcfendTxt, 5)];
        for (var kind = 0; kind < 2; kind++)
        {
            var references = _file.TableSlice(kinds[kind].Ref);
            var texts = _file.TableSlice(kinds[kind].Text);
            var count = references.Length >= 4 ? (references.Length - 4) / 6 : 0;
            var start = _file.StoryStart(kinds[kind].Story);
            for (var index = 0; index < count && (index + 2) * 4 <= texts.Length; index++)
            {
                _notes.TryAdd(DocFile.I32(references, index * 4), (kind, index));
                _noteTexts[kind].Add(StoryRange(start, texts, index));
            }
        }
    }

    private void ReadComments()
    {
        var references = _file.TableSlice(DocFile.PlcfandRef);
        var texts = _file.TableSlice(DocFile.PlcfandTxt);
        var count = references.Length >= 4 ? (references.Length - 4) / 34 : 0;
        var start = _file.StoryStart(4);
        var authors = new List<string>();
        var owners = _file.TableSlice(DocFile.GrpXstAtnOwners);
        for (var at = 0; at + 2 <= owners.Length;)
        {
            var length = DocFile.U16(owners, at);
            authors.Add(at + 2 + (length * 2) <= owners.Length ? Encoding.Unicode.GetString(owners.Slice(at + 2, length * 2)) : string.Empty);
            at += 2 + (length * 2);
        }

        // The ranges comments mark: annotation bookmarks, each with the tag its comment names.
        var ranges = new Dictionary<int, (int Start, int End)>();
        var tags = DocStrings.Read(_file.TableSlice(DocFile.SttbfAtnBkmk));
        var starts = _file.TableSlice(DocFile.PlcfAtnBkf);
        var ends = _file.TableSlice(DocFile.PlcfAtnBkl);
        var startCount = starts.Length >= 4 ? (starts.Length - 4) / 8 : 0;
        var endCount = ends.Length >= 4 ? (ends.Length - 4) / 4 : 0;
        for (var index = 0; index < startCount && index < tags.Count; index++)
        {
            var end = (short)DocFile.U16(starts, ((startCount + 1) * 4) + (index * 4));
            if (end >= 0 && end < endCount && tags[index].Extra.Length >= 6)
            {
                ranges[DocFile.I32(tags[index].Extra, 2)] = (DocFile.I32(starts, index * 4), DocFile.I32(ends, end * 4));
            }
        }

        for (var index = 0; index < count && (index + 2) * 4 <= texts.Length; index++)
        {
            var atrd = references.Slice(((count + 1) * 4) + (index * 30), 30);
            var initialsLength = Math.Min((int)DocFile.U16(atrd, 0), 9);
            var initials = Encoding.Unicode.GetString(atrd.Slice(2, initialsLength * 2));
            var owner = (short)DocFile.U16(atrd, 20);
            var tag = DocFile.I32(atrd, 26);
            string? range = null;
            if (tag != -1 && ranges.TryGetValue(tag, out var marked))
            {
                range = tag.ToString(CultureInfo.InvariantCulture);
                AddMark(marked.Start, @"{\*\atrfstart " + range + "}");
                AddMark(marked.End, @"{\*\atrfend " + range + "}");
            }

            // shortcut: no comment dates (ATRDPost10 is not parsed); read them when a user misses them.
            _comments.TryAdd(DocFile.I32(references, index * 4), _commentTexts.Count);
            var (from, to) = StoryRange(start, texts, index);
            _commentTexts.Add((from, to, initials, owner >= 0 && owner < authors.Count ? authors[owner] : string.Empty, range));
        }
    }

    /// <summary>A story's text range from its PLC, kept inside the text.</summary>
    private (int Start, int End) StoryRange(int start, ReadOnlySpan<byte> plc, int index)
    {
        var from = Math.Clamp(start + DocFile.I32(plc, index * 4), 0, _file.Text.Length);
        return (from, Math.Clamp(start + DocFile.I32(plc, (index + 1) * 4), from, _file.Text.Length));
    }

    private void ReadBookmarks()
    {
        var names = DocStrings.Read(_file.TableSlice(DocFile.SttbfBkmk));
        var starts = _file.TableSlice(DocFile.PlcfBkf);
        var ends = _file.TableSlice(DocFile.PlcfBkl);
        var startCount = starts.Length >= 4 ? (starts.Length - 4) / 8 : 0;
        var endCount = ends.Length >= 4 ? (ends.Length - 4) / 4 : 0;
        for (var index = 0; index < startCount && index < names.Count; index++)
        {
            var name = Escaped(names[index].Text);
            var end = (short)DocFile.U16(starts, ((startCount + 1) * 4) + (index * 4));
            AddMark(DocFile.I32(starts, index * 4), @"{\*\bkmkstart " + name + "}");
            if (end >= 0 && end < endCount)
            {
                AddMark(DocFile.I32(ends, end * 4), @"{\*\bkmkend " + name + "}");
            }
        }
    }

    private void AddMark(int cp, string rtf)
    {
        if (!_marksBefore.TryGetValue(cp, out var marks))
        {
            marks = [];
            _marksBefore[cp] = marks;
        }

        marks.Add(rtf);
    }
}

/// <summary>String tables (STTB): Unicode (marked by 0xFFFF) or single-byte strings, each with its extra data.</summary>
internal static class DocStrings
{
    public static List<(string Text, byte[] Extra)> Read(ReadOnlySpan<byte> sttb)
    {
        var strings = new List<(string, byte[])>();
        if (sttb.Length < 4)
        {
            return strings;
        }

        var wide = DocFile.U16(sttb, 0) == 0xFFFF;
        var at = wide ? 2 : 0;
        var count = DocFile.U16(sttb, at);
        var extra = DocFile.U16(sttb, at + 2);
        at += 4;
        for (var index = 0; index < count && at < sttb.Length; index++)
        {
            int length;
            string text;
            if (wide)
            {
                if (at + 2 > sttb.Length)
                {
                    break;
                }

                length = DocFile.U16(sttb, at);
                if (at + 2 + (length * 2) > sttb.Length)
                {
                    break;
                }

                text = Encoding.Unicode.GetString(sttb.Slice(at + 2, length * 2));
                at += 2 + (length * 2);
            }
            else
            {
                length = sttb[at];
                if (at + 1 + length > sttb.Length)
                {
                    break;
                }

                text = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(sttb.Slice(at + 1, length));
                at += 1 + length;
            }

            var data = at + extra <= sttb.Length ? sttb.Slice(at, extra).ToArray() : [];
            at += extra;
            strings.Add((text, data));
        }

        return strings;
    }
}
