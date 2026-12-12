using System.IO.Compression;
using System.Text;

namespace Reglet;

/// <summary>
/// Pictures as RTF <c>\pict</c> groups: in-line pictures (a PICF in the Data stream followed by an OfficeArt BLIP) and
/// floating ones (a shape anchored at a CP, whose BLIP is in the drawing group's store). PNG, JPEG, EMF and WMF pass as
/// they are; DIB and TIFF become PNG; what cannot be shown is reported.
/// </summary>
internal sealed class DocPictures(DocFile file, List<string> warnings)
{
    private const int MaxRecords = 100_000;

    private Dictionary<int, int>? _pibs;
    private List<int>? _store;
    private readonly Dictionary<int, (int Id, int Width, int Height)>?[] _anchors = new Dictionary<int, (int, int, int)>?[2];
    private readonly Dictionary<int, string> _inline = [];
    private readonly Dictionary<int, string> _floating = [];
    private long _decoded;

    /// <summary>The picture of an in-line picture character, from its PICF at <paramref name="fc"/> in the Data stream.</summary>
    /// <remarks>A picture is decoded once, however often the text shows it.</remarks>
    public string Inline(int fc)
    {
        if (!_inline.TryGetValue(fc, out var pict))
        {
            pict = ReadInline(fc);
            _inline[fc] = pict;
        }

        return pict;
    }

    private string ReadInline(int fc)
    {
        var data = file.Data;
        if (data is null || fc < 0 || fc + 68 > data.Length)
        {
            Warn("DOC: a picture whose data is missing is left out.");
            return string.Empty;
        }

        var end = (int)Math.Min((long)fc + (uint)DocFile.I32(data, fc), data.Length);
        var header = DocFile.U16(data, fc + 4);
        var (mode, width, height) = (DocFile.U16(data, fc + 6), (short)DocFile.U16(data, fc + 28), (short)DocFile.U16(data, fc + 30));
        var (scaleX, scaleY) = (DocFile.U16(data, fc + 32), DocFile.U16(data, fc + 34));
        var at = fc + header;
        if (mode == 0x66 && at < end)
        {
            at += 1 + data[at];
        }

        if (mode is not (0x64 or 0x66))
        {
            Warn("DOC: a picture in an old metafile form is left out.");
            return string.Empty;
        }

        // An OfficeArtInlineSpContainer: the shape, then the BLIP store entries it uses.
        foreach (var (type, instance, start, length) in Records(data, at, end))
        {
            if (type == 0xF004)
            {
                continue;
            }

            if (type == 0xF007 && Blip(data, start, start + length, file.Word) is { } blip)
            {
                return Pict(blip, width * scaleX / 1000, height * scaleY / 1000);
            }

            if (type is >= 0xF018 and <= 0xF117 && Picture(data, type, instance, start, start + length) is { } direct)
            {
                return Pict(direct, width * scaleX / 1000, height * scaleY / 1000);
            }
        }

        Warn("DOC: a picture in a form that cannot be read is left out.");
        return string.Empty;
    }

    /// <summary>The picture of a floating shape anchored at <paramref name="cp"/> (PlcSpa), read in line.</summary>
    public string Floating(int cp)
    {
        if (_floating.TryGetValue(cp, out var known))
        {
            return known;
        }

        // Shapes of the headers have their own list, counted from the start of the header story.
        var header = cp >= file.StoryStart(2) && cp < file.StoryStart(3);
        var anchors = Anchors(header ? 1 : 0);
        var pict = string.Empty;
        if (anchors.TryGetValue(header ? cp - file.StoryStart(2) : cp, out var anchor))
        {
            ReadDrawings();
            if (_pibs!.TryGetValue(anchor.Id, out var pib) && pib > 0 && pib <= _store!.Count && Blip(file.Table, _store[pib - 1], -1, file.Word) is { } blip)
            {
                Warn("DOC: a floating picture is read in line.");
                pict = Pict(blip, Math.Abs(anchor.Width), Math.Abs(anchor.Height));
            }
        }

        if (pict.Length == 0)
        {
            Warn("DOC: a drawing, text box or shape other than a picture is left out.");
        }

        _floating[cp] = pict;
        return pict;
    }

    /// <summary>The shapes anchored in the main text (0) or the headers (1), by their CP: shape id and size (FSPA).</summary>
    private Dictionary<int, (int Id, int Width, int Height)> Anchors(int kind)
    {
        if (_anchors[kind] is { } known)
        {
            return known;
        }

        var anchors = new Dictionary<int, (int, int, int)>();
        var spa = file.TableSlice(kind == 1 ? DocFile.PlcSpaHdr : DocFile.PlcSpaMom);
        var count = spa.Length >= 4 ? (spa.Length - 4) / 30 : 0;
        for (var index = 0; index < count; index++)
        {
            var entry = spa.Slice(((count + 1) * 4) + (index * 26), 26);
            anchors.TryAdd(DocFile.I32(spa, index * 4), (DocFile.I32(entry, 0), DocFile.I32(entry, 12) - DocFile.I32(entry, 4), DocFile.I32(entry, 16) - DocFile.I32(entry, 8)));
        }

        _anchors[kind] = anchors;
        return anchors;
    }

    /// <summary>The drawing group (OfficeArtContent): the BLIP store's entries and each shape's BLIP.</summary>
    private void ReadDrawings()
    {
        if (_pibs is not null)
        {
            return;
        }

        (_pibs, _store) = ([], []);
        var shape = -1;
        var at = file.TableOffset(DocFile.DggInfo);
        var content = file.TableSlice(DocFile.DggInfo);
        if (content.Length == 0)
        {
            return;
        }

        var end = at + content.Length;
        var visited = 0;
        void Walk(int from, int to, int depth)
        {
            foreach (var (type, _, start, length) in Records(file.Table, from, to))
            {
                if (++visited > MaxRecords || depth > 16)
                {
                    return;
                }

                switch (type)
                {
                    case 0xF000 or 0xF002 or 0xF003 or 0xF004 or 0xF001:
                        if (type == 0xF001)
                        {
                            foreach (var entry in Records(file.Table, start, start + length))
                            {
                                _store!.Add(entry.Start - 8);
                            }
                        }
                        else
                        {
                            Walk(start, start + length, depth + 1);
                        }

                        break;
                    case 0xF00A when length >= 8:
                        shape = DocFile.I32(file.Table, start);
                        break;
                    case 0xF00B when shape != -1:
                        // The shape's properties: pib (0x4104) names its BLIP in the store.
                        for (var property = 0; property * 6 + 6 <= length; property++)
                        {
                            var id = DocFile.U16(file.Table, start + (property * 6)) & 0x3FFF;
                            if (id == 0x0104)
                            {
                                _pibs!.TryAdd(shape, DocFile.I32(file.Table, start + (property * 6) + 2));
                                break;
                            }
                        }

                        break;
                }
            }
        }

        Walk(at, end, 0);
    }

    /// <summary>The picture of a BLIP store entry (FBSE) at <paramref name="at"/>: its BLIP follows it, or is in the document stream at foDelay.</summary>
    private (byte[] Data, string Kind)? Blip(byte[] source, int at, int end, byte[] delay)
    {
        if (at < 0 || at + 8 > source.Length)
        {
            return null;
        }

        if (end < 0)
        {
            // A store entry: its record header first.
            if (DocFile.U16(source, at + 2) != 0xF007)
            {
                return null;
            }

            end = (int)Math.Min((long)at + 8 + (uint)DocFile.I32(source, at + 4), source.Length);
            at += 8;
        }

        if (at + 36 > end)
        {
            return null;
        }

        var size = DocFile.I32(source, at + 20);
        var offset = DocFile.I32(source, at + 28);
        var nameLength = source[at + 33];
        var blip = at + 36 + nameLength;
        if (blip + 8 <= end)
        {
            foreach (var (type, instance, start, length) in Records(source, blip, end))
            {
                return Picture(source, type, instance, start, start + length);
            }
        }

        // The BLIP is stored in the document stream (a delayed entry).
        if (size > 8 && offset >= 0 && (long)offset + size <= delay.Length)
        {
            foreach (var (type, instance, start, length) in Records(delay, offset, offset + size))
            {
                return Picture(delay, type, instance, start, start + length);
            }
        }

        return null;
    }

    /// <summary>A BLIP record's picture: its unique ids skipped, a metafile inflated.</summary>
    private (byte[] Data, string Kind)? Picture(byte[] source, int type, int instance, int start, int end)
    {
        var uids = (instance & 1) == 1 ? 32 : 16;
        switch (type)
        {
            case 0xF01A or 0xF01B:
                var at = start + uids;
                if (at + 34 > end)
                {
                    return null;
                }

                var (size, saved, compression) = (DocFile.I32(source, at), DocFile.I32(source, at + 28), source[at + 32]);
                at += 34;
                if (saved < 0 || at + saved > end || size < 0 || size > ReaderGuard.MaxDecodedBytes)
                {
                    return null;
                }

                Charge(compression == 0 ? size : saved);
                var metafile = compression == 0 ? Inflate(source.AsSpan(at, saved).ToArray(), size) : source.AsSpan(at, saved).ToArray();
                if (metafile is null)
                {
                    return null;
                }

                return type == 0xF01A ? (metafile, @"\emfblip") : (metafile, @"\wmetafile8");
            case 0xF01D or 0xF02A or 0xF01E or 0xF01F or 0xF029:
                var data = start + uids + 1;
                if (data > end)
                {
                    return null;
                }

                Charge(end - data);
                var bytes = source.AsSpan(data, end - data).ToArray();
                if (type is 0xF01D or 0xF02A)
                {
                    return (bytes, @"\jpegblip");
                }

                if (type == 0xF01F)
                {
                    // A DIB: a bitmap file once its 14-byte file header is in front.
                    var header = new byte[14];
                    header[0] = (byte)'B';
                    header[1] = (byte)'M';
                    BitConverter.TryWriteBytes(header.AsSpan(2), 14 + bytes.Length);
                    var colors = bytes.Length >= 36 ? DocFile.I32(bytes, 32) : 0;
                    var bits = bytes.Length >= 16 ? DocFile.U16(bytes, 14) : 24;
                    var palette = colors > 0 ? colors : bits <= 8 ? 1 << bits : 0;
                    BitConverter.TryWriteBytes(header.AsSpan(10), 14 + (bytes.Length >= 4 ? DocFile.I32(bytes, 0) : 40) + (palette * 4));
                    bytes = [.. header, .. bytes];
                }

                if (type != 0xF01E)
                {
                    try
                    {
                        bytes = ImageConversion.ToPng(bytes);
                    }
                    catch (Exception exception) when (exception is DocumentValidationException or UnsupportedFeatureException or ImageException or InvalidDataException)
                    {
                        return null;
                    }
                }

                return (bytes, @"\pngblip");
            default:
                return null;
        }
    }

    /// <summary>Counts the bytes a picture decodes to: all pictures of a document together stay within the decoded-size limit.</summary>
    private void Charge(long bytes)
    {
        _decoded += bytes;
        if (_decoded > ReaderGuard.MaxDecodedBytes)
        {
            throw new DocumentValidationException("DOC: the pictures are larger than the decoded-size limit.");
        }
    }

    private static byte[]? Inflate(byte[] compressed, int size)
    {
        try
        {
            using var input = new MemoryStream(compressed);
            using var inflater = new ZLibStream(input, CompressionMode.Decompress);
            var output = new byte[size];
            var read = 0;
            while (read < size)
            {
                var count = inflater.Read(output, read, size - read);
                if (count == 0)
                {
                    break;
                }

                read += count;
            }

            return read == size ? output : output[..read];
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The OfficeArt records between two offsets: type, instance, and where its body starts and how long it is.</summary>
    private static IEnumerable<(int Type, int Instance, int Start, int Length)> Records(byte[] source, int at, int end)
    {
        end = Math.Min(end, source.Length);
        for (var count = 0; at >= 0 && at + 8 <= end && count < MaxRecords; count++)
        {
            var instance = DocFile.U16(source, at) >> 4;
            var type = DocFile.U16(source, at + 2);
            var length = (uint)DocFile.I32(source, at + 4);
            var start = at + 8;
            if (start + length > end)
            {
                length = (uint)(end - start);
            }

            yield return (type, instance, start, (int)length);
            at = start + (int)length;
        }
    }

    private static string Pict((byte[] Data, string Kind) picture, int width, int height)
    {
        var rtf = new StringBuilder(@"{\pict").Append(picture.Kind);
        if (width > 0 && height > 0)
        {
            rtf.Append(@"\picwgoal").Append(width).Append(@"\pichgoal").Append(height);
        }

        rtf.Append('\n').Append(Convert.ToHexString(picture.Data)).Append('}');
        return rtf.ToString();
    }

    private void Warn(string message)
    {
        if (!warnings.Contains(message))
        {
            warnings.Add(message);
        }
    }
}
