namespace Reglet;

/// <summary>
/// The fonts of the layout: a CSS family list resolved to the first family of the font collection, else to a standard
/// font (a generic family of the list preferred), measured with the handles the PDF writer draws with.
/// </summary>
internal sealed class CssFonts(PdfCanvas canvas, FontCollection? collection)
{
    private readonly Dictionary<(string Family, bool Bold, bool Italic), PdfFontHandle> _handles = [];
    private readonly Dictionary<string, string> _families = new(StringComparer.Ordinal);

    public PdfFontHandle Handle(CssStyle style) => Handle(Family(style.FontFamily), style.Bold, style.Italic);

    public PdfCanvasFont CanvasFont(CssStyle style) => new(Family(style.FontFamily), style.Bold, style.Italic);

    private PdfFontHandle Handle(string family, bool bold, bool italic)
    {
        if (!_handles.TryGetValue((family, bold, italic), out var handle))
        {
            handle = canvas.Font(new PdfCanvasFont(family, bold, italic));
            _handles[(family, bold, italic)] = handle;
        }

        return handle;
    }

    /// <summary>The family a CSS <c>font-family</c> list stands for.</summary>
    public string Family(string list)
    {
        if (_families.TryGetValue(list, out var known))
        {
            return known;
        }

        var names = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => name.Trim('"', '\'').Trim())
            .Where(name => name.Length > 0)
            .ToList();
        string? found = null;
        foreach (var name in names)
        {
            var (resolved, _) = FontFamilies.Resolve(name);
            if (collection?.Contains(resolved) == true)
            {
                found = resolved;
                break;
            }
        }

        // Without a font of the collection: the generic family of the list decides the standard font, else its first name.
        found ??= names.Select(name => FontFamilies.Resolve(name)).FirstOrDefault(pair => pair.Generic is not null).Name
            ?? (names.Count > 0 ? names[0] : "Times New Roman");
        _families[list] = found;
        return found;
    }
}
