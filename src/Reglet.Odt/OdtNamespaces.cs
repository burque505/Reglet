namespace Reglet;

/// <summary>Fixed XML namespaces and media types of the ODF package (ODF 1.3).</summary>
internal static class OdtNamespaces
{
    public const string MimeType = "application/vnd.oasis.opendocument.text";

    public const string Manifest = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";
    public const string Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    public const string Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    public const string Table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    public const string Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
    public const string Fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";
    public const string Form = "urn:oasis:names:tc:opendocument:xmlns:form:1.0";
    public const string Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    public const string Svg = "urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0";
    public const string XLink = "http://www.w3.org/1999/xlink";
    public const string Meta = "urn:oasis:names:tc:opendocument:xmlns:meta:1.0";
    public const string DublinCore = "http://purl.org/dc/elements/1.1/";
    public const string Config = "urn:oasis:names:tc:opendocument:xmlns:config:1.0";
    public const string LibreOfficeExtension = "urn:org:documentfoundation:names:experimental:office:xmlns:loext:1.0";
    public const string Number = "urn:oasis:names:tc:opendocument:xmlns:datastyle:1.0";

    /// <summary>
    /// Reglet's own attributes, for values ODF has no place for but the reader reads back (the table's border and cell
    /// padding). Foreign attributes keep a document an extended conforming one; other programs ignore them.
    /// </summary>
    public const string Reglet = "urn:reglet:xmlns:odf:1.0";

    public const string XmlContentType = "text/xml";
    public const string PngContentType = "image/png";
    public const string JpegContentType = "image/jpeg";
    public const string SvgContentType = "image/svg+xml";
}
