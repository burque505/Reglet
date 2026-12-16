# Reglet – Release notes

## Unreleased

### HTML to PDF: line breaks, clipping and page breaks

- A `<br>` directly in a flex container belongs to the text around it: `A<br>B` is one item on two lines, not items side
  by side.
- Content clipped away by `overflow` below a box's height no longer adds empty pages.
- Forced page breaks apply inside flex items: the item breaks there beside its neighbours, and what follows the
  container comes after it. `break-before` on a container's first item and `break-after` on its last are the
  container's, also through nested containers. Not applied, as before, inside table cells, floats and inline-blocks, and
  inside the items of a wrapping column.
- More than three flex containers nested on a page break: what follows them no longer stands on an earlier page.

## 1.16.0

### Flexbox in HTML to PDF

`HtmlPdfWriter` lays out `display: flex` and `inline-flex` as css-flexbox-1 says instead of as blocks: items along
a row or a column, sized with `flex-grow`, `flex-shrink` and `flex-basis` (and the `flex` shorthand),
placed with `justify-content`, `align-items`, `align-self`, `gap` and auto margins, stretched to the line, and kept
at their content's minimum width. Text directly in a container is an item of its own, and list items keep their
markers. An item that is itself a flex container lays out in the height it is stretched to, so a card's foot with
`margin-top: auto` sits at the bottom. `flex-wrap` (also `wrap-reverse`) puts the items on several lines in rows and
columns, shared out by `align-content`; `order` moves boxes while the reading order (tagged PDF) and the drawing order
stay the document's; `align-items: baseline` sets items on one baseline. A line that crosses a page break moves to the
next page whole when it fits there, else breaks inside its items, and a column breaks between and inside its items as
blocks do; `break-before` and `break-after` between items start new pages (ADR-0053 phase 14, steps 14a to 14c). A link laid out as a block (`<a
style="display: block">`, or an `<a>` as a flex item) now keeps its link.

### List labels and legal numbering

`NumberingLevel.Label` keeps a level's marker text: for a numbered level a pattern in which `%1` to `%9` stand for the
numbers of levels 1 to 9 (`"ARTICLE %1."`, `"Section %1.%2"`, `"(%3)"`), for a bullet level the bullet character.
`NumberingLevel.LegalNumbering` is Word's legal numbering (`w:isLgl`: the numbers of the levels above in Arabic,
"Section 1.01" under "ARTICLE I"), `ListNumberFormat.DecimalZero` gives 01, 02, 10. Null keeps `"%N."` and the
writer's bullets, so ordinary numbering reads and writes as before. DOCX (`w:lvlText`, `w:isLgl`, `decimalZero`) and
RTF (`\leveltext`, `\levellegal`, `\levelnfc22`) keep everything; ODT keeps the text around the numbers, the levels
shown and the bullet (ODF has no legal numbering). The PDF, RTF and plain text draw the labels, also in table cells.
Bullets Word draws from Symbol or Wingdings private-use characters become the Unicode characters they show. A level
text is cut to 255 characters when read.

### List indents as Word lays them out

`NumberingLevel.LeftIndent` and `FirstLineIndent` keep a level's own indents (DOCX `w:ind`, RTF `\listlevel \li\fi`,
ODT list-level margins); null means 0.5 inch per level with a 0.25 inch hanging indent. **Changed:** the paragraphs of
a `ListItem` state their indents against the level's: a paragraph's `LeftIndent` adds to the level's and a first-line
indent replaces the level's, in the DOCX, RTF, ODT and PDF writers alike. Up to 1.15 the DOCX writer took a numbered
paragraph's own left indent as its whole indent (further paragraphs of the item already added the level's). Also: a
list that names a list style (`w:numStyleLink`) takes that style's levels, Word 6 legacy numbering (`w:legacy`) keeps
what follows the number, `ParagraphStyle.MarkBold` makes the number bold as Word's paragraph mark does, an item that
only holds nested lists has no number of its own (DOCX, RTF, PDF), and an item goes to the list of its own level when a
list starts at a deeper level.

### Tables of contents

`TableOfContents.Entries` holds the entries a document showed: the DOCX reader reads a TOC field over several
paragraphs (also with many unfinished fields, in one pass), the RTF reader one written so, the ODT reader
`text:table-of-content`. DOCX and RTF write the entries as the field's result, so a copy shows
the entries and page numbers the source showed until the field is updated. `PageRefField.Result` keeps a cached page
number through DOCX, RTF and ODT. `Section.PageNumberFormat` (DOCX `w:pgNumType`, RTF `\pgnlcrm` and kin) numbers
pages i, ii, iii and the like, also in the PDF.

### Import and conversion fixes

- RTF: the style sheet's paragraph styles are kept as named styles, and paragraphs state only what differs from their
  style; a heading keeps the style it names. Character styles are written to the style sheet and referred to with `\cs`.
- `DocumentDefaults.AddParagraphSpacing`: whether the space after a paragraph and the space before the next add up
  (DOCX `w:doNotUseHTMLParagraphAutoSpacing`, RTF `\htmautsp`); false is the larger of the two, as Word lays out a
  document without the setting.
- ODT: LibreOffice's names for Word's built-in styles ("Text body", "Quotations", "Contents 1") become Word's styles
  in DOCX; a Word document's own style of such a name keeps its id. A tenth list level no longer replaces the first.
- `DateField.Format` keeps the date picture (DOCX `\@`, ODT date styles); bookmark references keep their number format.
- DOCX: no empty `w:tabs`; an empty tab list clears the stops of the paragraph's style.
- Flat OPC to DOCX gives the zip entries the fixed time, so the same file always gives the same bytes.
- PDF: text after letter-spacing (CSS) or character spacing (Word), horizontal scaling or synthetic bold is no longer
  spaced, scaled or only stroked as well; these are text state the PDF keeps past the text object, and are now reset.

## 1.15.0

### PDF/UA

`PdfWriteOptions.PdfUA = true` claims PDF/UA-1 in the XMP metadata (`pdfuaid:part`; with PDF/A also the extension
schema PDF/A asks for). PDF/UA wants every font embedded: give the fonts in `PdfWriteOptions.FontCollection` (or
`Fonts`, empty key for the default font). Text in a standard font (Helvetica, Times, Courier), which cannot be embedded,
is still written, but the file then does not claim PDF/UA and says so in a warning. A missing title or language and
images without alternative text are reported. It works for the document writer, `PdfCanvas` and `HtmlPdfWriter`
(`HtmlPdfOptions.Pdf`). A metadata edit with `PdfRewriter` keeps the claim; merged or extracted pages drop it,
because they lose the structure tree. With `HtmlPdfWriter` register the fonts under the CSS family names
(`Times New Roman` for the default style sheet).

### Running headers in HTML to PDF

`HtmlPdfWriter` sets running headers and footers as CSS Generated Content for Paged Media says: `string-set` on an
element assigns a named string (strings, `content()` for the element's text, `attr()`, several names separated by
commas, on block, inline and row elements; a value is cut at 1,000 characters), and `string(name)` in the `content` of a
margin box shows it. `content(before)`, `content(after)` and assignments on row groups are reported and left out. The keywords
`first` (default), `start`, `last` and `first-except` choose among the assignments on a page; a page without one shows
the last value before it.

```css
h1 { string-set: chapter content() }
@page { @top-center { content: string(chapter) } @bottom-right { content: counter(page) } }
```

### Page size and margins per page in HTML to PDF

An `@page` rule with a selector now gives its pages their own `size` and margins: `@page :first`, `:left`, `:right`
and named pages (`@page wide { size: A4 landscape }` with `page: wide` on an element), by specificity and then in
document order. Each page holds the height of its own page area, so a first page with a taller top margin holds less;
mirrored margins for binding move the flow to each page's left margin. A named page of another width, such as a
landscape page for a wide table, lays its content out in its own width; the boxes around it continue on both sides as
over a page break. Other pages whose area is wider or narrower (a `:left` page narrower than a `:right` one) keep the
width of the page their content starts on, with a warning.

```css
@page wide { size: A4 landscape }
.wide-table { page: wide }
@page :right { margin: 20mm 15mm 20mm 25mm }
@page :left { margin: 20mm 25mm 20mm 15mm }
```

### Fixes

- PDF/A (and now PDF/UA) with fonts only for named families no longer fails at every page start: the footnote font is
  looked up only when there are footnotes.
- `HtmlPdfWriter` takes the first `<title>` in tree order as the document title, also one the parser put into the
  body (a document without `<head>`), and no longer one inside SVG, MathML or a template; `HtmlDocumentReader` skips those too.

## 1.14.0

### Markdown and plain text

Reglet reads and writes Markdown and plain text, as a new package `Reglet.Markdown` that the facade includes
(ADR-0053, the first phase of the conversion engine). Convert in either direction with the file extension:

```csharp
var read = DocumentReader.Read("README.md");
await DocumentWriter.WriteAsync(read.Document, "README.pdf");

await DocumentWriter.WriteAsync(DocumentReader.Read("report.docx").Document, "report.md");
```

- **Reading** follows CommonMark 0.31.2 (651 of the 652 examples of the spec pass) with GitHub's tables,
  strikethrough, task lists and autolinks. A thematic break (`---`) is a page break, a block quote an indented
  paragraph, a code block a paragraph in a monospaced font. Images are read from `data:` URIs only; nothing is fetched.
- **Writing** gives headings, bold, italic, strikethrough, code, links, nested and task lists, code blocks, block
  quotes, pipe tables, images as `data:` URIs and footnotes; what Markdown cannot hold (headers, footers, merged cells)
  is reported.
- **Plain text** (`.txt`) as Word reads and saves it: a line per paragraph, a form feed for a page break, list markers
  and tab-separated table cells.
- The MCP server's `create_document` now reads full Markdown (block quotes, code blocks, links, task lists) and also
  writes `.md` and `.txt`; `convert_document` and `read_document` take `.md` and `.txt`.

### Word XML (Flat OPC)

Word's "Word XML Document" (`.xml`), a DOCX package as one XML file, is read and written like DOCX
(`DocumentFormat.FlatOpc`, `DocxWriteOptions.FlatOpc`). `DocxFlatOpc.ToDocx` and `FromDocx` convert between the two part
by part, without changing anything.

### BMP, GIF and TIFF pictures

Pictures in BMP, GIF and TIFF are read as PNG, so every writer takes them: in DOCX, ODT, HTML and Markdown sources,
and with `ImageConversion.ToPng(bytes)` for your own files. A GIF gives its first frame, a TIFF its first page.

### RTF

Documents are written as RTF, with a new package `Reglet.Rtf` that the facade includes (ADR-0053 phase 4):

```csharp
await DocumentWriter.WriteAsync(DocumentReader.Read("report.docx").Document, "report.rtf");
```

Formatting, styles, lists, tables with merged and nested cells, pictures, links, fields, footnotes, comments, tracked
changes, headers, footers and sections come through; LibreOffice and TextEdit read them. What RTF has no form for here
(charts, equations, shapes, form fields) is reported.

RTF files are read as well (ADR-0053 phase 5):
`DocumentReader.Read("letter.rtf")`. Text in any Windows code page or Unicode, formatting, headings, lists, tables with
merged and nested cells, PNG and JPEG pictures, links, fields, bookmarks, footnotes, comments, tracked changes,
headers, footers, sections and document properties come into the model; WMF and EMF pictures, shapes and text boxes
are reported.

The plain text writer now numbers list items in the format and from the start of their level (`a.`, `II.`, `5.`), and
continues a list of the same numbering, as Word saves plain text; it numbered every list `1.`, `2.` before.

### PDF pages as images

A new package `Reglet.Imaging` draws PDF pages as PNG images with Reglet's own renderer, any PDF, not only Reglet's,
and the pages of any document as Reglet lays it out as PDF (ADR-0053 phase 7):

```csharp
var image = PdfRasterizer.RenderPage(File.OpenRead("report.pdf"), 1, new PdfRasterOptions { Resolution = 150 });
File.WriteAllBytes("page-1.png", image.Png);

var document = DocumentReader.Read("letter.docx").Document;
var pages = await DocumentRasterizer.RenderPagesAsync(document, new PdfRasterOptions { Resolution = 150 });
```

- Shapes: filled and stroked paths with anti-aliasing, both fill rules, caps, joins, dashes and hairlines, clipping,
  form XObjects, annotation appearances (form fields, stamps), grey, RGB, CMYK, ICC-based and indexed colours, constant
  opacity, the crop box and `/Rotate`.
- Text in embedded TrueType, CFF, Type 1 and Type 3 fonts, simple and composite, with the text state, all rendering
  modes (text as a clip too) and vertical writing. Fonts the PDF names but does not embed, as Helvetica, Times and
  Courier in Reglet's own PDFs, are drawn with an installed font of the same family or class, stretched to the PDF's
  widths: `PdfRasterOptions.FontCollection`, by default the system's fonts (read once); `FontCollection.Empty` leaves
  such text out with a warning.
- Lab, CalRGB and CalGray colours converted as poppler converts them (Lab was drawn grey before).
- Tiling patterns laid out as poppler lays them out: scaled and turned tiles were blurred or out of phase before.
  Filled rectangles on the page now sit on whole pixels, as poppler's stroke adjustment puts them.
- Images (JPEG, JPEG 2000, JBIG2 and CCITT fax decoded) with their masks, shadings of all seven types, tiling patterns, spot colours
  through their tint transforms, blend modes, soft masks and transparency groups (knockout groups too), composed as poppler draws them.
- Documents (DOCX, ODT, HTML, RTF, Markdown or built in code) through `DocumentRasterizer`: laid out by the PDF writer,
  then drawn; the writer's warnings come with the pages.
- A page has a work limit (about two and a half seconds), so a crafted file cannot keep it busy.
- The MCP server has a tool for it: `render_page`, for a PDF or any document it reads.

### XPS

Documents are written as XPS, laid out as their PDF (`Reglet.Imaging`, ADR-0053 phase 8):

```csharp
using var output = File.Create("letter.xps");
var result = await new XpsDocumentWriter().WriteAsync(DocumentReader.Read("letter.docx").Document, output);
```

- Paths, strokes, clips and images are XPS elements; text is searchable `Glyphs` in TrueType fonts: the PDF's embedded
  fonts, or for the standard fonts an installed font, subset to the glyphs shown and stretched to the PDF's widths.
- Links, bookmarks, the outline and the document properties come along.
- What XPS cannot draw (shadings, patterns, soft masks, transparency groups) is an image at 192 dpi in its place; blend
  modes are reported.
- The MCP server's `convert_document` writes `.xps`.

### HTML to PDF with a CSS layout

HTML is laid out with CSS as a browser prints it, by a new package `Reglet.Css` (ADR-0053 phase 10, first step), not
mapped to the document model as `DocumentReader` does:

```csharp
var result = await new HtmlPdfWriter().WriteAsync(File.ReadAllText("note.html"), File.Create("note.pdf"));
```

- Blocks and inline text with margins that collapse, padding, borders, backgrounds and rounded corners; text with its
  font, size, weight, colour, line height, alignment and justification, decorations and inline backgrounds; lists;
  images from `data:` URIs; links.
- Pages from `@page` (size and margins; A4 with 10 mm margins by default), forced page breaks, `break-inside: avoid`,
  orphans and widows; a box that breaks keeps its background on both pages.
- Tables: rows and cells (also without `<tr>` or `<tbody>`), `colspan` and `rowspan`, column widths from the content
  or given (`width`, percentages, `<col>`, `table-layout: fixed`), separated borders with spacing or collapsed borders,
  captions, cells aligned in the middle or at the bottom, and the attributes of HTML 4 (`border`, `cellpadding`,
  `cellspacing`, `align`, `valign`, `bgcolor`). Over pages a row moves whole and the header repeats on every page.
- Floats (`float`, also `align` on pictures and tables) with the text flowing around them, `clear` (also
  `<br clear>`), `inline-block` and `inline-table` on the line, and boxes that hold their floats (`overflow`,
  `display: flow-root`). Positioned boxes: `relative`, `absolute` (against the nearest positioned ancestor), `fixed`
  (on every page), `z-index`, and `overflow: hidden` clipping.
- Pages: headers and footers from the `@page` margin boxes (`@top-center` and the others) with page numbers
  (`counter(page)`, `counter(pages)`), different ones on the first, left and right pages (`:first`, `:left`, `:right`),
  and named pages (`page: chapter` starts a page whose margin boxes come from `@page chapter`).
- A tagged PDF: headings, paragraphs, lists, tables, figures (with their `alt` text) and links in the order of the
  document, for screen readers and accessibility checks; headers and footers are artifacts.
  Nothing is fetched: images come from `data:` URIs, fonts from `PdfWriteOptions.FontCollection`.
- The MCP server's `convert_document` lays HTML out this way when it writes PDF, and `render_page` draws HTML pages so.

### Word 97–2003 (DOC)

Word's binary `.doc` files are read, as a new package `Reglet.Doc` that the facade includes (ADR-0053 phase 9):

```csharp
var read = DocumentReader.Read("old-letter.doc");
await DocumentWriter.WriteAsync(read.Document, "old-letter.docx");
```

- Text with character and paragraph formatting, styles and headings, lists, tables with merged and nested cells and
  cell shading, pictures (inline and floating; PNG, JPEG, EMF, WMF, DIB, TIFF), links and other fields with their
  result, bookmarks, footnotes and endnotes, comments, tracked changes, headers, footers, sections and the document
  properties.
- Encrypted files and Word 6.0/95 files are refused with a clear message. DOC is not written; write DOCX instead.
- The MCP server's `convert_document` and `read_document` take `.doc`.

### HTML

- A heading read from HTML stays a heading when written as DOCX or ODT (it lost its style name before).
- `page-break-before`/`page-break-after: always` (and `break-before`/`break-after: page`) are read as page breaks, so
  the page breaks the HTML writer writes come back.

### Hardening and fixes from a code audit

- **PDF forms:** `PdfForm.Fill` and `Flatten` number new objects above every object of the file (a `/Size` that was
  too small let them replace existing objects), fill every field of the same name, take a check box state such as `1`
  literally before the words for "on", stay linear for long multiline values and repeated widgets, and warn when the
  file is signed or certified. A null value is an `ArgumentException`, not a damaged file.
- **PDF pages as images and text extraction:** crafted JBIG2 and JPEG 2000 images, font width and ToUnicode tables,
  strokes, meshes, tiles and sampled functions are bound by the page's limits before memory is taken; a damaged
  content stream keeps what was drawn before the damage; large lossless JPEG 2000 pictures are no longer left out; a
  JPEG that ends inside a marker is kept and narrow chroma planes are upsampled as libjpeg does.
- **Pictures:** BMP, GIF and TIFF pictures of one document decode to at most a billion pixels in total; TIFF strips
  and tags and the points of an EMF or WMF record are bounded.
- **HTML:** style sheets with many at-rules or long class lists stay fast; `<a href=" ">` and positions of
  non-finite size no longer throw an `ArgumentException`.
- **Markdown:** many tables, long runs of blank lines in HTML blocks and long emphasis runs stay fast; the writer keeps
  a lone carriage return, a table inside a cell, adjacent bold and italic runs and code with `|` or `\` in a cell
  intact through a round trip.
- **RTF:** link targets with a backslash and keywords with spaces survive a round trip.
- **Mail merge:** `MergeDataSource.FromXml` finds a named row element in a file with a default namespace.
- **Flat OPC:** part names with a colon are refused.
- **MCP server:** `read_workbook` takes `max_characters` (20,000 by default); `merge_pdfs`, `extract_pdf_pages` and
  `render_page` write only `.pdf` or `.png` files.

## 1.13.1

### PDF and paged HTML in the browser

- In the browser (WebAssembly) `WriteAsync` and `WriteHtmlAsync` for PDF and paged HTML no longer freeze the page:
  the layout gives control back about every 50 ms (between blocks, table rows and list items), so the browser draws
  and reacts, and a cancelled token stops the write between pages. Outside the browser nothing changes: a seekable
  stream is still written synchronously.
- `WriteOptions.Progress` now also counts pages: the PDF writer reports each page as it starts (`"page"`, the total is
  the page count of the previous layout pass, 0 while unknown), paged HTML each page it paints (`"html page"`).

### Faster PDF and paged HTML

- A document with a table of contents, a page count ("page x of y") or page references was laid out three times and
  is now laid out twice: the last counting pass becomes the document once its numbers are stable (it is kept in
  memory for that).
- Text without right-to-left letters skips the bidi algorithm; numbers in content streams and paged HTML are
  formatted by hand; a page of a document without pictures is no longer searched for them.
- A 4,000-row table with "page x of y" went from 1.0 s to 0.54 s as PDF and from 1.14 s to 0.72 s as paged HTML.

### Fixes

- A lone surrogate (from a damaged source) next to East Asian text no longer stops the PDF writer with an exception.
- A chart with very long category labels is drawn quickly: the labels were shortened one character at a time, which
  took seconds per chart and, for a chart in a header, minutes for a long document.

## 1.13.0

### Fill existing PDF forms

Reglet now reads, fills and flattens PDF forms it did not write: tax forms, applications, LibreOffice or Acrobat
forms (ADR-0052).

```csharp
var form = PdfForm.Read(File.OpenRead("application.pdf"));
foreach (var field in form.Fields) Console.WriteLine($"{field.Name} ({field.Kind}) = {field.Value}");

using var output = File.Create("filled.pdf");
PdfForm.Fill(File.OpenRead("application.pdf"), output,
    new Dictionary<string, string> { ["Name"] = "Ada Lovelace", ["Country"] = "UK", ["Agree"] = "true" });
```

- **Read:** every field with its full name, kind, value, options, flags and page.
- **Fill:** text, check boxes, radio buttons, drop-downs and list boxes (several entries too), comb fields. Reglet
  draws the appearances itself, so every viewer shows the values. The result is an incremental update: the original
  bytes stay, and so does a signature over them.
- **Flatten:** draws the fields into the pages and removes them, all or by name. Signature fields stay.
- **Any script:** values Helvetica cannot show (Greek, Cyrillic, Chinese, Arabic…) are drawn in an embedded font
  subset of `PdfFormFillOptions.Fonts`.
- **Encrypted forms:** opened with `PdfFormFillOptions.Password` (RC4, AES-128, AES-256); the update uses the form's
  own key, and the form's permissions hold.
- **Reported, not guessed:** XFA forms, JavaScript calculations, unknown field names and values that are no option.

### Form fields in HTML

- HTML form controls are form fields (ADR-0051): `input` (text, check box, radio), `select` and `textarea` are read
  as `FormField` and written back, with name, value, options, limits, tool tip and size.
- A text box may hold form fields; a box of a positioned area that holds only a field places the PDF field exactly
  there.

### Form fields in PDF and ODT

- PDF/UA: form fields are tagged (a `Form` element in the reading order), also in table cells, text boxes, headers
  and footers.
- A field in a header or footer is one field with a widget on every page, instead of a duplicate name from page 2 on.
- ODT: multi-line text fields carry the property LibreOffice needs to show and export them on several lines.

### HTML

- `HtmlDocumentReader.ToXhtml(byte[])` reads HTML in the character set its meta tag names (Windows-1252,
  ISO-8859-1, UTF-16) and writes XHTML in UTF-8.

## 1.12.1

### HTML: limits against crafted style sheets

- Small crafted documents no longer hold up the HTML reader or exhaust its memory: a long style sheet without
  semicolons (the reader searched for one up to its end for every rule), a long `class` attribute against many class
  rules (split again for every rule), and a rule with many declarations matching many elements (copied into every
  element's style; now at most 2 million copies, beyond that the style sheet is left out with a warning).
- `HtmlDocumentReader.ToXhtml` escapes the `>` of `]]>` in a style sheet, which XML does not allow in text; the child
  combinator `>` stays as it is.

## 1.12.0

### HTML: style sheets and print layout

- The HTML reader applies the rules of `<style>` elements (ADR-0049): type, `*`, `.class` and `#id` selectors, their
  compounds, the descendant and child combinators, ordered by specificity with the `style` attribute last. Rules for
  print and all media apply (`@media print`, `<style media="print">`), screen-only ones do not. HTML that programs write
  for printing, with its formatting in the head, now reads as it prints. Selectors with attributes, pseudo-classes or
  sibling combinators are reported and left out; limits keep large or crafted style sheets from slowing the reader.
- `margin` (one to four values) and `margin-top`/`-bottom` on paragraphs and headings are their space before and after;
  headings keep their element's alignment and indent.
- `table-layout: fixed` keeps the given column widths (or equal ones) whatever the content; an absolute table width
  (`21cm`, a pixel `width` attribute) is a share of the text width, at most all of it.
- `HtmlDocumentReader.ToXhtml(html)` (ADR-0050) writes any HTML, HTML 4 included (unclosed `<meta>` and `<br>`, implied
  end tags, unquoted attributes), as XHTML an XML parser reads, from the tree the reader sees.

### PDF tables

- In a table sized by its content (`AutoFit`), cells spanning several columns now widen those columns to their text.
  They were not measured, so a table whose text stood only in such cells got columns as narrow as their padding, one
  letter per line. Tables with merged cells may therefore wrap differently than in 1.11; the longest word of a merged
  cell does not raise the minimum, so a long unbroken value still breaks inside instead of squeezing other columns.

### Gallery

- Two new examples, 47 in all: a positioned area (a form head) and an OpenDocument spreadsheet.

### MCP server

- `Reglet.Mcp` is of the package type `McpServer` (beside `DotnetTool`) and carries `.mcp/server.json`, so nuget.org
  lists it among MCP servers and offers a ready client configuration (`dnx Reglet.Mcp`). The file is the description
  for the MCP registry too (`io.github.m-rehder/reglet`); `build/set-version.sh` keeps its version and
  `build/check-package.sh` checks it.

## 1.11.0

### Positioned areas

- `PositionedArea` (ADR-0048): a block of fixed size in the flow whose shapes and text boxes are placed by their
  offsets, for forms with a fixed grid. PDF places the text exactly (no inset) and moves on by exactly the area's height;
  DOCX and ODT write a group, HTML `position:absolute` boxes, which the HTML reader reads back.
- The HTML reader reads CSS lengths in `mm`, `cm` and `in`.

## 1.10.1

1.10.0 was unlisted on nuget.org: two of its packages (`Reglet.Docx`, `Reglet.Mcp`) stayed in nuget.org's validation, so
`Reglet` 1.10.0 could not be installed. This release contains everything of 1.10.0 (the smaller paged HTML below it)
and the following.

### Paged HTML

- Fonts of the `FontCollection` are embedded as the subset of the characters the pages write with them, as in the PDF,
  instead of the whole file (a face whose licence forbids subsetting stays whole). A short document in Arial and Arial
  Bold came to over twelve times its PDF and now comes to about twice it, fonts included.

## 1.10.0

### Paged HTML

- Much smaller output: the text of a line in one style is one SVG `text` instead of one per word and space, with
  font, size and colour as a class of the document instead of inline on every element, and upright text placed by `x`
  and `y`. A document of plain paragraphs comes to about the size of its PDF (before some twenty times). Every text
  still ends where it ends in the PDF; selection, search and copy keep the reading order.

## 1.9.1

### Fixes

- Paged HTML (`WriteHtmlAsync`): bold and italic text in the standard fonts (Helvetica, Times, Courier) is drawn with
  its own width. It was measured with the regular font's widths, so the browser squeezed a bold word and left a
  gap after it; the PDF itself was right. Text read from PDFs whose standard fonts have no width table gets the right
  widths too.

## 1.9.0

### Workbooks as ODS (new package `Reglet.Ods`)

- `OdsWorkbookWriter` writes a `Workbook` as ODS for LibreOffice Calc, `OdsWorkbookReader` reads one back (also the
  files LibreOffice saves). The same model as for XLSX, so one workbook is written as both.
- Values, rich text (spaces and tabs kept), cell styles, merged ranges, column widths and row heights, images anchored at
  cells with alternative text, and the page setup (paper, orientation, margins, fit to pages, print area, repeated
  rows). Column widths follow LibreOffice's reading of Excel widths, so a workbook looks the same in both formats.
- Formulas are translated to OpenFormula and back; LibreOffice calculates them on load. Excel's newer functions get the
  `COM.MICROSOFT.` prefix and the 12 whose ODF name differs are renamed (`FORMULATEXT` is `FORMULA`, Excel's old
  statistics functions are `LEGACY.*`), both taken from LibreOffice's own save of 513 Excel functions. Defined names,
  unions, array constants and structured or external references are reported and written as text.
- Number formats become ODF data styles and back: digits, grouping, scaling, percent, currency, scientific, fractions,
  text, dates and times, sections with conditions and colours. What ODF cannot show (engineering notation, indexed
  colours, a fourth section, `00.00.00`, `0.`, `0/0`) is reported instead of changed.
- Files pass the ODF 1.3 schema; checked against LibreOffice 26.8, which shows the values, formats, images and page
  setup as written.
- The reader is bounded against hostile files: at most 1 000 000 cells from repeated rows and cells, a cell's text
  within `MaxTextLength`, digit counts of data styles at most 30; NaN and infinite values drop the value, not the file.
- MCP: `create_workbook` writes `.ods` by the file extension, `read_workbook` reads it.

### Workbooks (XLSX and both)

- Functions Excel added from 2010 on (`CONCAT`, `IFS`, `XLOOKUP`, `FILTER`, …) are written with Excel's `_xlfn.` prefix;
  without it LibreOffice (and Excel) showed #NAME?. The reader removes it, so `Formula` reads `CONCAT(…)`.
- The XLSX reader reads merges of whole rows and columns (`1:3`, `$D:$E`; LibreOffice saves a merge of the whole sheet
  as `1:1048576`) and hidden rows, as height 0. The writer marks a row of height 0 `hidden="1"`, as Excel does;
  LibreOffice ignored the height alone and showed the row.
- `GetFormattedText` shows fractions with a fixed denominator of two or more digits right (1234.567 with `# ?/100` is
  `1234 57/100`, was `1234 1/1`), and a slash in quotes or after a backslash is no fraction.
- Shared formulas: names with non-ASCII letters (`Umsätze2024`) and nested structured references stay as they are when
  the formula is moved; cells beyond XFD (`XFE1`) are names.

### HTML

- A page field's font no longer resizes the text around it: `<p>Page <span data-field="page"
  style="font-size:30pt">` keeps "Page" at its own size.
- A table column width below 0.1 % is none (a browser keeps the content's width).

### Fonts

- `FontCollection.FromDirectory` throws a `FontException` when not one font file of the directory can be read (no
  permission), instead of returning an empty collection.

### API

- `TableRow` and `RichText` have one constructor, `params IEnumerable<…>`, for individual cells or runs, collection
  expressions and sequences (C# 13). Analyzers such as Sonar's S3220 no longer report every call as ambiguous between
  two overloads. The array constructors stay for code compiled against earlier versions (hidden, with
  `OverloadResolutionPriority(-1)`), so nothing needs to be rebuilt, and code on C# 12 still compiles.

### DOCX

- Reading a DOCX took time quadratic in the number of body elements since 1.7.8: the check for the paragraph Reglet
  writes after a closing table looked at all earlier siblings of every element. It now checks only the last element, so
  reading 10 000 paragraphs takes 37 ms again instead of 340 ms (on the Raspberry Pi CI 150 ms instead of 870 ms).

## 1.8.0

### HTML

- Tables are read as a browser shows them: without a `border` attribute (or with `border="0"`) a table has no grid
  instead of the default thin grid, and columns are sized by their content (AutoFit) instead of being equal. Percent
  widths are read from `<col>`/`<colgroup>` or the cells of the first row (`width` attribute or `style="width:…"`),
  columns without a width share the rest; widths that do not fit the table are ignored and reported. A table's own
  percent `width` becomes its width. Pixel widths are still ignored.
  HTML→ODT now reports once that ODT has no column widths by content (the columns stay equal, as before).
- A paragraph right after a table gets the paragraph spacing before it, so the text no longer touches the table.
- `<span data-field="page">` and `<span data-field="pages">` are read as page number and page count fields (their
  content is only a placeholder). Fields have no format of their own, so the paragraph takes the font size and family
  around its first field.

### Fonts

- `FontCollection.FromDirectory` no longer fails when several fonts claim the same family and style, as the Light,
  Condensed and Regular fonts of one macOS `.ttc` all do. It now chooses, as `FromSystem` does: the weight closest to
  400 (700 for bold), then a plain style name (Regular, Bold, Italic, …), then the first file. `FromSystem` took the
  first font before, so Chalkboard SE came out as Light.
- `FontCollection.FromDirectory` skips fonts it cannot use (CFF outlines, corrupted files) instead of failing on the
  first, as `FromSystem` already did; a macOS font directory always holds some. This reverses the choice of 1.7.13.
  Only a directory that cannot be read still fails.
- A font whose license forbids embedding (OS/2 fsType) is reported only when text asks for its family and gets another
  font because of it, once per font. Before, every such font of a `FontCollection` was reported, so a system font
  directory produced reports for fonts the document never uses, and `UnsupportedContent = Fail` aborted on them.

### PDF

- A table column sized to its longest word (AutoFit) could split that word through rounding ("Pos" and "." on two
  lines); the column now keeps 0.01 pt of slack.

## 1.7.18

### Security

- Signing a document that was read from a file parsed its parts without a depth limit, and the canonicalizer walks
  them recursively: an ODT or DOCX with a part nested 100,000 levels deep overflowed the stack, which ends a .NET
  process. The signature writers now parse foreign parts without DTD and within `MaxXmlDepth` (1,024 levels); a part
  beyond the limit is signed as it is.
- MCP server: a chain of symbolic links (`a → sub/x`, `sub → ../outside`) could reach files outside the allowed roots,
  and on case-sensitive file systems a differently spelled root was accepted. The path policy now follows link chains
  to their end (at most 40 links, also for loops) and compares paths with their spelling on disk; ignoring case is
  left to Windows.

### Bidi

- A bracket forced to L or R by LRO/RLO is no longer paired (BD14/BD15); all 91,707 cases of the Unicode
  BidiCharacterTest pass.

## 1.7.17

### PDF

- Each line in a table cell takes its height from the fonts of its own text, as in Word. Before, every line of a row
  took the tallest font of the whole row, so a Latin header such as "Material Group" beside a cell in Yu Gothic was
  set 1.672 em high instead of Arial's 1.15 em.
- Room between East Asian text and Latin letters or digits, as Word's `w:autoSpaceDE`/`w:autoSpaceDN`: a quarter of
  the size of the East Asian text ("パーツ No.", "1 個"), not next to CJK punctuation or full-width forms.
- Justified text adds its extra room only after real spaces. Before, an atom without text (a bookmark, or the new
  East Asian spacing) also got it, so a justified line could run past the margin.

### API

- `ParagraphStyle.EastAsianLatinSpacing` and `ParagraphStyle.EastAsianDigitSpacing`: null (the default) is on, as in
  Word; `false` switches the room off. DOCX writes and reads `w:autoSpaceDE`/`w:autoSpaceDN` (only an explicit off
  is written), ODT `style:text-autospace` (`none` when both are off).

## 1.7.16

### PDF

- A line set in an East Asian font is as high as in Word: 1.3 times the font's Windows ascent and descent (OS/2
  `usWinAscent` + `usWinDescent`), the extra room half above and half below the text. A font counts as East Asian when
  its OS/2 table names a Japanese, Chinese or Korean code page. Measured in Word for Windows with 13 fonts, among them
  Microsoft YaHei (1.716 em), Yu Gothic (1.672 em), SimSun (1.30 em) and Meiryo (1.95 em). Before, Reglet took the
  hhea line (YaHei 1.32 em, Yu Gothic 1.60 em), so Chinese documents had fewer pages than in Word and Japanese more.

## 1.7.15

### PDF

- A table row with a paragraph that keeps with the next (`ParagraphStyle.KeepWithNext`, or a heading) moves to the
  next page together with the start of the next row when that one no longer fits, as in Word; a chain of such rows
  moves as one. Before, a subheading row of an order stayed alone at the foot of the page.
- The room a minimum line height (`LineSpacing.AtLeast`) adds lies above the text, as in Word: the baseline sits at
  the foot of the line. Before, the text sat at the top and stood up to the extra room higher than in Word.
- A line may break after a hyphen inside a word before any character but a space, another hyphen or a mark that
  cannot start a line, as Word does: `Staub-` / `/Putzschutzabdeckung.`.

## 1.7.14

### Fonts

- A TrueType collection whose fonts claim more table data than the file holds, or more than 1 024 fonts, is rejected
  with a `FontException` when it is loaded. Before, a crafted `.ttc` whose table records all pointed at one large
  region made Reglet try to copy it thousands of times and run out of memory, also from `FontCollection.FromSystem`.
- `FontFace.Load`/`LoadFile`, with or without a family name, copy out only the font they return; the others of the
  collection are only read in place. A broken font elsewhere in the collection no longer stops them.

### PDF

- The ideographic space U+3000 is East Asian text and takes the East Asian font, as in Word. Before, a space took the
  font of the character before it, so `2020　による` drew U+3000 in Arial, which lacks it, and a document in strict mode
  stopped with "the embedded font does not contain all required glyphs".
- Any other space the font before it lacks (U+2009, U+202F, …) goes through the East Asian and the fallback fonts like
  any other character.

## 1.7.13

### Fonts

- TrueType collections (`.ttc`) load: `FontFace.LoadFile(path, familyName)` and `FontFace.Load(data, familyName)`
  take the font of a family (case-insensitive), so `LoadFile(@"C:\Windows\Fonts\msyh.ttc", "Microsoft YaHei")` and
  `"Microsoft YaHei UI"` are told apart; `FontFace.LoadCollection`/`LoadCollectionFile` list all fonts of a
  collection; `Load`/`LoadFile` without a family take its first font. Only the chosen font is kept and embedded (as a
  subset), not the whole collection. Windows ships its CJK fonts (Microsoft YaHei, Yu Gothic, MS Gothic, Microsoft
  JhengHei, SimSun) only as collections. Before, any `.ttc` failed with "TrueType collections (ttcf) are not
  supported".
- `FontCollection.FromDirectory` and `FromSystem` also read `.ttc` files, every font of them. `FromSystem` skips a
  single unusable font of a collection and keeps the others; `FromDirectory` still fails on the first unusable file.
- An unknown family names the families the file has. A font that cannot be used fails when it is loaded, not later
  when the PDF is written.

## 1.7.12

### Widow and orphan control

- `ParagraphStyle.WidowControl`: null (the default) is on, as in Word, where a missing `w:widowControl` is on; `false`
  switches it off. DOCX reads and writes `w:widowControl` (only an explicit off is written), ODT `fo:widows` and
  `fo:orphans` (the default style states 2, since LibreOffice takes missing values as none).
- The PDF keeps at least two lines of a split paragraph on each page in a table row as well, as in the text: a row
  whose paragraph may not split where the page ends moves whole. Measured in Word 16 for paragraphs of 2 to 5 lines
  with room for 1 to 4 (4 lines with room for 3: 2 + 2, not 3 + 1); LibreOffice lays out Reglet's DOCX and ODT the
  same way. This replaces the 1.7.11 rule that only kept a paragraph's first line from standing alone.
- With `WidowControl = false` a paragraph splits exactly where the room ends, in the text and in a table row.

## 1.7.11

### East Asian text

- `TextRun.EastAsianFontFamily` and `DocumentDefaults.EastAsianFontFamily` name the font for East Asian characters
  (Han, kana, Hangul, Bopomofo, CJK punctuation and full-width forms). DOCX writes and reads them as
  `w:rFonts/@w:eastAsia` (on the run and in `w:docDefaults`), ODT as `style:font-name-asian`; HTML lists the font after
  the run's own in `font-family`.
- `FontCollection.AddFallback(face)` adds a font and makes its family a fallback (`FontCollection.FallbackFamilies`).
- The PDF draws an East Asian character with the run's East Asian font, then the document's; a character the chosen
  font does not have takes the first of the run's font, its East Asian font and the fallback fonts that has it, as Word
  falls back to a font of the character's script. Before, a run in Arial with Chinese or Japanese text stopped the PDF
  with "the embedded font does not contain all required glyphs" (or showed `?` with the standard fonts).

### PDF

- When the automatic table layout widens a column to its longest word, every other column gives up an equal share of
  the room, as Word does. Before, the columns gave in proportion to their width, so a wide description column lost
  most of it and its text broke where Word's did not. A column that reaches its own longest word stops giving.
- A cell's own border (`TableCell.Borders`) also stays inside a row without a minimum height, as Word draws it; only
  the table's grid above a row takes room in it. A table without a grid whose cells have a 0.625 pt bottom border was
  0.625 pt higher per row than in Word.
- A line may break after a hyphen before a digit as well, as Word does: `DIN EN ISO 9170-` / `2`, `12-12-` / `2022`.
  Before, Reglet followed UAX #14 (no break between a hyphen and a number) and moved the whole word to the next line.
  A hyphen that starts a word (`-5`) still stays with what follows. Within a line, the parts of such a word remain one
  piece of text in the page.
- Spaces at the end of a line no longer count when the line is aligned right, centered or justified; they hang over
  the edge, as in Word. A right-aligned `Date: ` ends with the colon at the edge instead of 3 pt before it.
- In a line of exact height (`LineSpacing.Exactly`), the baseline lies at four fifths of the line, whatever the size of
  its text, as in Word: lines of 21 pt with 6 pt and 10 pt text both have it 16.8 pt below their top. Before, it lay at
  the ascender of the text, so small text stood high in its line, up to 11 pt above Word's.
- Each page has its own resource dictionary that names only the images and forms its content draws. Before, every page
  named every image of the document, so a page copied or extracted on its own carried all of them.
- A table row at the foot of a page no longer leaves the first line of a paragraph with more lines alone there; that
  line moves on with the rest, and the row moves whole when nothing else of it would stay, as Word does also without
  widow control (measured in Word with rows of line breaks, wrapped text and single-line paragraphs).

## 1.7.10

### PDF

- The space before the first paragraph of a page stays after a section break and after a hard page or column break
  (`PageBreak`, `ParagraphStyle.PageBreakBefore`, `ColumnBreak`), as Word does in compatibility mode 15, which Reglet's
  DOCX declares.
  It is dropped only at the top of a page or column the flow began. Before, it was dropped after a hard break and
  reduced by 6 pt after a section break, so a page that began with a section break stood 6 pt higher than in Word.
- A paragraph that starts at the top of a page no longer moves to the next page for widow and orphan control because
  of its space before.

### ODT

- The paragraph after a page break or a section break keeps its space before (`fo:margin-top`), as in Word.

### API

- `Typography.SpaceBeforeReductionAtSectionStart` is obsolete; Reglet no longer applies the reduction.

## 1.7.9

### PDF

- Only the table's grid above a row comes on top of a minimum row height. A cell's own border (`TableCell.Borders`)
  stays inside the row, as Word draws it: a table without a grid whose cells have a 0.625 pt bottom border and rows of
  at least 34.5 pt with 1.2 pt of padding is 36.9 pt per row again, as in 1.7.7 and in Word. The check whether a row
  still fits on the page keeps counting its bottom border.
- A line with text takes its height from its runs, as in Word; the paragraph mark only sizes an empty paragraph. A cell
  paragraph with a 9 pt run in a 10 pt document is as high as its 9 pt line, no longer as the 10 pt mark. This applies
  to body paragraphs too: a larger `MarkFontSize` no longer raises the last line of a paragraph with text.
- A table without a fixed layout no longer measures the unbroken text of every cell to widen its columns, only the
  longest word.

### DOCX

- `w:tblBorders` is read as no border only when all four outer sides are `none` or `nil`; inner lines cleared alone
  keep the outer border of the table style.
- A body, cell or band that ends with a table of contents, table of figures or index no longer gets an extra empty
  paragraph after it; these are written as paragraphs. The reader also leaves out the closing paragraph after any
  element that is not a paragraph.

### ODT

- Only the table's grid above a row goes into `style:min-row-height`, not a cell's own border. Rows repeated with
  `table:number-rows-repeated` at the end of a table: only the last one counts the border below the table.

## 1.7.8

### PDF

- A minimum row height also leaves the border above the row on top, as Word does: a 15 pt row with 1.2 pt of padding
  and the 0.5 pt default grid is 17.9 pt high, as in Word and in LibreOffice.
- A row that ends on a page also needs room for its bottom border, as in Word: a row whose bottom edge just fits but
  whose border would reach below the text area moves to the next page.
- The empty paragraph the DOCX writer puts after a table that ends the document, and the one that carries a section end,
  is set too (one twip high), so a table that fills the last page to its end gives the same empty page as in Word.

### DOCX

- A body that ends with a table gets an empty paragraph one twip high (no spacing, `w:line="1"` exact) before
  `w:sectPr`. Without it Word adds a paragraph in the default formatting when it opens the file, which could push a
  full last page onto a new, empty one. The paragraph that carries a section end is as small. The reader leaves this
  paragraph out again.
- A header, footer or cell that ends with a chart, an embedded object or a column break no longer gets an extra empty
  paragraph after it; one that ends with a diagram or equation, which a header or footer cannot hold, now gets the
  paragraph it needs.

### ODT

- A minimum row height is written the way the PDF and Word lay it out: ODF's `style:min-row-height` covers the whole
  row, so the cells' top and bottom padding and the border above the row go into it, and come off again when an ODT
  file is read. DOCX, ODT and PDF now give a row the same height.
- In the table's last row the border below goes into the minimum as well: Word adds it to the table, LibreOffice draws
  it inside the row. A table whose last row just fits with its bottom border now breaks in LibreOffice where it breaks in
  Word and in the PDF.

## 1.7.7

### DOCX reader

- A table whose `w:tblBorders` are `none` or `nil` on every side is read as `ParagraphBorder.None`, so a table the
  writer stored without a border no longer comes back with the default grid.

### PDF

- A minimum row height is for the content, as in Word: the cells' top and bottom padding comes on top of it. A 15 pt
  row with 1.2 pt of padding above and below is now 17.4 pt high, as in Word, instead of 15 pt. An exact height still
  includes the padding.
- Outside a fixed layout (`FixedColumnWidths` false, the default) a column narrower than its longest word widens to it,
  as in Word's automatic layout; the other columns give up the room in proportion. Before, the word broke inside
  ("Materi" / "al"). A fixed layout still breaks inside the word.

## 1.7.6

### DOCX reader

- The paragraph font also comes back when the runs have sizes of their own beside fields: if the field runs carry the
  mark's font or size (the writer puts the paragraph's formatting on every field run since 1.7.2), it becomes the
  paragraph's again, so the fields keep it. Runs with exactly that value leave it to the paragraph, runs with their own
  keep theirs.

## 1.7.5

### DOCX reader

- A cell's own margins (`w:tcMar`) are read as `TableCell.Padding` (or per axis); a side equal to the table's padding
  stays with the table, so a table whose padding the writer repeats on every cell reads back unchanged.
- A paragraph that holds only a picture and is centred or right-aligned stays a paragraph with an `InlineImage`, so the
  alignment is kept (a logo set right in a header). Other picture-only paragraphs still become `ImageBlock`s.
- Empty paragraphs are kept, in the text and in cells, with their style: since 1.7.3 the paragraph mark gives them their
  height. The paragraph that only closes a cell or a header/footer after a table, the bare paragraph of an empty cell
  and the paragraph that carries a section boundary are still left out.
- An empty first-page header or footer is kept as a `HeaderFooter` without blocks ("nothing on page 1") instead of
  falling back to the default one. The first-page bands are read only with `w:titlePg`, as Word uses them.
- A paragraph font that Word stores on the paragraph mark and on every run comes back as `ParagraphStyle.FontFamily` and
  `FontSize` instead of as the mark's font plus a font on each run; a mark equal to the paragraph's font is dropped.
  Paragraphs with hyperlinks keep the mark as it is.

### Writers

- A table without rows or cells, which no format shows, is reported once per document by every writer (DOCX, ODT, PDF,
  HTML) instead of being left out silently.

### Templates

- A stray `{{EndIf}}` and an `{{If:…}}` without an end are removed with their paragraph like paired markers, instead of
  leaving an empty paragraph (the unclosed one is still reported).

### PDF

- The last line of a paragraph beside a square-wrapped picture starts at the margin once the picture has ended. A last
  line that held only one word after a wrap fell back to the indent of the paragraph's start.

## 1.7.4

### Tables

- `TableBlock.AutoFit` sizes the columns by their content (Word's AutoFit to contents) when the table has neither
  `ColumnWidths` nor `ColumnWidthPercents`. Every column gets at least its longest word and at most its text without
  line breaks; the rest of the room goes to the columns in proportion to what they still want. Without `WidthPercent`
  the table is only as wide as its content needs, with it the table fills that width.
- DOCX writes `w:tblLayout w:type="autofit"` and `w:tcW w:type="auto"`, so Word sizes the columns itself; the reader
  recognises such a table. The PDF measures the cells; cells that span several columns, images and nested tables do
  not count yet. ODT has no automatic layout: it reports the table and writes equal columns.

## 1.7.3

### Paragraph mark

- New `ParagraphStyle.MarkFontFamily` and `MarkFontSize` format the paragraph mark. Without them the mark takes the
  paragraph's `FontFamily`/`FontSize`, else the document default. DOCX writes the mark as `w:pPr/w:rPr` and reads it
  back; ODT has no paragraph mark.
- PDF, as in Word: the mark sets the height of a paragraph without visible text; an empty run no longer gives its
  paragraph a line of its size. The mark also counts towards the last line of a paragraph, so a paragraph whose text is
  smaller than the mark gets a taller last line. This changes the layout of such paragraphs; give the paragraph style
  the text's size (or `MarkFontSize`) to keep the old one.

### Header distance

- PDF: a `Section.HeaderDistance` (or `FooterDistance`) larger than the page margin is no longer cut to the margin.
  The header starts at its distance, the body below max(top margin, distance + header height), as in Word.

## 1.7.2

### Fields

- DOCX: fields (page number, page count, date, document property, …) write the run formatting of their paragraph style
  (font, size, bold, italic, color, …) on every run of the field, as text runs without their own do. The field result
  no longer appears in the document's default font. The PDF already drew it so.

### Tables

- `TableBlock.Border = null` keeps the thin default grid (0.5 pt), as all writers have done; the documentation said
  "no borders" and is corrected. The new `ParagraphBorder.None` gives a table without borders: DOCX writes every side
  of `w:tblBorders` as `nil`, ODT clears the cell borders. Before, `BorderStyle.None` fell back to the default grid in
  DOCX and ODT.
- A negative `LeftIndent` gives a full set of `ColumnWidths` the room it opens in the left margin: such a table is
  shrunk only where it is wider than the text width plus that room.
- `WidthPercent` accepts up to 600 percent, Word's limit; above 100 the table runs into the right margin. The DOCX and
  ODT readers keep such widths.
- DOCX: a header or footer that ends with a table gets the closing paragraph the format requires without height
  (`w:spacing` before and after 0, exactly 1 twip line), so it no longer adds a line under the table.

## 1.7.1

See ADR-0046.

### Workbooks

- `Worksheet.ColumnWidths` is now the width Excel shows (Format → Column Width): the writer adds Excel's cell padding
  (5 px at Calibri 11) when it stores a width, and the reader takes it off. Before, a width of 40 showed as 39.29 in
  Excel. Excel rounds widths to whole pixels, so 10.5 reads back as 10.43.
- A cell with an indent and General alignment is written left aligned; Excel indents only left or right aligned cells
  and ignored the indent before.
- `WorksheetCell.Evaluate()` calculates a cell for tests: numbers, references (also to other sheets), `SUM` and
  `PRODUCT` over references and ranges, `+ - * / ^`, sign, `%` and parentheses; referenced formulas are calculated
  too. Anything else throws a `FormulaException` that names the cell and the reason. Excel still calculates the file
  itself when it opens it.

## 1.7.0

See ADR-0045.

### MCP server (new tool Reglet.Mcp)

- `reglet-mcp` (`dotnet tool install -g Reglet.Mcp`) gives AI agents nine tools over the Model Context Protocol
  (stdio): create DOCX, ODT, PDF or HTML from Markdown, convert between them, read a document as text, fill a DOCX/ODT
  template, validate a file, create and read Excel workbooks, merge PDFs and extract pages.
- It uses files only inside the `--root` directories (default: the working directory), also not through `..` or a
  symbolic link, and replaces an existing file only on request and only once the new file is complete.
- An application under `apps/`, with the MCP C# SDK and Microsoft.Extensions as dependencies; the libraries stay free
  of dependencies.

## 1.6.1

Fixes from a review of 1.6.0, most of them for files built to harm a service that validates or reads untrusted input.

### Validation

- A PDF whose page tree is nested very deeply no longer exhausts the stack (which ends the process); trees deeper
  than 256 levels are reported and not walked further.
- Decoding PDF streams has a budget of 512 MB per check, so a file of many highly compressed streams, or one content
  stream shared by very many pages, cannot keep a validation busy for long; the rest is reported as not checked.
- The ODF schema check no longer keeps the patterns it derives in the shared schema: memory stays flat across
  validations, validations run in parallel without a lock, and one part that would need more than 400,000 patterns
  stops with a warning.
- Whatever stops a check (an ODF package with an entry twice, a part over the size limit, …) is now a finding in the
  report instead of an exception.

### Workbooks

- `XlsxWorkbookReader` keeps sheet names and cell texts beyond Excel's limits (from other programs) instead of
  refusing the workbook; `XlsxWorkbookWriter` refuses such a name and warns about such a text.
- Reading stops at 10,000 merged ranges per sheet, so a workbook with very many merges reads in bounded time.
- Fractions in number formats (`# ??/??`) are found by continued fractions instead of trying every denominator.

### DOCX

- The warning that a highlight colour falls back to shading comes once per colour, not once per run.

## 1.6.0

See ADR-0043 and ADR-0044.

### DOCX

- The story parts (document, headers, footers, notes, comments) declare the Word 2010 extension namespaces they may
  use (`w14`, `wps`, `wpg`) at their root and mark them ignorable (`mc:Ignorable`), so Word 2007 and ECMA-only readers
  skip shapes, check boxes and comment ids they do not know instead of refusing the file. Word 2010 and later and
  LibreOffice read the files as before.

### ODT

- The output is valid against the ODF schema: heading styles write their paragraph properties before their text
  properties, tracked-change regions carry `xml:id` (beside `text:id`), a pie chart keeps its categories in an x axis,
  and a table's border and cell padding, which ODF only knows on cells, are written as `reglet:border`/`reglet:padding*`
  instead of `fo:*` on the table (read back as before; the old attributes are still read). LibreOffice shows the files
  as before.

### Validation (new package Reglet.Validation)

- `DocumentValidator.Validate(stream)` checks DOCX, XLSX, ODF and PDF files for what Word, Excel, LibreOffice and PDF
  readers reject and reports each finding with severity, part and line. Office Open XML: package structure, content
  types, relationships, well-formed XML and the ECMA-376 Transitional schemas (embedded) after Office's markup
  compatibility; ODF: mimetype and manifest and the ODF 1.3/1.4 RELAX NG schemas (own validator, foreign markup removed
  first); PDF: header, end marker, cross-references without repair, trailer and catalog, and the structure (stream
  lengths and data, page tree, page boxes, content operators and nesting, fonts, annotations).

### Workbooks (new package Reglet.Xlsx)

- A workbook model in Reglet.Core, beside the document model and filled cell by cell: `Workbook`, `Worksheet`,
  `WorksheetCell`, `CellStyle` (font, fill, borders, alignment, wrap, indent, number format), `RichText`,
  `WorksheetImage`, `SheetPageSetup`. `Workbook.AddWorksheet` rejects names Excel refuses (over 31 characters, one of
  `[ ] : * ? / \`, an apostrophe at either end, a duplicate ignoring case); `Workbook.IsValidSheetName` checks one first.
- `XlsxWorkbookWriter` writes it as XLSX: text, numbers, dates, booleans, rich text, formulas (recalculated by Excel on
  open; no cached values), number formats, styles, merged ranges, column widths, row heights, images anchored at a cell,
  page setup with fit to page, print area and repeated rows.
- `XlsxWorkbookReader` reads workbooks back (values, formulas, number formats, styles, geometry, images, page setup),
  resolves theme and indexed colours, and expands shared formulas into each cell. `WorksheetCell.GetFormattedText`
  gives the text Excel shows for a value, including conditions, scientific notation, fractions, elapsed time and digits split by literals
  (`000-00-0000`).
- The OPC package writer moved from Reglet.Docx to Reglet.Core (internal); DOCX output is unchanged.

## 1.5.2

See ADR-0042.

### Tables

- `TableBlock.ColumnWidthPercents` gives the columns in percent of the table width, for code that builds a table
  without knowing the section's text width. Columns past the list share the rest of 100 percent; a full list that sums
  to less than 100 is stretched, as Word does. It replaces `ColumnWidths` when both are set. The PDF, ODT and DOCX
  writers resolve it against the section's text width (times `WidthPercent`); DOCX writes `w:tcW w:type="pct"`, a
  percent `w:tblW` and the grid from the text width, and the reader takes the percents back.

## 1.5.1

See ADR-0042.

### DOCX

- `TextRun.Highlight` (and a character or paragraph style's highlight) is written as Word's marker, `w:highlight`,
  when its colour is one of Word's 16 marker colours (`FF0000` → `red`, `FFFF00` → `yellow`, …), so Word shows it as
  highlighting and "No Color" removes it. Highlight and `Background` now stay apart: a run with both writes
  `w:highlight` and `w:shd`. Any other highlight colour is written as shading, as before, and reported in the write
  warnings (body text; a style's highlight falls back without a warning). 1.5.0 wrote every highlight as `w:shd`.
- The reader reads `w:highlight` back into `Highlight` (it was dropped before).
- Run properties are written in schema order: `w:vanish` after the text effects, `w:bdr` and `w:shd` after
  `w:u` (1.5.0 wrote them earlier).

## 1.5.0

See ADR-0041.

### Images

- `InlineImage` places an image in the line of a paragraph, next to text runs (Word's `wp:inline`, MigraDoc's image
  in a paragraph): it stands on the baseline, follows the paragraph's alignment, and its line is as high as the
  font's line gap, the image and the font's descent. Size, crop and alternative text come from its `ImageBlock`. PDF,
  DOCX (`wp:inline` in a run), ODT (a frame anchored as a character) and HTML write it; the DOCX reader keeps a picture
  that stands in a line of text in its paragraph, a paragraph of pictures alone still reads as image blocks.

### PDF

- A line also breaks after a hyphen inside a word, before a letter (UAX #14 class HY, as Word and MigraDoc):
  `handelsübliche UP-` / `Kombination`. A hyphen before a digit (`-5`, `2026-09-25`) or at the start of a word keeps
  its neighbours together.
- `PdfWriteOptions.Kerning = false` and `Ligatures = false` switch off the embedded fonts' kerning and standard
  ligatures, for documents and `PdfCanvas` (measuring included), as PDFsharp and MigraDoc set text. Both stay on by
  default. `TextRun.Kerning` is now honoured: below its threshold size a run is not kerned (Word's `w:kern`).

### Sections

- `Section.HeaderDistance` and `Section.FooterDistance` set how far the header and footer stand from the sheet edge
  (Word's `w:pgMar w:header`/`w:footer`, read and written; ODT writes them). Null keeps 0.5 in.
- `Section.HeaderPushesBody = false` keeps the body at the top margin when the header grows past it (MigraDoc's
  behaviour); the header may then overlap the body. The PDF honours it, DOCX and ODT report it. The default keeps
  Word's.

### Tables

- `TableRow.KeepTogether` keeps a row on one page: a row that does not fit at the bottom moves whole to the next page,
  below the repeated header rows (MigraDoc's behaviour). DOCX reads and writes `w:cantSplit`, ODT
  `fo:keep-together`, HTML `break-inside: avoid`. A row taller than a page is still split.
- `TableBlock.FixedColumnWidths` keeps a full set of column widths wider than the text area, so the table runs into
  the right margin (Word's fixed table layout, read and written as `w:tblLayout w:type="fixed"`; ODT writes the width
  on a left-aligned table). The default still shrinks such a table to the text width.
- DOCX: `w:tblInd` is written before `w:tblBorders`, in schema order (1.4.0 wrote it after).

## 1.4.0

### PDF

- Page number, page count, date and other fields take the font and size of their paragraph (its style), like any text
  run; before they took the document's defaults, so a right-aligned "1 von 3" in a 10 pt paragraph of a document with
  another default size was measured and drawn in the wrong size and could overlap.
- A table row is as high as its text: a 9 pt row stays 9 pt in a 10 pt document. The document's font size applies only
  to a row without text.
- An empty paragraph is as high as its (empty) text run or its paragraph style's font size, as in Word and MigraDoc,
  instead of the document's size.
- `ImageBlock.TakesAnchorLine = false` places a floating image without the empty anchor paragraph (MigraDoc's
  behaviour); the default keeps Word's. DOCX and ODT keep the anchor paragraph and report it.

### Tables

- `TableBlock.CellPaddingHorizontal`/`CellPaddingVertical` and `TableCell.PaddingHorizontal`/`PaddingVertical` set
  left/right and top/bottom padding apart; `TableBlock.LeftIndent` (negative allowed) moves the table and its borders.
  Written to DOCX (`w:tcMar`/`w:tblCellMar`, `w:tblInd`), ODT and PDF, and read back from DOCX and ODT (ADR-0040).
- DOCX and ODT tables written with the default padding are read back with 5.4 pt left and right and 0 top and bottom,
  not 5.4 pt on all sides; ODT cells show their table's padding in LibreOffice.

## 1.3.0

### PDF

- Table rows are as far apart as in Word: a horizontal border takes its width (the text starts below it, the table
  ends with its bottom border); before, 0.5 pt borders made Reglet fit about 6 % more rows on a page than Word.
- A floating image or shape takes the line of its own anchor paragraph, as in Word and LibreOffice: text after a
  logo in front of the text (for example as the first block of a header) no longer moves up by one line.
- A paragraph that breaks onto the next page beside a floating image no longer indents its last line there.

### Packaging

- The release workflow publishes the facade `Reglet` only after nuget.org lists its dependencies; with 1.2.0 a restore
  right after the release could fail because `Reglet` was listed before `Reglet.Html`.

## 1.2.0

### PDF

- Paged HTML: `PdfDocumentWriter.WriteHtmlAsync` and `PdfCanvas.WriteHtmlAsync` write the pages of the PDF writer as
  HTML (one SVG page each, real text in reading order, the fonts of the collection embedded as `@font-face`, every image
  once), as a complete document or as a fragment with scoped styles and a class prefix (`PdfHtmlOptions`, ADR-0039).

## 1.1.0

### PDF

- `PdfCanvas`: a PDF drawn page by page at fixed coordinates (text with anchors, lines, rectangles, PNG/JPEG
  images, `Translate`/`SaveState`/`RestoreState`), written with the usual `PdfWriteOptions` (ADR-0037).
- Text measurement (`PdfCanvas.MeasureText`) identical to the drawing; `FontFace.Ascent`, `Descent`, `LineGap`,
  `UnitsPerEm`.
- `ImageInfo.Read`: pixel size and DPI of a PNG or JPEG from its header.
- `PdfInspection.Read`: pages, fonts (embedded, subset) and images of a PDF, for tests.
- `DocumentMetadata.Creator`: written as Info `/Creator` and XMP `xmp:CreatorTool`, read back by the PDF reader.
- A standard font that is only measured, never drawn, is no longer written into the resources.

### Documents

- Floating images and shapes can be anchored to the page, the margin, the column or the paragraph
  (`HorizontalRelativeTo`, `VerticalRelativeTo`) and aligned instead of offset (`HorizontalAlignment`,
  `VerticalAlignment`); written and read in DOCX (`wp:positionH`/`wp:positionV`) and ODT, honoured by the PDF (ADR-0038).

## 1.0.0

The first public release. Reglet creates, reads and converts DOCX, ODT, PDF and HTML documents in .NET 10 with no
dependencies beyond the base class library.

### Documents

- One format-neutral model (`PortableDocument`) with a fluent builder; DOCX, ODT, PDF and HTML writers and readers.
- Text: character formatting (fonts, sizes, colours, highlight, underline styles, strikethrough, sub- and superscript,
  small capitals, spacing, effects), paragraph formatting (alignment, indents, spacing, line spacing, borders, shading,
  tab stops, keep rules), named paragraph and character styles, lists with numbering definitions, links and bookmarks,
  right-to-left scripts (Unicode bidirectional algorithm), hyphenation for the PDF with the patterns of 24
  languages (optional package `Reglet.Hyphenation`).
- Layout: page sizes, orientation and margins per section, section breaks, headers and footers (first, even, odd),
  text columns, footnotes and endnotes, table of contents, table of figures, index, fields (page, page count, date,
  document properties), line numbering, page borders.
- Tables: column widths, merged cells, shading, borders, cell padding and alignment, repeating header rows, row heights,
  nested tables, table styles.
- Graphics: PNG, JPEG and SVG pictures (inline or floating with text wrap), shapes and text boxes, editable charts
  (column, bar, line, area, pie, scatter), barcodes (Code 128, EAN-13, EAN-8, QR code), flow diagrams, display formulas
  (Office Math in DOCX, MathML in ODT).
- Collaboration: comments with replies and resolved state, tracked insertions and deletions.
- Automation: find and replace, document templates with placeholders, conditions and repeating rows or regions, mail
  merge from CSV, JSON, XML or Excel data, merging documents.
- Preservation: unknown content of a read DOCX or ODT is kept when the document is written back unchanged; VBA
  projects (opt-in, never run) and embedded OLE objects are kept as bytes.

### PDF

- Embedded and subset TrueType/OpenType fonts with text shaping, PDF/A-2b and PDF/A-3b, tagged PDF (structure, reading order and alternative texts),
  attachments, page templates and watermarks, annotations, outlines, viewer preferences.
- Encryption (AES-256) with permissions, digital signatures (CMS and PAdES, timestamps, long-term validation data),
  AcroForm form fields, merging and splitting pages, metadata rewrite, text extraction.
- Opt-in structure recovery turns a PDF back into an editable document (paragraphs, headings, lists, tables, columns,
  images, formulas).

### Security and robustness

- Encrypted and signed DOCX and ODT, limits and guards against malicious input (zip bombs, deep nesting, huge
  images), deterministic output, Native AOT and trimming compatible.

### Examples and documentation

- An example gallery of forty runnable programs (`examples/Gallery`), from "Hello World" to an invoice, a report and a
  business letter; a feature matrix per format; architecture decision records.
