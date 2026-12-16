<p align="center"><img src="https://raw.githubusercontent.com/m-rehder/Reglet/main/docs/logo/reglet-128.png" width="96" alt="Reglet logo"></p>

<h1 align="center">Reglet</h1>

<p align="center"><b>Create, read, convert and validate Word, Excel, LibreOffice, PDF, HTML, Markdown and RTF files, read Word 97–2003 files, lay out HTML as PDF with CSS, render pages as images and fill PDF forms in .NET — with no dependencies.</b></p>

Reglet builds documents from one format-neutral model and writes them as **DOCX** (Word), **ODT** (LibreOffice),
**PDF**, **HTML**, **Markdown**, plain text and **RTF**. It reads the same formats back, so it also converts between them. Beside documents it writes
and reads **workbooks** for Excel (XLSX) and LibreOffice Calc (ODS), and it **validates** DOCX, XLSX, ODT, ODS and PDF
files against their standards. Optional packages lay out **HTML with CSS** as a browser prints it (`Reglet.Css`),
draw PDF pages and documents as **PNG images** and write **XPS** (`Reglet.Imaging`). It
needs nothing but the .NET base class library: no Office installation, no LibreOffice, no browser, no native
libraries.

**Guides with examples:** [m-rehder.github.io/Reglet](https://m-rehder.github.io/Reglet/) — HTML to PDF, Word, conversion to PDF, PDF forms, PDF/UA and Excel.

*A reglet is the strip of wood a printer puts between paragraphs of metal type.*

## Install

```
dotnet add package Reglet
```

Reglet targets .NET 10 and runs on Windows, macOS and Linux (also with Native AOT; WebAssembly is supported for
demos). The packages `Reglet.Core`, `Reglet.Docx`, `Reglet.Odt`, `Reglet.Pdf`, `Reglet.Html`, `Reglet.Fonts` and
the optional `Reglet.Hyphenation` can be used on their own. Excel workbooks come with `dotnet add package
Reglet.Xlsx`, LibreOffice workbooks with `dotnet add package Reglet.Ods`, HTML to PDF with a CSS layout with `dotnet add
package Reglet.Css`, page images and XPS with `dotnet add package Reglet.Imaging`, a validator for DOCX, XLSX, ODF and PDF files
with `dotnet add package Reglet.Validation`, and an MCP server for AI agents with `dotnet tool install -g Reglet.Mcp`.

## Quick start

```csharp
using Reglet;

var document = PortableDocument.Create()
    .Metadata(title: "Monthly report", author: "Example Ltd")
    .Heading("March 2026")
    .Paragraph(p => p.Text("Status: ").Bold("on track"))
    .BulletList("Layout finished", "Proofs sent", "Printing next week")
    .Table(t => t.Header("Metric", "Value").Row("Pages", "40").Row("Pictures", "12"))
    .Build();

await DocumentWriter.WriteAsync(document, "report.docx");
await DocumentWriter.WriteAsync(document, "report.odt");
await DocumentWriter.WriteAsync(document, "report.pdf");

// Read any supported file and save it in another format.
var read = DocumentReader.Read("report.docx");
await DocumentWriter.WriteAsync(read.Document, "report.html");
```

Workbooks and validation come in their own packages, and AI agents can use all of it through the MCP server
(`dotnet tool install -g Reglet.Mcp`, then for example `claude mcp add reglet -- reglet-mcp --root ~/Documents`).

Workbooks and validation in code:

```csharp
// dotnet add package Reglet.Xlsx
var workbook = new Workbook();
var sheet = workbook.AddWorksheet("Quotation");
sheet.Cell("A1").Value = "Monitor arm";
sheet.Cell("B1").Value = 4;
sheet.Cell("C1").Value = 89.90;
sheet.Cell("D1").Formula = "B1*C1";
sheet.Cell("D1").Style = new CellStyle { NumberFormat = "#,##0.00", Font = new CellFont { Bold = true } };
await using (var file = File.Create("quotation.xlsx"))
{
    await new XlsxWorkbookWriter().WriteAsync(workbook, file);
}

// dotnet add package Reglet.Ods: the same workbook for LibreOffice Calc
await using (var file = File.Create("quotation.ods"))
{
    await new OdsWorkbookWriter().WriteAsync(workbook, file);
}

// dotnet add package Reglet.Validation
using var input = File.OpenRead("report.docx");
var report = new DocumentValidator().Validate(input);
foreach (var issue in report.Issues)
{
    Console.WriteLine(issue); // Error word/document.xml:12: The element ... is not allowed here
}
```

Every writer returns the list of things a format could not show (for example a chart in HTML), so nothing is lost
silently.

## What it can do

| Area | Features |
| --- | --- |
| Text | Character and paragraph formatting, named styles, lists, links and bookmarks, right-to-left scripts, hyphenation |
| Layout | Page sizes and margins, sections, headers and footers, columns, footnotes and endnotes, table of contents, fields |
| Tables | Column widths (absolute, in percent of the table, fixed past the margin, or by content), widths up to 600 %, merged cells, shading, borders or none, cell padding per axis, table indent, rows kept on one page, repeating header rows, nested tables |
| Graphics | Pictures (PNG, JPEG, SVG; BMP, GIF and TIFF read as PNG, EMF and WMF as SVG; in the flow, floating or in a line of text), shapes and text boxes (floating, anchored to the page, margin or paragraph), positioned areas with text and shapes at fixed places in the flow, editable charts, barcodes and QR codes, flow diagrams, formulas |
| Collaboration | Comments with replies, tracked changes |
| Automation | Find and replace, templates with placeholders and repeating rows, mail merge from CSV, JSON, XML or Excel |
| PDF | Embedded fonts with an East Asian font and fallback fonts for characters the named font lacks, PDF/A, a PDF/UA claim on request, encryption, digital signatures (incl. PAdES), form fields (written, and existing forms read, filled and flattened with `PdfForm`), watermarks, merge and split, text extraction, structure recovery (PDF to DOCX), pages drawn at fixed coordinates with text measurement (`PdfCanvas`), inspection of fonts and images for tests, pages drawn as PNG images with their text, images, shadings, patterns and transparency, and any document's pages as the PDF lays them out (`Reglet.Imaging`) |
| Page images | PDF pages, of any PDF, and documents as PNG images with Reglet's own renderer: paths, text in embedded or installed fonts, images (JPEG, JPEG 2000, JBIG2, CCITT fax), shadings, patterns, transparency, form fields and annotations (`PdfRasterizer`, `DocumentRasterizer`, `Reglet.Imaging`, ADR-0053) |
| XPS | Any document written as XPS with the PDF's page layout: vector paths, searchable text in embedded TrueType fonts, images, links, bookmarks and the outline (`XpsDocumentWriter`, `Reglet.Imaging`, ADR-0053) |
| HTML to PDF | HTML laid out with CSS as a browser prints it, not mapped to the document model: blocks and inline text with margins that collapse, padding, borders, backgrounds and rounded corners, text alignment and justification, line height, decorations, lists, images from `data:` URIs, `@page` size and margins, page breaks with orphans, widows and `break-inside: avoid`; tables with spans, automatic and fixed column widths, separated or collapsed borders and the header repeated on every page; floats with text around them, `clear`, `inline-block`; flexbox (`flex-grow`, `flex-shrink`, `flex-basis`, `justify-content`, `align-items` with baselines, `gap`, auto margins, rows and columns, `flex-wrap` with `align-content`, `order`, breaking across pages); relative, absolute and fixed positioning with `z-index`, `overflow` clipping; `@page` margin boxes with page numbers and running headers (`string-set`, `string()`), `:first`, `:left`, `:right` and named pages, each with its own size and margins; a tagged PDF (headings, paragraphs, lists, tables, figures, links), PDF/UA on request (`HtmlPdfWriter`, `Reglet.Css`, ADR-0053) |
| DOC | Word 97–2003 files read into the same model: formatting, styles, lists, tables with merged and nested cells, pictures, fields, notes, comments, tracked changes, headers, footers and sections; encrypted and Word 95 files are refused; not written (`Reglet.Doc`, ADR-0053) |
| HTML | Simple editable HTML in and out (`<style>` rules by type, class and id applied; margins as paragraph spacing, `table-layout: fixed`, absolute table widths; `HtmlDocumentReader.ToXhtml` turns HTML 4 into XHTML; form controls as fillable form fields; tables read as a browser shows them, with percent column widths; page number fields read from `<span data-field="page">`); a page-faithful preview with the PDF's layout and embedded fonts, as a page or a fragment for a host page |
| Markdown and text | Markdown in and out: CommonMark (651 of the 652 spec examples) with GitHub tables, strikethrough, task lists and autolinks; read the way HTML is read, written with emphasis, links, lists, code blocks, quotes, pipe tables and images as `data:` URIs. Plain text as Word reads and saves it: a line per paragraph, list markers, tab-separated cells (`Reglet.Markdown`, ADR-0053) |
| RTF | Rich Text Format written from and read into the same model: formatting, styles, lists, tables with merged and nested cells, pictures, links, fields, footnotes, comments, tracked changes, headers, footers and sections; checked with Word, LibreOffice and TextEdit; RTF from LibreOffice, TextEdit, WordPad-style lists and Word-style tables is read (`Reglet.Rtf`, ADR-0053) |
| Word XML | Flat OPC (Word's "Word XML Document", `.xml`): read and written like DOCX, or converted to and from DOCX part by part (`DocxFlatOpc`) |
| Security | Encrypted DOCX and ODT, signed DOCX and ODT, limits against malicious input |
| Validation | `DocumentValidator` checks DOCX, XLSX, ODT/ODS and PDF files for what Word, Excel, LibreOffice and PDF readers reject: package structure, content types and relationships, the ECMA-376 schemas with Office's markup compatibility, ODF mimetype, manifest and the ODF 1.3/1.4 RELAX NG schemas, PDF cross-references, page tree, content streams and fonts; findings with part and line (`Reglet.Validation`) |
| AI agents | An MCP server (`reglet-mcp`, package `Reglet.Mcp`) gives agents ten tools: create documents from Markdown (DOCX, ODT, PDF, HTML, Markdown, text, RTF), convert (also to XPS), read, fill templates, validate, create and read workbooks (XLSX or ODS), merge and split PDFs, draw a PDF page as an image; files only inside the directories it is given |
| Workbooks | Excel (XLSX) workbooks written and read (`Reglet.Xlsx`): sheets, text, numbers, dates, rich text, formulas recalculated on open, number formats, fonts, fills, borders, alignment, merged cells, column widths and row heights, images, page setup with fit to page, print area and repeated rows; values formatted as Excel shows them. The same workbook as ODS for LibreOffice Calc (`Reglet.Ods`: written and read with values, rich text, formulas, number formats, styles, merged cells, geometry, images and page setup) |

The exact state of every feature per format is in the [feature matrix](https://github.com/m-rehder/Reglet/blob/main/docs/feature-matrix.md).

## Examples

The [example gallery](https://github.com/m-rehder/Reglet/blob/main/docs/examples.md) has forty-seven runnable programs — from "Hello World" to a complete invoice, a
report, a business letter and a calculation workbook:

```
dotnet run --project examples/Gallery -- --list
dotnet run --project examples/Gallery -- --out ./out
```

## Documentation

- [Example gallery](https://github.com/m-rehder/Reglet/blob/main/docs/examples.md) — what each example shows and where its code is.
- [Guide](https://github.com/m-rehder/Reglet/blob/main/docs/guide.md) — writer options per format, templates, workbooks and validation in detail.
- [API reference](https://github.com/m-rehder/Reglet/blob/main/docs/api-reference.md) — every public type and member on one line each, generated; made for
  search and for coding agents.
- [Feature matrix](https://github.com/m-rehder/Reglet/blob/main/docs/feature-matrix.md) — what each format supports, known limits.
- [Fields](https://github.com/m-rehder/Reglet/blob/main/docs/fields.md), [units](https://github.com/m-rehder/Reglet/blob/main/docs/units.md), [hardening](https://github.com/m-rehder/Reglet/blob/main/docs/hardening.md), [performance](https://github.com/m-rehder/Reglet/blob/main/docs/performance.md),
  [Native AOT and trimming](https://github.com/m-rehder/Reglet/blob/main/docs/aot-trimming.md).
- [Architecture decisions](https://github.com/m-rehder/Reglet/blob/main/docs/decisions/README.md) — why things are the way they are.

## What Reglet is not

- Not a pixel-perfect Word or LibreOffice layout engine: the content is the same in every format, line and page breaks
  can differ with fonts and programs.
- Reading keeps the content and its formatting, not every detail of a foreign file; what cannot be mapped is reported.
- No OCR: a scanned PDF has no text to recover.

## Building and contributing

```
dotnet build Reglet.sln
dotnet run --project tests/Reglet.CompatibilityTests
build/run-examples.sh
```

See [CONTRIBUTING.md](https://github.com/m-rehder/Reglet/blob/main/CONTRIBUTING.md) and [docs/build.md](https://github.com/m-rehder/Reglet/blob/main/docs/build.md); security issues go the way described in
[SECURITY.md](https://github.com/m-rehder/Reglet/blob/main/SECURITY.md).

## Using Reglet?

Tell us what you build with it in [Who uses Reglet?](https://github.com/m-rehder/Reglet/discussions/1): a line with
the project and what Reglet does there helps decide what comes next.

## Support

Reglet is free and stays free. If it saves you time, you can [buy me a coffee on Ko-fi](https://ko-fi.com/mrehder).

## License

Reglet is licensed under the [MIT License](https://github.com/m-rehder/Reglet/blob/main/LICENSE). It contains data from the Unicode Character Database and Adobe's
font metrics for the PDF standard fonts; see [THIRD-PARTY-NOTICES.md](https://github.com/m-rehder/Reglet/blob/main/THIRD-PARTY-NOTICES.md). The shipped packages
have no dependencies (see [ZERO-DEPENDENCY.md](https://github.com/m-rehder/Reglet/blob/main/ZERO-DEPENDENCY.md)).
