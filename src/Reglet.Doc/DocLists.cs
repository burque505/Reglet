using System.Text;

namespace Reglet;

/// <summary>
/// The list definitions (PlfLst, each LSTF followed by its levels) and the list overrides (PlfLfo) as Word RTF's list
/// table and list override table; paragraphs refer to an override by its 1-based index, as <c>\ls</c> does.
/// </summary>
internal static class DocLists
{
    private const int MaxLists = 4096;

    public static string WriteRtf(DocFile file)
    {
        var rtf = new StringBuilder();
        var plf = file.TableSlice(DocFile.PlfLst);
        if (plf.Length >= 2)
        {
            var count = Math.Min((int)(short)DocFile.U16(plf, 0), Math.Min(MaxLists, (plf.Length - 2) / 28));
            var at = file.TableOffset(DocFile.PlfLst) + plf.Length;
            rtf.Append(@"{\*\listtable");
            for (var index = 0; index < count; index++)
            {
                var lstf = plf.Slice(2 + (index * 28), 28);
                var simple = (lstf[26] & 0x01) != 0;
                rtf.Append(@"{\list\listtemplateid").Append(DocFile.I32(lstf, 4));
                if (simple)
                {
                    rtf.Append(@"\listsimple");
                }

                for (var level = 0; level < (simple ? 1 : 9); level++)
                {
                    at = Level(file.Table, at, rtf);
                }

                rtf.Append(@"\listid").Append(DocFile.I32(lstf, 0)).Append('}');
            }

            rtf.Append('}');
        }

        var lfo = file.TableSlice(DocFile.PlfLfo);
        if (lfo.Length >= 4)
        {
            var count = Math.Min(DocFile.I32(lfo, 0), Math.Min(MaxLists, (lfo.Length - 4) / 16));
            rtf.Append(@"{\*\listoverridetable");
            // shortcut: the LFO's level overrides are not read (the RTF reader ignores \lfolevel); add both together.
            for (var index = 0; index < count; index++)
            {
                rtf.Append(@"{\listoverride\listid").Append(DocFile.I32(lfo, 4 + (index * 16))).Append(@"\listoverridecount0\ls").Append(index + 1).Append('}');
            }

            rtf.Append('}');
        }

        return rtf.ToString();
    }

    /// <summary>A LVL: its LVLF, the paragraph and character sprms and the number text, as an RTF list level.</summary>
    private static int Level(byte[] table, int at, StringBuilder rtf)
    {
        if (at < 0 || at + 28 > table.Length)
        {
            return table.Length;
        }

        var lvlf = table.AsSpan(at, 28);
        var start = DocFile.I32(lvlf, 0);
        var (format, alignment, follow) = (lvlf[4], lvlf[5] & 0x03, lvlf[15]);
        var (characterSize, paragraphSize) = (lvlf[24], lvlf[25]);
        var papx = table.AsSpan(Math.Min(at + 28, table.Length), Math.Min(paragraphSize, table.Length - Math.Min(at + 28, table.Length))).ToArray();
        at += 28 + paragraphSize + characterSize;
        var text = string.Empty;
        if (at + 2 <= table.Length)
        {
            var length = DocFile.U16(table, at);
            if (at + 2 + (length * 2) <= table.Length)
            {
                text = Encoding.Unicode.GetString(table, at + 2, length * 2);
            }

            at += 2 + (length * 2);
        }

        var pap = new Pap();
        pap.Apply(papx, null);
        rtf.Append(@"{\listlevel\levelnfc").Append(format).Append(@"\levelnfcn").Append(format).Append(@"\leveljc").Append(alignment)
            .Append(@"\levelfollow").Append(follow).Append(@"\levelstartat").Append(start).Append(@"{\leveltext\'").Append(Math.Min(text.Length, 255).ToString("x2"));
        foreach (var character in text)
        {
            // The placeholders 0–8 stand for the levels' numbers.
            if (character < 9)
            {
                rtf.Append(@"\'0").Append((int)character);
            }
            else
            {
                DocRtf.Escape(character, rtf);
            }
        }

        rtf.Append(";}");
        rtf.Append(@"\fi").Append(pap.FirstLine).Append(@"\li").Append(pap.Left).Append('}');
        return at;
    }
}
