using System.Text;

namespace Reglet;

/// <summary>The document properties of the summary information property set (MS-OLEPS) as RTF's info group.</summary>
internal static class DocMetadata
{
    public static string InfoRtf(DocFile file)
    {
        if (file.Summary is not { Length: >= 48 } stream || DocFile.U16(stream, 0) != 0xFFFE)
        {
            return string.Empty;
        }

        var set = DocFile.I32(stream, 44);
        if (set < 0 || set + 8 > stream.Length)
        {
            return string.Empty;
        }

        var count = Math.Min(DocFile.I32(stream, set + 4), 1000);
        var values = new Dictionary<int, int>();
        for (var index = 0; index < count && set + 8 + (index * 8) + 8 <= stream.Length; index++)
        {
            values[DocFile.I32(stream, set + 8 + (index * 8))] = set + DocFile.I32(stream, set + 12 + (index * 8));
        }

        // PID 1 is the code page of the single-byte strings.
        var codePage = values.TryGetValue(1, out var at) && at + 6 <= stream.Length && DocFile.U16(stream, at) == 2 ? DocFile.U16(stream, at + 4) : 1252;
        string? Text(int id)
        {
            if (!values.TryGetValue(id, out var offset) || offset < 0 || offset + 8 > stream.Length)
            {
                return null;
            }

            var (type, length) = (DocFile.I32(stream, offset), DocFile.I32(stream, offset + 4));
            var start = offset + 8;
            if (type == 0x1F && length > 0 && start + ((long)length * 2) <= stream.Length)
            {
                return Encoding.Unicode.GetString(stream, start, length * 2).TrimEnd('\0');
            }

            if (type != 0x1E || length <= 0 || start + (long)length > stream.Length)
            {
                return null;
            }

            var encoding = codePage switch
            {
                1200 => Encoding.Unicode,
                65001 => Encoding.UTF8,
                _ => CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!,
            };
            return encoding.GetString(stream, start, length).TrimEnd('\0');
        }

        var rtf = new StringBuilder(@"{\info");
        foreach (var (id, word) in new[] { (2, "title"), (3, "subject"), (4, "author"), (5, "keywords") })
        {
            if (Text(id) is { Length: > 0 } value)
            {
                rtf.Append(@"{\").Append(word).Append(' ').Append(DocRtf.Escaped(value)).Append('}');
            }
        }

        return rtf.Append('}').ToString();
    }
}
