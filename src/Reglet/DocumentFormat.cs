namespace Reglet;

/// <summary>Output format of a document.</summary>
public enum DocumentFormat
{
    /// <summary>WordprocessingML according to ECMA-376 (<c>.docx</c>).</summary>
    Docx,

    /// <summary>OpenDocument Text according to ODF 1.3 (<c>.odt</c>).</summary>
    Odt,

    /// <summary>Portable Document Format according to ISO 32000-1 (<c>.pdf</c>).</summary>
    Pdf,

    /// <summary>HTML (a subset, ADR-0032).</summary>
    Html,

    /// <summary>Markdown: CommonMark with the GitHub tables, strikethrough, task list and autolink extensions (<c>.md</c>, ADR-0053).</summary>
    Markdown,

    /// <summary>Plain text, a line per paragraph (<c>.txt</c>, ADR-0053).</summary>
    Text,

    /// <summary>Flat OPC: a DOCX package as one XML file, Word's "Word XML Document" (<c>.xml</c>, ADR-0053).</summary>
    FlatOpc,

    /// <summary>Rich Text Format 1.9 (<c>.rtf</c>, ADR-0053), read and written.</summary>
    Rtf,

    /// <summary>Word 97–2003 binary documents (<c>.doc</c>, ADR-0053 phase 9), read only.</summary>
    Doc,
}
