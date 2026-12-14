using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Reglet;

/// <summary>Flat OPC (ADR-0053 phase 2): a DOCX package as one XML file, read, written and converted part by part.</summary>
internal static class FlatOpcChecks
{
    private static readonly XNamespace Pkg = "http://schemas.microsoft.com/office/2006/xmlPackage";

    internal static int Run()
    {
        try
        {
            ConvertsPartByPart();
            WritesAndReadsThroughTheFacade();
            KeepsWhitespaceAndImages();
            RejectsWhatItCannotWrite();
            RejectsMalformedPackages();
            KeepsAuditCases();
            ConvertsToTheSameBytes();
            Console.WriteLine("Flat OPC: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Flat OPC: " + exception);
            return 1;
        }
    }

    /// <summary>
    /// Flat OPC to DOCX stamps its zip entries with a fixed time, as the package writers do: the same file always gives
    /// the same bytes (with the time of day, a conversion either side of a two-second step differed).
    /// </summary>
    private static void ConvertsToTheSameBytes()
    {
        var flat = Write(Sample(), DocumentFormat.FlatOpc);
        using var docx = new MemoryStream();
        DocxFlatOpc.ToDocx(new MemoryStream(flat), docx);
        using var zip = new ZipArchive(new MemoryStream(docx.ToArray()), ZipArchiveMode.Read);
        var stamped = zip.Entries.Where(entry => entry.LastWriteTime.Year != 1980).Select(entry => entry.FullName + " " + entry.LastWriteTime).ToList();
        Require(zip.Entries.Count > 0 && stamped.Count == 0, "Every entry has the fixed time: " + string.Join(", ", stamped));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFBQIAX8jx0gAAAABJRU5ErkJggg==");

    private static PortableDocument Sample() => new(new DocumentMetadata { Title = "Flat" }, new Section([
        new Heading(HeadingLevel.Level1, new TextRun("Title")),
        new Paragraph([new TextRun("  two  spaces  "), new TextRun("bold") { Bold = true }, new Hyperlink("https://example.com", "link")]),
        new ImageBlock(Png, ImageMediaType.Png) { AltText = "dot" },
        new TableBlock([new TableRow([new TableCell(new Paragraph(new TextRun("a"))), new TableCell(new Paragraph(new TextRun("b")))])]),
    ]));

    private static byte[] Write(PortableDocument document, DocumentFormat format, WriteOptions? options = null)
    {
        using var output = new MemoryStream();
        DocumentWriter.WriteAsync(document, output, format, options).GetAwaiter().GetResult();
        return output.ToArray();
    }

    private static Dictionary<string, byte[]> Parts(byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        });
    }

    private static void ConvertsPartByPart()
    {
        var docx = Write(Sample(), DocumentFormat.Docx);
        using var flat = new MemoryStream();
        DocxFlatOpc.FromDocx(new MemoryStream(docx), flat);
        var xml = XDocument.Parse(Encoding.UTF8.GetString(flat.ToArray()));
        Require(xml.Root?.Name == Pkg + "package" && xml.Nodes().OfType<XProcessingInstruction>().Any(pi => pi.Target == "mso-application"),
            "Flat OPC: pkg:package with the mso-application instruction.");
        Require(xml.Root!.Elements(Pkg + "part").Any(part => (string?)part.Attribute(Pkg + "name") == "/word/document.xml" && part.Element(Pkg + "xmlData") is not null)
            && xml.Root.Elements(Pkg + "part").Any(part => ((string?)part.Attribute(Pkg + "contentType"))?.StartsWith("image/", StringComparison.Ordinal) == true && part.Element(Pkg + "binaryData") is not null),
            "XML parts inline, images in Base64.");
        Require(!xml.Root.Elements(Pkg + "part").Any(part => (string?)part.Attribute(Pkg + "name") == "/[Content_Types].xml"), "The content types are attributes, not a part.");

        using var back = new MemoryStream();
        DocxFlatOpc.ToDocx(new MemoryStream(flat.ToArray()), back);
        var original = Parts(docx);
        var restored = Parts(back.ToArray());
        Require(original.Keys.Order().SequenceEqual(restored.Keys.Order()), "Every part comes back: " + string.Join(", ", restored.Keys));
        foreach (var (name, data) in original)
        {
            if (name == "[Content_Types].xml")
            {
                continue;
            }

            var same = name.EndsWith(".png", StringComparison.Ordinal)
                ? data.AsSpan().SequenceEqual(restored[name])
                : XNode.DeepEquals(XDocument.Load(new MemoryStream(data), LoadOptions.PreserveWhitespace).Root, XDocument.Load(new MemoryStream(restored[name]), LoadOptions.PreserveWhitespace).Root);
            Require(same, $"Part {name} survives DOCX → Flat OPC → DOCX.");
        }

        var report = new DocumentValidator().Validate(new MemoryStream(back.ToArray()));
        Require(report.IsValid, "The restored package is valid DOCX: " + string.Join("; ", report.Issues.Select(issue => issue.Message)));
    }

    private static void WritesAndReadsThroughTheFacade()
    {
        Require(DocumentWriter.FormatFromPath("letter.xml") == DocumentFormat.FlatOpc, "Extension .xml.");
        var flat = Write(Sample(), DocumentFormat.FlatOpc);
        var read = DocumentReader.Read(new MemoryStream(flat), DocumentFormat.FlatOpc);
        var viaDocx = DocumentReader.Read(new MemoryStream(Write(Sample(), DocumentFormat.Docx)), DocumentFormat.Docx);
        Require(read.Warnings.Count == 0 && Shape(read.Document) == Shape(viaDocx.Document), "Flat OPC reads as the DOCX does:\n" + Shape(read.Document) + "\n----\n" + Shape(viaDocx.Document));
        Require(read.Document.Metadata.Title == "Flat", "Metadata comes along.");

        // The DOCX reader takes Flat OPC by its content, and a read file is written back unchanged.
        var asDocx = new DocxDocumentReader().Read(new MemoryStream(flat)).Document;
        var again = Write(asDocx, DocumentFormat.FlatOpc);
        Require(again.AsSpan().SequenceEqual(Write(DocumentReader.Read(new MemoryStream(again), DocumentFormat.FlatOpc).Document, DocumentFormat.FlatOpc)),
            "An unchanged Flat OPC file is written back the same.");
        using var docx = new MemoryStream();
        DocxFlatOpc.ToDocx(new MemoryStream(flat), docx);
        Require(Write(asDocx, DocumentFormat.Docx).AsSpan().SequenceEqual(docx.ToArray()), "A read Flat OPC file saved as DOCX is the package it describes.");

        // Converted to and from the other formats.
        foreach (var format in new[] { DocumentFormat.Odt, DocumentFormat.Pdf, DocumentFormat.Html, DocumentFormat.Markdown })
        {
            Require(Write(read.Document, format).Length > 0, $"Flat OPC → {format}.");
        }
    }

    private static string Shape(PortableDocument document) => string.Join("\n", document.Sections[0].Blocks.Select(block => block switch
    {
        Paragraph paragraph => "P: " + string.Concat(paragraph.Inlines.Select(Text)),
        Heading heading => $"H{(int)heading.Level}: " + string.Concat(heading.Inlines.Select(Text)),
        TableBlock table => "T: " + table.Rows.Count + "x" + table.Rows[0].Cells.Count,
        _ => block.GetType().Name,
    }));

    private static string Text(Inline inline) => inline switch
    {
        TextRun run => run.Text,
        Hyperlink link => string.Concat(link.Inlines.Select(Text)),
        InlineImage => "[image]",
        _ => string.Empty,
    };

    private static void KeepsWhitespaceAndImages()
    {
        var read = DocumentReader.Read(new MemoryStream(Write(Sample(), DocumentFormat.FlatOpc)), DocumentFormat.FlatOpc).Document;
        var paragraph = read.Sections[0].Blocks.OfType<Paragraph>().First();
        Require(paragraph.Inlines.OfType<TextRun>().First().Text == "  two  spaces  ", "Spaces in a run survive.");
        var image = read.Sections[0].Blocks.OfType<ImageBlock>().SingleOrDefault()
            ?? read.Sections[0].Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<InlineImage>().Select(inline => inline.Image).Single();
        Require(image.Data.Span.SequenceEqual(Png), "The image bytes survive.");
    }

    private static void RejectsWhatItCannotWrite()
    {
        foreach (var options in new[]
        {
            new DocxWriteOptions { FlatOpc = true, Encryption = new DocxEncryptionOptions("secret") },
            new DocxWriteOptions { FlatOpc = true, Signature = new DocxSignatureOptions(Certificate()) },
        })
        {
            var rejected = false;
            try
            {
                Write(Sample(), DocumentFormat.Docx, options);
            }
            catch (DocumentValidationException)
            {
                rejected = true;
            }

            Require(rejected, "Flat OPC with encryption or a signature is rejected.");
        }
    }

    private static void RejectsMalformedPackages()
    {
        var part = "<pkg:part pkg:name=\"/word/document.xml\" pkg:contentType=\"application/xml\"><pkg:xmlData><x/></pkg:xmlData></pkg:part>";
        string[] bad =
        [
            "<root/>",
            "<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\">" + part + part + "</pkg:package>",
            "<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\"><pkg:part pkg:name=\"/../evil\" pkg:contentType=\"a/b\"><pkg:binaryData>AA==</pkg:binaryData></pkg:part></pkg:package>",
            "<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\"><pkg:part pkg:name=\"/a\" pkg:contentType=\"a/b\"/></pkg:package>",
            "<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\"><pkg:part pkg:name=\"/a\" pkg:contentType=\"a/b\"><pkg:binaryData>not base64!</pkg:binaryData></pkg:part></pkg:package>",
            "<!DOCTYPE x [<!ENTITY e \"e\">]><pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\"/>",
            "<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\">",
            "<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\"><pkg:part pkg:name=\"/a.xml\" pkg:contentType=\"application/xml\"><pkg:xmlData><a/><b/></pkg:xmlData></pkg:part></pkg:package>",
        ];
        foreach (var xml in bad)
        {
            var clean = false;
            try
            {
                DocumentReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(xml)), DocumentFormat.FlatOpc);
            }
            catch (DocumentValidationException)
            {
                clean = true;
            }

            Require(clean, "A malformed Flat OPC file is a validation error: " + xml);
        }

        // Damaged copies of a real file fail cleanly.
        var flat = Write(Sample(), DocumentFormat.FlatOpc);
        var random = new Random(61);
        for (var i = 0; i < 200; i++)
        {
            var bytes = (byte[])flat.Clone();
            for (var change = 0; change < 1 + random.Next(8); change++)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            try
            {
                DocumentReader.Read(new MemoryStream(bytes), DocumentFormat.FlatOpc);
            }
            catch (DocumentValidationException)
            {
            }
        }
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Flat", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static byte[] FromDocx(byte[] docx)
    {
        using var flat = new MemoryStream();
        DocxFlatOpc.FromDocx(new MemoryStream(docx), flat);
        return flat.ToArray();
    }

    private static byte[] ToDocx(byte[] flat)
    {
        using var docx = new MemoryStream();
        DocxFlatOpc.ToDocx(new MemoryStream(flat), docx);
        return docx.ToArray();
    }

    /// <summary>What the phase audit found.</summary>
    private static void KeepsAuditCases()
    {
        // A part name with a drive is refused, as the package path rules refuse it in a ZIP.
        var drive = Encoding.UTF8.GetBytes("<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\"><pkg:part pkg:name=\"/C:/Users/Public/x.txt\" pkg:contentType=\"text/plain\"><pkg:binaryData>QUJD</pkg:binaryData></pkg:part></pkg:package>");
        try
        {
            ToDocx(drive);
            Require(false, "A Flat OPC part name with a colon is refused.");
        }
        catch (DocumentValidationException)
        {
        }

        // Namespaces declared on pkg:package or pkg:xmlData (as XSLT writes them) keep their prefixes in the part.
        var flat = FromDocx(Write(Sample(), DocumentFormat.Docx));
        var xml = XDocument.Parse(Encoding.UTF8.GetString(flat), LoadOptions.PreserveWhitespace);
        var documentPart = xml.Root!.Elements(Pkg + "part").Single(part => (string?)part.Attribute(Pkg + "name") == "/word/document.xml");
        var root = documentPart.Element(Pkg + "xmlData")!.Elements().Single();
        foreach (var declaration in root.Attributes().Where(attribute => attribute.IsNamespaceDeclaration).ToList())
        {
            declaration.Remove();
            xml.Root.Add(new XAttribute(declaration.Name, declaration.Value));
        }

        root.SetAttributeValue(XNamespace.Get("http://schemas.openxmlformats.org/markup-compatibility/2006") + "Ignorable", "w14");
        xml.Root.SetAttributeValue(XNamespace.Xmlns + "mc", "http://schemas.openxmlformats.org/markup-compatibility/2006");
        xml.Root.SetAttributeValue(XNamespace.Xmlns + "w14", "http://schemas.microsoft.com/office/word/2010/wordml");
        var moved = ToDocx(Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting)));
        var part = Encoding.UTF8.GetString(Parts(moved)["word/document.xml"]);
        Require(part.Contains("<w:document", StringComparison.Ordinal) && part.Contains("xmlns:w14=", StringComparison.Ordinal) && part.Contains("mc:Ignorable=\"w14\"", StringComparison.Ordinal),
            "Declarations above the part root keep their prefixes: " + part[..Math.Min(400, part.Length)]);

        // A lone carriage return in text (a character reference in the part) survives the trip.
        var withCr = Repack(Parts(Write(Sample(), DocumentFormat.Docx)), "word/document.xml", text => text.Replace("two", "t&#xD;o", StringComparison.Ordinal));
        var crText = XDocument.Load(new MemoryStream(Parts(ToDocx(FromDocx(withCr)))["word/document.xml"]), LoadOptions.PreserveWhitespace).Descendants().Where(element => element.Name.LocalName == "t").Select(element => element.Value).FirstOrDefault(text => text.Contains("o", StringComparison.Ordinal) && text.Contains("t", StringComparison.Ordinal) && !text.Contains("Title", StringComparison.Ordinal)) ?? string.Empty;
        Require(crText.Contains("t\ro", StringComparison.Ordinal), "A carriage return in a part is kept: " + System.Text.Json.JsonSerializer.Serialize(crText));

        // UTF-16 with a byte order mark is recognised.
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(Encoding.UTF8.GetString(flat).Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.OrdinalIgnoreCase))).ToArray();
        Require(DocumentReader.Read(new MemoryStream(utf16), DocumentFormat.FlatOpc).Document.Sections[0].Blocks.Count == 4, "A UTF-16 Flat OPC file reads.");

        // A signed package loses its signature in Flat OPC (it covers bytes Flat OPC does not keep), not its content.
        var signed = Write(Sample(), DocumentFormat.Docx, new DocxWriteOptions { Signature = new DocxSignatureOptions(Certificate()) });
        var restored = ToDocx(FromDocx(signed));
        Require(DocxSignatureReader.Read(restored).Count == 0 && !Parts(restored).Keys.Any(name => name.StartsWith("_xmlsignatures", StringComparison.Ordinal))
            && new DocumentValidator().Validate(new MemoryStream(restored)).IsValid, "Signature parts and their origin are left out.");

        // Duplicate content type entries are taken as the reader takes them.
        var duplicate = Repack(Parts(Write(Sample(), DocumentFormat.Docx)), "[Content_Types].xml",
            types => types.Replace("<Default Extension=\"png\"", "<Default Extension=\"PNG\" ContentType=\"image/png\"/><Default Extension=\"png\"", StringComparison.Ordinal));
        Require(Encoding.UTF8.GetString(Parts(duplicate)["[Content_Types].xml"]).Contains("\"PNG\"", StringComparison.Ordinal) && FromDocx(duplicate).Length > 0,
            "Duplicate content type entries do not stop the conversion.");
    }

    /// <summary>The package again with one XML part changed as text.</summary>
    private static byte[] Repack(Dictionary<string, byte[]> parts, string changed, Func<string, string> change)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in parts)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(name == changed ? Encoding.UTF8.GetBytes(change(Encoding.UTF8.GetString(data))) : data);
            }
        }

        return output.ToArray();
    }
}
