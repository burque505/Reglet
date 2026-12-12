namespace Reglet;

/// <summary>Walks a grpprl: each sprm with the position and length of its operand (MS-DOC 2.2.5).</summary>
internal static class Sprms
{
    public static IEnumerable<(ushort Sprm, int Offset, int Length)> Read(byte[] grpprl)
    {
        var at = 0;
        while (at + 2 <= grpprl.Length)
        {
            var sprm = DocFile.U16(grpprl, at);
            at += 2;
            int length;
            switch (sprm >> 13)
            {
                case 0 or 1: length = 1; break;
                case 2 or 4 or 5: length = 2; break;
                case 3: length = 4; break;
                case 7: length = 3; break;
                default:
                    if (at >= grpprl.Length)
                    {
                        yield break;
                    }

                    if (sprm is 0xD608 or 0xD606)
                    {
                        // sprmTDefTable: a two-byte count of the bytes after it, plus one.
                        if (at + 2 > grpprl.Length)
                        {
                            yield break;
                        }

                        length = 2 + Math.Max(DocFile.U16(grpprl, at) - 1, 0);
                    }
                    else if (sprm == 0xC615 && grpprl[at] == 255 && at + 1 < grpprl.Length)
                    {
                        // sprmPChgTabs too long for its count byte: the deleted and the added tabs give its size.
                        var deleted = grpprl[at + 1];
                        var added = at + 2 + (deleted * 4) < grpprl.Length ? grpprl[at + 2 + (deleted * 4)] : 0;
                        length = 3 + (deleted * 4) + (added * 3);
                    }
                    else
                    {
                        length = 1 + grpprl[at];
                    }

                    break;
            }

            if (at + length > grpprl.Length)
            {
                yield break;
            }

            yield return (sprm, at, length);
            at += length;
        }
    }

    /// <summary>The operand of a variable sprm without its count byte.</summary>
    public static ReadOnlySpan<byte> Variable(byte[] grpprl, int offset, int length) => grpprl.AsSpan(offset + 1, Math.Max(length - 1, 0));

    public static int Byte(byte[] grpprl, int offset) => grpprl[offset];

    public static int Short(byte[] grpprl, int offset) => (short)DocFile.U16(grpprl, offset);

    public static int Int(byte[] grpprl, int offset) => DocFile.I32(grpprl, offset);
}

/// <summary>A border (BRC or BRC80): its line, width in eighths of a point and colour (null: automatic).</summary>
internal readonly record struct DocBorder(int Type, int Eighths, int? Color)
{
    public bool IsVisible => Type is not (0 or 255) && Eighths != 255;

    /// <summary>A BRC80 (4 bytes): width, type, colour index, flags.</summary>
    public static DocBorder? From80(ReadOnlySpan<byte> brc)
        => brc.Length < 4 || (brc[0] == 0xFF && brc[1] == 0xFF && brc[2] == 0xFF && brc[3] == 0xFF) ? null : new DocBorder(brc[1], brc[0], DocColors.FromIco(brc[2]));

    /// <summary>A BRC (8 bytes): colour, width, type, flags.</summary>
    public static DocBorder? From(ReadOnlySpan<byte> brc)
        => brc.Length < 8 || (brc[4] == 0xFF && brc[5] == 0xFF) ? null : new DocBorder(brc[5], brc[4], DocColors.FromColorRef(brc));
}

/// <summary>Word's colours: the 16 indexed ones and COLORREFs, as 0xRRGGBB (null: automatic).</summary>
internal static class DocColors
{
    private static readonly int[] Indexed =
    [
        0x000000, 0x0000FF, 0x00FFFF, 0x00FF00, 0xFF00FF, 0xFF0000, 0xFFFF00, 0xFFFFFF,
        0x000080, 0x008080, 0x008000, 0x800080, 0x800000, 0x808000, 0x808080, 0xC0C0C0,
    ];

    public static int? FromIco(int ico) => ico is >= 1 and <= 16 ? Indexed[ico - 1] : null;

    /// <summary>A COLORREF: red, green, blue and 0xFF for automatic.</summary>
    public static int? FromColorRef(ReadOnlySpan<byte> value)
        => value.Length < 4 || value[3] == 0xFF ? null : (value[0] << 16) | (value[1] << 8) | value[2];

    /// <summary>The background colour of a SHD (10 bytes: foreground, background, pattern); null when clear.</summary>
    public static int? FromShd(ReadOnlySpan<byte> shd)
    {
        if (shd.Length < 10)
        {
            return null;
        }

        var pattern = shd[8] | (shd[9] << 8);
        var background = FromColorRef(shd[4..]);
        return pattern switch
        {
            0 => background,
            1 => FromColorRef(shd) ?? 0x000000,
            0xFFFF => null,
            _ => background,
        };
    }

    /// <summary>The background colour of a SHD80 (2 bytes: foreground and background index, pattern).</summary>
    public static int? FromShd80(int shd)
    {
        var (foreground, background, pattern) = (shd & 0x1F, (shd >> 5) & 0x1F, shd >> 10);
        return pattern switch
        {
            0 => FromIco(background),
            1 => FromIco(foreground) ?? 0x000000,
            _ => FromIco(background),
        };
    }
}

/// <summary>Character properties (CHP), as far as the reader writes them.</summary>
internal sealed class Chp
{
    public bool Bold, Italic, Strike, DoubleStrike, Outline, Shadow, SmallCaps, Caps, Hidden, Emboss, Imprint, RightToLeft;
    public bool Special, FieldData, Ole, Inserted, Deleted;
    public int Underline, HalfPoints = 20, Position, Super, Spacing, Scale = 100, Font, FontEastAsia, FontOther, Language = 0x0409;
    public int Style = 10, Highlight, PictureFc = -1, InsertAuthor, DeleteAuthor, InsertDate, DeleteDate;
    public int? Color, Background;
    public (int Font, char Character)? Symbol;

    public Chp Clone() => (Chp)MemberwiseClone();

    /// <summary>Applies the character sprms of a grpprl; toggles take their "as the style" values from <paramref name="style"/>.</summary>
    public void Apply(byte[] grpprl, Chp style, Func<int, Chp?> characterStyle)
    {
        var reference = style;
        foreach (var (sprm, at, length) in Sprms.Read(grpprl))
        {
            if ((sprm >> 10 & 7) != 2)
            {
                continue;
            }

            bool Toggle(bool value)
            {
                var operand = grpprl[at];
                return operand switch { 0 => false, 1 => true, 0x80 => value, 0x81 => !value, _ => operand != 0 };
            }

            switch (sprm)
            {
                case 0x0835: Bold = Toggle(reference.Bold); break;
                case 0x0836: Italic = Toggle(reference.Italic); break;
                case 0x0837: Strike = Toggle(reference.Strike); break;
                case 0x2A53: DoubleStrike = grpprl[at] != 0; break;
                case 0x0838: Outline = Toggle(reference.Outline); break;
                case 0x0839: Shadow = Toggle(reference.Shadow); break;
                case 0x083A: SmallCaps = Toggle(reference.SmallCaps); break;
                case 0x083B: Caps = Toggle(reference.Caps); break;
                case 0x083C: Hidden = Toggle(reference.Hidden); break;
                case 0x0858: Emboss = Toggle(reference.Emboss); break;
                case 0x0854: Imprint = Toggle(reference.Imprint); break;
                case 0x085A: RightToLeft = grpprl[at] != 0; break;
                case 0x2A3E: Underline = grpprl[at]; break;
                case 0x4A43: HalfPoints = Math.Clamp(Sprms.Short(grpprl, at), 2, 3276); break;
                case 0x4845: Position = Sprms.Short(grpprl, at); break;
                case 0x2A48: Super = grpprl[at]; break;
                case 0x8840: Spacing = Sprms.Short(grpprl, at); break;
                case 0x4852: Scale = Math.Clamp(Sprms.Short(grpprl, at), 1, 600); break;
                case 0x2A42: Color = DocColors.FromIco(grpprl[at]); break;
                case 0x6870: Color = DocColors.FromColorRef(grpprl.AsSpan(at, 4)); break;
                case 0x2A0C: Highlight = grpprl[at]; break;
                case 0x4866: Background = DocColors.FromShd80(Sprms.Short(grpprl, at) & 0xFFFF); break;
                case 0xCA71: Background = DocColors.FromShd(Sprms.Variable(grpprl, at, length)); break;
                case 0x4A4F: Font = DocFile.U16(grpprl, at); break;
                case 0x4A50: FontEastAsia = DocFile.U16(grpprl, at); break;
                case 0x4A51: FontOther = DocFile.U16(grpprl, at); break;
                case 0x486D or 0x4873: Language = DocFile.U16(grpprl, at); break;
                case 0x0855: Special = grpprl[at] != 0; break;
                case 0x0806: FieldData = grpprl[at] != 0; break;
                case 0x080A: Ole = grpprl[at] != 0; break;
                case 0x6A03: PictureFc = Sprms.Int(grpprl, at); break;
                case 0x6A09: Symbol = (DocFile.U16(grpprl, at), (char)DocFile.U16(grpprl, at + 2)); break;
                case 0x0801: Inserted = grpprl[at] != 0; break;
                case 0x4804: InsertAuthor = DocFile.U16(grpprl, at); break;
                case 0x6805: InsertDate = Sprms.Int(grpprl, at); break;
                case 0x0800: Deleted = grpprl[at] != 0; break;
                case 0x4863: DeleteAuthor = DocFile.U16(grpprl, at); break;
                case 0x6864: DeleteDate = Sprms.Int(grpprl, at); break;
                case 0x4A30:
                    // A character style: its properties under the direct ones that follow.
                    Style = DocFile.U16(grpprl, at);
                    if (characterStyle(Style) is { } applied)
                    {
                        CopyFormatting(applied);
                        reference = applied;
                    }

                    break;
                case 0x2A33:
                    CopyFormatting(reference);
                    break;
            }
        }
    }

    /// <summary>Takes over the formatting of another CHP, not the special marks of a run.</summary>
    public void CopyFormatting(Chp other)
    {
        (Bold, Italic, Strike, DoubleStrike, Outline, Shadow, SmallCaps, Caps, Hidden) =
            (other.Bold, other.Italic, other.Strike, other.DoubleStrike, other.Outline, other.Shadow, other.SmallCaps, other.Caps, other.Hidden);
        (Emboss, Imprint, RightToLeft, Underline, HalfPoints, Position, Super, Spacing, Scale) =
            (other.Emboss, other.Imprint, other.RightToLeft, other.Underline, other.HalfPoints, other.Position, other.Super, other.Spacing, other.Scale);
        (Font, FontEastAsia, FontOther, Language, Highlight, Color, Background) =
            (other.Font, other.FontEastAsia, other.FontOther, other.Language, other.Highlight, other.Color, other.Background);
    }
}

/// <summary>Paragraph properties (PAP), with the row of a table row's end mark.</summary>
internal sealed class Pap
{
    public int Style, Alignment, Left, Right, FirstLine, Before, After, Line = 240, Outline = 9, List, Level, Depth;
    public bool MultipleLines = true, Keep, KeepNext, PageBreakBefore, WidowControl = true, RightToLeft, InTable, RowEnd, InnerCell, InnerRowEnd;
    public DocBorder? Top, LeftBorder, Bottom, RightBorder;
    public int? Background;
    public List<(int Position, int Kind, int Leader)> Tabs = [];

    public Pap Clone()
    {
        var copy = (Pap)MemberwiseClone();
        copy.Tabs = [.. Tabs];
        return copy;
    }

    /// <summary>Applies the paragraph sprms of a grpprl; a huge one (sprmPHugePapx) is read from the Data stream.</summary>
    public void Apply(byte[] grpprl, byte[]? data, int depth = 0)
    {
        foreach (var (sprm, at, length) in Sprms.Read(grpprl))
        {
            switch (sprm)
            {
                case 0x4600: Style = DocFile.U16(grpprl, at); break;
                case 0x2403 or 0x2461: Alignment = grpprl[at]; break;
                case 0x2405: Keep = grpprl[at] != 0; break;
                case 0x2406: KeepNext = grpprl[at] != 0; break;
                case 0x2407: PageBreakBefore = grpprl[at] != 0; break;
                case 0x2431: WidowControl = grpprl[at] != 0; break;
                case 0x260A: Level = Math.Clamp((int)grpprl[at], 0, 8); break;
                case 0x460B: List = (short)DocFile.U16(grpprl, at); break;
                case 0x840E or 0x845D: Right = Sprms.Short(grpprl, at); break;
                case 0x840F or 0x845E: Left = Sprms.Short(grpprl, at); break;
                case 0x8411 or 0x8460: FirstLine = Sprms.Short(grpprl, at); break;
                case 0x6412: (Line, MultipleLines) = (Sprms.Short(grpprl, at), Sprms.Short(grpprl, at + 2) != 0); break;
                case 0xA413: Before = DocFile.U16(grpprl, at); break;
                case 0xA414: After = DocFile.U16(grpprl, at); break;
                case 0x2416: InTable = grpprl[at] != 0; break;
                case 0x2417: RowEnd = grpprl[at] != 0; break;
                case 0x6649: Depth = Math.Clamp(Sprms.Int(grpprl, at), 0, 64); break;
                case 0x664A: Depth = Math.Clamp(Depth + Sprms.Int(grpprl, at), 0, 64); break;
                case 0x244B: InnerCell = grpprl[at] != 0; break;
                case 0x244C: InnerRowEnd = grpprl[at] != 0; break;
                case 0x2640: Outline = grpprl[at]; break;
                case 0x2441: RightToLeft = grpprl[at] != 0; break;
                case 0x6424: Top = DocBorder.From80(grpprl.AsSpan(at, 4)); break;
                case 0x6425: LeftBorder = DocBorder.From80(grpprl.AsSpan(at, 4)); break;
                case 0x6426: Bottom = DocBorder.From80(grpprl.AsSpan(at, 4)); break;
                case 0x6427: RightBorder = DocBorder.From80(grpprl.AsSpan(at, 4)); break;
                case 0xC64E: Top = DocBorder.From(Sprms.Variable(grpprl, at, length)); break;
                case 0xC64F: LeftBorder = DocBorder.From(Sprms.Variable(grpprl, at, length)); break;
                case 0xC650: Bottom = DocBorder.From(Sprms.Variable(grpprl, at, length)); break;
                case 0xC651: RightBorder = DocBorder.From(Sprms.Variable(grpprl, at, length)); break;
                case 0x442D: Background = DocColors.FromShd80(DocFile.U16(grpprl, at)); break;
                case 0xC64D: Background = DocColors.FromShd(Sprms.Variable(grpprl, at, length)); break;
                case 0xC60D or 0xC615: ChangeTabs(Sprms.Variable(grpprl, at, length), sprm == 0xC615); break;
                case 0x6646 when data is not null && depth == 0:
                    // The properties did not fit the page: a count and a grpprl in the Data stream.
                    var fc = Sprms.Int(grpprl, at);
                    if (fc >= 0 && fc + 2 <= data.Length)
                    {
                        var size = DocFile.U16(data, fc);
                        if (fc + 2 + size <= data.Length)
                        {
                            Apply(data.AsSpan(fc + 2, size).ToArray(), data, depth + 1);
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>sprmPChgTabsPapx and sprmPChgTabs: tab stops deleted, then added (in the second, each deletion with a reach).</summary>
    private void ChangeTabs(ReadOnlySpan<byte> operand, bool withReach)
    {
        if (operand.Length < 1)
        {
            return;
        }

        var deleted = operand[0];
        var at = 1;
        var removed = new List<int>();
        for (var index = 0; index < deleted && at + (index * 2) + 2 <= operand.Length; index++)
        {
            removed.Add((short)DocFile.U16(operand, at + (index * 2)));
        }

        at += deleted * (withReach ? 4 : 2);
        Tabs.RemoveAll(tab => removed.Contains(tab.Position));
        if (at >= operand.Length)
        {
            return;
        }

        var added = operand[at++];
        for (var index = 0; index < added && at + (added * 2) + index < operand.Length; index++)
        {
            var position = (short)DocFile.U16(operand, at + (index * 2));
            var descriptor = operand[at + (added * 2) + index];
            Tabs.RemoveAll(tab => tab.Position == position);
            Tabs.Add((position, descriptor & 0x07, (descriptor >> 3) & 0x07));
        }

        Tabs.Sort((a, b) => a.Position.CompareTo(b.Position));
    }
}

/// <summary>Section properties (SEP).</summary>
internal sealed class Sep
{
    public int Break = 2, Width = 12240, Height = 15840, Left = 1800, Right = 1800, Top = 1440, Bottom = 1440, Header = 720, Footer = 720;
    public int Columns = 1, ColumnSpace = 720, PageStart = 1, LineModulus, LineDistance, LineStart = 1, LineRestart, PageFormat;
    public bool Landscape, TitlePage, RestartPages;

    public void Apply(byte[] grpprl)
    {
        foreach (var (sprm, at, _) in Sprms.Read(grpprl))
        {
            switch (sprm)
            {
                case 0x3009: Break = grpprl[at]; break;
                case 0xB01F: Width = DocFile.U16(grpprl, at); break;
                case 0xB020: Height = DocFile.U16(grpprl, at); break;
                case 0xB021: Left = DocFile.U16(grpprl, at); break;
                case 0xB022: Right = DocFile.U16(grpprl, at); break;
                case 0x9023: Top = Math.Abs(Sprms.Short(grpprl, at)); break;
                case 0x9024: Bottom = Math.Abs(Sprms.Short(grpprl, at)); break;
                case 0xB017: Header = DocFile.U16(grpprl, at); break;
                case 0xB018: Footer = DocFile.U16(grpprl, at); break;
                case 0x301D: Landscape = grpprl[at] == 2; break;
                case 0x500B: Columns = Math.Clamp(DocFile.U16(grpprl, at) + 1, 1, 45); break;
                case 0x900C: ColumnSpace = DocFile.U16(grpprl, at); break;
                case 0x300A: TitlePage = grpprl[at] != 0; break;
                case 0x3011: RestartPages = grpprl[at] != 0; break;
                case 0x501C: PageStart = DocFile.U16(grpprl, at); break;
                case 0x7044: PageStart = Sprms.Int(grpprl, at); break;
                case 0x300E: PageFormat = grpprl[at]; break;
                case 0x5015: LineModulus = DocFile.U16(grpprl, at); break;
                case 0x9016: LineDistance = Sprms.Short(grpprl, at); break;
                case 0x501B: LineStart = DocFile.U16(grpprl, at) + 1; break;
                case 0x3013: LineRestart = grpprl[at]; break;
            }
        }
    }
}
