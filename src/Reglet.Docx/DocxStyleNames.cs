using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Reglet;

/// <summary>
/// The Word style id and display name of a model style name. Most names come from Word (ids such as "BodyText" or
/// "a6") and are kept as they are. Names read from ODT are ODF-encoded ("Text_20_body": _20_ is a space) and LibreOffice
/// gives some of Word's built-in styles names of its own ("Text body", "Quotations", "Contents 1"): those become Word's
/// built-in style, so Word and other editors treat them as theirs, and any other encoded name becomes an id of its
/// letters and digits with the decoded name as its display name. A name that could be a Word id (one word, nothing
/// encoded: "Quotations", "Footnote") is taken as LibreOffice's only while a document read from ODT is written
/// (<see cref="For"/>); in any other document it is a style of its own and keeps its id.
/// </summary>
internal static partial class DocxStyleNames
{
    // Whether the document being written on this thread has ODT style names (the writers set it for one write).
    [ThreadStatic]
    private static bool s_odf;

    // LibreOffice's names (decoded) for styles Word has built in: Word's id and name.
    private static readonly Dictionary<string, (string Id, string Name)> LibreOffice = new(StringComparer.Ordinal)
    {
        ["Text body"] = ("BodyText", "Body Text"),
        ["Body Text"] = ("BodyText", "Body Text"),
        ["Quotations"] = ("Quote", "Quote"),
        ["Contents Heading"] = ("TOCHeading", "TOC Heading"),
        ["List Paragraph"] = ("ListParagraph", "List Paragraph"),
        ["Header"] = ("Header", "header"),
        ["Footer"] = ("Footer", "footer"),
        ["Footnote"] = ("FootnoteText", "footnote text"),
        ["Endnote"] = ("EndnoteText", "endnote text"),
        ["Caption"] = ("Caption", "caption"),
        ["Title"] = ("Title", "Title"),
        ["Subtitle"] = ("Subtitle", "Subtitle"),
        ["Strong Emphasis"] = ("Strong", "Strong"),
        ["Emphasis"] = ("Emphasis", "Emphasis"),
        ["Internet link"] = ("Hyperlink", "Hyperlink"),
    };

    // Word's built-in ids whose display name is not the id ("toc 1" and "heading 1" are lower case in Word).
    private static readonly Dictionary<string, string> WordNames = new(StringComparer.Ordinal)
    {
        ["BodyText"] = "Body Text",
        ["BodyText2"] = "Body Text 2",
        ["BodyText3"] = "Body Text 3",
        ["BodyTextIndent"] = "Body Text Indent",
        ["BlockText"] = "Block Text",
        ["PlainText"] = "Plain Text",
        ["ListParagraph"] = "List Paragraph",
        ["NoSpacing"] = "No Spacing",
        ["IntenseQuote"] = "Intense Quote",
        ["TOCHeading"] = "TOC Heading",
        ["FootnoteText"] = "footnote text",
        ["EndnoteText"] = "endnote text",
        ["Header"] = "header",
        ["Footer"] = "footer",
        ["Caption"] = "caption",
    };

    [GeneratedRegex("_([0-9A-Fa-f]{2,4})_")]
    private static partial Regex OdfEscape();

    [GeneratedRegex("^Contents ([1-9])$")]
    private static partial Regex Contents();

    [GeneratedRegex("^TOC([1-9])$")]
    private static partial Regex TocId();

    /// <summary>
    /// Takes the style names of <paramref name="document"/> as ODT's or Word's until the result is disposed: the DOCX
    /// writers call it once per write, which runs on one thread.
    /// </summary>
    public static IDisposable For(PortableDocument document)
    {
        var scope = new Scope(s_odf);
        s_odf = document.OdfStyleNames;
        return scope;
    }

    /// <summary>The Word style id of a model style name.</summary>
    public static string Id(string name)
    {
        var decoded = Decode(name);
        if (Known(name, decoded) is { } known)
        {
            return known.Id;
        }

        if (Contents().Match(decoded) is { Success: true } contents)
        {
            return "TOC" + contents.Groups[1].Value;
        }

        if (decoded == name && !name.Contains(' ', StringComparison.Ordinal))
        {
            return name;
        }

        var id = new StringBuilder(decoded.Length);
        foreach (var character in decoded)
        {
            if (char.IsLetterOrDigit(character))
            {
                id.Append(character);
            }
        }

        return id.Length == 0 ? name : id.ToString();
    }

    /// <summary>The display name (w:name) of a model style name.</summary>
    public static string Name(string name)
    {
        var decoded = Decode(name);
        if (Known(name, decoded) is { } known)
        {
            return known.Name;
        }

        if (Contents().Match(decoded) is { Success: true } contents)
        {
            return "toc " + contents.Groups[1].Value;
        }

        if (TocId().Match(name) is { Success: true } toc)
        {
            return "toc " + toc.Groups[1].Value;
        }

        return WordNames.TryGetValue(name, out var word) ? word : decoded;
    }

    /// <summary>
    /// Word's id and name for LibreOffice's name of a built-in style: for a name that cannot be a Word id (encoded, or
    /// with a space) always, for any other only in a document read from ODT.
    /// </summary>
    private static (string Id, string Name)? Known(string name, string decoded)
        => (s_odf || decoded != name || name.Contains(' ', StringComparison.Ordinal))
            && LibreOffice.TryGetValue(decoded, out var known) ? known : null;

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => s_odf = previous;
    }

    /// <summary>An ODF-encoded name decoded: _20_ is a space, _xx_ the character with that hexadecimal code (a lone surrogate, no character, stays encoded).</summary>
    private static string Decode(string name)
        => name.Contains('_', StringComparison.Ordinal)
            ? OdfEscape().Replace(name, match => (char)int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) is var decoded
                && !char.IsSurrogate(decoded) ? decoded.ToString() : match.Value)
            : name;
}
