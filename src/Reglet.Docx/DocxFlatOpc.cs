using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Reglet;

/// <summary>
/// Flat OPC (ADR-0053 phase 2): a DOCX package as one XML file, as Word saves a "Word XML Document" (<c>.xml</c>).
/// Each part is a <c>pkg:part</c> with its name and content type, XML parts inline (<c>pkg:xmlData</c>), the others in
/// Base64 (<c>pkg:binaryData</c>). The conversion keeps every part as it is, without going through the model.
/// </summary>
public static class DocxFlatOpc
{
    private static readonly DateTimeOffset FixedTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly XNamespace Pkg = "http://schemas.microsoft.com/office/2006/xmlPackage";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string ContentTypesPart = "[Content_Types].xml";
    private const int MaxParts = 10_000;

    /// <summary>Converts a Flat OPC file into a DOCX package.</summary>
    /// <param name="flat">The Flat OPC XML.</param>
    /// <param name="docx">Receives the DOCX package.</param>
    /// <exception cref="DocumentValidationException">The XML is not a Flat OPC package or exceeds a limit.</exception>
    public static void ToDocx(Stream flat, Stream docx)
    {
        ArgumentNullException.ThrowIfNull(flat);
        ArgumentNullException.ThrowIfNull(docx);
        var package = ToPackage(ReaderGuard.ReadAllBounded(flat, "Flat OPC"));
        docx.Write(package);
    }

    /// <summary>Converts a DOCX package into a Flat OPC file.</summary>
    /// <param name="docx">The DOCX package (not encrypted).</param>
    /// <param name="flat">Receives the Flat OPC XML (UTF-8).</param>
    /// <exception cref="DocumentValidationException">The package is damaged or encrypted.</exception>
    public static void FromDocx(Stream docx, Stream flat)
    {
        ArgumentNullException.ThrowIfNull(docx);
        ArgumentNullException.ThrowIfNull(flat);
        flat.Write(FromPackage(ReaderGuard.ReadAllBounded(docx, "DOCX")));
    }

    /// <summary>Whether the bytes are XML rather than a ZIP package or compound file (a Flat OPC candidate).</summary>
    internal static bool IsXml(ReadOnlySpan<byte> bytes)
    {
        // UTF-16 with a byte order mark (the XML reader decodes it).
        if (bytes.Length >= 4 && ((bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == (byte)'<' && bytes[3] == 0)
            || (bytes[0] == 0xFE && bytes[1] == 0xFF && bytes[2] == 0 && bytes[3] == (byte)'<')))
        {
            return true;
        }

        if (bytes.StartsWith("\uFEFF"u8))
        {
            bytes = bytes[3..];
        }

        var start = 0;
        while (start < bytes.Length && bytes[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            start++;
        }

        return start < bytes.Length && bytes[start] == (byte)'<';
    }

    internal static byte[] ToPackage(byte[] flat)
    {
        // Base64 makes the parts a third larger than the decoded limit allows; beyond that (plus room for the markup)
        // the file is refused before it is parsed, which takes several times its size in memory.
        if (flat.LongLength > ReaderGuard.MaxDecodedBytes / 3L * 4 + 32L * 1024 * 1024)
        {
            throw new DocumentValidationException("The Flat OPC file exceeds the size limit.");
        }

        return ReaderGuard.Run("Flat OPC", () =>
        {
            // Whitespace is kept: it is text in w:t and the parts are written back as they came.
            var document = ReaderGuard.LoadXmlPreservingWhitespace(new MemoryStream(flat, writable: false));
            if (document.Root is not { } root || root.Name != Pkg + "package")
            {
                throw new DocumentValidationException("The XML is not a Flat OPC package (pkg:package).");
            }

            var parts = new List<(string Name, string ContentType, byte[] Data)>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var part in root.Elements(Pkg + "part"))
            {
                if (parts.Count >= MaxParts)
                {
                    throw new DocumentValidationException("The Flat OPC package has too many parts.");
                }

                var name = (string?)part.Attribute(Pkg + "name") ?? string.Empty;
                var contentType = (string?)part.Attribute(Pkg + "contentType") ?? string.Empty;
                if (!IsPartName(name) || contentType.Length == 0 || !names.Add(name))
                {
                    throw new DocumentValidationException($"The Flat OPC part '{name}' has no valid name or content type, or comes twice.");
                }

                byte[] data;
                if (part.Element(Pkg + "xmlData") is { } xmlData)
                {
                    var elements = xmlData.Elements().Take(2).ToList();
                    if (elements.Count != 1)
                    {
                        throw new DocumentValidationException($"The Flat OPC part '{name}' must hold one XML element.");
                    }

                    data = Serialize(WithAncestorNamespaces(elements[0]));
                }
                else if (part.Element(Pkg + "binaryData") is { } binaryData)
                {
                    data = Convert.FromBase64String(binaryData.Value);
                }
                else
                {
                    throw new DocumentValidationException($"The Flat OPC part '{name}' has no data.");
                }

                total += data.Length;
                ReaderGuard.CheckDecodedLength(total, "Flat OPC");
                parts.Add((name, contentType, data));
            }

            using var output = new MemoryStream();
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                var types = new XElement(
                    ContentTypes + "Types",
                    parts.Select(part => new XElement(ContentTypes + "Override", new XAttribute("PartName", part.Name), new XAttribute("ContentType", part.ContentType))));
                Add(zip, ContentTypesPart, Serialize(types));
                foreach (var (name, _, data) in parts)
                {
                    Add(zip, name[1..], data);
                }
            }

            return output.ToArray();
        });
    }

    internal static byte[] FromPackage(byte[] package)
    {
        return ReaderGuard.Run("DOCX", () =>
        {
            var parts = ReaderGuard.ReadPackageParts(package, "DOCX");
            if (!parts.TryGetValue(ContentTypesPart, out var typesBytes))
            {
                throw new DocumentValidationException("The DOCX package has no [Content_Types].xml.");
            }

            var types = ReaderGuard.LoadXml(typesBytes).Root;
            // The first entry of a key counts, as a duplicate does not stop the reader either.
            var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in types?.Elements(ContentTypes + "Default") ?? [])
            {
                defaults.TryAdd((string?)element.Attribute("Extension") ?? string.Empty, (string?)element.Attribute("ContentType") ?? string.Empty);
            }

            foreach (var element in types?.Elements(ContentTypes + "Override") ?? [])
            {
                overrides.TryAdd((string?)element.Attribute("PartName") ?? string.Empty, (string?)element.Attribute("ContentType") ?? string.Empty);
            }

            var root = new XElement(Pkg + "package", new XAttribute(XNamespace.Xmlns + "pkg", Pkg));

            // Relationships first, as Word writes them; then the parts in package order.
            foreach (var (entry, data) in parts.OrderBy(pair => pair.Key.EndsWith(".rels", StringComparison.Ordinal) ? 0 : 1))
            {
                // A signature covers the part bytes, which Flat OPC does not keep: it is left out with its origin.
                if (entry == ContentTypesPart || entry.EndsWith('/') || entry.StartsWith("_xmlsignatures/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = "/" + entry;
                var contentType = overrides.GetValueOrDefault(name)
                    ?? defaults.GetValueOrDefault(Path.GetExtension(entry).TrimStart('.'))
                    ?? "application/octet-stream";
                var part = new XElement(Pkg + "part", new XAttribute(Pkg + "name", name), new XAttribute(Pkg + "contentType", contentType));
                // XML parts inline (not images such as SVG, which Word keeps as bytes); a part that does not parse stays bytes.
                if (contentType.EndsWith("xml", StringComparison.OrdinalIgnoreCase) && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && TryParse(data) is { } element)
                {
                    if (entry == "_rels/.rels")
                    {
                        element.Elements().Where(relationship => ((string?)relationship.Attribute("Type"))?.EndsWith("/digital-signature/origin", StringComparison.Ordinal) == true).Remove();
                    }

                    part.Add(new XElement(Pkg + "xmlData", element));
                }
                else
                {
                    part.Add(new XAttribute(Pkg + "compression", "store"));
                    part.Add(new XElement(Pkg + "binaryData", Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\n", StringComparison.Ordinal)));
                }

                root.Add(part);
            }

            // The processing instruction lets Windows open the file with Word.
            var document = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XProcessingInstruction("mso-application", "progid=\"Word.Document\""),
                root);
            using var output = new MemoryStream();
            using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false, NewLineHandling = NewLineHandling.Entitize }))
            {
                document.Save(writer);
            }

            return output.ToArray();
        });
    }

    /// <summary>
    /// The part's root element with the namespace declarations of its ancestors (pkg:package, pkg:part, pkg:xmlData)
    /// it does not declare itself, so prefixes keep their names: mc:Ignorable lists prefixes, not namespaces.
    /// </summary>
    private static XElement WithAncestorNamespaces(XElement content)
    {
        var copy = new XElement(content);
        foreach (var declaration in content.Ancestors().SelectMany(ancestor => ancestor.Attributes()).Where(attribute => attribute.IsNamespaceDeclaration && attribute.Value != Pkg.NamespaceName))
        {
            if (copy.Attribute(declaration.Name) is null)
            {
                copy.Add(new XAttribute(declaration.Name, declaration.Value));
            }
        }

        return copy;
    }

    /// <summary>A part name as OPC allows it: absolute, no empty or dot segments, no backslash, no drive (a colon).</summary>
    private static bool IsPartName(string name)
        => name.Length is > 1 and < 1024 && name[0] == '/' && !name.EndsWith('/') && !name.Contains('\\') && !name.Contains(':')
            && name[1..].Split('/').All(segment => segment.Length > 0 && segment != "." && segment != "..")
            && !name.Equals("/" + ContentTypesPart, StringComparison.OrdinalIgnoreCase);

    private static XElement? TryParse(byte[] data)
    {
        try
        {
            return ReaderGuard.LoadXmlPreservingWhitespace(new MemoryStream(data, writable: false)).Root;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static byte[] Serialize(XElement element)
    {
        using var output = new MemoryStream();
        using (var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false, NewLineHandling = NewLineHandling.Entitize }))
        {
            new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), element).Save(writer);
        }

        return output.ToArray();
    }

    private static void Add(ZipArchive zip, string name, byte[] data)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);

        // A fixed time, as the other package writers: the same Flat OPC file always gives the same DOCX bytes.
        entry.LastWriteTime = FixedTimestamp;
        using var stream = entry.Open();
        stream.Write(data);
    }
}
