using System.Xml;

namespace Reglet;

/// <summary>
/// writes <c>settings.xml</c> with only interoperable, required
/// settings.
/// </summary>
internal static class OdtSettingsWriter
{
    public static void Write(OdtPackageWriter package, PortableDocument document)
    {
        package.AddXmlPart("settings.xml", WriteSettings);
    }

    private static void WriteSettings(XmlWriter writer)
    {
        writer.WriteStartElement("office", "document-settings", OdtNamespaces.Office);
        writer.WriteAttributeString("office", "version", OdtNamespaces.Office, "1.3");
        // LibreOffice reads a set's name ("ooo:configuration-settings") as a qualified name: without the ooo prefix
        // declared it ignores the whole set.
        writer.WriteAttributeString("xmlns", "ooo", null, "http://openoffice.org/2004/office");

        writer.WriteStartElement("office", "settings", OdtNamespaces.Office);

        writer.WriteStartElement("config", "config-item-set", OdtNamespaces.Config);
        writer.WriteAttributeString("config", "name", OdtNamespaces.Config, "ooo:view-settings");
        WriteConfigItem(writer, "ViewAreaTop", "long", "0");
        WriteConfigItem(writer, "ViewAreaLeft", "long", "0");
        WriteConfigItem(writer, "ZoomValue", "int", "100");
        writer.WriteEndElement();

        // Word's layout, as LibreOffice writes it for a document from Word. With the set present LibreOffice takes a
        // missing item at its old default, so the line-height items are stated too: a list number in its paragraph
        // mark's formatting (loext:marker-style-name, OdtContentWriter); a line's height with the font's external
        // leading; proportional line spacing as now (not as in OpenOffice 1); a list paragraph's own first-line
        // indent places its number (a hanging indent restated by ListIndents).
        writer.WriteStartElement("config", "config-item-set", OdtNamespaces.Config);
        writer.WriteAttributeString("config", "name", OdtNamespaces.Config, "ooo:configuration-settings");
        WriteConfigItem(writer, "ApplyParagraphMarkFormatToNumbering", "boolean", "true");
        WriteConfigItem(writer, "AddExternalLeading", "boolean", "true");
        WriteConfigItem(writer, "UseFormerLineSpacing", "boolean", "false");
        WriteConfigItem(writer, "IgnoreFirstLineIndentInNumbering", "boolean", "false");
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteConfigItem(XmlWriter writer, string name, string type, string value)
    {
        writer.WriteStartElement("config", "config-item", OdtNamespaces.Config);
        writer.WriteAttributeString("config", "name", OdtNamespaces.Config, name);
        writer.WriteAttributeString("config", "type", OdtNamespaces.Config, type);
        writer.WriteString(value);
        writer.WriteEndElement();
    }
}
