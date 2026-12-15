using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>
/// Builds the RTF text of a document. The body is written first, so the font, colour, list and author tables of the
/// header hold what the body used. Paragraphs and runs state their formatting in full after <c>\pard\plain</c>: an RTF
/// reader does not take it from the style sheet, which names the styles only (with their formatting for Word's list).
/// </summary>
internal sealed class RtfBuilder(PortableDocument document, RtfWriteOptions options, UnsupportedFeatureHandler handler, CancellationToken cancellationToken)
{
    private const int FirstNamedStyle = 7;

    private readonly StringBuilder _out = new();
    private readonly List<string> _fonts = [];
    private readonly Dictionary<string, int> _fontIndex = new(StringComparer.Ordinal);
    private readonly List<Color> _colors = [];
    private readonly Dictionary<Color, int> _colorIndex = [];
    private readonly List<string> _authors = ["Unknown"];
    private readonly Dictionary<string, int> _styleIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _characterStyleIndex = new(StringComparer.Ordinal);
    private readonly List<NumberingDefinition> _lists = [];
    private readonly Dictionary<string, int> _listIndex = new(StringComparer.Ordinal);
    private readonly ListCounters _counters = new();
    private readonly NumberingLookup _numbering = new(document.Numbering);
    private readonly ParagraphSpacing _spacing = new();
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly IReadOnlySet<string> _bookmarkRanges = BookmarkScan.Collect(document).RangeNames;
    private readonly MarkScan.MarkInfo<Comment> _comments = CommentScan.Collect(document);
    private readonly MarkScan.MarkInfo<TrackedChange> _revisions = RevisionScan.Collect(document);
    private readonly HashSet<object> _bodyMarks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, Comment> _openComments = [];
    private readonly List<TrackedChange> _openRevisions = [];
    private readonly bool _applyDefaults = document.SourcePackage is null;

    // A paragraph of no list, to ask the spacing whether a block outside a paragraph is compact (in a table or band).
    private static readonly Paragraph Probe = new([]);

    private static readonly HeaderFooter EmptyBand = new(Array.Empty<Block>());

    private readonly bool _evenAndOdd = document.Sections.Any(section => section.EvenHeader is not null || section.EvenFooter is not null);
    private bool _headerSeen;
    private bool _footerSeen;

    // Two tables in a row would join in RTF: the second one gets an empty paragraph before it, as Word does.
    private bool _afterTable;

    private int _tableDepth;
    private int _listLevel;
    private bool _inBody = true;
    private string? _pendingBreak;

    // Where the last paragraph's \par ends, so a cell's last paragraph can end with \cell instead.
    private int _lastParagraphEnd = -1;

    internal string Build()
    {
        _bodyMarks.UnionWith(_comments.Body);
        _bodyMarks.UnionWith(_revisions.Body);
        _fontIndex[document.Defaults.FontFamily] = 0;
        _fonts.Add(document.Defaults.FontFamily);
        for (var level = 1; level <= 6; level++)
        {
            _styleIndex[Heading.StyleNameFor((HeadingLevel)level)] = level;
        }

        foreach (var style in document.Styles)
        {
            if (style.StyleName is { Length: > 0 } name && !_styleIndex.ContainsKey(name))
            {
                _styleIndex[name] = FirstNamedStyle + _styleIndex.Count - 6;
            }
        }

        // Character styles are numbered after the paragraph styles (one number space in RTF).
        var nextStyle = _styleIndex.Values.Max() + 1;
        foreach (var style in document.CharacterStyles)
        {
            _characterStyleIndex.TryAdd(style.Name, nextStyle + _characterStyleIndex.Count);
        }

        var body = Body();
        var styles = StyleSheet();
        var lists = ListTables();

        var rtf = new StringBuilder(body.Length + 4096);
        rtf.Append(@"{\rtf1\ansi\ansicpg1252\deff0\uc1").Append('\n');
        rtf.Append(@"{\fonttbl");
        for (var i = 0; i < _fonts.Count; i++)
        {
            rtf.Append(@"{\f").Append(i).Append(@"\fnil\fcharset0 ").Append(Name(_fonts[i])).Append(";}");
        }

        rtf.Append("}\n{\\colortbl;");
        foreach (var color in _colors)
        {
            rtf.Append(@"\red").Append(color.Red).Append(@"\green").Append(color.Green).Append(@"\blue").Append(color.Blue).Append(';');
        }

        // The default character formatting, so a reader knows the size the runs are written against.
        rtf.Append("}\n{\\*\\defchp\\f0\\fs").Append(Math.Max(1, (int)Math.Round(document.Defaults.FontSize.Points * 2))).Append("}\n");
        rtf.Append(styles).Append(lists);
        if (_authors.Count > 1)
        {
            rtf.Append(@"{\*\revtbl");
            foreach (var author in _authors)
            {
                rtf.Append('{').Append(Name(author)).Append(";}");
            }

            rtf.Append("}\n");
        }

        rtf.Append(Info());
        var first = document.Sections[0];
        var (width, height) = PageDimensions(first);
        rtf.Append(@"\paperw").Append(width).Append(@"\paperh").Append(height)
            .Append(@"\margl").Append(Twips(first.Margins.Left)).Append(@"\margr").Append(Twips(first.Margins.Right))
            .Append(@"\margt").Append(Twips(first.Margins.Top)).Append(@"\margb").Append(Twips(first.Margins.Bottom))
            .Append(@"\deftab720\widowctrl\ftnbj\aenddoc\fet2");
        if (!document.Defaults.AddParagraphSpacing)
        {
            // The gap between two paragraphs is the larger of their spaces, as Word lays out a DOCX without
            // w:doNotUseHTMLParagraphAutoSpacing (and writes this word for it); without it Word adds them up.
            rtf.Append(@"\htmautsp");
        }

        // The tab after a list number goes to the item's hanging indent, as Word lays out a DOCX (and writes this word
        // for it); without it Word takes the next tab stop, a right-aligned one at the end of a contents line included.
        rtf.Append(@"\noindnmbrts");

        if (_evenAndOdd)
        {
            rtf.Append(@"\facingp");
        }

        if (Language() is { } language)
        {
            rtf.Append(@"\deflang").Append(language);
        }

        rtf.Append('\n').Append(body).Append("}\n");
        return rtf.ToString();
    }

    // ---- header tables ----

    private string Info()
    {
        var metadata = document.Metadata;
        var info = new StringBuilder(@"{\info");
        void Add(string keyword, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                info.Append(@"{\").Append(keyword).Append(' ').Append(Escape(value)).Append('}');
            }
        }

        Add("title", metadata.Title);
        Add("subject", metadata.Subject);
        Add("author", metadata.Author);
        Add("keywords", metadata.Keywords is { Count: > 0 } keywords ? string.Join(", ", keywords) : null);
        if (metadata.Created is { } created)
        {
            var utc = created.UtcDateTime;
            info.Append(@"{\creatim\yr").Append(utc.Year).Append(@"\mo").Append(utc.Month).Append(@"\dy").Append(utc.Day)
                .Append(@"\hr").Append(utc.Hour).Append(@"\min").Append(utc.Minute).Append('}');
        }

        info.Append("}\n");
        if (metadata.CustomProperties is { Count: > 0 } properties)
        {
            info.Append(@"{\*\userprops");
            foreach (var (name, value) in properties)
            {
                info.Append(@"{\propname ").Append(Escape(name)).Append(@"}\proptype30{\staticval ").Append(Escape(value)).Append('}');
            }

            info.Append("}\n");
        }

        foreach (var (name, value) in metadata.Variables ?? new Dictionary<string, string>())
        {
            info.Append(@"{\*\docvar {").Append(Escape(name)).Append("}{").Append(Escape(value)).Append("}}\n");
        }

        return info.ToString();
    }

    private int? Language()
    {
        if (document.Metadata.Language is not { Length: > 0 } language)
        {
            return null;
        }

        try
        {
            // 4096 is the LCID of a culture Windows has no number for.
            var lcid = CultureInfo.GetCultureInfo(language).LCID;
            return lcid is 4096 or 127 ? null : lcid;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private string StyleSheet()
    {
        var sheet = new StringBuilder("{\\stylesheet{\\s0\\snext0 Normal;}\n");
        for (var level = 1; level <= 6; level++)
        {
            var name = Heading.StyleNameFor((HeadingLevel)level);
            var style = HeadingStyle(document.Styles.FirstOrDefault(each => each.StyleName == name) ?? ParagraphStyle.Default, (HeadingLevel)level);
            sheet.Append(@"{\s").Append(level).Append(@"\outlinelevel").Append(level - 1);
            ParagraphProperties(sheet, style, compact: false);
            RunProperties(sheet, RunFormatResolver.Resolve(new TextRun(string.Empty), style, null));
            sheet.Append(@"\sbasedon0\snext0 heading ").Append(level).Append(";}\n");
        }

        foreach (var style in document.Styles)
        {
            if (style.StyleName is not { Length: > 0 } name || _styleIndex[name] < FirstNamedStyle)
            {
                continue;
            }

            sheet.Append(@"{\s").Append(_styleIndex[name]);
            ParagraphProperties(sheet, style, compact: false);
            RunProperties(sheet, RunFormatResolver.Resolve(new TextRun(string.Empty), style, null));
            sheet.Append(@"\sbasedon0\snext0 ").Append(Name(name)).Append(";}\n");
        }

        foreach (var (name, number) in _characterStyleIndex)
        {
            if (RunFormatResolver.Find(document.CharacterStyles, name) is { } style)
            {
                sheet.Append(@"{\*\cs").Append(number).Append(@"\additive").Append(CharacterStyleProperties(style)).Append(' ').Append(Name(style.Name)).Append(";}\n");
            }
        }

        return sheet.Append("}\n").ToString();
    }

    private string ListTables()
    {
        if (_lists.Count == 0)
        {
            return string.Empty;
        }

        var table = new StringBuilder("{\\*\\listtable");
        for (var index = 0; index < _lists.Count; index++)
        {
            table.Append("\n{\\list\\listtemplateid").Append(index + 1);
            for (var level = 0; level < NumberingDefinition.MaxLevels; level++)
            {
                var spec = _lists[index].Levels[level];
                var bullet = spec.Kind == ListKind.Bullet;
                var format = bullet ? 23 : spec.Format switch
                {
                    ListNumberFormat.UpperRoman => 1,
                    ListNumberFormat.LowerRoman => 2,
                    ListNumberFormat.UpperLetter => 3,
                    ListNumberFormat.LowerLetter => 4,
                    ListNumberFormat.DecimalZero => 22,
                    _ => 0,
                };
                table.Append(@"{\listlevel\levelnfc").Append(format).Append(@"\levelnfcn").Append(format)
                    .Append(@"\leveljc0\leveljcn0\levelfollow").Append((int)spec.Suffix)
                    .Append(@"\levelstartat").Append(bullet ? 1 : spec.Start);
                if (!bullet && spec.LegalNumbering)
                {
                    table.Append(@"\levellegal1");
                }

                table.Append(bullet
                    ? @"{\leveltext\'01" + Escape(spec.Label ?? BulletText(level)) + ";}{\\levelnumbers;}"
                    : LevelText(spec.Label ?? ListNumbers.DefaultPattern(level)));
                if (spec.NumberBold)
                {
                    table.Append(@"\b");
                }

                if (spec.NumberColor is { } color)
                {
                    table.Append(@"\cf").Append(ColorIndex(color));
                }

                table.Append(@"\fi").Append(Twips(Length.FromPoints(ListIndents.FirstLine(spec))))
                    .Append(@"\li").Append(Twips(Length.FromPoints(ListIndents.Left(spec, level)))).Append('}');
            }

            table.Append(@"\listid").Append(index + 1).Append("}");
        }

        table.Append("}\n{\\*\\listoverridetable");
        for (var index = 0; index < _lists.Count; index++)
        {
            table.Append(@"{\listoverride\listid").Append(index + 1).Append(@"\listoverridecount0\ls").Append(index + 1).Append('}');
        }

        return table.Append("}\n").ToString();
    }

    // ---- body ----

    private string Body()
    {
        for (var index = 0; index < document.Sections.Count; index++)
        {
            var section = document.Sections[index];
            if (index > 0)
            {
                FlushBreak();
                _out.Append(@"\sect").Append('\n');
            }

            SectionProperties(section);
            Blocks(section.Blocks, Available(section));
        }

        FlushBreak();
        return _out.ToString();
    }

    private void SectionProperties(Section section)
    {
        var (width, height) = PageDimensions(section);
        _out.Append(@"\sectd").Append(section.StartType switch
        {
            SectionStartType.Continuous => @"\sbknone",
            SectionStartType.OddPage => @"\sbkodd",
            SectionStartType.EvenPage => @"\sbkeven",
            _ => @"\sbkpage",
        });
        _out.Append(@"\pgwsxn").Append(width).Append(@"\pghsxn").Append(height)
            .Append(@"\marglsxn").Append(Twips(section.Margins.Left)).Append(@"\margrsxn").Append(Twips(section.Margins.Right))
            .Append(@"\margtsxn").Append(Twips(section.Margins.Top)).Append(@"\margbsxn").Append(Twips(section.Margins.Bottom))
            .Append(@"\headery").Append(Twips(section.HeaderDistance ?? Typography.HeaderFooterDistance))
            .Append(@"\footery").Append(Twips(section.FooterDistance ?? Typography.HeaderFooterDistance));
        if (section.Orientation == PageOrientation.Landscape)
        {
            _out.Append(@"\lndscpsxn");
        }

        if (section.PageNumberStart is { } start)
        {
            _out.Append(@"\pgnrestart\pgnstarts").Append(start);
        }

        _out.Append(section.PageNumberFormat switch
        {
            ListNumberFormat.LowerRoman => @"\pgnlcrm",
            ListNumberFormat.UpperRoman => @"\pgnucrm",
            ListNumberFormat.LowerLetter => @"\pgnlcltr",
            ListNumberFormat.UpperLetter => @"\pgnucltr",
            _ => string.Empty,
        });

        if (section.TextColumns is > 1 and var columns)
        {
            _out.Append(@"\cols").Append(columns);
        }

        if (section.LineNumbering is { } numbering)
        {
            _out.Append(@"\linemod").Append(numbering.CountBy).Append(@"\linex").Append(Twips(numbering.Distance))
                .Append(@"\linestarts").Append(numbering.Start).Append(numbering.Restart switch
                {
                    LineNumberRestart.Continuous => @"\linecont",
                    LineNumberRestart.NewSection => @"\linerestart",
                    _ => @"\lineppage",
                });
        }

        if (section.FirstHeader is not null || section.FirstFooter is not null)
        {
            _out.Append(@"\titlepg");
        }

        if (section.PageBorders is not null)
        {
            Report("page borders");
        }

        _out.Append('\n');
        // A section without a band inherits the previous section's, so it gets an empty one once an earlier section had
        // one; and even pages are a setting of the whole document, so a section without even bands repeats its default.
        var even = _evenAndOdd;
        var available = Available(section);
        var header = section.Header ?? (_headerSeen ? EmptyBand : null);
        var footer = section.Footer ?? (_footerSeen ? EmptyBand : null);
        _headerSeen |= section.Header is not null;
        _footerSeen |= section.Footer is not null;
        Band(even ? "headerr" : "header", header, available);
        Band(even ? "footerr" : "footer", footer, available);
        Band("headerl", even ? section.EvenHeader ?? header : null, available);
        Band("footerl", even ? section.EvenFooter ?? footer : null, available);
        Band("headerf", section.FirstHeader, available);
        Band("footerf", section.FirstFooter, available);
    }

    private void Band(string keyword, HeaderFooter? band, double available)
    {
        if (band is null)
        {
            return;
        }

        _out.Append(@"{\").Append(keyword).Append('\n');
        var inBody = _inBody;
        _inBody = false;
        using (_spacing.EnterCompact())
        {
            Blocks(band.Blocks, available);
        }

        FlushBreak();
        _inBody = inBody;
        _out.Append("}\n");
    }

    private double Available(Section section)
        => Math.Max(1, (PageDimensions(section).Width - Twips(section.Margins.Left) - Twips(section.Margins.Right)) / 20.0);

    private (int Width, int Height) PageDimensions(Section section)
    {
        var landscape = section.Orientation == PageOrientation.Landscape;
        var width = landscape ? section.PageSize.Height : section.PageSize.Width;
        var height = landscape ? section.PageSize.Width : section.PageSize.Height;
        return (Twips(width), Twips(height));
    }

    private void Blocks(IReadOnlyList<Block> blocks, double available)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReaderGuard.EnsureStack();
        foreach (var block in blocks)
        {
            Block(block, available);
        }
    }

    private void Block(Block block, double available)
    {
        switch (block)
        {
            case Paragraph paragraph:
                Paragraph(StyleOf(paragraph), paragraph.Inlines, _spacing.IsCompact(paragraph), null);
                break;
            case Heading heading:
                Paragraph(HeadingStyle(heading.Style, heading.Level), heading.Inlines, compact: false, null, outline: (int)heading.Level - 1);
                break;
            case ListBlock list:
                List(list, available);
                break;
            case TableBlock table:
                FlushBreak();
                if (_afterTable)
                {
                    Paragraph(ParagraphStyle.Default with { SpaceAfter = Length.Zero }, [], compact: true, null);
                }

                Table(table, available);
                _afterTable = true;
                break;
            case ImageBlock image:
                Paragraph(ParagraphStyle.Default, [new InlineImage(image)], _spacing.IsCompact(Probe), null);
                break;
            case TableOfContents contents:
                if (contents.Title is { Length: > 0 } title)
                {
                    Paragraph(ParagraphStyle.Default with { Bold = true, FontSize = Typography.HeadingSize(HeadingLevel.Level1) }, [new TextRun(title)], compact: false, null);
                }

                var tocCode = $"TOC \\o \"1-{contents.MaxLevel}\" \\h \\z \\u";
                if (contents.Entries is { Count: > 0 } entries)
                {
                    // The entries the source showed are the field's result, as Word writes it: the field opens in the
                    // first entry and closes after the last.
                    for (var index = 0; index < entries.Count; index++)
                    {
                        var entry = entries[index];
                        Paragraph(
                            StyleOf(entry),
                            entry.Inlines,
                            _spacing.IsCompact(entry),
                            null,
                            before: index == 0 ? @"{\field{\*\fldinst " + Escape(tocCode) + @"}{\fldrslt " : null,
                            after: index == entries.Count - 1 ? "}}" : null);
                    }

                    break;
                }

                Paragraph(ParagraphStyle.Default, [new Field(tocCode, string.Empty)], compact: false, null);
                Notice("a table of contents is written as a field without entries; Word fills it when the fields are updated.");
                break;
            case PageBreak:
                FlushBreak();
                _pendingBreak = @"\page";
                break;
            case ColumnBreak:
                FlushBreak();
                _pendingBreak = @"\column";
                break;
            default:
                Report(block.GetType().Name);
                break;
        }
    }

    /// <summary>A break the model holds as a block is written at the start of the next paragraph, as Word does.</summary>
    private void FlushBreak()
    {
        if (_pendingBreak is not null)
        {
            Paragraph(ParagraphStyle.Default with { SpaceAfter = Length.Zero }, [], compact: true, null);
        }
    }

    private ParagraphStyle StyleOf(Paragraph paragraph)
    {
        if (ParagraphStyleResolver.TryResolve(paragraph.Style, paragraph.SourceStyleBase, document.Styles, document.SourceStyles, out var effective, out _))
        {
            return effective;
        }

        return _applyDefaults || paragraph.Style.StyleName is null
            ? ParagraphStyleResolver.ApplyDefaults(paragraph.Style, document.Defaults.ParagraphStyle)
            : paragraph.Style;
    }

    private static ParagraphStyle HeadingStyle(ParagraphStyle style, HeadingLevel level) => style with
    {
        Bold = style.Bold ?? true,
        FontSize = style.FontSize ?? Typography.HeadingSize(level),
        SpaceBefore = style.SpaceBefore ?? Typography.HeadingSpaceBefore,
        SpaceAfter = style.SpaceAfter ?? Typography.HeadingSpaceAfter,
        KeepWithNext = style.KeepWithNext ?? true,
    };

    /// <summary>A paragraph; <c>marker</c> holds the list (table index, level) and marker text of a list item's first paragraph.</summary>
    private void Paragraph(ParagraphStyle style, IReadOnlyList<Inline> inlines, bool compact, (int List, int Level, string Text, NumberingLevel Spec)? marker, int? outline = null, string? before = null, string? after = null)
    {
        _afterTable = false;
        var start = _out.Length;
        _out.Append(@"\pard\plain");
        if (_tableDepth > 0)
        {
            _out.Append(@"\intbl");
            if (_tableDepth > 1)
            {
                _out.Append(@"\itap").Append(_tableDepth);
            }
        }

        if (style.StyleName is { Length: > 0 } name && _styleIndex.TryGetValue(name, out var index))
        {
            _out.Append(@"\s").Append(index);
        }

        if (outline is { } level)
        {
            _out.Append(@"\outlinelevel").Append(level);
        }

        ParagraphProperties(_out, style, compact);
        if (marker is { } list)
        {
            // A list paragraph states even a zero indent, as Word does: without it a reader may take the level's.
            if ((style.LeftIndent?.Points ?? 0) == 0)
            {
                _out.Append(@"\li0");
            }

            if ((style.FirstLineIndent?.Points ?? 0) == 0)
            {
                _out.Append(@"\fi0");
            }

            _out.Append(@"\ls").Append(list.List).Append(@"\ilvl").Append(list.Level);
        }

        // The paragraph mark takes the paragraph's run formatting under its own font (its size sets the height of an
        // empty line); a list's number has the mark's formatting, as in Word.
        var mark = RunFormatResolver.Resolve(new TextRun(string.Empty) { FontFamily = style.MarkFontFamily, FontSize = style.MarkFontSize, Bold = style.MarkBold }, style, null);
        RunProperties(_out, mark);
        _out.Append(' ');
        var properties = _out.ToString(start, _out.Length - start);
        if (marker is { } item)
        {
            // The marker as text for readers without list tables; RTF readers that know them skip \listtext.
            _out.Append(@"{\listtext\pard\plain");
            RunProperties(_out, new TextRun(string.Empty)
            {
                FontFamily = mark.FontFamily,
                FontSize = mark.FontSize,
                Bold = item.Spec.NumberBold || mark.Bold == true,
                Color = item.Spec.NumberColor ?? mark.Color,
            });
            _out.Append(' ').Append(Escape(item.Text)).Append(item.Spec.Suffix switch
            {
                ListSuffix.Space => " ",
                ListSuffix.Nothing => string.Empty,
                _ => @"\tab",
            }).Append('}');
        }

        if (_pendingBreak is not null)
        {
            _out.Append(_pendingBreak).Append(' ');
            _pendingBreak = null;
        }

        // (before and after: the start and end of a field whose result runs over several paragraphs)
        _out.Append(before);
        Inlines(inlines, style);
        if (after is not null)
        {
            // The field's group began in an earlier paragraph: closing it restores that paragraph's formatting, so
            // this one's is stated again before its mark, as Word writes it.
            _out.Append(after).Append(properties);
        }

        // A tracked change without an end ends with its paragraph.
        _openRevisions.RemoveAll(open => !_revisions.EndedIds.Contains(open.Id));

        _out.Append(@"\par").Append('\n');
        _lastParagraphEnd = _out.Length;
    }

    private void ParagraphProperties(StringBuilder output, ParagraphStyle style, bool compact)
    {
        output.Append((style.Alignment ?? TextAlignment.Left) switch
        {
            TextAlignment.Center => @"\qc",
            TextAlignment.Right => @"\qr",
            TextAlignment.Justify => @"\qj",
            _ => @"\ql",
        });
        if (style.RightToLeft == true)
        {
            output.Append(@"\rtlpar");
        }

        Twip(output, @"\li", style.LeftIndent);
        Twip(output, @"\ri", style.RightIndent);
        Twip(output, @"\fi", style.FirstLineIndent);
        Twip(output, @"\sb", style.SpaceBefore);
        output.Append(@"\sa").Append(Twips(Length.FromPoints(ParagraphSpacing.SpaceAfter(style, compact))));
        switch (style.LineSpacing)
        {
            case { Rule: LineSpacingRule.Multiple } multiple:
                output.Append(@"\sl").Append((int)Math.Round(multiple.Factor * 240)).Append(@"\slmult1");
                break;
            case { Rule: LineSpacingRule.AtLeast } atLeast:
                output.Append(@"\sl").Append(Twips(atLeast.Height)).Append(@"\slmult0");
                break;
            case { Rule: LineSpacingRule.Exactly } exactly:
                output.Append(@"\sl-").Append(Twips(exactly.Height)).Append(@"\slmult0");
                break;
        }

        if (style.KeepWithNext == true)
        {
            output.Append(@"\keepn");
        }

        if (style.KeepTogether == true)
        {
            output.Append(@"\keep");
        }

        if (style.PageBreakBefore == true)
        {
            output.Append(@"\pagebb");
        }

        if (style.WidowControl is { } widows)
        {
            output.Append(widows ? @"\widctlpar" : @"\nowidctlpar");
        }

        foreach (var tab in style.TabStops ?? [])
        {
            output.Append(tab.Alignment switch
            {
                TabStopAlignment.Center => @"\tqc",
                TabStopAlignment.Right => @"\tqr",
                TabStopAlignment.Decimal => @"\tqdec",
                _ => string.Empty,
            });
            output.Append(tab.Leader switch
            {
                TabStopLeader.Dot => @"\tldot",
                TabStopLeader.Hyphen => @"\tlhyph",
                TabStopLeader.Underscore => @"\tlul",
                _ => string.Empty,
            });
            output.Append(@"\tx").Append(Twips(tab.Position));
        }

        if (style.Borders is { } borders)
        {
            Border(output, @"\brdrt", borders.Top);
            Border(output, @"\brdrl", borders.Left);
            Border(output, @"\brdrb", borders.Bottom);
            Border(output, @"\brdrr", borders.Right);
        }

        if (style.Background is { } background)
        {
            output.Append(@"\cbpat").Append(ColorIndex(background));
        }
    }

    private void Border(StringBuilder output, string side, ParagraphBorder? border)
    {
        if (border is null || border.Style == BorderStyle.None)
        {
            return;
        }

        output.Append(side).Append(border.Style switch
        {
            BorderStyle.Double => @"\brdrdb",
            BorderStyle.Dotted => @"\brdrdot",
            BorderStyle.Dashed => @"\brdrdash",
            _ => @"\brdrs",
        });

        // RTF limits a border to 75 twips (3.75 pt).
        output.Append(@"\brdrw").Append(Math.Clamp(Twips(border.Width), 1, 75)).Append(@"\brdrcf").Append(ColorIndex(border.Color));
    }

    /// <summary>The formatting a character style sets (font and size only when it sets them).</summary>
    private string CharacterStyleProperties(CharacterStyle style)
    {
        var properties = new StringBuilder();
        RunProperties(properties, RunFormatResolver.Resolve(new TextRun(string.Empty), null, style));
        var text = properties.ToString();
        // RunProperties begins with \fN\fsN: a style that sets neither leaves them to the run.
        var fontEnd = text.IndexOf(@"\fs", StringComparison.Ordinal);
        var sizeEnd = fontEnd + 3;
        while (sizeEnd < text.Length && char.IsAsciiDigit(text[sizeEnd]))
        {
            sizeEnd++;
        }

        return (RunFormatResolver.FontName(style.FontFamily) is null ? string.Empty : text[..fontEnd])
            + (style.FontSize is null ? string.Empty : text[fontEnd..sizeEnd])
            + text[sizeEnd..];
    }

    private void RunProperties(StringBuilder output, TextRun run)
    {
        output.Append(@"\f").Append(FontIndex(run.FontFamily ?? document.Defaults.FontFamily));
        output.Append(@"\fs").Append(Math.Max(1, (int)Math.Round((run.FontSize ?? document.Defaults.FontSize).Points * 2)));
        if ((run.Color ?? document.Defaults.TextColor) is var color && color != Color.Black)
        {
            output.Append(@"\cf").Append(ColorIndex(color));
        }

        if (run.Bold == true)
        {
            output.Append(@"\b");
        }

        if (run.Italic == true)
        {
            output.Append(@"\i");
        }

        output.Append(run.UnderlineStyle switch
        {
            TextUnderlineStyle.Single => @"\ul",
            TextUnderlineStyle.Double => @"\uldb",
            TextUnderlineStyle.Dotted => @"\uld",
            TextUnderlineStyle.Dashed => @"\uldash",
            TextUnderlineStyle.Wave => @"\ulwave",
            _ => string.Empty,
        });
        if (run.UnderlineColor is { } underlineColor && run.UnderlineStyle is not (null or TextUnderlineStyle.None))
        {
            output.Append(@"\ulc").Append(ColorIndex(underlineColor));
        }

        output.Append(run.Strikethrough switch
        {
            TextStrikethrough.Single => @"\strike",
            TextStrikethrough.Double => @"\striked1",
            _ => string.Empty,
        });
        output.Append(run.Baseline switch
        {
            TextBaseline.Superscript => @"\super",
            TextBaseline.Subscript => @"\sub",
            _ => string.Empty,
        });
        if (run.AllCaps == true)
        {
            output.Append(@"\caps");
        }

        if (run.SmallCaps == true)
        {
            output.Append(@"\scaps");
        }

        if (run.Hidden == true)
        {
            output.Append(@"\v");
        }

        if (run.Effects is { } effects)
        {
            output.Append(effects.HasFlag(TextEffects.Outline) ? @"\outl" : string.Empty)
                .Append(effects.HasFlag(TextEffects.Shadow) ? @"\shad" : string.Empty)
                .Append(effects.HasFlag(TextEffects.Emboss) ? @"\embo" : string.Empty)
                .Append(effects.HasFlag(TextEffects.Engrave) ? @"\impr" : string.Empty);
        }

        if (run.Background is { } background)
        {
            output.Append(@"\chcbpat").Append(ColorIndex(background));
        }

        if (run.Highlight is { } highlight)
        {
            output.Append(@"\highlight").Append(ColorIndex(highlight));
        }

        if (run.CharacterSpacing is { } spacing)
        {
            output.Append(@"\expndtw").Append(Twips(spacing));
        }

        if (run.HorizontalScaling is { } scaling)
        {
            output.Append(@"\charscalex").Append((int)Math.Round(scaling));
        }

        if (run.Position is { } position && position.Points != 0)
        {
            output.Append(position.Points > 0 ? @"\up" : @"\dn").Append((int)Math.Round(Math.Abs(position.Points) * 2));
        }

        if (run.Kerning is { } kerning)
        {
            output.Append(@"\kerning").Append((int)Math.Round(kerning.Points * 2));
        }

        if (run.Border is { } border)
        {
            output.Append(@"\chbrdr");
            Border(output, string.Empty, border);
        }
    }

    // ---- inline content ----

    private void Inlines(IEnumerable<Inline> inlines, ParagraphStyle style)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case TextRun run:
                    Run(run, style);
                    break;
                case Hyperlink link:
                    var target = link.Target;
                    if (!ReaderGuard.IsAllowedLinkTarget(target))
                    {
                        Report("a link with a disallowed target (kept as text)");
                        Inlines(link.Inlines, style);
                        break;
                    }

                    var instruction = target.StartsWith('#')
                        ? "HYPERLINK \\l \"" + FieldText(target[1..]) + "\""
                        : "HYPERLINK \"" + FieldText(target) + "\"";
                    // A link to a bookmark carries an empty data field, as Word writes it: without one, Word rebuilds
                    // the field while it reads the file, and a page reference inside it (a table of contents entry)
                    // is calculated before there are pages and shows 1.
                    _out.Append(@"{\field{\*\fldinst ").Append(Escape(instruction))
                        .Append(target.StartsWith('#') ? @"{\*\datafield }" : string.Empty).Append(@"}{\fldrslt ");
                    Inlines(link.Inlines, style);
                    _out.Append("}}");
                    break;
                case Bookmark bookmark:
                    _out.Append(@"{\*\bkmkstart ").Append(Escape(bookmark.Name)).Append('}');
                    if (!_bookmarkRanges.Contains(bookmark.Name))
                    {
                        _out.Append(@"{\*\bkmkend ").Append(Escape(bookmark.Name)).Append('}');
                    }

                    break;
                case BookmarkEnd end:
                    _out.Append(@"{\*\bkmkend ").Append(Escape(end.Name)).Append('}');
                    break;
                case InlineImage image:
                    Picture(image.Image);
                    break;
                case Footnote note:
                    Note(note, style);
                    break;
                case PageNumberField:
                    Field("PAGE", "1", style);
                    break;
                case PageCountField:
                    Field("NUMPAGES", "1", style);
                    break;
                case DateField date:
                    Field(
                        DatePicture.Instruction(date),
                        DatePicture.Format(date.Value ?? DateTimeOffset.Now, date.Format),
                        style);
                    break;
                case DocPropertyField property:
                    Field("DOCPROPERTY " + FieldArgument(property.Name), document.Metadata.CustomProperties?.GetValueOrDefault(property.Name), style);
                    break;
                case DocVariableField variable:
                    Field("DOCVARIABLE " + FieldArgument(variable.Name), document.Metadata.Variables?.GetValueOrDefault(variable.Name), style);
                    break;
                case PageRefField pageRef:
                    Field("PAGEREF " + FieldArgument(pageRef.BookmarkName) + " \\h", pageRef.Result ?? "1", style);
                    break;
                case Field field:
                    Field(field.Instruction.Trim(), field.Result, style);
                    break;
                case IndexEntry entry:
                    _out.Append(@"{\field{\*\fldinst ").Append(Escape("XE " + FieldArgument(entry.SubText is { } sub ? entry.Text + ":" + sub : entry.Text, always: true))).Append(@"}{\fldrslt }}");
                    break;
                case AlignmentTab:
                    Notice("an alignment tab is written as a tab.");
                    _out.Append(@"\tab ");
                    break;
                case Comment comment:
                    CommentStart(comment, style);
                    break;
                case CommentEnd end:
                    if (_openComments.Remove(end.Id, out var open))
                    {
                        Annotation(open, style);
                    }

                    break;
                case TrackedChange change:
                    if (_inBody && _bodyMarks.Contains(change))
                    {
                        _openRevisions.Add(change);
                    }
                    else
                    {
                        Report("a tracked change outside the body text");
                    }

                    break;
                case TrackedChangeEnd end:
                    _openRevisions.RemoveAll(open => open.Id == end.Id);
                    break;
                default:
                    Report(inline.GetType().Name);
                    break;
            }
        }
    }

    private void Run(TextRun raw, ParagraphStyle style)
    {
        if (raw.Text.Length == 0)
        {
            return;
        }

        var run = RunFormatResolver.Resolve(raw, style, RunFormatResolver.Find(document.CharacterStyles, raw.CharacterStyleName));
        // \plain: a run states its own formatting and inherits nothing switched on at the paragraph mark. Its
        // character style is named as well (Word, for one, does not show the Hyperlink style of a table of
        // contents entry, but does show the same formatting given directly).
        _out.Append(@"{\plain");
        if (raw.CharacterStyleName is { } characterStyle && _characterStyleIndex.TryGetValue(characterStyle, out var number))
        {
            _out.Append(@"\cs").Append(number);
        }

        RunProperties(_out, run);
        Revision();
        _out.Append(' ').Append(Escape(run.Text)).Append('}');
    }

    /// <summary>The run belongs to the innermost open tracked change: inserted or deleted text by its author.</summary>
    private void Revision()
    {
        if (_openRevisions.Count == 0)
        {
            return;
        }

        var change = _openRevisions[^1];
        _out.Append(change.Kind == TrackedChangeKind.Deletion ? @"\deleted" : @"\revised");
        var author = _authors.IndexOf(change.Author);
        if (author < 0)
        {
            author = _authors.Count;
            _authors.Add(change.Author);
        }

        _out.Append(change.Kind == TrackedChangeKind.Deletion ? @"\revauthdel" : @"\revauth").Append(author);
        if (change.Date is { } date)
        {
            _out.Append(change.Kind == TrackedChangeKind.Deletion ? @"\revdttmdel" : @"\revdttm").Append(Dttm(date));
        }
    }

    private void Field(string instruction, string? result, ParagraphStyle style)
    {
        _out.Append(@"{\field{\*\fldinst ").Append(Escape(instruction)).Append(@"}{\fldrslt ");
        if (!string.IsNullOrEmpty(result))
        {
            Run(new TextRun(result), style);
        }

        _out.Append("}}");
    }

    /// <summary>A link target inside the quotes of a field: a backslash is the field's escape character, so it is doubled.</summary>
    private static string FieldText(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "%22", StringComparison.Ordinal);

    /// <summary>A field argument; a name with spaces or quotes is quoted to stay one argument.</summary>
    private static string FieldArgument(string name, bool always = false)
        => always || name.Any(character => char.IsWhiteSpace(character) || character is '"' or '\\')
            ? "\"" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : name;

    private void Note(Footnote note, ParagraphStyle style)
    {
        var mark = RunFormatResolver.Resolve(new TextRun(string.Empty), style, null);
        _out.Append('{');
        RunProperties(_out, mark);
        _out.Append(@"\super\chftn}{\footnote");
        if (note.Kind == NoteKind.Endnote)
        {
            _out.Append(@"\ftnalt");
        }

        _out.Append('\n');

        // A note's paragraphs are not in the table or list around its reference.
        var (depth, inBody, last) = (_tableDepth, _inBody, _lastParagraphEnd);
        (_tableDepth, _inBody) = (0, false);
        _pendingBreak = null;
        var marked = false;
        using (_spacing.EnterCompact())
        {
            foreach (var block in note.Blocks)
            {
                if (!marked && block is Paragraph paragraph)
                {
                    // The note's own number starts its first paragraph.
                    NoteParagraph(StyleOf(paragraph), paragraph.Inlines);
                    marked = true;
                }
                else
                {
                    Block(block, Available(document.Sections[0]));
                }
            }

            if (!marked)
            {
                NoteParagraph(ParagraphStyle.Default, []);
            }
        }

        // A break left at the end of the note has no paragraph after it in the note; it must not move into the text.
        (_tableDepth, _inBody, _lastParagraphEnd, _pendingBreak) = (depth, inBody, last, null);
        _out.Append('}');
    }

    private void NoteParagraph(ParagraphStyle style, IReadOnlyList<Inline> inlines)
    {
        var mark = RunFormatResolver.Resolve(new TextRun(string.Empty), style, null);
        _out.Append(@"\pard\plain");
        ParagraphProperties(_out, style, compact: true);
        _out.Append('{');
        RunProperties(_out, mark);
        _out.Append(@"\super\chftn}{");
        RunProperties(_out, mark);
        _out.Append(" }");
        Inlines(inlines, style);
        _out.Append(@"\par").Append('\n');
    }

    private void CommentStart(Comment comment, ParagraphStyle style)
    {
        if (!_inBody || !_bodyMarks.Contains(comment))
        {
            Report("a comment outside the body text");
            return;
        }

        _out.Append(@"{\*\atrfstart ").Append(comment.Id).Append('}');
        if (_comments.EndedIds.Contains(comment.Id))
        {
            _openComments[comment.Id] = comment;
        }
        else
        {
            Annotation(comment, style);
        }
    }

    /// <summary>The end of a commented range and the annotation with its replies, each one in its own group.</summary>
    private void Annotation(Comment comment, ParagraphStyle style)
    {
        _out.Append(@"{\*\atrfend ").Append(comment.Id).Append('}');
        var mark = RunFormatResolver.Resolve(new TextRun(string.Empty), style, null);
        foreach (var each in comment.Replies.Prepend(comment))
        {
            _out.Append(@"{\*\atnid ").Append(Escape(each.Initials ?? Initials(each.Author))).Append('}');
            _out.Append(@"{\*\atnauthor ").Append(Escape(each.Author)).Append('}');
            _out.Append('{');
            RunProperties(_out, mark);
            _out.Append(@"\chatn}{\*\annotation");
            if (ReferenceEquals(each, comment))
            {
                _out.Append(@"{\*\atnref ").Append(comment.Id).Append('}');
            }

            if (each.Date is { } date)
            {
                _out.Append(@"{\*\atndate ").Append(Dttm(date)).Append('}');
            }

            foreach (var text in each.Paragraphs)
            {
                _out.Append(@"\pard\plain{\chatn}").Append(Escape(text)).Append(@"\par");
            }

            _out.Append('}');
        }

        if (comment.Replies.Count > 0 || comment.Resolved)
        {
            Notice("comment replies are written as comments of their own, a resolved state is not kept.");
        }
    }

    private static string Initials(string author)
        => string.Concat(author.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(part => part.EnumerateRunes().First().ToString()));

    /// <summary>The packed date and time of Word's binary format (DTTM), which RTF uses for revisions and comments.</summary>
    private static long Dttm(DateTimeOffset value)
    {
        var date = value.UtcDateTime;
        return (long)date.Minute | ((long)date.Hour << 6) | ((long)date.Day << 11) | ((long)date.Month << 16) | ((long)(date.Year - 1900) << 20) | ((long)date.DayOfWeek << 29);
    }

    // ---- pictures ----

    private void Picture(ImageBlock image)
    {
        ImageGuard.Check(image, options.Limits);
        if (image.MediaType == ImageMediaType.Svg)
        {
            if (image.RasterFallback is not { } fallback)
            {
                Report("an SVG image without a raster fallback");
                return;
            }

            image = fallback;
        }

        if (image.Wrap != ImageWrap.None)
        {
            Notice("a floating image is written in line.");
        }

        if (image.Crop is not null)
        {
            Report("image cropping");
        }

        var (width, height) = ImageLayout.Resolve(image);
        var pixels = ImageMetadataReader.Read(image.RawData.Span, image.MediaType);
        _out.Append(@"{\pict").Append(image.MediaType == ImageMediaType.Jpeg ? @"\jpegblip" : @"\pngblip")
            .Append(@"\picw").Append(pixels.PixelWidth).Append(@"\pich").Append(pixels.PixelHeight)
            .Append(@"\picwgoal").Append(Twips(width)).Append(@"\pichgoal").Append(Twips(height)).Append('\n');
        var data = image.RawData.Span;
        for (var offset = 0; offset < data.Length; offset += 64)
        {
            _out.Append(Convert.ToHexString(data.Slice(offset, Math.Min(64, data.Length - offset)))).Append('\n');
        }

        _out.Append('}');
    }

    // ---- lists ----

    private void List(ListBlock list, double available)
    {
        var definition = _numbering.Definition(list);
        if (!_listIndex.TryGetValue(definition.Name, out var index))
        {
            _lists.Add(definition);
            index = _listIndex[definition.Name] = _lists.Count;
        }

        var level = Math.Max(list.NestingLevel, _listLevel + 1);
        var ilvl = Math.Clamp(level - 1, 0, NumberingDefinition.MaxLevels - 1);
        var spec = definition.Levels[ilvl];
        var parent = _listLevel;
        _listLevel = level;
        using var spacing = _spacing.EnterList(list);
        foreach (var item in list.Items)
        {
            var marked = false;
            foreach (var block in item.Blocks)
            {
                if (!marked && block is Paragraph paragraph)
                {
                    Paragraph(ListStyle(StyleOf(paragraph), spec, ilvl, hanging: true), paragraph.Inlines, _spacing.IsCompact(paragraph), (index, ilvl, _counters.Next(definition, ilvl, BulletText(ilvl)), spec));
                    marked = true;
                }
                else if (block is Paragraph continuation)
                {
                    // Further paragraphs of the item line up with its text.
                    Paragraph(ListStyle(StyleOf(continuation), spec, ilvl, hanging: false), continuation.Inlines, _spacing.IsCompact(continuation), null);
                }
                else
                {
                    Block(block, available);
                }
            }

            // An item that only holds nested lists (as Word writes deeper ODT levels) has no number of its own, as in
            // DOCX and PDF: an empty numbered paragraph would count and shift the later numbers.
            if (!marked && !(item.Blocks.Count > 0 && item.Blocks.All(block => block is ListBlock)))
            {
                Paragraph(ListStyle(ParagraphStyle.Default, spec, ilvl, hanging: true), [], compact: true, (index, ilvl, _counters.Next(definition, ilvl, BulletText(ilvl)), spec));
            }
        }

        _listLevel = parent;
    }

    /// <summary>
    /// The indents of an item's paragraph at its level (<see cref="ListIndents"/>): the numbered one takes the level's
    /// first-line indent unless it has its own; further paragraphs line up with the item's text.
    /// </summary>
    private static ParagraphStyle ListStyle(ParagraphStyle style, NumberingLevel spec, int level, bool hanging) => style with
    {
        LeftIndent = Length.FromPoints(ListIndents.ItemLeft(spec, level, style)),
        FirstLineIndent = hanging ? Length.FromPoints(ListIndents.ItemFirstLine(spec, style)) : style.FirstLineIndent,
    };

    /// <summary>
    /// a numbered level's \leveltext and \levelnumbers: the pattern's %1 to %9 become the characters 0 to 8, and
    /// \levelnumbers gives where each stands (the length character being 0).
    /// </summary>
    private static string LevelText(string pattern)
    {
        var text = new StringBuilder();
        var numbers = new StringBuilder();
        var length = 0;
        for (var index = 0; index < pattern.Length && length < 255; index++)
        {
            var character = pattern[index];
            length++;
            if (character == '%' && index + 1 < pattern.Length && pattern[index + 1] is >= '1' and <= '9')
            {
                text.Append(@"\'").Append((pattern[++index] - '1').ToString("x2", CultureInfo.InvariantCulture));
                numbers.Append(@"\'").Append(length.ToString("x2", CultureInfo.InvariantCulture));
            }
            else
            {
                text.Append(Escape(character.ToString()));
            }
        }

        return @"{\leveltext\'" + length.ToString("x2", CultureInfo.InvariantCulture) + text + ";}{\\levelnumbers" + numbers + ";}";
    }

    private static string BulletText(int level) => (level % 3) switch
    {
        0 => "\u2022",
        1 => "\u25E6",
        _ => "\u25AA",
    };

    // ---- tables ----

    private void Table(TableBlock table, double available)
    {
        var columns = TableLayout.LogicalColumns(table);
        if (columns == 0)
        {
            return;
        }

        if (table.CornerRadius is { Points: > 0 })
        {
            Report("rounded table corners");
        }

        var left = table.LeftIndent?.Points ?? 0;
        var widths = TableLayout.ResolveColumnWidthsWithPercent(table, columns, Math.Max(1, available - left));
        var edges = new int[columns + 1];
        edges[0] = Twips(Length.FromPoints(left));
        for (var column = 0; column < columns; column++)
        {
            edges[column + 1] = edges[column] + Math.Max(1, Twips(Length.FromPoints(widths[column])));
        }

        var remaining = new int[columns];
        var coveredSpans = new int[columns];

        // A list in a cell starts at the top level again, as in DOCX.
        var listLevel = _listLevel;
        _listLevel = 0;
        _tableDepth++;
        using (_spacing.EnterCompact())
        {
            foreach (var row in table.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Row(table, row, edges, remaining, coveredSpans);
            }
        }

        _tableDepth--;
        _listLevel = listLevel;
    }

    private void Row(TableBlock table, TableRow row, int[] edges, int[] remaining, int[] coveredSpans)
    {
        var columns = edges.Length - 1;
        var definition = new StringBuilder(@"\trowd");
        var (horizontal, vertical) = TableLayout.CellPadding(table, null);
        definition.Append(@"\trgaph").Append(Twips(horizontal)).Append(@"\trleft").Append(edges[0])
            .Append(@"\trpaddl").Append(Twips(horizontal)).Append(@"\trpaddr").Append(Twips(horizontal))
            .Append(@"\trpaddt").Append(Twips(vertical)).Append(@"\trpaddb").Append(Twips(vertical))
            .Append(@"\trpaddfl3\trpaddfr3\trpaddft3\trpaddfb3");
        if (row.IsHeader)
        {
            definition.Append(@"\trhdr");
        }

        if (row.KeepTogether)
        {
            definition.Append(@"\trkeep");
        }

        if (row.Height is { } height)
        {
            definition.Append(@"\trrh").Append(row.HeightRule == TableRowHeightRule.Exactly ? -Twips(height) : Twips(height));
        }

        if (table.AutoFit)
        {
            definition.Append(@"\trautofit1");
        }

        // The cells in grid order: a cell of the row, or the continuation of a cell above that spans rows.
        var cells = new List<(TableCell? Cell, double Width)>();
        var cellIndex = 0;
        var column = 0;
        while (column < columns)
        {
            if (remaining[column] > 0)
            {
                var covered = Math.Clamp(coveredSpans[column], 1, columns - column);
                for (var offset = 0; offset < covered; offset++)
                {
                    remaining[column + offset] = Math.Max(0, remaining[column + offset] - 1);
                }

                CellDefinition(definition, table, null, restart: false, continuation: true);
                definition.Append(@"\cellx").Append(edges[column + covered]);
                cells.Add((null, 0));
                column += covered;
                continue;
            }

            if (cellIndex >= row.Cells.Count)
            {
                // A short row is filled with empty cells, as the other writers do.
                CellDefinition(definition, table, null, restart: false, continuation: false);
                definition.Append(@"\cellx").Append(edges[column + 1]);
                cells.Add((new TableCell(string.Empty), (edges[column + 1] - edges[column]) / 20.0));
                column++;
                continue;
            }

            var cell = row.Cells[cellIndex++];
            var span = Math.Min(cell.ColumnSpan, Math.Max(1, columns - column));
            if (cell.RowSpan > 1)
            {
                coveredSpans[column] = span;
                for (var offset = 0; offset < span; offset++)
                {
                    remaining[column + offset] = cell.RowSpan - 1;
                }
            }

            CellDefinition(definition, table, cell, restart: cell.RowSpan > 1, continuation: false);
            definition.Append(@"\cellx").Append(edges[column + span]);
            cells.Add((cell, (edges[column + span] - edges[column]) / 20.0));
            column += span;
        }

        if (_tableDepth == 1)
        {
            _out.Append(definition).Append('\n');
        }

        foreach (var (cell, width) in cells)
        {
            if (cell is not null)
            {
                // A nested table fits the cell inside its padding.
                var inner = Math.Max(1, width - (2 * TableLayout.CellPadding(table, cell).Horizontal.Points));
                foreach (var block in cell.Blocks)
                {
                    var styled = block is Paragraph paragraph
                        ? new Paragraph(paragraph.Inlines) { Style = TableLayout.CellParagraphStyle(StyleOf(paragraph), cell) }
                        : block;
                    Block(styled, inner);
                }
            }

            EndCell();
        }

        if (_tableDepth == 1)
        {
            _out.Append(@"\row").Append('\n');
        }
        else
        {
            _out.Append(@"{\*\nesttableprops").Append(definition).Append(@"\nestrow}{\nonesttables\par}").Append('\n');
        }
    }

    /// <summary>Ends a cell: its last paragraph ends with the cell mark, or an empty paragraph does after a nested table.</summary>
    private void EndCell()
    {
        FlushBreak();
        var mark = _tableDepth > 1 ? @"\nestcell" : @"\cell";
        const string paragraphEnd = "\\par\n";
        if (_lastParagraphEnd == _out.Length && _out.Length >= paragraphEnd.Length
            && _out.ToString(_out.Length - paragraphEnd.Length, paragraphEnd.Length) == paragraphEnd)
        {
            _out.Length -= paragraphEnd.Length;
            _out.Append(mark).Append('\n');
        }
        else
        {
            _out.Append(@"\pard\plain\intbl");
            if (_tableDepth > 1)
            {
                _out.Append(@"\itap").Append(_tableDepth);
            }

            _out.Append(mark).Append('\n');
        }

        _lastParagraphEnd = -1;
        _afterTable = false;
    }

    private void CellDefinition(StringBuilder definition, TableBlock table, TableCell? cell, bool restart, bool continuation)
    {
        if (restart)
        {
            definition.Append(@"\clvmgf");
        }
        else if (continuation)
        {
            definition.Append(@"\clvmrg");
        }

        if (cell is not null)
        {
            definition.Append(cell.VerticalAlignment switch
            {
                TableCellVerticalAlignment.Center => @"\clvertalc",
                TableCellVerticalAlignment.Bottom => @"\clvertalb",
                _ => @"\clvertalt",
            });
        }

        var grid = (table.Border ?? table.Style?.Border) switch
        {
            null => new ParagraphBorder(BorderStyle.Single, Typography.TableBorderWidth, Color.Black),
            var border => border,
        };
        var borders = cell?.Borders;
        Border(definition, @"\clbrdrt", borders?.Top ?? grid);
        Border(definition, @"\clbrdrl", borders?.Left ?? grid);
        Border(definition, @"\clbrdrb", borders?.Bottom ?? grid);
        Border(definition, @"\clbrdrr", borders?.Right ?? grid);
        if (cell?.Background is { } background)
        {
            definition.Append(@"\clcbpat").Append(ColorIndex(background));
        }

        if (cell is { Padding: not null } or { PaddingHorizontal: not null } or { PaddingVertical: not null })
        {
            // Word reads \clpadl as the top and \clpadt as the left padding (and so does every reader that follows it).
            var (horizontal, vertical) = TableLayout.CellPadding(table, cell);
            definition.Append(@"\clpadt").Append(Twips(horizontal)).Append(@"\clpadft3\clpadr").Append(Twips(horizontal)).Append(@"\clpadfr3")
                .Append(@"\clpadl").Append(Twips(vertical)).Append(@"\clpadfl3\clpadb").Append(Twips(vertical)).Append(@"\clpadfb3");
        }
    }

    // ---- shared ----

    private int FontIndex(string family)
    {
        if (!_fontIndex.TryGetValue(family, out var index))
        {
            index = _fontIndex[family] = _fonts.Count;
            _fonts.Add(family);
        }

        return index;
    }

    private int ColorIndex(Color color)
    {
        if (!_colorIndex.TryGetValue(color, out var index))
        {
            _colors.Add(color);
            index = _colorIndex[color] = _colors.Count;
        }

        return index;
    }

    private void Twip(StringBuilder output, string keyword, Length? length)
    {
        if (length is { } value && value.Points != 0)
        {
            output.Append(keyword).Append(Twips(value));
        }
    }

    private static int Twips(Length length) => (int)Math.Clamp(Math.Round(length.Points * 20), -31680, 31680);

    private void Report(string what)
    {
        if (_reported.Add(what))
        {
            handler.Report($"RTF: {what} is not written.");
        }
    }

    private void Notice(string text) => handler.ReportOnce("RTF: " + text);

    /// <summary>
    /// Text as RTF: the control characters escaped, tabs and line breaks as control words, everything outside ASCII as a
    /// UTF-16 unit in <c>\u</c> with <c>?</c> for readers without Unicode.
    /// </summary>
    /// <summary>A name in a font, style or author table, where a semicolon would end the entry.</summary>
    private static string Name(string name) => Escape(name.Replace(';', ','));

    internal static string Escape(string text)
    {
        var output = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var character = text[i];
            switch (character)
            {
                case '\\' or '{' or '}':
                    output.Append('\\').Append(character);
                    break;
                case '\t':
                    output.Append(@"\tab ");
                    break;
                case '\r' when i + 1 < text.Length && text[i + 1] == '\n':
                    break;
                case '\n' or '\r' or '\u2028':
                    output.Append(@"\line ");
                    break;
                case '\u00A0':
                    output.Append(@"\~");
                    break;
                case '\u00AD':
                    output.Append(@"\-");
                    break;
                case '\u2011':
                    output.Append(@"\_");
                    break;
                case < ' ':
                    break;
                case < '\u0080':
                    output.Append(character);
                    break;
                default:
                    output.Append(@"\u").Append(unchecked((short)character)).Append('?');
                    break;
            }
        }

        return output.ToString();
    }
}
