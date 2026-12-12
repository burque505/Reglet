using System.Text;

namespace Reglet;

/// <summary>
/// The style sheet (STSH): each style's name, kind, base style and property groups, resolved along its bases into the
/// paragraph and character properties a paragraph of the style starts from.
/// </summary>
internal sealed class DocStyles
{
    private const int MaxDepth = 32;

    private readonly List<Style?> _styles = [];
    private readonly Dictionary<int, (Pap Pap, Chp Chp)> _paragraphs = [];
    private readonly (int Ascii, int EastAsia, int Other) _fonts;
    private readonly byte[]? _data;

    public DocStyles(DocFile file)
    {
        _data = file.Data;
        var stsh = file.TableSlice(DocFile.Stshf);
        if (stsh.Length < 2)
        {
            return;
        }

        var header = DocFile.U16(stsh, 0);
        if (header < 4 || 2 + header > stsh.Length)
        {
            return;
        }

        var count = DocFile.U16(stsh, 2);
        var baseSize = DocFile.U16(stsh, 4);
        if (header >= 18)
        {
            _fonts = (DocFile.U16(stsh, 2 + 12), DocFile.U16(stsh, 2 + 14), DocFile.U16(stsh, 2 + 16));
        }

        var at = 2 + header;
        for (var index = 0; index < count && at + 2 <= stsh.Length; index++)
        {
            var size = DocFile.U16(stsh, at);
            at += 2;
            if (size == 0 || at + size > stsh.Length)
            {
                _styles.Add(null);
                at += Math.Min(size, stsh.Length - at);
                continue;
            }

            _styles.Add(ReadStyle(stsh.Slice(at, size), baseSize));
            at += size;
        }
    }

    /// <summary>The number of style slots (istd values).</summary>
    public int Count => _styles.Count;

    /// <summary>A style's name; the built-in headings by their English names, which the RTF reader knows.</summary>
    public string? Name(int istd) => istd >= 0 && istd < _styles.Count && _styles[istd] is { } style
        ? style.Sti is >= 1 and <= 9 ? "heading " + style.Sti : style.Name
        : null;

    /// <summary>Whether a style is a paragraph style.</summary>
    public bool IsParagraph(int istd) => istd >= 0 && istd < _styles.Count && _styles[istd] is { Kind: 1 };

    /// <summary>The paragraph and character properties a paragraph of a style starts from.</summary>
    public (Pap Pap, Chp Chp) Paragraph(int istd) => Resolve(IsParagraph(istd) ? istd : 0, 0);

    /// <summary>A character style applied to the character properties of a paragraph.</summary>
    public Chp? Character(int istd, Chp paragraph)
    {
        var chain = new List<Style>();
        for (var current = istd; chain.Count < MaxDepth && current >= 0 && current < _styles.Count && _styles[current] is { Kind: 2 } style; current = style.Base)
        {
            chain.Add(style);
        }

        if (chain.Count == 0)
        {
            return null;
        }

        var chp = paragraph.Clone();
        for (var index = chain.Count - 1; index >= 0; index--)
        {
            var reference = chp.Clone();
            chp.Apply(chain[index].Chpx, reference, _ => null);
        }

        return chp;
    }

    private (Pap Pap, Chp Chp) Resolve(int istd, int depth)
    {
        if (_paragraphs.TryGetValue(istd, out var known))
        {
            return known;
        }

        (Pap Pap, Chp Chp) result;
        if (istd < 0 || istd >= _styles.Count || _styles[istd] is not { } style || depth > MaxDepth)
        {
            result = (new Pap(), new Chp { Font = _fonts.Ascii, FontEastAsia = _fonts.EastAsia, FontOther = _fonts.Other });
        }
        else
        {
            var (basePap, baseChp) = style.Base is >= 0 and < 0xFFF && style.Base != istd ? Resolve(style.Base, depth + 1) : Resolve(-1, depth + 1);
            var pap = basePap.Clone();
            pap.Apply(style.Papx, _data);
            pap.Style = istd;
            var chp = baseChp.Clone();
            chp.Apply(style.Chpx, baseChp, _ => null);
            result = (pap, chp);
        }

        _paragraphs[istd] = result;
        return result;
    }

    private static Style ReadStyle(ReadOnlySpan<byte> std, int baseSize)
    {
        var sti = DocFile.U16(std, 0) & 0x0FFF;
        var kind = DocFile.U16(std, 2) & 0x000F;
        var parent = DocFile.U16(std, 2) >> 4;
        var groups = DocFile.U16(std, 4) & 0x000F;

        // The name (an Xstz: a count, the characters and a terminating zero), then the property groups, each padded to even.
        var at = baseSize;
        var name = string.Empty;
        if (at + 2 <= std.Length)
        {
            var length = DocFile.U16(std, at);
            if (at + 2 + (length * 2) <= std.Length)
            {
                name = Encoding.Unicode.GetString(std.Slice(at + 2, length * 2));
            }

            at += 2 + ((length + 1) * 2);
        }

        var upx = new List<byte[]>();
        for (var index = 0; index < groups && at + 2 <= std.Length; index++)
        {
            var size = DocFile.U16(std, at);
            at += 2;
            if (at + size > std.Length)
            {
                break;
            }

            upx.Add(std.Slice(at, size).ToArray());
            at += size + (size % 2);
        }

        // Paragraph styles: PAPX (with its istd) and CHPX; character styles: CHPX; table styles: TAPX, PAPX, CHPX.
        byte[] Group(int index) => index < upx.Count ? upx[index] : [];
        var (papx, chpx) = kind switch
        {
            1 => (Group(0) is { Length: >= 2 } p ? p[2..] : [], Group(1)),
            2 => ([], Group(0)),
            3 => (Group(1) is { Length: >= 2 } p ? p[2..] : [], Group(2)),
            _ => (Group(0) is { Length: >= 2 } p ? p[2..] : [], []),
        };
        return new Style(sti, kind, parent, name, papx, chpx);
    }

    private sealed record Style(int Sti, int Kind, int Base, string Name, byte[] Papx, byte[] Chpx);
}
