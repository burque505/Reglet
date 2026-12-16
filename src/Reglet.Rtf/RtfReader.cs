using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>
/// The RTF reader: a tokenizer over the bytes and an interpreter with a stack of group states, as the specification
/// describes it. Text flows into the current context (body, note, header or footer) and becomes runs, paragraphs, list
/// items and table cells; the header tables (fonts, colours, styles, lists, revision authors) are read on the way.
/// </summary>
internal sealed class RtfReader
{
    private const int MaxGroupDepth = 1024;
    private const int MaxTableDepth = 64;
    private const int MaxTabStops = 64;
    private const int MaxCellsPerRow = 1000;
    private const int RtfDefaultSize = 24;

    private readonly byte[] _data;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _collecting;
    private readonly Dictionary<string, AnnotationBuilder> _annotations;
    private readonly List<ReadWarning> _warnings = [];
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private readonly Stack<State> _stack = new();
    private State _state;
    private int _pos;
    private int _skip;

    // Undecoded bytes of the text and the code page they are in.
    private byte[] _pending = new byte[256];
    private int _pendingLength;
    private int _pendingCodePage;
    private readonly Dictionary<int, Encoding> _encodings = [];

    // Header tables.
    private readonly Dictionary<int, (string Name, int CodePage)> _fonts = [];
    private int _fontId;
    private int _fontCodePage;
    private readonly List<Color?> _colors = [];
    private int _red;
    private int _green;
    private int _blue;
    private bool _colorSet;
    private readonly Dictionary<int, (string Name, int Outline)> _styles = [];
    // The formatting a paragraph style of the style sheet gives (Word writes each style's whole formatting there).
    private readonly Dictionary<int, (ParaFormat Para, CharFormat Char)> _styleFormats = [];
    private int _styleNumber;
    private bool _styleIsParagraph;
    private readonly Dictionary<int, ListEntry> _lists = [];
    private readonly Dictionary<int, int> _overrides = [];
    private ListEntry? _list;
    private LevelEntry? _level;
    private int _overrideList;
    private int _overrideNumber;
    private readonly Dictionary<string, NumberingDefinition> _definitions = new(StringComparer.Ordinal);
    private readonly List<string> _authors = [];
    private int _codePage = 1252;
    private int _defaultFont = -1;
    private int _defaultSize = RtfDefaultSize;
    private int _language;
    private bool _facing;
    private bool _htmlAutoSpacing;

    // Document properties.
    private readonly Dictionary<string, string> _info = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _properties = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _variables = new(StringComparer.Ordinal);
    private string? _propertyName;
    private readonly int[] _time = new int[5];
    private DateTimeOffset? _created;

    // Sections.
    private PageSetup _document = PageSetup.Default;
    private PageSetup _section = PageSetup.Default;
    private readonly List<Section> _sections = [];
    private readonly Dictionary<string, HeaderFooter?> _bands = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeaderFooter?> _inherited = new(StringComparer.Ordinal);
    private Context _body = new(ContextKind.Body);

    // A table of contents whose field closed inside its last entry: the entry's paragraph ends it (context, paragraphs
    // including that one, field code).
    private (Context Context, int Paragraphs, string Instruction)? _openContents;

    // Tables: the row being defined and the last definition of each depth.
    private RowDefinition? _row;
    private CellDefinition _cell = new();
    private (BorderTarget Target, Border Border)? _border;
    private TabStopAlignment _tabAlignment;
    private TabStopLeader _tabLeader;

    // Older lists (\pn), for the paragraph until the next \pard.
    private OldList _oldList;

    // Comments, tracked changes and counters.
    private string? _annotationInitials;
    private string? _annotationAuthor;
    private readonly Dictionary<string, int> _commentIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rangeStarts = new(StringComparer.Ordinal);
    private int _nextComment = 1;
    private int _nextRevision = 1;
    private long _textLength;
    private int _blocks;
    private long _cells;
    private long _mediaBytes;
    private readonly ReaderGuard.MediaBudget _media = new();

    private RtfReader(byte[] data, CancellationToken cancellationToken, Dictionary<string, AnnotationBuilder>? annotations)
    {
        _data = data;
        _cancellationToken = cancellationToken;
        _collecting = annotations is null;
        _annotations = annotations ?? new Dictionary<string, AnnotationBuilder>(StringComparer.Ordinal);
        _state = new State { Context = _body };
    }

    internal static ReadResult Read(byte[] data, CancellationToken cancellationToken)
    {
        var start = 0;
        while (start < data.Length && data[start] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
        {
            start++;
        }

        if (data.Length - start < 5 || Encoding.ASCII.GetString(data, start, 5) != "{\\rtf")
        {
            throw new DocumentValidationException("RTF: the file does not start with {\\rtf.", "input");
        }

        // A comment's author and text follow the range it marks: a first pass collects them when there are ranges.
        Dictionary<string, AnnotationBuilder> annotations = new(StringComparer.Ordinal);
        if (data.AsSpan().IndexOf("atrfstart"u8) >= 0)
        {
            var first = new RtfReader(data, cancellationToken, null);
            first.Parse();
            annotations = first._annotations;
        }

        return new RtfReader(data, cancellationToken, annotations).Parse();
    }

    // ---- tokenizer ----

    private ReadResult Parse()
    {
        var steps = 0;
        while (_pos < _data.Length)
        {
            if ((++steps & 4095) == 0)
            {
                _cancellationToken.ThrowIfCancellationRequested();
            }

            switch (_data[_pos])
            {
                case (byte)'{':
                    _pos++;
                    GroupStart();
                    break;
                case (byte)'}':
                    _pos++;
                    GroupEnd();
                    break;
                case (byte)'\\':
                    Control();
                    break;
                case (byte)'\r' or (byte)'\n':
                    _pos++;
                    break;
                default:
                    var start = _pos;
                    while (_pos < _data.Length && _data[_pos] is not ((byte)'{' or (byte)'}' or (byte)'\\' or (byte)'\r' or (byte)'\n'))
                    {
                        _pos++;
                    }

                    PlainBytes(start, _pos);
                    break;
            }
        }

        FlushBytes();
        while (_stack.Count > 0)
        {
            GroupEnd();
        }

        return Finish();
    }

    private void Control()
    {
        _pos++;
        if (_pos >= _data.Length)
        {
            return;
        }

        var first = _data[_pos];
        if (!IsLetter(first))
        {
            _pos++;
            Symbol((char)first);
            return;
        }

        var start = _pos;
        while (_pos < _data.Length && IsLetter(_data[_pos]) && _pos - start < 32)
        {
            _pos++;
        }

        var word = Encoding.ASCII.GetString(_data, start, _pos - start);
        while (_pos < _data.Length && IsLetter(_data[_pos]))
        {
            _pos++;
        }

        int? parameter = null;
        var negative = _pos < _data.Length && _data[_pos] == '-' && _pos + 1 < _data.Length && IsDigit(_data[_pos + 1]);
        if (negative)
        {
            _pos++;
        }

        if (_pos < _data.Length && IsDigit(_data[_pos]))
        {
            long value = 0;
            while (_pos < _data.Length && IsDigit(_data[_pos]))
            {
                value = Math.Min(value * 10 + (_data[_pos] - '0'), int.MaxValue);
                _pos++;
            }

            parameter = (int)(negative ? -value : value);
        }

        if (_pos < _data.Length && _data[_pos] == ' ')
        {
            _pos++;
        }

        if (word == "bin")
        {
            // Binary data: the parameter counts the bytes that follow.
            var length = Math.Clamp(parameter ?? 0, 0, _data.Length - _pos);
            if (_skip == 0 && _state.Destination == Destination.Picture && _state.Picture is { } picture)
            {
                picture.Data.Write(_data, _pos, length);
            }

            _pos += length;
            return;
        }

        if (_skip > 0)
        {
            _skip--;
            return;
        }

        FlushBytes();
        Word(word, parameter);
    }

    private void Symbol(char symbol)
    {
        if (symbol == '\'')
        {
            var value = _pos + 1 < _data.Length && Hex(_data[_pos]) is >= 0 and var high && Hex(_data[_pos + 1]) is >= 0 and var low
                ? (high << 4) | low
                : -1;
            if (value >= 0)
            {
                _pos += 2;
            }

            if (_skip > 0)
            {
                _skip--;
                return;
            }

            if (value >= 0)
            {
                AddByte((byte)value);
            }

            return;
        }

        if (_skip > 0)
        {
            _skip--;
            return;
        }

        switch (symbol)
        {
            case '\\' or '{' or '}':
                AddByte((byte)symbol);
                break;
            case '*':
                _state.Starred = true;
                break;
            case '~':
                Text(" ");
                break;
            case '-':
                Text("­");
                break;
            case '_':
                Text("‑");
                break;
            case '\r' or '\n':
                FlushBytes();
                Word("par", null);
                break;
            case '\t':
                Text("\t");
                break;
        }
    }

    private void PlainBytes(int start, int end)
    {
        if (_skip > 0)
        {
            var skipped = Math.Min(_skip, end - start);
            _skip -= skipped;
            start += skipped;
        }

        if (_state.Destination == Destination.Picture)
        {
            _state.Picture?.AddHex(_data.AsSpan(start, end - start));
            return;
        }

        for (var i = start; i < end; i++)
        {
            AddByte(_data[i]);
        }
    }

    private void AddByte(byte value)
    {
        if (_state.Destination is Destination.Skip || _state.IgnoreText)
        {
            return;
        }

        if (_state.Destination == Destination.Picture)
        {
            _state.Picture?.AddHex([value]);
            return;
        }

        var codePage = CodePage();
        if (_pendingLength > 0 && codePage != _pendingCodePage)
        {
            FlushBytes();
        }

        if (_pendingLength == _pending.Length)
        {
            Array.Resize(ref _pending, _pending.Length * 2);
        }

        _pendingCodePage = codePage;
        _pending[_pendingLength++] = value;
    }

    private void FlushBytes()
    {
        if (_pendingLength == 0)
        {
            return;
        }

        var text = EncodingFor(_pendingCodePage).GetString(_pending, 0, _pendingLength);
        _pendingLength = 0;
        Text(text);
    }

    private int CodePage()
    {
        if (_state.Destination == Destination.FontTable)
        {
            return _fontCodePage == 0 ? _codePage : _fontCodePage;
        }

        var font = _state.Char.Font < 0 ? _defaultFont : _state.Char.Font;
        return _fonts.TryGetValue(font, out var entry) && entry.CodePage != 0 ? entry.CodePage : _codePage;
    }

    private Encoding EncodingFor(int codePage)
    {
        if (_encodings.TryGetValue(codePage, out var encoding))
        {
            return encoding;
        }

        encoding = codePage switch
        {
            65001 => Encoding.UTF8,
            1200 => Encoding.Unicode,
            _ => CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? Fallback(codePage),
        };
        _encodings[codePage] = encoding;
        return encoding;
    }

    private Encoding Fallback(int codePage)
    {
        Warn($"RTF: code page {codePage} is not known; its text is read as Windows-1252.");
        return CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
    }

    private static bool IsLetter(byte value) => value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z';

    private static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';

    private static int Hex(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        _ => -1,
    };

    // ---- groups ----

    private void GroupStart()
    {
        FlushBytes();
        _skip = 0;
        if (_stack.Count >= MaxGroupDepth)
        {
            throw new DocumentValidationException("RTF: the groups are nested too deeply.", "input");
        }

        var parent = _state;
        _stack.Push(parent);
        _state = parent.Clone();

        // An entry of a table in the header is a group of its own.
        switch (parent.Destination)
        {
            // A group inside an entry (\panose, \falt, \keycode) is not an entry of its own.
            case Destination.FontTable or Destination.StyleSheet when parent.Entry:
                break;
            case Destination.FontTable:
                _state.Text = new StringBuilder();
                _state.Opened = true;
                _state.Entry = true;
                _fontCodePage = 0;
                break;
            case Destination.StyleSheet:
                _state.Text = new StringBuilder();
                _state.Opened = true;
                _state.Entry = true;
                _styleNumber = 0;
                _styleIsParagraph = true;
                break;
            case Destination.Parts:
                _state.Destination = Destination.Part;
                _state.Text = new StringBuilder();
                _state.Opened = true;
                break;
        }
    }

    private void GroupEnd()
    {
        FlushBytes();
        _skip = 0;
        if (_stack.Count == 0)
        {
            return;
        }

        var closing = _state;
        if (closing.OpenedContext is { } context && (context.Run.Length > 0 || context.Inlines.Count > 0))
        {
            // The last paragraph of a note or band often has no \par.
            EndParagraph();
        }

        _state = _stack.Pop();
        if (closing.Opened)
        {
            Close(closing);
        }
    }

    private void Close(State closing)
    {
        if (closing.OpenedContext is { } context)
        {
            CloseContext(closing, context);
            return;
        }

        if (closing.Field is { } field && closing.Destination == Destination.FieldGroup)
        {
            FinishField(field);
            return;
        }

        var text = closing.Text?.ToString() ?? string.Empty;
        switch (closing.Destination)
        {
            case Destination.FontTable when text.Trim().Length > 0:
                AddFont(text);
                break;
            case Destination.StyleSheet when closing.Text is not null:
                var name = text.Split(';')[0].Trim();
                if (_styleIsParagraph && name.Length > 0)
                {
                    _styles[_styleNumber] = (name, closing.Para.Outline);
                    _styleFormats[_styleNumber] = (closing.Para, closing.Char);
                }

                break;
            case Destination.InfoText:
                _info[closing.Key!] = text.Trim();
                break;
            case Destination.CreationTime:
                _created = Date(_time[0], _time[1], _time[2], _time[3], _time[4]);
                break;
            case Destination.PropertyName:
                _propertyName = text.Trim();
                break;
            case Destination.PropertyValue:
                if (!string.IsNullOrEmpty(_propertyName))
                {
                    _properties[_propertyName] = text;
                }

                break;
            case Destination.Part:
                _state.Parts?.Add(text);
                break;
            case Destination.Parts when closing.Key == "docvar" && closing.Parts is [var variable, var value, ..]:
                _variables[variable.Trim()] = value;
                break;
            case Destination.Parts when closing.Key == "revtbl":
                _authors.AddRange(closing.Parts!.Select(author => author.TrimEnd(';').Trim()));
                break;
            case Destination.ListLevel when _list is not null && _level is not null:
                _level.Bold = closing.Char.Bold;
                _level.Color = closing.Char.Color;
                _level.Font = closing.Char.Font;
                _list.Levels.Add(_level);
                _level = null;
                break;
            case Destination.LevelText when _level is not null:
                _level.Text = text;
                break;
            case Destination.List when _list is not null:
                _lists[_list.Id] = _list;
                _list = null;
                break;
            case Destination.ListOverride:
                _overrides[_overrideNumber] = _overrideList;
                break;
            case Destination.DefaultCharacter:
                if (closing.Char.Size > 0)
                {
                    _defaultSize = closing.Char.Size;
                }

                if (closing.Char.Font >= 0)
                {
                    _defaultFont = closing.Char.Font;
                }

                break;
            case Destination.Picture when closing.Picture is { } picture:
                AddPicture(picture);
                break;
            case Destination.BookmarkStart:
                AddBookmark(text.Trim(), end: false);
                break;
            case Destination.BookmarkEnd:
                AddBookmark(text.Trim(), end: true);
                break;
            case Destination.IndexEntry when text.Trim().Length > 0:
                var parts = text.Split(':', 2);
                try
                {
                    Inline(new IndexEntry(parts[0], parts.Length > 1 ? parts[1] : null));
                }
                catch (ArgumentException)
                {
                    Warn("RTF: an index entry the model cannot hold is left out.");
                }

                break;
            case Destination.AnnotationId:
                _annotationInitials = text.Trim();
                break;
            case Destination.AnnotationAuthor:
                _annotationAuthor = text.Trim();
                break;
            case Destination.AnnotationReference when closing.Annotation is { } reference:
                reference.Reference = text.Trim();
                break;
            case Destination.AnnotationDate when closing.Annotation is { } dated:
                dated.Date = long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dttm) ? Dttm(dttm) : null;
                break;
            case Destination.Annotation when closing.Annotation is { } annotation:
                FinishAnnotation(annotation);
                break;
            case Destination.RangeStart:
                CommentStart(text.Trim());
                break;
            case Destination.RangeEnd:
                if (_commentIds.TryGetValue(text.Trim(), out var id))
                {
                    Inline(new CommentEnd(id));
                }

                break;
        }
    }

    // ---- control words ----

    private void Word(string word, int? parameter)
    {
        var value = parameter ?? 0;
        var on = parameter is not 0;
        if (_state.Starred)
        {
            _state.Starred = false;
            if (!StarredDestinations.Contains(word))
            {
                _state.Destination = Destination.Skip;
                return;
            }
        }

        if (_state.Destination == Destination.Skip)
        {
            return;
        }

        if (Destinations(word))
        {
            return;
        }

        if (_state.Destination == Destination.CreationTime)
        {
            switch (word)
            {
                case "yr": _time[0] = value; return;
                case "mo": _time[1] = value; return;
                case "dy": _time[2] = value; return;
                case "hr": _time[3] = value; return;
                case "min": _time[4] = value; return;
            }
        }

        if (_state.Destination == Destination.ListOverride && word == "ls")
        {
            _overrideNumber = value;
            return;
        }

        // A list level's indents and Word 6's numbering (\levelold: with a \levelindent the text starts at the
        // paragraph's indent as after a tab, with none it follows the number after \levelspace).
        if (_state.Destination == Destination.ListLevel && _level is not null)
        {
            switch (word)
            {
                case "li" or "lin": _level.Left = value; return;
                case "fi": _level.First = value; return;
                case "levelold": _level.Old = on; return;
                case "levelindent": _level.OldIndent = value; return;
                case "levelspace": _level.OldSpace = value; return;
            }
        }

        if (word is "up" or "dn" && parameter is null)
        {
            value = 6;
        }

        if (Picture(word, value) || HeaderWord(word, value) || CharacterWord(word, value, on) || ParagraphWord(word, value) || TableWord(word, value) || SectionWord(word, value))
        {
            return;
        }

        switch (word)
        {
            case "par":
                if (_state.Destination == Destination.Annotation)
                {
                    _state.Annotation?.Paragraphs.Add(new StringBuilder());
                }
                else if (_state.Destination == Destination.Body)
                {
                    EndParagraph();
                }

                break;
            case "sect":
                if (_state.Destination == Destination.Body && _state.Context == _body)
                {
                    EndSection();
                }

                break;
            case "page":
                Break(new PageBreak());
                break;
            case "column":
                Break(new ColumnBreak());
                break;
            case "cell":
                EndCell(nested: false);
                break;
            case "nestcell":
                EndCell(nested: true);
                break;
            case "row":
                EndRow(nested: false);
                break;
            case "nestrow":
                EndRow(nested: true);
                break;
            case "u":
                Text(((char)(ushort)(short)Math.Clamp(value, short.MinValue, ushort.MaxValue)).ToString());
                _skip = _state.Uc;
                break;
            case "uc":
                _state.Uc = Math.Clamp(value, 0, 16);
                break;
            case "tab":
                Text("\t");
                break;
            case "line":
                // In a field code a line break is the line separator the writer turned into \line.
                Text(_state.Destination == Destination.FieldInstruction ? "\u2028" : "\n");
                break;
            case "emdash": Text("—"); break;
            case "endash": Text("–"); break;
            case "bullet": Text("•"); break;
            case "lquote": Text("‘"); break;
            case "rquote": Text("’"); break;
            case "ldblquote": Text("“"); break;
            case "rdblquote": Text("”"); break;
            case "emspace": Text(" "); break;
            case "enspace": Text(" "); break;
            case "qmspace": Text(" "); break;
            case "zwj": Text("‍"); break;
            case "zwnj": Text("‌"); break;
            case "ltrmark": Text("‎"); break;
            case "rtlmark": Text("‏"); break;
            case "chpgn":
                Inline(new PageNumberField());
                break;
            case "chdate":
                Inline(new DateField());
                break;
            case "ftnalt":
                _state.Endnote = true;
                break;
            case "red": _red = value; _colorSet = true; break;
            case "green": _green = value; _colorSet = true; break;
            case "blue": _blue = value; _colorSet = true; break;
            case "listid" when _state.Destination == Destination.List && _list is not null:
                _list.Id = value;
                break;
            case "listid" when _state.Destination == Destination.ListOverride:
                _overrideList = value;
                break;
            case "levelnfc" or "levelnfcn" when _level is not null:
                _level.Format = value;
                break;
            case "levelstartat" when _level is not null:
                _level.Start = value;
                break;
            case "levelfollow" when _level is not null:
                _level.Follow = value;
                break;
            case "levellegal" when _level is not null:
                _level.Legal = value != 0;
                break;
            case "pnlvlblt": _oldList = _oldList with { Active = true, Bullet = true }; break;
            case "pnlvlbody": _oldList = _oldList with { Active = true, Bullet = false }; break;
            case "pnlvlcont": _oldList = _oldList with { Active = true, Continue = true }; break;
            case "pnlvl": _oldList = _oldList with { Active = true, Level = Math.Clamp(value - 1, 0, 8) }; break;
            case "pndec": _oldList = _oldList with { Format = ListNumberFormat.Decimal }; break;
            case "pnucrm": _oldList = _oldList with { Format = ListNumberFormat.UpperRoman }; break;
            case "pnlcrm": _oldList = _oldList with { Format = ListNumberFormat.LowerRoman }; break;
            case "pnucltr": _oldList = _oldList with { Format = ListNumberFormat.UpperLetter }; break;
            case "pnlcltr": _oldList = _oldList with { Format = ListNumberFormat.LowerLetter }; break;
            case "pnstart": _oldList = _oldList with { Start = Math.Max(1, value) }; break;
        }
    }

    /// <summary>The words that open a destination; true when the word was one.</summary>
    private bool Destinations(string word)
    {
        switch (word)
        {
            case "fonttbl": Open(Destination.FontTable); _fontCodePage = 0; return true;
            case "colortbl": Open(Destination.ColorTable); return true;
            case "stylesheet": Open(Destination.StyleSheet); return true;
            case "info": Open(Destination.Info); return true;
            case "title" or "subject" or "author" or "keywords" when _state.Destination == Destination.Info:
                Open(Destination.InfoText);
                _state.Key = word;
                return true;
            case "creatim" when _state.Destination == Destination.Info:
                Array.Clear(_time);
                Open(Destination.CreationTime);
                return true;
            case "userprops": Open(Destination.UserProperties); return true;
            case "propname": Open(Destination.PropertyName); return true;
            case "staticval": Open(Destination.PropertyValue); return true;
            case "docvar" or "revtbl":
                Open(Destination.Parts);
                _state.Key = word;
                _state.Parts = [];
                return true;
            case "listtable": Open(Destination.ListTable); return true;
            case "list" when _state.Destination == Destination.ListTable:
                _list = new ListEntry();
                Open(Destination.List);
                return true;
            case "listlevel" when _list is not null:
                _level = new LevelEntry();
                Open(Destination.ListLevel);
                return true;
            case "leveltext" when _level is not null:
                Open(Destination.LevelText);
                return true;
            case "listoverridetable": Open(Destination.ListOverrideTable); return true;
            case "listoverride":
                _overrideList = 0;
                _overrideNumber = 0;
                Open(Destination.ListOverride);
                return true;
            case "defchp": Open(Destination.DefaultCharacter); return true;
            case "field":
                if (_state.Destination == Destination.Body)
                {
                    var context = _state.Context;
                    FlushRun(context);
                    Open(Destination.FieldGroup);
                    _state.Field = new FieldBuilder(context, context.Inlines.Count, context.Paragraphs);
                }

                return true;
            case "fldinst":
                if (_state.Field is { } field && _state.Destination == Destination.FieldGroup)
                {
                    _state.Destination = Destination.FieldInstruction;
                    _state.Text = field.Instruction;
                }
                else if (_state.Destination != Destination.FieldInstruction)
                {
                    _state.Destination = Destination.Skip;
                }

                return true;
            case "fldrslt":
                if (_state.Destination == Destination.FieldGroup)
                {
                    _state.Destination = Destination.Body;
                }
                else if (_state.Destination != Destination.FieldInstruction)
                {
                    _state.Destination = Destination.Skip;
                }

                return true;
            case "pict":
                if (_state.Destination is Destination.Body or Destination.ShapeInstance)
                {
                    Open(Destination.Picture);
                    _state.Picture = new PictureBuilder();
                }
                else
                {
                    _state.Destination = Destination.Skip;
                }

                return true;
            case "shppict" or "result" or "ud":
                _state.IgnoreText = false;
                return true;
            case "upr":
                _state.IgnoreText = true;
                return true;
            case "object":
                Warn("RTF: an embedded object is read as its picture.");
                return true;
            case "shp":
                Warn("RTF: a floating picture is read in line; shapes and text boxes are left out.");
                return true;
            case "shpinst":
                _state.Destination = Destination.ShapeInstance;
                return true;
            case "nesttableprops":
                _state.Destination = Destination.NestTableProperties;
                return true;
            case "bkmkstart": Open(Destination.BookmarkStart); return true;
            case "bkmkend": Open(Destination.BookmarkEnd); return true;
            case "xe" when _state.Destination == Destination.Body: Open(Destination.IndexEntry); return true;
            case "atnid": Open(Destination.AnnotationId); return true;
            case "atnauthor": Open(Destination.AnnotationAuthor); return true;
            case "atrfstart": Open(Destination.RangeStart); return true;
            case "atrfend": Open(Destination.RangeEnd); return true;
            case "annotation":
                if (_state.Destination == Destination.Body)
                {
                    Open(Destination.Annotation);
                    _state.Annotation = new AnnotationBuilder(_annotationInitials, _annotationAuthor);
                    (_annotationInitials, _annotationAuthor) = (null, null);
                }
                else
                {
                    _state.Destination = Destination.Skip;
                }

                return true;
            case "atnref" when _state.Annotation is not null: Open(Destination.AnnotationReference); return true;
            case "atndate" when _state.Annotation is not null: Open(Destination.AnnotationDate); return true;
            case "footnote":
                OpenContext(ContextKind.Note, null);
                return true;
            case "header" or "headerr" or "headerl" or "headerf" or "footer" or "footerr" or "footerl" or "footerf":
                OpenContext(ContextKind.Band, word);
                return true;
            case "pn":
                _state.Destination = Destination.OldList;
                _oldList = _oldList with { Active = true };
                return true;
            case "pntext" or "listtext" or "pntxta" or "pntxtb" or "nonshppict" or "shprslt" or "nonesttables" or "tc" or "txe"
                or "rxe" or "template" or "filetbl" or "ftnsep" or "ftnsepc" or "ftncn" or "aftnsep" or "aftnsepc" or "aftncn"
                or "objdata" or "objclass" or "objname" or "datafield" or "defpap" or "levelnumbers" or "listname"
                or "operator" or "comment" or "doccomm" or "company" or "manager" or "category" or "hlinkbase" or "revtim"
                or "printim" or "buptim" or "private" or "atnparent" or "atntime" or "atnicn" or "mmathPr" or "generator":
                _state.Destination = Destination.Skip;
                return true;
            case "shptxt":
                Warn("RTF: a text box is left out.");
                _state.Destination = Destination.Skip;
                return true;
            default:
                return false;
        }
    }

    private static readonly HashSet<string> StarredDestinations = new(StringComparer.Ordinal)
    {
        "userprops", "propname", "staticval", "docvar", "revtbl", "listtable", "list", "listlevel", "leveltext",
        "listoverridetable", "listoverride", "defchp", "fldinst", "shppict", "ud", "upr", "shpinst", "nesttableprops",
        "bkmkstart", "bkmkend", "atnid", "atnauthor", "atrfstart", "atrfend", "annotation", "atnref", "atndate", "pn",
        "xe", "footnote", "field", "fldrslt", "pict", "shp", "object", "result",
    };

    private void Open(Destination destination)
    {
        _state.Destination = destination;
        _state.Opened = true;
        _state.Text = new StringBuilder();
    }

    private bool HeaderWord(string word, int value)
    {
        switch (word)
        {
            case "f" when _state.Destination == Destination.FontTable:
                _fontId = value;
                return true;
            case "fcharset" when _state.Destination == Destination.FontTable:
                _fontCodePage = Charsets.CodePage(value);
                return true;
            case "cpg" when _state.Destination == Destination.FontTable:
                _fontCodePage = value;
                return true;
            case "s" when _state.Destination == Destination.StyleSheet:
                _styleNumber = value;
                _styleIsParagraph = true;
                return true;
            case "cs" or "ds" or "ts" when _state.Destination == Destination.StyleSheet:
                _styleIsParagraph = false;
                return true;
            case "ansicpg":
                _codePage = value > 0 ? value : 1252;
                return true;
            case "mac":
                _codePage = 10000;
                return true;
            case "pc":
                _codePage = 437;
                return true;
            case "pca":
                _codePage = 850;
                return true;
            case "deff":
                _defaultFont = value;
                return true;
            case "deflang":
                _language = value;
                return true;
            case "facingp":
                _facing = true;
                return true;
            case "htmautsp":
                _htmlAutoSpacing = true;
                return true;
            case "paperw": _document = _document with { Width = value }; _section = _section with { Width = value }; return true;
            case "paperh": _document = _document with { Height = value }; _section = _section with { Height = value }; return true;
            case "margl": _document = _document with { Left = value }; _section = _section with { Left = value }; return true;
            case "margr": _document = _document with { Right = value }; _section = _section with { Right = value }; return true;
            case "margt": _document = _document with { Top = value }; _section = _section with { Top = value }; return true;
            case "margb": _document = _document with { Bottom = value }; _section = _section with { Bottom = value }; return true;
            case "landscape": _document = _document with { Landscape = true }; _section = _section with { Landscape = true }; return true;
            default:
                return false;
        }
    }

    private bool CharacterWord(string word, int value, bool on)
    {
        var format = _state.Char;
        switch (word)
        {
            case "plain":
                format = CharFormat.Plain;
                break;
            case "b": format = format with { Bold = on }; break;
            case "i": format = format with { Italic = on }; break;
            case "ul" or "ulw" or "ulth" or "ulhair": format = format with { Underline = on ? TextUnderlineStyle.Single : TextUnderlineStyle.None }; break;
            case "uldb": format = format with { Underline = TextUnderlineStyle.Double }; break;
            case "uld" or "ulthd": format = format with { Underline = TextUnderlineStyle.Dotted }; break;
            case "uldash" or "ulthdash" or "uldashd" or "uldashdd" or "ulldash": format = format with { Underline = TextUnderlineStyle.Dashed }; break;
            case "ulwave" or "ululdbwave" or "ulhwave": format = format with { Underline = TextUnderlineStyle.Wave }; break;
            case "ulnone": format = format with { Underline = TextUnderlineStyle.None }; break;
            case "ulc": format = format with { UnderlineColor = value }; break;
            case "strike": format = format with { Strike = on ? TextStrikethrough.Single : TextStrikethrough.None }; break;
            case "striked": format = format with { Strike = on ? TextStrikethrough.Double : TextStrikethrough.None }; break;
            case "super": format = format with { Baseline = on ? TextBaseline.Superscript : TextBaseline.Normal }; break;
            case "sub": format = format with { Baseline = on ? TextBaseline.Subscript : TextBaseline.Normal }; break;
            case "nosupersub": format = format with { Baseline = TextBaseline.Normal }; break;
            case "up": format = format with { Position = value }; break;
            case "dn": format = format with { Position = -value }; break;
            case "caps": format = format with { Caps = on }; break;
            case "scaps": format = format with { SmallCaps = on }; break;
            case "v": format = format with { Hidden = on }; break;
            case "outl": format = format with { Effects = Flag(format.Effects, TextEffects.Outline, on) }; break;
            case "shad": format = format with { Effects = Flag(format.Effects, TextEffects.Shadow, on) }; break;
            case "embo": format = format with { Effects = Flag(format.Effects, TextEffects.Emboss, on) }; break;
            case "impr": format = format with { Effects = Flag(format.Effects, TextEffects.Engrave, on) }; break;
            case "cf": format = format with { Color = value }; break;
            case "cb" or "chcbpat": format = format with { Background = value }; break;
            case "highlight": format = format with { Highlight = value }; break;
            case "f" when _state.Destination != Destination.FontTable: format = format with { Font = value }; break;
            case "fs": format = format with { Size = Math.Clamp(value, 0, 3276) }; break;
            case "expndtw": format = format with { Spacing = value }; break;
            case "expnd": format = format with { Spacing = value * 5 }; break;
            case "charscalex": format = format with { Scale = value == 100 ? 0 : Math.Clamp(value, 1, 600) }; break;
            case "kerning": format = format with { Kerning = value }; break;
            case "chbrdr":
                _border = (BorderTarget.Character, new Border(BorderStyle.Single, 0, 0));
                format = format with { Border = _border.Value.Border };
                break;
            case "revised": format = format with { Revised = on }; break;
            case "deleted": format = format with { Deleted = on }; break;
            case "revauth": format = format with { RevisionAuthor = value }; break;
            case "revauthdel": format = format with { DeletionAuthor = value }; break;
            case "revdttm": format = format with { RevisionDate = value }; break;
            case "revdttmdel": format = format with { DeletionDate = value }; break;
            default:
                return false;
        }

        _state.Char = format;
        return true;
    }

    private bool ParagraphWord(string word, int value)
    {
        var format = _state.Para;
        switch (word)
        {
            case "pard":
                format = default;
                _oldList = default;
                _tabAlignment = TabStopAlignment.Left;
                _tabLeader = TabStopLeader.None;
                break;
            case "ql": format = format with { Alignment = TextAlignment.Left }; break;
            case "qc": format = format with { Alignment = TextAlignment.Center }; break;
            case "qr": format = format with { Alignment = TextAlignment.Right }; break;
            case "qj" or "qd": format = format with { Alignment = TextAlignment.Justify }; break;
            case "li" or "lin": format = format with { Left = value }; break;
            case "ri" or "rin": format = format with { Right = value }; break;
            case "fi": format = format with { First = value }; break;
            case "sb": format = format with { Before = value }; break;
            case "sa": format = format with { After = value }; break;
            case "sl": format = format with { Line = value }; break;
            case "slmult": format = format with { LineMultiple = value != 0 }; break;
            case "keepn": format = format with { KeepNext = true }; break;
            case "keep": format = format with { Keep = true }; break;
            case "pagebb": format = format with { PageBreakBefore = true }; break;
            case "widctlpar": format = format with { Widows = true }; break;
            case "nowidctlpar": format = format with { Widows = false }; break;
            case "rtlpar": format = format with { RightToLeft = true }; break;
            case "ltrpar": format = format with { RightToLeft = false }; break;
            case "intbl": format = format with { InTable = true }; break;
            case "itap": format = format with { Depth = Math.Clamp(value, 0, MaxTableDepth), InTable = value > 0 || format.InTable }; break;
            case "ls": format = format with { List = value }; break;
            case "ilvl": format = format with { Level = Math.Clamp(value, 0, 8) }; break;
            case "outlinelevel": format = format with { Outline = Math.Clamp(value, 0, 9) + 1 }; break;
            case "s": format = format with { Style = value }; break;
            case "cbpat": format = format with { Background = value }; break;
            case "tqc": _tabAlignment = TabStopAlignment.Center; return true;
            case "tqr": _tabAlignment = TabStopAlignment.Right; return true;
            case "tqdec": _tabAlignment = TabStopAlignment.Decimal; return true;
            case "tldot": _tabLeader = TabStopLeader.Dot; return true;
            case "tlhyph": _tabLeader = TabStopLeader.Hyphen; return true;
            case "tlul" or "tlth": _tabLeader = TabStopLeader.Underscore; return true;
            case "tx":
                // Word keeps at most 64 tab stops a paragraph; more would make every \tx copy a long list.
                if (value > 0 && (format.Tabs?.Count ?? 0) < MaxTabStops)
                {
                    format = format with { Tabs = [.. format.Tabs ?? [], new TabStop(Twips(value), _tabAlignment, _tabLeader)] };
                }

                _tabAlignment = TabStopAlignment.Left;
                _tabLeader = TabStopLeader.None;
                break;
            case "brdrt": _border = (BorderTarget.Top, new Border(BorderStyle.None, 0, 0)); return true;
            case "brdrl": _border = (BorderTarget.Left, new Border(BorderStyle.None, 0, 0)); return true;
            case "brdrb": _border = (BorderTarget.Bottom, new Border(BorderStyle.None, 0, 0)); return true;
            case "brdrr": _border = (BorderTarget.Right, new Border(BorderStyle.None, 0, 0)); return true;
            case "box": _border = (BorderTarget.Box, new Border(BorderStyle.None, 0, 0)); return true;
            case "brdrs" or "brdrth" or "brdrsh" or "brdrhair" or "brdrthtnsg" or "brdrtnthsg" or "brdrengrave" or "brdremboss" or "brdrtriple":
                return SetBorder(border => border with { Style = BorderStyle.Single });
            case "brdrdb": return SetBorder(border => border with { Style = BorderStyle.Double });
            case "brdrdot": return SetBorder(border => border with { Style = BorderStyle.Dotted });
            case "brdrdash" or "brdrdashsm" or "brdrdashd" or "brdrdashdd": return SetBorder(border => border with { Style = BorderStyle.Dashed });
            case "brdrnone" or "brdrnil" or "brdrtbl": return SetBorder(border => border with { Style = BorderStyle.None });
            case "brdrw": return SetBorder(border => border with { Width = value });
            case "brdrcf": return SetBorder(border => border with { Color = value });
            default:
                return false;
        }

        _state.Para = format;
        return true;
    }

    private bool Picture(string word, int value)
    {
        if (_state.Destination != Destination.Picture || _state.Picture is not { } picture)
        {
            return false;
        }

        switch (word)
        {
            case "pngblip": picture.Kind = ImageMediaType.Png; picture.Metafile = false; break;
            case "jpegblip": picture.Kind = ImageMediaType.Jpeg; picture.Metafile = false; break;
            case "emfblip" or "wmetafile": picture.Kind = null; picture.Metafile = true; break;
            case "macpict" or "pmmetafile" or "dibitmap" or "wbitmap": picture.Kind = null; picture.Metafile = false; break;
            case "picwgoal": picture.Width = value; break;
            case "pichgoal": picture.Height = value; break;
            case "picscalex": picture.ScaleX = value; break;
            case "picscaley": picture.ScaleY = value; break;
            default: return false;
        }

        return true;
    }

    private bool SetBorder(Func<Border, Border> change)
    {
        if (_border is not { } border)
        {
            return true;
        }

        var changed = change(border.Border);
        _border = (border.Target, changed);
        switch (border.Target)
        {
            case BorderTarget.Top: _state.Para = _state.Para with { Top = changed }; break;
            case BorderTarget.Left: _state.Para = _state.Para with { LeftBorder = changed }; break;
            case BorderTarget.Bottom: _state.Para = _state.Para with { Bottom = changed }; break;
            case BorderTarget.Right: _state.Para = _state.Para with { RightBorder = changed }; break;
            case BorderTarget.Box: _state.Para = _state.Para with { Top = changed, LeftBorder = changed, Bottom = changed, RightBorder = changed }; break;
            case BorderTarget.Character: _state.Char = _state.Char with { Border = changed }; break;
            case BorderTarget.CellTop: _cell.Top = changed; break;
            case BorderTarget.CellLeft: _cell.Left = changed; break;
            case BorderTarget.CellBottom: _cell.Bottom = changed; break;
            case BorderTarget.CellRight: _cell.Right = changed; break;
        }

        return true;
    }

    private bool TableWord(string word, int value)
    {
        switch (word)
        {
            case "trowd":
                _row = new RowDefinition();
                _state.Context.Rows[_state.Destination == Destination.NestTableProperties ? Math.Max(2, _state.Para.Depth) : 1] = _row;
                _cell = new CellDefinition();
                return true;
            case "cellx":
                _row ??= _state.Context.Rows[1] = new RowDefinition();
                if (_row.Cells.Count >= MaxCellsPerRow)
                {
                    return true;
                }

                _cell.Edge = value;
                _row.Cells.Add(_cell);
                _cell = new CellDefinition();
                return true;
            case "trleft": Row().Left = value; return true;
            case "trgaph": Row().Gap = value; return true;
            case "trhdr": Row().Header = true; return true;
            case "trkeep": Row().Keep = true; return true;
            case "trrh": Row().Height = value; return true;
            case "clvmgf": _cell.VerticalFirst = true; return true;
            case "clvmrg": _cell.VerticalContinue = true; return true;
            case "clmgf": _cell.HorizontalFirst = true; return true;
            case "clmrg": _cell.HorizontalContinue = true; return true;
            case "clcbpat": _cell.Background = value; return true;
            case "clvertalt": _cell.Alignment = TableCellVerticalAlignment.Top; return true;
            case "clvertalc": _cell.Alignment = TableCellVerticalAlignment.Center; return true;
            case "clvertalb": _cell.Alignment = TableCellVerticalAlignment.Bottom; return true;
            case "clbrdrt": _border = (BorderTarget.CellTop, new Border(BorderStyle.None, 0, 0)); _cell.HasBorders = true; return true;
            case "clbrdrl": _border = (BorderTarget.CellLeft, new Border(BorderStyle.None, 0, 0)); _cell.HasBorders = true; return true;
            case "clbrdrb": _border = (BorderTarget.CellBottom, new Border(BorderStyle.None, 0, 0)); _cell.HasBorders = true; return true;
            case "clbrdrr": _border = (BorderTarget.CellRight, new Border(BorderStyle.None, 0, 0)); _cell.HasBorders = true; return true;
            default:
                return false;
        }
    }

    private RowDefinition Row() => _row ??= _state.Context.Rows[1] = new RowDefinition();

    private bool SectionWord(string word, int value)
    {
        switch (word)
        {
            case "sectd": _section = _document; return true;
            case "sbknone": _section = _section with { Start = SectionStartType.Continuous }; return true;
            case "sbkpage" or "sbkcol": _section = _section with { Start = SectionStartType.NextPage }; return true;
            case "sbkodd": _section = _section with { Start = SectionStartType.OddPage }; return true;
            case "sbkeven": _section = _section with { Start = SectionStartType.EvenPage }; return true;
            case "pgwsxn": _section = _section with { Width = value }; return true;
            case "pghsxn": _section = _section with { Height = value }; return true;
            case "marglsxn": _section = _section with { Left = value }; return true;
            case "margrsxn": _section = _section with { Right = value }; return true;
            case "margtsxn": _section = _section with { Top = value }; return true;
            case "margbsxn": _section = _section with { Bottom = value }; return true;
            case "headery": _section = _section with { HeaderDistance = value }; return true;
            case "footery": _section = _section with { FooterDistance = value }; return true;
            case "lndscpsxn": _section = _section with { Landscape = true }; return true;
            case "pgnrestart": _section = _section with { PageRestart = true }; return true;
            case "pgnstarts": _section = _section with { PageStart = value }; return true;
            case "pgndec": _section = _section with { PageFormat = null }; return true;
            case "pgnlcrm": _section = _section with { PageFormat = ListNumberFormat.LowerRoman }; return true;
            case "pgnucrm": _section = _section with { PageFormat = ListNumberFormat.UpperRoman }; return true;
            case "pgnlcltr": _section = _section with { PageFormat = ListNumberFormat.LowerLetter }; return true;
            case "pgnucltr": _section = _section with { PageFormat = ListNumberFormat.UpperLetter }; return true;
            case "cols": _section = _section with { Columns = value }; return true;
            case "linemod": _section = _section with { LineCountBy = value }; return true;
            case "linex": _section = _section with { LineDistance = value }; return true;
            case "linestarts": _section = _section with { LineStart = value }; return true;
            case "linerestart": _section = _section with { LineRestart = LineNumberRestart.NewSection }; return true;
            case "lineppage": _section = _section with { LineRestart = LineNumberRestart.NewPage }; return true;
            case "linecont": _section = _section with { LineRestart = LineNumberRestart.Continuous }; return true;
            case "titlepg": _section = _section with { TitlePage = true }; return true;
            default:
                return false;
        }
    }

    // ---- text ----

    private void Text(string text)
    {
        // Bytes still waiting to be decoded come first (FlushBytes empties the buffer before it calls back).
        FlushBytes();
        if (_state.IgnoreText)
        {
            return;
        }

        switch (_state.Destination)
        {
            case Destination.Body:
                BodyText(text);
                break;
            case Destination.FontTable:
                foreach (var character in text)
                {
                    if (character == ';')
                    {
                        AddFont(_state.Text!.ToString());
                        _state.Text!.Clear();
                    }
                    else
                    {
                        _state.Text!.Append(character);
                    }
                }

                break;
            case Destination.ColorTable:
                foreach (var character in text)
                {
                    if (character == ';')
                    {
                        _colors.Add(_colorSet ? new Color((byte)Math.Clamp(_red, 0, 255), (byte)Math.Clamp(_green, 0, 255), (byte)Math.Clamp(_blue, 0, 255)) : null);
                        (_red, _green, _blue, _colorSet) = (0, 0, 0, false);
                    }
                }

                break;
            case Destination.Annotation:
                _state.Annotation?.Paragraphs[^1].Append(text);
                break;
            case Destination.Picture:
                _state.Picture?.AddHex(Encoding.ASCII.GetBytes(text));
                break;
            case Destination.StyleSheet or Destination.InfoText or Destination.PropertyName or Destination.PropertyValue
                or Destination.Part or Destination.LevelText or Destination.FieldInstruction or Destination.BookmarkStart
                or Destination.BookmarkEnd or Destination.IndexEntry or Destination.AnnotationId or Destination.AnnotationAuthor
                or Destination.AnnotationReference or Destination.AnnotationDate or Destination.RangeStart or Destination.RangeEnd:
                if (_state.Text is { } collected && collected.Length < ReaderGuard.MaxTextLength)
                {
                    collected.Append(text);
                }

                break;
        }
    }

    private void BodyText(string text)
    {
        var context = _state.Context;
        _textLength += text.Length;
        if (_textLength > ReaderGuard.MaxTextLength)
        {
            throw new DocumentValidationException("RTF: the text is too long.", "input");
        }

        var format = _state.Char;
        if (context.Run.Length > 0 && format != context.RunFormat)
        {
            FlushRun(context);
        }

        context.RunFormat = format;
        context.Run.Append(text);
    }

    private void FlushRun(Context context)
    {
        FlushBytes();
        if (context.Run.Length == 0)
        {
            return;
        }

        var format = context.RunFormat;
        var revision = format.Deleted
            ? (Kind: 2, Author: format.DeletionAuthor, Date: format.DeletionDate)
            : format.Revised ? (Kind: 1, Author: format.RevisionAuthor, Date: format.RevisionDate) : (Kind: 0, Author: 0, Date: 0L);
        if (context.Revision?.Key != revision)
        {
            CloseRevision(context);
            if (revision.Kind != 0)
            {
                var author = revision.Author >= 0 && revision.Author < _authors.Count && _authors[revision.Author].Length > 0 ? _authors[revision.Author] : "Unknown";
                var id = _nextRevision++;
                context.Inlines.Add(new TrackedChange(id, revision.Kind == 2 ? TrackedChangeKind.Deletion : TrackedChangeKind.Insertion, author)
                {
                    Date = revision.Date != 0 ? Dttm(revision.Date) : null,
                });
                context.Revision = (revision, id);
            }
        }

        var text = Clean(context.Run);
        context.Run.Clear();
        if (text.Length > 0)
        {
            context.Inlines.Add(MakeRun(text, format));
        }
    }

    private static void CloseRevision(Context context)
    {
        if (context.Revision is { } open)
        {
            context.Inlines.Add(new TrackedChangeEnd(open.Id));
            context.Revision = null;
        }
    }

    /// <summary>The text without control characters (a tab and a line break stay) and with lone surrogates replaced.</summary>
    private static string Clean(StringBuilder text)
    {
        var output = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            if (char.IsHighSurrogate(character) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                output.Append(character).Append(text[++i]);
            }
            else if (char.IsSurrogate(character))
            {
                output.Append('�');
            }
            else if (character >= ' ' || character is '\t' or '\n')
            {
                output.Append(character);
            }
        }

        return output.ToString();
    }

    private TextRun MakeRun(string text, CharFormat format, bool relative = true)
    {
        var font = format.Font < 0 ? _defaultFont : format.Font;
        var family = _fonts.TryGetValue(font, out var entry) ? entry.Name : null;
        var defaultFamily = _fonts.TryGetValue(_defaultFont, out var standard) ? standard.Name : null;
        var size = format.Size == 0 ? _defaultSize : format.Size;
        var color = ColorAt(format.Color);

        // In a paragraph of a named style, the run carries only what differs from the style's own run formatting, and
        // that even where it is the default (not bold in a bold heading), so the text is not given the style's.
        if (relative && _state?.Destination != Destination.StyleSheet && StyleFormatOf(_state?.Para.Style ?? 0) is { Char: var basis })
        {
            var basisFont = basis.Font < 0 ? _defaultFont : basis.Font;
            var basisSize = basis.Size == 0 ? _defaultSize : basis.Size;
            return new TextRun(text)
            {
                Bold = format.Bold == basis.Bold ? null : format.Bold,
                Italic = format.Italic == basis.Italic ? null : format.Italic,
                UnderlineStyle = format.Underline == basis.Underline ? null : format.Underline,
                UnderlineColor = format.Underline != TextUnderlineStyle.None ? ColorAt(format.UnderlineColor) : null,
                Strikethrough = format.Strike == basis.Strike ? null : format.Strike,
                Baseline = format.Baseline == basis.Baseline ? null : format.Baseline,
                AllCaps = format.Caps == basis.Caps ? null : format.Caps,
                SmallCaps = format.SmallCaps == basis.SmallCaps ? null : format.SmallCaps,
                Hidden = format.Hidden == basis.Hidden ? null : format.Hidden,
                Effects = format.Effects == basis.Effects ? null : format.Effects,
                Color = format.Color == basis.Color ? null : color ?? Color.Black,

                // shortcut: the model has no "no background" or "no highlight", so a run without the style's keeps it.
                Background = format.Background == basis.Background ? null : ColorAt(format.Background),
                Highlight = format.Highlight == basis.Highlight ? null : ColorAt(format.Highlight),
                FontFamily = font == basisFont ? null : family,
                FontSize = size == basisSize ? null : Length.FromPoints(size / 2.0),
                CharacterSpacing = format.Spacing == basis.Spacing ? null : Twips(format.Spacing),
                HorizontalScaling = format.Scale == basis.Scale ? null : format.Scale != 0 ? format.Scale : 100,
                Position = format.Position == basis.Position ? null : Length.FromPoints(format.Position / 2.0),
                Kerning = format.Kerning == basis.Kerning ? null : Length.FromPoints(Math.Max(0, format.Kerning) / 2.0),
                Border = format.Border == basis.Border ? null
                    : format.Border is { Style: not BorderStyle.None } relativeBorder ? BorderOf(relativeBorder) : new ParagraphBorder(BorderStyle.None),
            };
        }

        return new TextRun(text)
        {
            Bold = format.Bold ? true : null,
            Italic = format.Italic ? true : null,
            UnderlineStyle = format.Underline != TextUnderlineStyle.None ? format.Underline : null,
            UnderlineColor = format.Underline != TextUnderlineStyle.None ? ColorAt(format.UnderlineColor) : null,
            Strikethrough = format.Strike != TextStrikethrough.None ? format.Strike : null,
            Baseline = format.Baseline != TextBaseline.Normal ? format.Baseline : null,
            AllCaps = format.Caps ? true : null,
            SmallCaps = format.SmallCaps ? true : null,
            Hidden = format.Hidden ? true : null,
            Effects = format.Effects != TextEffects.None ? format.Effects : null,
            Color = color is { } value && value != Color.Black ? value : null,
            Background = ColorAt(format.Background),
            Highlight = ColorAt(format.Highlight),
            FontFamily = family is { Length: > 0 } && family != defaultFamily ? family : null,
            FontSize = size != _defaultSize ? Length.FromPoints(size / 2.0) : null,
            CharacterSpacing = format.Spacing != 0 ? Twips(format.Spacing) : null,
            HorizontalScaling = format.Scale != 0 ? format.Scale : null,
            Position = format.Position != 0 ? Length.FromPoints(format.Position / 2.0) : null,
            Kerning = format.Kerning > 0 ? Length.FromPoints(format.Kerning / 2.0) : null,
            Border = format.Border is { Style: not BorderStyle.None } border ? BorderOf(border) : null,
        };
    }

    private Color? ColorAt(int index) => index > 0 && index < _colors.Count ? _colors[index] : null;

    private static TextEffects Flag(TextEffects effects, TextEffects flag, bool on) => on ? effects | flag : effects & ~flag;

    private void Inline(Inline inline)
    {
        var context = _state.Context;
        FlushRun(context);
        context.Inlines.Add(inline);
    }

    private void AddFont(string text)
    {
        var name = text.Split(';')[0].Trim();
        if (name.Length > 0)
        {
            _fonts[_fontId] = (name, _fontCodePage);
        }

        _fontCodePage = 0;
    }

    // ---- paragraphs ----

    private void EndParagraph(int? depth = null)
    {
        EndParagraphCore(depth);
        if (_openContents is { } contents && contents.Context == _state.Context)
        {
            _openContents = null;
            GroupContents(contents.Context, contents.Paragraphs, contents.Instruction);
        }
    }

    /// <summary>The last paragraphs, a TOC field's result, become a table of contents with them as its entries.</summary>
    private void GroupContents(Context context, int paragraphs, string instruction)
    {
        if (context.Tables.Count > 0 || !context.Blocks.TryGroupParagraphs(paragraphs, entries =>
        {
            var kept = entries.Where(entry => entry.Inlines.Count > 0).ToList();
            return new TableOfContents { MaxLevel = TocLevels(instruction), Entries = kept.Count > 0 ? kept : null };
        }))
        {
            Warn("RTF: a table of contents is read as the text of its entries.");
        }
    }

    private void EndParagraphCore(int? depth = null)
    {
        var context = _state.Context;
        FlushRun(context);
        CloseRevision(context);
        var inlines = context.Inlines;
        context.Inlines = [];
        context.Paragraphs++;
        CountBlock();

        var format = _state.Para;
        var level = depth ?? (format.InTable ? Math.Clamp(format.Depth == 0 ? 1 : format.Depth, 1, MaxTableDepth) : 0);
        var target = Align(context, level);
        var style = NamedStyle(format);
        if (format.List > 0 && Definition(format.List) is { } definition)
        {
            var index = Math.Clamp(format.Level, 0, NumberingDefinition.MaxLevels - 1);
            target.AddListItem(definition, format.Level, new ListItem(new Paragraph(inlines) { Style = ItemStyle(style, format, definition.Levels[index], index) }));
            context.ListIndent = (format.Left, level);
            return;
        }

        if (format.List == 0 && _oldList.Active && !_oldList.Continue)
        {
            target.AddListItem(OldListDefinition(), _oldList.Level, new ListItem(new Paragraph(inlines) { Style = ItemStyle(style) }));
            context.ListIndent = (format.Left, level);
            return;
        }

        if (inlines.Count > 0 && HeadingOf(format) is { } heading)
        {
            // The paragraph keeps the style it names, as the DOCX reader does: its runs state only what differs from that
            // style, so a custom heading style (an outline level on "Chapter Title") keeps its formatting.
            target.Add(new Heading((HeadingLevel)heading, inlines) { Style = style });
            context.ListIndent = null;
            return;
        }

        if (TableOfContentsOf(inlines) is { } contents)
        {
            target.Add(contents);
            context.ListIndent = null;
            return;
        }

        // A further paragraph of a list item lines up with the item's text, without a number of its own.
        if (target.InList && ((_oldList.Active && _oldList.Continue) || context.ListIndent == (format.Left, level)) && format.Left != 0)
        {
            target.AddToLastItem(new Paragraph(inlines) { Style = ItemStyle(style) });
            return;
        }

        context.ListIndent = null;
        target.Add(new Paragraph(inlines) { Style = style });
    }

    private static ParagraphStyle ItemStyle(ParagraphStyle style) => style with { LeftIndent = null, FirstLineIndent = null };

    /// <summary>
    /// A numbered paragraph's style: its indent (RTF states the whole of it on the paragraph, \li and \fi) as the model
    /// keeps it, the left indent as what it adds to the level's and the first-line indent where it differs from the
    /// level's (<see cref="ListIndents"/>).
    /// </summary>
    private static ParagraphStyle ItemStyle(ParagraphStyle style, ParaFormat format, NumberingLevel level, int index)
    {
        var added = (format.Left / 20.0) - ListIndents.Left(level, index);
        var first = format.First / 20.0;
        return style with
        {
            LeftIndent = Math.Abs(added) < 0.01 ? null : Length.FromPoints(added),
            FirstLineIndent = Math.Abs(first - ListIndents.FirstLine(level)) < 0.01 ? null : Length.FromPoints(first),
        };
    }

    /// <summary>
    /// The style id a paragraph style of the style sheet takes in the model, as Word gives one: "heading 1" to "heading 6"
    /// are the heading styles; any other name keeps its letters and digits ("Body Text 2" is BodyText2). Null for Normal
    /// (\s0, or a style named so), for a number the style sheet does not have, and for a name with no letter or digit.
    /// </summary>
    private string? StyleIdOf(int number)
    {
        if (!_styles.TryGetValue(number, out var entry) || number == 0)
        {
            return null;
        }

        if (HeadingNumber(entry.Name) is { } level)
        {
            return Heading.StyleNameFor((HeadingLevel)level);
        }

        var id = new StringBuilder(entry.Name.Length);
        foreach (var character in entry.Name)
        {
            if (char.IsLetterOrDigit(character))
            {
                id.Append(character);
            }
        }

        return id.Length == 0 || id.ToString() == "Normal" ? null : id.ToString();
    }

    private static int? HeadingNumber(string name)
        => name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number is >= 1 and <= 6
            ? number
            : null;

    /// <summary>The formatting of the paragraph style `number` names, when it is one the model names (see StyleIdOf).</summary>
    private (ParaFormat Para, CharFormat Char)? StyleFormatOf(int number)
        => StyleIdOf(number) is not null && _styleFormats.TryGetValue(number, out var formats) ? formats : null;

    /// <summary>
    /// A paragraph's style: the paragraph style of the style sheet it names, and as its own formatting only what differs
    /// from that style. A value that differs is written even where it is the default (left alignment, no indent), so it is
    /// not taken from the style.
    /// </summary>
    private ParagraphStyle NamedStyle(ParaFormat format)
    {
        var style = Style(format);
        if (StyleFormatOf(format.Style) is not { Para: var basis })
        {
            return style;
        }

        return style with
        {
            StyleName = StyleIdOf(format.Style),
            Alignment = format.Alignment == basis.Alignment ? null : format.Alignment,
            LeftIndent = format.Left == basis.Left ? null : Twips(format.Left),
            RightIndent = format.Right == basis.Right ? null : Twips(format.Right),
            FirstLineIndent = format.First == basis.First ? null : Twips(format.First),
            SpaceBefore = format.Before == basis.Before ? null : Twips(Math.Max(0, format.Before)),
            SpaceAfter = format.After == basis.After ? null : Twips(Math.Max(0, format.After)),
            LineSpacing = format.Line == basis.Line && format.LineMultiple == basis.LineMultiple ? null : style.LineSpacing ?? LineSpacing.Multiple(1),
            KeepWithNext = format.KeepNext == basis.KeepNext ? null : format.KeepNext,
            KeepTogether = format.Keep == basis.Keep ? null : format.Keep,
            PageBreakBefore = format.PageBreakBefore == basis.PageBreakBefore ? null : format.PageBreakBefore,
            WidowControl = format.Widows == basis.Widows ? null : format.Widows != false,
            TabStops = SameTabs(format.Tabs, basis.Tabs) ? null : format.Tabs ?? [],
            Borders = format.Top == basis.Top && format.LeftBorder == basis.LeftBorder && format.Bottom == basis.Bottom && format.RightBorder == basis.RightBorder
                ? null : style.Borders ?? ParagraphBorders.None,
            // shortcut: the model has no "no background", so a paragraph without the style's background keeps it.
            Background = format.Background == basis.Background ? null : ColorAt(format.Background),
            RightToLeft = format.RightToLeft == basis.RightToLeft ? null : format.RightToLeft,
        };
    }

    private static bool SameTabs(IReadOnlyList<TabStop>? a, IReadOnlyList<TabStop>? b)
        => (a is null || a.Count == 0) ? (b is null || b.Count == 0) : b is not null && a.SequenceEqual(b);

    /// <summary>The paragraph styles of the style sheet the model names, each with its whole formatting (Normal stays the default).</summary>
    private List<ParagraphStyle> StyleSheetStyles()
    {
        var styles = new List<ParagraphStyle>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var number in _styles.Keys.Order())
        {
            if (StyleIdOf(number) is not { } id || !ids.Add(id) || !_styleFormats.TryGetValue(number, out var formats))
            {
                continue;
            }

            var run = MakeRun(string.Empty, formats.Char, relative: false);
            styles.Add(Style(formats.Para with { Style = 0 }) with
            {
                StyleName = id,
                Bold = run.Bold,
                Italic = run.Italic,
                UnderlineStyle = run.UnderlineStyle,
                Strikethrough = run.Strikethrough,
                AllCaps = run.AllCaps,
                SmallCaps = run.SmallCaps,
                Hidden = run.Hidden,
                TextColor = run.Color,
                FontFamily = run.FontFamily,
                FontSize = run.FontSize,
                CharacterSpacing = run.CharacterSpacing,
            });
        }

        return styles;
    }

    private int? HeadingOf(ParaFormat format)
    {
        var outline = format.Outline;
        if (outline == 0 && _styles.TryGetValue(format.Style, out var style))
        {
            outline = style.Outline;
            if (outline == 0 && style.Name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(style.Name.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                outline = number;
            }
        }

        return outline is >= 1 and <= 6 ? outline : null;
    }

    private ParagraphStyle Style(ParaFormat format)
    {
        Length? Points(int twips) => twips != 0 ? Twips(twips) : null;
        ParagraphBorders? borders = null;
        if (format.Top is { Style: not BorderStyle.None } || format.LeftBorder is { Style: not BorderStyle.None }
            || format.Bottom is { Style: not BorderStyle.None } || format.RightBorder is { Style: not BorderStyle.None })
        {
            borders = new ParagraphBorders
            {
                Top = format.Top is { } top ? BorderOf(top) : null,
                Left = format.LeftBorder is { } left ? BorderOf(left) : null,
                Bottom = format.Bottom is { } bottom ? BorderOf(bottom) : null,
                Right = format.RightBorder is { } right ? BorderOf(right) : null,
            };
        }

        return ParagraphStyle.Default with
        {
            Alignment = format.Alignment == TextAlignment.Left ? null : format.Alignment,
            LeftIndent = Points(format.Left),
            RightIndent = Points(format.Right),
            FirstLineIndent = Points(format.First),
            SpaceBefore = Points(Math.Max(0, format.Before)),
            SpaceAfter = Twips(Math.Max(0, format.After)),
            LineSpacing = format.Line switch
            {
                0 => null,
                > 0 when format.LineMultiple => LineSpacing.Multiple(format.Line / 240.0),
                > 0 => LineSpacing.AtLeast(Twips(format.Line)),
                _ => LineSpacing.Exactly(Twips(-format.Line)),
            },
            KeepWithNext = format.KeepNext ? true : null,
            KeepTogether = format.Keep ? true : null,
            PageBreakBefore = format.PageBreakBefore ? true : null,
            WidowControl = format.Widows == false ? false : null,
            TabStops = format.Tabs,
            Borders = borders,
            Background = ColorAt(format.Background),
            RightToLeft = format.RightToLeft ? true : null,
        };
    }

    private ParagraphBorder? BorderOf(Border border) => border.Style == BorderStyle.None
        ? null
        : new ParagraphBorder(border.Style, Length.FromPoints(Math.Max(border.Width, 1) / 20.0), ColorAt(border.Color) ?? Color.Black);

    private static TableOfContents? TableOfContentsOf(List<Inline> inlines)
    {
        var content = inlines.Where(inline => inline is not TextRun { Text.Length: 0 } and not Bookmark and not BookmarkEnd).ToList();
        if (content is not [Field field] || !field.Instruction.TrimStart().StartsWith("TOC", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new TableOfContents { MaxLevel = TocLevels(field.Instruction) };
    }

    /// <summary>The deepest level of a TOC field code's <c>\o "1-3"</c> switch (1–6), or 3.</summary>
    private static int TocLevels(string instruction)
    {
        var words = FieldWords(instruction);
        var index = words.FindIndex(word => word == "\\o");
        if (index >= 0 && index + 1 < words.Count && words[index + 1].Split('-') is [_, var last]
            && int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            return Math.Clamp(parsed, 1, 6);
        }

        return 3;
    }

    private void Break(Block block)
    {
        if (_state.Destination != Destination.Body || _state.Context.Kind != ContextKind.Body || _state.Para.InTable)
        {
            return;
        }

        var context = _state.Context;
        FlushRun(context);
        if (context.Inlines.Count > 0)
        {
            // The text before the break is a paragraph of its own; the rest keeps its formatting.
            EndParagraph();
        }

        CountBlock();
        Align(context, 0).Add(block);
        context.ListIndent = null;
    }

    private void CountBlock()
    {
        if (++_blocks > ResourceLimits.Default.MaxBlocks)
        {
            throw new DocumentValidationException("RTF: the document has too many paragraphs.", "input");
        }
    }

    private void CountCells(int count)
    {
        _cells += count;
        if (_cells > ResourceLimits.Default.MaxTableCells)
        {
            throw new DocumentValidationException("RTF: the tables have too many cells.", "input");
        }
    }

    // ---- lists ----

    private NumberingDefinition? Definition(int number)
    {
        var id = _overrides.TryGetValue(number, out var listId) ? listId : number;
        if (!_lists.TryGetValue(id, out var entry))
        {
            Warn("RTF: a list paragraph refers to a list that is not defined; it is read as a paragraph.");
            return null;
        }

        var name = "list" + (id < 0 ? "m" + (-(long)id).ToString(CultureInfo.InvariantCulture) : id.ToString(CultureInfo.InvariantCulture));
        if (_definitions.TryGetValue(name, out var definition))
        {
            return definition;
        }

        var levels = entry.Levels.Take(NumberingDefinition.MaxLevels).Select((level, index) =>
        {
            var bullet = level.Format is 23 or 255 || !level.Text.Any(character => character < '\u0009');
            var text = LevelText(level.Text);
            return new NumberingLevel
            {
                Kind = bullet ? ListKind.Bullet : ListKind.Number,
                Format = level.Format switch
                {
                    1 => ListNumberFormat.UpperRoman,
                    2 => ListNumberFormat.LowerRoman,
                    3 => ListNumberFormat.UpperLetter,
                    4 => ListNumberFormat.LowerLetter,
                    22 => ListNumberFormat.DecimalZero,
                    _ => ListNumberFormat.Decimal,
                },
                // \leveltext: the marker's text, its numbers as \'00 to \'08 (the model's %1 to %9); a bullet in its font.
                Label = bullet
                    ? ListNumbers.BulletOrNull(text, _fonts.TryGetValue(level.Font < 0 ? _defaultFont : level.Font, out var font) ? font.Name : null, index)
                    : ListNumbers.PatternOrNull(text, index),
                LegalNumbering = !bullet && level.Legal,
                Start = Math.Max(1, level.Start),
                Suffix = level.Old
                    ? level.OldIndent > 0 ? ListSuffix.Tab : level.OldSpace > 0 ? ListSuffix.Space : ListSuffix.Nothing
                    : level.Follow switch
                    {
                        1 => ListSuffix.Space,
                        2 => ListSuffix.Nothing,
                        _ => ListSuffix.Tab,
                    },
                LeftIndent = level.Left is { } left ? Twips(left) : null,
                FirstLineIndent = level.First is { } first ? Twips(first) : null,
                NumberBold = level.Bold,
                NumberColor = ColorAt(level.Color),
            };
        }).ToList();
        if (levels.Count == 0)
        {
            levels.Add(new NumberingLevel { Kind = ListKind.Bullet });
        }

        return _definitions[name] = new NumberingDefinition(name, levels);
    }

    /// <summary>
    /// the marker text of a \leveltext as the model writes it: the first character is the length, then the text in
    /// which the characters 0 to 8 stand for the numbers of levels 1 to 9 (%1 to %9); the closing ; is not part of it.
    /// </summary>
    private static string LevelText(string text)
    {
        if (text.Length < 2)
        {
            return string.Empty;
        }

        var length = Math.Min(text[0], text.Length - 1);
        var pattern = new StringBuilder(length + 4);
        foreach (var character in text.AsSpan(1, length))
        {
            if (character < '\u0009')
            {
                pattern.Append('%').Append((char)('1' + character));
            }
            else
            {
                pattern.Append(character);
            }
        }

        return pattern.ToString();
    }

    private NumberingDefinition OldListDefinition()
    {
        var name = _oldList.Bullet ? "pnbullet" : "pn" + _oldList.Format.ToString().ToLowerInvariant() + _oldList.Start.ToString(CultureInfo.InvariantCulture);
        if (!_definitions.TryGetValue(name, out var definition))
        {
            var level = _oldList.Bullet
                ? new NumberingLevel { Kind = ListKind.Bullet }
                : new NumberingLevel { Kind = ListKind.Number, Format = _oldList.Format, Start = Math.Max(1, _oldList.Start) };
            definition = _definitions[name] = new NumberingDefinition(name, [level]);
        }

        return definition;
    }

    // ---- tables ----

    /// <summary>Opens or closes tables until the context is at the depth; returns where a block at that depth goes.</summary>
    private BlockCollector Align(Context context, int depth)
    {
        while (context.Tables.Count > depth)
        {
            CloseTable(context);
        }

        while (context.Tables.Count < depth)
        {
            CountCells(1);
            context.Tables.Add(new TableBuilder());
        }

        return depth == 0 ? context.Blocks : context.Tables[depth - 1].Cell;
    }

    private void CloseTable(Context context)
    {
        var builder = context.Tables[^1];
        context.Tables.RemoveAt(context.Tables.Count - 1);
        if (BuildTable(builder) is { } table)
        {
            (context.Tables.Count == 0 ? context.Blocks : context.Tables[^1].Cell).Add(table);
        }
    }

    private void EndCell(bool nested)
    {
        if (_state.Destination != Destination.Body)
        {
            return;
        }

        var context = _state.Context;
        FlushRun(context);
        var depth = nested ? Math.Clamp(Math.Max(2, _state.Para.Depth), 2, MaxTableDepth) : 1;
        if (context.Inlines.Count > 0 || context.Tables.Count < depth || context.Tables[depth - 1].Cell.IsEmpty)
        {
            EndParagraph(depth);
        }
        else
        {
            Align(context, depth);
        }

        context.Tables[depth - 1].EndCell();
        CountCells(1);
    }

    private void EndRow(bool nested)
    {
        if (_state.Destination is not (Destination.Body or Destination.NestTableProperties))
        {
            return;
        }

        var context = _state.Context;
        FlushRun(context);
        var depth = nested ? Math.Clamp(Math.Max(2, _state.Para.Depth), 2, MaxTableDepth) : 1;
        if (context.Inlines.Count > 0)
        {
            EndCell(nested);
        }

        if (context.Tables.Count < depth)
        {
            return;
        }

        Align(context, depth);
        context.Tables[depth - 1].EndRow(context.Rows.GetValueOrDefault(depth));
    }

    private TableBlock? BuildTable(TableBuilder builder)
    {
        builder.EndRow(builder.Rows.Count > 0 ? builder.Rows[^1].Definition : null);
        if (builder.Rows.Count == 0)
        {
            return null;
        }
        // The grid: every cell edge of every row.
        var rows = new List<(List<List<Block>> Cells, RowDefinition? Definition, int Left, List<int> Edges)>();
        var grid = new SortedSet<int>();
        foreach (var (cells, definition) in builder.Rows)
        {
            var gap = definition?.Gap ?? 0;
            var left = definition is null ? 0 : definition.Left == -gap ? 0 : definition.Left;
            var edges = new List<int>();
            var previous = left;
            var count = Math.Max(cells.Count, definition?.Cells.Count ?? 0);
            // The cells \cellx defines beyond the row's own are made empty: they count too.
            CountCells(count - cells.Count);
            for (var i = 0; i < count; i++)
            {
                var edge = definition is not null && i < definition.Cells.Count
                    ? definition.Cells[i].Edge - (definition.Left == -gap ? definition.Left : 0)
                    : previous + 1440;
                previous = Math.Max(edge, previous + 1);
                edges.Add(previous);
            }

            grid.Add(left);
            grid.UnionWith(edges);
            rows.Add((cells, definition, left, edges));
        }

        var columns = grid.ToList();
        var index = new Dictionary<int, int>();
        for (var i = 0; i < columns.Count; i++)
        {
            index[columns[i]] = i;
        }

        var built = new List<List<CellBuilder>>();
        var open = new Dictionary<int, CellBuilder>();
        var definitions = new List<CellDefinition?>();
        foreach (var (cells, definition, left, edges) in rows)
        {
            var row = new List<CellBuilder>();
            var column = index[left];
            for (var i = 0; i < edges.Count; i++)
            {
                var cell = definition is not null && i < definition.Cells.Count ? definition.Cells[i] : null;
                var right = index[edges[i]];
                var span = Math.Max(1, right - column);
                var blocks = i < cells.Count ? cells[i] : [];
                if (cell is { HorizontalContinue: true } && row.Count > 0)
                {
                    row[^1].ColumnSpan += span;
                }
                else if (cell is { VerticalContinue: true } && open.TryGetValue(column, out var above))
                {
                    above.RowSpan++;
                }
                else
                {
                    var builderCell = new CellBuilder(blocks, span, cell);
                    row.Add(builderCell);
                    definitions.Add(cell);
                    if (cell is { VerticalFirst: true })
                    {
                        open[column] = builderCell;
                    }
                    else
                    {
                        open.Remove(column);
                    }
                }

                column = right;
            }

            built.Add(row);
        }

        // One border for the table when every cell has the same (or none), else each cell its own.
        var specs = definitions.Select(cell => cell is { HasBorders: true } ? (cell.Top, cell.Left, cell.Bottom, cell.Right) : default).Distinct().ToList();
        var uniform = specs.Count == 1 && specs[0] is var only && only.Top == only.Left && only.Top == only.Bottom && only.Top == only.Right;
        ParagraphBorder? tableBorder = uniform
            ? BorderOf(specs[0].Top ?? new Border(BorderStyle.None, 0, 0)) ?? new ParagraphBorder(BorderStyle.None)
            : new ParagraphBorder(BorderStyle.None);

        var tableRows = new List<TableRow>();
        for (var i = 0; i < built.Count; i++)
        {
            var definition = rows[i].Definition;
            var cells = built[i].Select(cell => cell.Build(this, uniform)).ToList();
            tableRows.Add(new TableRow(cells)
            {
                IsHeader = definition?.Header ?? false,
                KeepTogether = definition?.Keep ?? false,
                Height = definition is { Height: not 0 } ? Twips(Math.Abs(definition.Height)) : null,
                HeightRule = definition is { Height: < 0 } ? TableRowHeightRule.Exactly : definition is { Height: > 0 } ? TableRowHeightRule.AtLeast : TableRowHeightRule.Auto,
            });
        }

        var widths = columns.Zip(columns.Skip(1), (left, right) => Twips(right - left)).ToList();
        var probe = new TableBlock(tableRows);
        var indent = columns[0];
        return new TableBlock(tableRows)
        {
            ColumnWidths = widths.Count > 0 && TableLayout.LogicalColumns(probe) == widths.Count ? widths : null,
            LeftIndent = indent != 0 ? Twips(indent) : null,
            Border = tableBorder,
        };
    }

    // ---- fields ----

    private void FinishField(FieldBuilder field)
    {
        var context = field.Context;
        FlushRun(context);
        var instruction = field.Instruction.ToString().Trim();
        if (context.Paragraphs != field.Paragraphs || field.Start > context.Inlines.Count)
        {
            // A result over several paragraphs: a table of contents holds them as its entries (as Word writes one, the
            // field closes in the last entry, which its paragraph mark ends); any other field stays as its text.
            if (instruction.StartsWith("TOC", StringComparison.OrdinalIgnoreCase))
            {
                var ended = context.Paragraphs - field.Paragraphs;
                if (context.Kind != ContextKind.Body || context.Tables.Count > 0)
                {
                    Warn("RTF: a table of contents is read as the text of its entries.");
                }
                else if (context.Inlines.Count > 0)
                {
                    _openContents = (context, ended + 1, instruction);
                }
                else
                {
                    GroupContents(context, ended, instruction);
                }
            }

            return;
        }

        var result = context.Inlines.GetRange(field.Start, context.Inlines.Count - field.Start);
        context.Inlines.RemoveRange(field.Start, result.Count);
        var inlines = FieldInlines(instruction, result);
        context.Inlines.AddRange(inlines);
        if (inlines != result && inlines is not [Hyperlink])
        {
            // A tracked change that starts or ends in the result still starts or ends here.
            context.Inlines.AddRange(result.Where(inline => inline is TrackedChange or TrackedChangeEnd));
        }
    }

    private List<Inline> FieldInlines(string instruction, List<Inline> result)
    {
        var words = FieldWords(instruction);
        if (words.Count == 0)
        {
            return result;
        }

        var text = string.Concat(result.OfType<TextRun>().Select(run => run.Text));
        try
        {
            switch (words[0].ToUpperInvariant())
            {
                case "HYPERLINK":
                    string? url = null;
                    string? anchor = null;
                    for (var i = 1; i < words.Count; i++)
                    {
                        if (words[i] == "\\l" && i + 1 < words.Count)
                        {
                            anchor = words[++i];
                        }
                        else if (words[i] is "\\o" or "\\t" && i + 1 < words.Count)
                        {
                            i++;
                        }
                        else if (!words[i].StartsWith('\\'))
                        {
                            url ??= words[i];
                        }
                    }

                    var target = anchor is null ? url : (url ?? string.Empty) + "#" + anchor;
                    if (target is not { Length: > 0 } || !ReaderGuard.IsAllowedLinkTarget(target))
                    {
                        if (target is { Length: > 0 })
                        {
                            Warn("RTF: a link with a disallowed target is read as its text.");
                        }

                        return result;
                    }

                    return [new Hyperlink(target, result)];
                case "PAGE":
                    return [new PageNumberField()];
                case "NUMPAGES":
                    return [new PageCountField()];
                case "DATE" or "CREATEDATE" or "SAVEDATE" when words.Count == 1:
                    // As the DOCX reader: the date of the reading; a picture switch keeps the field with its result.
                    return [new DateField()];
                case "PAGEREF" when words.Count > 1:
                    return [new PageRefField(words[1]) { Result = text.Length > 0 ? text : null }];
                case "DOCPROPERTY" when words.Count > 1:
                    return [new DocPropertyField(words[1])];
                case "DOCVARIABLE" when words.Count > 1:
                    return [new DocVariableField(words[1])];
                case "XE" when words.Count > 1:
                    var parts = words[1].Split(':', 2);
                    return [new IndexEntry(parts[0], parts.Length > 1 ? parts[1] : null)];
                default:
                    // A picture in the result (INCLUDEPICTURE) is what the field shows: it stays.
                    return result.Any(inline => inline is InlineImage) ? result : [new Field(instruction, text)];
            }
        }
        catch (Exception exception) when (exception is ArgumentException or DocumentValidationException)
        {
            return result;
        }
    }

    /// <summary>The words of a field instruction: quoted arguments without their quotes, switches as written.</summary>
    internal static List<string> FieldWords(string instruction)
    {
        var words = new List<string>();
        var i = 0;
        while (i < instruction.Length)
        {
            if (char.IsWhiteSpace(instruction[i]))
            {
                i++;
                continue;
            }

            var word = new StringBuilder();
            if (instruction[i] == '"')
            {
                i++;
                while (i < instruction.Length && instruction[i] != '"')
                {
                    if (instruction[i] == '\\' && i + 1 < instruction.Length && instruction[i + 1] is '"' or '\\')
                    {
                        i++;
                    }

                    word.Append(instruction[i++]);
                }

                i++;
            }
            else
            {
                while (i < instruction.Length && !char.IsWhiteSpace(instruction[i]))
                {
                    word.Append(instruction[i++]);
                }
            }

            words.Add(word.ToString());
        }

        return words;
    }

    // ---- bookmarks, pictures, notes, bands, comments ----

    private void AddBookmark(string name, bool end)
    {
        if (name.Length == 0 || _state.Destination != Destination.Body)
        {
            return;
        }

        var context = _state.Context;
        FlushRun(context);
        if (end && context.Inlines.Count > 0 && context.Inlines[^1] is Bookmark { } start && start.Name == name)
        {
            // Start and end together: a point.
            return;
        }

        try
        {
            context.Inlines.Add(end ? new BookmarkEnd(name) : new Bookmark(name));
        }
        catch (Exception exception) when (exception is ArgumentException or DocumentValidationException)
        {
            Warn("RTF: a bookmark with an invalid name is left out.");
        }
    }

    private void AddPicture(PictureBuilder picture)
    {
        if ((picture.Kind is not (ImageMediaType.Png or ImageMediaType.Jpeg) && !picture.Metafile)
            || _state.Destination is not (Destination.Body or Destination.ShapeInstance))
        {
            Warn("RTF: a picture other than PNG, JPEG, EMF or WMF (a bitmap, PICT) is left out.");
            return;
        }

        var data = picture.Data.ToArray();
        _mediaBytes += data.Length;
        if (_mediaBytes > ReaderGuard.MaxMediaBytesPerDocument || data.Length > ResourceLimits.Default.MaxImageBytes)
        {
            throw new DocumentValidationException("RTF: the pictures are too large.", "input");
        }

        if (picture.Metafile)
        {
            // ADR-0053 phase 6: an EMF or WMF becomes SVG, sized as the picture says.
            if (!ImageConversion.IsMetafile(data))
            {
                Warn("RTF: a damaged picture is left out.");
                return;
            }

            if (ImageConversion.ForReading(data, ImageMediaType.Png, "RTF", "picture", Warn, _media) is not { Type: ImageMediaType.Svg } svg)
            {
                return;
            }

            data = svg.Data;
            picture.Kind = ImageMediaType.Svg;
        }

        Length? Size(int goal, int scale) => goal > 0 ? Length.FromPoints(goal * (scale > 0 ? scale : 100) / 100.0 / 20.0) : null;
        try
        {
            var kind = picture.Kind!.Value;
            if (kind != ImageMediaType.Svg)
            {
                ImageMetadataReader.Read(data, kind);
            }

            Inline(new InlineImage(data, kind, Size(picture.Width, picture.ScaleX), Size(picture.Height, picture.ScaleY)));
        }
        catch (Exception exception) when (exception is ArgumentException or DocumentValidationException or ImageException or InvalidDataException or IndexOutOfRangeException)
        {
            Warn("RTF: a damaged picture is left out.");
        }
    }

    private void OpenContext(ContextKind kind, string? band)
    {
        if (_state.Destination != Destination.Body || _state.Context.Kind != ContextKind.Body)
        {
            // A note in a note or a header in a note is not something Word writes.
            if (_state.Context.Kind != ContextKind.Body)
            {
                Warn("RTF: a footnote or header inside a footnote or header is left out.");
            }

            _state.Destination = Destination.Skip;
            return;
        }

        FlushRun(_state.Context);
        var context = new Context(kind);
        _row = null;
        _state.Context = context;
        _state.OpenedContext = context;
        _state.Opened = true;
        _state.Key = band;
        _state.Para = default;
    }

    private void CloseContext(State closing, Context context)
    {
        _row = null;
        Align(context, 0);
        var blocks = context.Blocks.ToList();
        if (context.Kind == ContextKind.Note)
        {
            Inline(new Footnote(blocks.Count > 0 ? blocks : [new Paragraph([])]) { Kind = closing.Endnote ? NoteKind.Endnote : NoteKind.Footnote });
            return;
        }

        var empty = blocks.Count == 0 || (blocks is [Paragraph { Inlines.Count: 0 }]);
        var key = closing.Key switch
        {
            "headerr" => "header",
            "footerr" => "footer",
            var other => other!,
        };
        _bands[key] = empty ? null : new HeaderFooter(blocks);
    }

    private void FinishAnnotation(AnnotationBuilder annotation)
    {
        if (_collecting)
        {
            if (annotation.Reference is { } reference)
            {
                _annotations[reference] = annotation;
            }

            return;
        }

        if (annotation.Reference is { } started && _rangeStarts.Contains(started))
        {
            return;
        }

        Inline(MakeComment(_nextComment++, annotation));
    }

    private void CommentStart(string reference)
    {
        _rangeStarts.Add(reference);
        if (_collecting || !_annotations.TryGetValue(reference, out var annotation))
        {
            return;
        }

        var id = _nextComment++;
        _commentIds[reference] = id;
        Inline(MakeComment(id, annotation));
    }

    private static Comment MakeComment(int id, AnnotationBuilder annotation)
    {
        var paragraphs = annotation.Paragraphs.Select(paragraph => Clean(paragraph)).ToList();
        while (paragraphs.Count > 1 && paragraphs[^1].Length == 0)
        {
            paragraphs.RemoveAt(paragraphs.Count - 1);
        }

        return new Comment(id, annotation.Author is { Length: > 0 } author ? author : "Unknown", paragraphs)
        {
            Initials = annotation.Initials is { Length: > 0 } initials ? initials : null,
            Date = annotation.Date,
        };
    }

    // ---- sections and the document ----

    private void EndSection()
    {
        CountBlock();
        var context = _body;
        FlushRun(context);
        if (context.Inlines.Count > 0)
        {
            EndParagraph();
        }

        Align(context, 0);
        _sections.Add(BuildSection(context.Blocks.ToList()));
        _body = new Context(ContextKind.Body);
        _state.Context = _body;
        foreach (var state in _stack)
        {
            if (state.Context.Kind == ContextKind.Body)
            {
                state.Context = _body;
            }
        }

        _bands.Clear();
    }

    private Section BuildSection(List<Block> blocks)
    {
        foreach (var key in new[] { "header", "footer", "headerl", "footerl", "headerf", "footerf" })
        {
            _inherited[key] = _bands.TryGetValue(key, out var own) ? own : _inherited.GetValueOrDefault(key);
        }

        var setup = _section;
        var width = setup.Width > 0 ? setup.Width : PageSetup.Default.Width;
        var height = setup.Height > 0 ? setup.Height : PageSetup.Default.Height;
        var landscape = setup.Landscape || width > height;
        var section = new Section(blocks.Count > 0 ? blocks : [new Paragraph([])])
        {
            PageSize = new PageSize(Twips(Math.Min(width, height)), Twips(Math.Max(width, height))),
            Orientation = landscape ? PageOrientation.Landscape : PageOrientation.Portrait,
            Margins = new PageMargins(Twips(Math.Max(0, setup.Top)), Twips(Math.Max(0, setup.Right)), Twips(Math.Max(0, setup.Bottom)), Twips(Math.Max(0, setup.Left))),
            HeaderDistance = setup.HeaderDistance > 0 ? Twips(setup.HeaderDistance) : null,
            FooterDistance = setup.FooterDistance > 0 ? Twips(setup.FooterDistance) : null,
            StartType = setup.Start,
            PageNumberStart = setup.PageRestart ? Math.Max(1, setup.PageStart) : null,
            PageNumberFormat = setup.PageFormat,
            TextColumns = setup.Columns > 1 ? Math.Min(setup.Columns, 12) : null,
            LineNumbering = setup.LineCountBy > 0
                ? new LineNumbering
                {
                    CountBy = setup.LineCountBy,
                    Start = Math.Max(1, setup.LineStart),
                    Distance = setup.LineDistance > 0 ? Twips(setup.LineDistance) : Length.FromPoints(12),
                    Restart = setup.LineRestart,
                }
                : null,
            Header = _inherited["header"],
            Footer = _inherited["footer"],
            EvenHeader = _facing ? _inherited["headerl"] : null,
            EvenFooter = _facing ? _inherited["footerl"] : null,
            FirstHeader = setup.TitlePage ? _inherited["headerf"] : null,
            FirstFooter = setup.TitlePage ? _inherited["footerf"] : null,
        };
        return section;
    }

    private ReadResult Finish()
    {
        var context = _body;
        FlushRun(context);
        if (context.Inlines.Count > 0)
        {
            EndParagraph();
        }

        Align(context, 0);
        var blocks = context.Blocks.ToList();
        if (blocks.Count > 0 || _sections.Count == 0)
        {
            _sections.Add(BuildSection(blocks));
        }

        var metadata = new DocumentMetadata
        {
            Title = _info.GetValueOrDefault("title") is { Length: > 0 } title ? title : null,
            Subject = _info.GetValueOrDefault("subject") is { Length: > 0 } subject ? subject : null,
            Author = _info.GetValueOrDefault("author") is { Length: > 0 } author ? author : null,
            Keywords = _info.GetValueOrDefault("keywords") is { Length: > 0 } keywords
                ? keywords.Split(keywords.IndexOfAny(ListSeparators) >= 0 ? ListSeparators : WordSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null,
            Created = _created,
            Language = Language(_language),
            CustomProperties = _properties.Count > 0 ? _properties : null,
            Variables = _variables.Count > 0 ? _variables : null,
        };

        // Without \htmautsp Word adds the space after a paragraph and the space before the next.
        var defaults = new DocumentDefaults { FontSize = Length.FromPoints(_defaultSize / 2.0), AddParagraphSpacing = !_htmlAutoSpacing };
        if (_fonts.TryGetValue(_defaultFont, out var font) && font.Name.Length > 0)
        {
            defaults = defaults with { FontFamily = font.Name };
        }

        var document = new PortableDocument(metadata, _sections)
        {
            Defaults = defaults,
            Styles = StyleSheetStyles(),
            Numbering = [.. _definitions.Values],
        };
        return new ReadResult(document, _warnings);
    }

    private static readonly char[] ListSeparators = [',', ';'];
    private static readonly char[] WordSeparators = [' '];

    private static string? Language(int lcid)
    {
        if (lcid <= 0 || lcid == 1024)
        {
            return null;
        }

        try
        {
            var name = CultureInfo.GetCultureInfo(lcid).Name;
            return name.Length > 0 ? name : null;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static DateTimeOffset? Date(int year, int month, int day, int hour, int minute)
    {
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour is < 0 or > 23 || minute is < 0 or > 59)
        {
            return null;
        }

        return new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero);
    }

    /// <summary>The packed date and time of Word's binary format (DTTM), as revisions and comments carry it.</summary>
    private static DateTimeOffset? Dttm(long value)
        => Date((int)((value >> 20) & 511) + 1900, (int)((value >> 16) & 15), (int)((value >> 11) & 31), (int)((value >> 6) & 31), (int)(value & 63));

    private static Length Twips(int twips) => Length.FromPoints(twips / 20.0);

    private void Warn(string message)
    {
        if (!_collecting && _warned.Add(message))
        {
            _warnings.Add(new ReadWarning(message));
        }
    }

    // ---- state ----

    private enum Destination
    {
        Body,
        Skip,
        FontTable,
        ColorTable,
        StyleSheet,
        Info,
        InfoText,
        CreationTime,
        UserProperties,
        PropertyName,
        PropertyValue,
        Parts,
        Part,
        ListTable,
        List,
        ListLevel,
        LevelText,
        ListOverrideTable,
        ListOverride,
        DefaultCharacter,
        FieldGroup,
        FieldInstruction,
        Picture,
        ShapeInstance,
        NestTableProperties,
        BookmarkStart,
        BookmarkEnd,
        IndexEntry,
        AnnotationId,
        AnnotationAuthor,
        Annotation,
        AnnotationReference,
        AnnotationDate,
        RangeStart,
        RangeEnd,
        OldList,
    }

    private enum ContextKind
    {
        Body,
        Note,
        Band,
    }

    private enum BorderTarget
    {
        Top,
        Left,
        Bottom,
        Right,
        Box,
        Character,
        CellTop,
        CellLeft,
        CellBottom,
        CellRight,
    }

    private sealed class State
    {
        public Destination Destination;
        public bool Opened;

        // The group is an entry of the font table or style sheet.
        public bool Entry;
        public bool Starred;
        public bool IgnoreText;
        public bool Endnote;
        public int Uc = 1;
        public CharFormat Char = CharFormat.Plain;
        public ParaFormat Para;
        public StringBuilder? Text;
        public string? Key;
        public List<string>? Parts;
        public Context Context = null!;
        public Context? OpenedContext;
        public FieldBuilder? Field;
        public PictureBuilder? Picture;
        public AnnotationBuilder? Annotation;

        public State Clone()
        {
            var clone = (State)MemberwiseClone();
            clone.Opened = false;
            clone.Entry = false;
            clone.Starred = false;
            clone.OpenedContext = null;
            return clone;
        }
    }

    private readonly record struct Border(BorderStyle Style, int Width, int Color);

    private readonly record struct CharFormat(
        int Font,
        int Size,
        bool Bold,
        bool Italic,
        TextUnderlineStyle Underline,
        int UnderlineColor,
        TextStrikethrough Strike,
        TextBaseline Baseline,
        bool Caps,
        bool SmallCaps,
        bool Hidden,
        TextEffects Effects,
        int Color,
        int Background,
        int Highlight,
        int Spacing,
        int Scale,
        int Position,
        int Kerning,
        Border? Border,
        bool Revised,
        bool Deleted,
        int RevisionAuthor,
        long RevisionDate,
        int DeletionAuthor,
        long DeletionDate)
    {
        public static CharFormat Plain { get; } = new() { Font = -1 };
    }

    private readonly record struct ParaFormat(
        TextAlignment Alignment,
        int Left,
        int Right,
        int First,
        int Before,
        int After,
        int Line,
        bool LineMultiple,
        bool KeepNext,
        bool Keep,
        bool PageBreakBefore,
        bool? Widows,
        IReadOnlyList<TabStop>? Tabs,
        Border? Top,
        Border? LeftBorder,
        Border? Bottom,
        Border? RightBorder,
        int Background,
        bool InTable,
        int Depth,
        int List,
        int Level,
        int Outline,
        int Style,
        bool RightToLeft);

    private readonly record struct PageSetup(
        int Width,
        int Height,
        int Left,
        int Right,
        int Top,
        int Bottom,
        bool Landscape,
        SectionStartType Start,
        int HeaderDistance,
        int FooterDistance,
        bool PageRestart,
        int PageStart,
        int Columns,
        int LineCountBy,
        int LineDistance,
        int LineStart,
        LineNumberRestart LineRestart,
        bool TitlePage)
    {
        /// <summary>How the page numbers are shown (<c>\pgnlcrm</c> …); null for Arabic numerals.</summary>
        public ListNumberFormat? PageFormat { get; init; }

        /// <summary>The page RTF assumes when the file names none: Letter with Word's margins.</summary>
        public static PageSetup Default { get; } = new() { Width = 12240, Height = 15840, Left = 1800, Right = 1800, Top = 1440, Bottom = 1440, LineRestart = LineNumberRestart.NewPage };
    }

    private readonly record struct OldList(bool Active, bool Bullet, bool Continue, int Level, ListNumberFormat Format, int Start);

    private sealed class Context(ContextKind kind)
    {
        public ContextKind Kind { get; } = kind;

        public BlockCollector Blocks { get; } = new();

        public List<Inline> Inlines { get; set; } = [];

        public StringBuilder Run { get; } = new();

        public CharFormat RunFormat { get; set; }

        public List<TableBuilder> Tables { get; } = [];

        // Per context: a table in a footnote must not take the definition of the row around it.
        public Dictionary<int, RowDefinition> Rows { get; } = [];

        public ((int Kind, int Author, long Date) Key, int Id)? Revision { get; set; }

        public int Paragraphs { get; set; }

        public (int Left, int Depth)? ListIndent { get; set; }
    }

    private sealed class FieldBuilder(Context context, int start, int paragraphs)
    {
        public Context Context { get; } = context;

        public int Start { get; } = start;

        public int Paragraphs { get; } = paragraphs;

        public StringBuilder Instruction { get; } = new();
    }

    private sealed class PictureBuilder
    {
        private int _high = -1;

        public MemoryStream Data { get; } = new();

        public ImageMediaType? Kind { get; set; }

        /// <summary>An EMF (<c>\emfblip</c>) or WMF (<c>\wmetafile</c>), translated to SVG.</summary>
        public bool Metafile { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public int ScaleX { get; set; }

        public int ScaleY { get; set; }

        public void AddHex(ReadOnlySpan<byte> text)
        {
            foreach (var character in text)
            {
                var nibble = Hex(character);
                if (nibble < 0)
                {
                    continue;
                }

                if (_high < 0)
                {
                    _high = nibble;
                }
                else
                {
                    Data.WriteByte((byte)((_high << 4) | nibble));
                    _high = -1;
                }
            }
        }
    }

    private sealed class AnnotationBuilder(string? initials, string? author)
    {
        public string? Initials { get; } = initials;

        public string? Author { get; } = author;

        public string? Reference { get; set; }

        public DateTimeOffset? Date { get; set; }

        public List<StringBuilder> Paragraphs { get; } = [new StringBuilder()];
    }

    private sealed class ListEntry
    {
        public int Id { get; set; }

        public List<LevelEntry> Levels { get; } = [];
    }

    private sealed class LevelEntry
    {
        public int Format { get; set; }

        public int Start { get; set; } = 1;

        public int Follow { get; set; }

        public string Text { get; set; } = string.Empty;

        public bool Bold { get; set; }

        public int Color { get; set; }

        public int Font { get; set; } = -1;

        public bool Legal { get; set; }

        /// <summary>\li of the level in twips; null when it has none.</summary>
        public int? Left { get; set; }

        /// <summary>\fi of the level in twips; null when it has none.</summary>
        public int? First { get; set; }

        /// <summary>\levelold: Word 6's numbering, laid out by <see cref="OldIndent"/> and <see cref="OldSpace"/>.</summary>
        public bool Old { get; set; }

        public int OldIndent { get; set; }

        public int OldSpace { get; set; }
    }

    private sealed class RowDefinition
    {
        public int Left { get; set; }

        public int Gap { get; set; }

        public bool Header { get; set; }

        public bool Keep { get; set; }

        public int Height { get; set; }

        public List<CellDefinition> Cells { get; } = [];
    }

    private sealed class CellDefinition
    {
        public int Edge { get; set; }

        public bool VerticalFirst { get; set; }

        public bool VerticalContinue { get; set; }

        public bool HorizontalFirst { get; set; }

        public bool HorizontalContinue { get; set; }

        public int Background { get; set; }

        public TableCellVerticalAlignment Alignment { get; set; }

        public bool HasBorders { get; set; }

        public Border? Top { get; set; }

        public Border? Left { get; set; }

        public Border? Bottom { get; set; }

        public Border? Right { get; set; }
    }

    private sealed class CellBuilder(List<Block> blocks, int span, CellDefinition? definition)
    {
        public int ColumnSpan { get; set; } = span;

        public int RowSpan { get; set; } = 1;

        public TableCell Build(RtfReader reader, bool uniformBorders)
        {
            var cell = blocks.Count > 0 ? new TableCell(blocks) : new TableCell(string.Empty);
            ParagraphBorders? borders = null;
            if (!uniformBorders && definition is { HasBorders: true })
            {
                borders = new ParagraphBorders
                {
                    Top = definition.Top is { } top ? reader.BorderOf(top) : null,
                    Left = definition.Left is { } left ? reader.BorderOf(left) : null,
                    Bottom = definition.Bottom is { } bottom ? reader.BorderOf(bottom) : null,
                    Right = definition.Right is { } right ? reader.BorderOf(right) : null,
                };
            }

            return cell with
            {
                ColumnSpan = ColumnSpan,
                RowSpan = RowSpan,
                Background = definition is null ? null : reader.ColorAt(definition.Background),
                VerticalAlignment = definition?.Alignment ?? TableCellVerticalAlignment.Top,
                Borders = borders,
            };
        }
    }

    private sealed class TableBuilder
    {
        public BlockCollector Cell { get; private set; } = new();

        public List<List<Block>> Cells { get; private set; } = [];

        public List<(List<List<Block>> Cells, RowDefinition? Definition)> Rows { get; } = [];

        public void EndCell()
        {
            Cells.Add(Cell.ToList());
            Cell = new BlockCollector();
        }

        public void EndRow(RowDefinition? definition)
        {
            if (!Cell.IsEmpty)
            {
                EndCell();
            }

            if (Cells.Count > 0)
            {
                Rows.Add((Cells, definition));
            }

            Cells = [];
        }
    }
}
