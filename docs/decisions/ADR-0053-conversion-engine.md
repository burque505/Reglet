# ADR-0053: Conversion engine, more formats in small phases

Status: Accepted (2026-12-05, product owner: "fang an"; after each phase a code audit); moves the row "Conversion
engine: other formats" of the feature matrix's [Out of scope](../feature-matrix.md#out-of-scope) into scope, phase by
phase. Phases 1 to 3 done.

## Context

Reglet reads and writes DOCX, ODT, PDF and HTML through one format-neutral model, so it already converts between
them (ADR-0032, ADR-0033). The feature matrix lists the rest of a conversion engine as out of scope (size XL):
Markdown beyond the MCP server's subset, TXT, RTF, XPS, DOC, flat OPC, the images EMF/WMF/TIFF/GIF/BMP, HTML to PDF
with a CSS layout, DOCX to image and a layout engine that follows Word. Taken as one piece this is larger than the
library so far; taken as phases most of it is small, because each new format only needs a reader or a writer of the
model that is already there.

## Decision

1. **The engine stays in this repository and under the MIT license.** New formats are new packages beside the
   existing ones (`Reglet.Markdown`, `Reglet.Rtf`, `Reglet.Imaging`, later `Reglet.Doc`), with access to the internals
   of `Reglet.Core` (`ReaderGuard`, limits, fonts) as the other format packages have. They plug into `DocumentFormat`,
   `DocumentReader`, `DocumentWriter`, the MCP tool `convert_document` and the cross-parity tests with the Swift port.
   Small packages join the facade `Reglet`; large ones (DOC, the rasterizer, a CSS layout) stay optional, so an
   application that only writes PDFs does not load them.
2. **Each phase is one release** with its own gate: no dependencies, a fidelity report (what is carried over, what is
   reported), round-trip tests, a check with a foreign reader where one exists (LibreOffice, poppler, Word on request),
   the reader limits of `docs/hardening.md` with a fuzz test, feature matrix, README, `llms.txt`, then the Swift port.
3. **The phases, in this order:**

   | Phase | Content | Size |
   | --- | --- | --- |
   | 1 | Markdown (CommonMark with GitHub tables, task lists and strikethrough) read and written; plain text (TXT) read and written; the MCP server uses the package instead of its own subset | S |
   | 2 | Flat OPC (a DOCX package as one XML file, `.xml` from Word) read and written | S |
   | 3 | BMP, GIF (first frame) and TIFF (baseline: none, PackBits, LZW, Deflate) read and stored as PNG, so every writer takes them | S–M |
   | 4 | RTF written | S–M |
   | 5 | RTF read: character and paragraph formatting, lists, tables, images, fields as text | M |
   | 6 | EMF and WMF translated to the drawing model and drawn in the PDF as vectors; what cannot be translated is reported | M |
   | 7a | Rasterizer, paths: a PDF page from Reglet's own renderer as PNG, filled and stroked paths with anti-aliasing | M |
   | 7b | Rasterizer, text: TrueType and CFF outlines | M |
   | 7c | Rasterizer, images and transparency; DOCX/ODT/HTML to image through the PDF renderer | M |
   | 8 | XPS written from the same page layout as the PDF | M |
   | 9 | DOC (Word 97–2003) read: text, character and paragraph formatting, tables, images; not written | L |
   | 10 | HTML to PDF with a CSS layout: CSS 2.1 block, inline, tables, floats, positioning and paged media; no flexbox or grid | L–XL |

   Phases 1 to 3 start once this ADR is accepted; 4 to 6 follow; from 7 on a phase starts only for a concrete need,
   since each one is as large as a whole format so far.
4. **Stays out**, also after this ADR: a layout engine that follows Word's line and page breaks (the compatibility
   promise of `scope.md` excludes pixel-identical output), writing DOC, reading XPS, OCR, and every other format
   without a documented subset and fidelity report.

## Phase 1: Markdown and plain text (2026-12-05)

- **Package `Reglet.Markdown`** (Core, Html) with `MarkdownDocumentReader`/`MarkdownDocumentWriter`,
  `TextDocumentReader`/`TextDocumentWriter`, `DocumentFormat.Markdown` (`.md`, `.markdown`) and `DocumentFormat.Text`
  (`.txt`) in the facade; the MCP server's `create_document` uses it instead of its own subset.
- **Reading goes through HTML.** The parser follows the algorithm of the CommonMark 0.31.2 appendix (block phase with
  open containers, inline phase with the delimiter stack) and writes HTML as the reference renderer does; the HTML
  reader maps that HTML to the model. Markdown and HTML therefore read alike, and raw HTML in Markdown needs nothing of
  its own. The 652 examples of the spec are a test (`MarkdownChecks`); 651 pass. Example 25 names character
  references only HTML5 knows (`&HilbertSpace;`): .NET decodes the HTML 4 set, the others stay as written.
- **GFM extensions:** tables (alignment, escaped pipes, a table interrupts a paragraph, a block start ends it),
  strikethrough with one or two tildes, task list items (`[ ]`/`[x]` read as ☐/☑ in the text, written back as
  `[ ]`/`[x]`) and extended autolinks (`www.`, `http(s)://`, e-mail addresses with the trailing punctuation rules).
  Footnotes are not read: `[^1]` and `[^1]: …` stay text, not a link definition, so nothing is lost.
- **Mapping choices:** the model has no horizontal rule, so a thematic break is a page break (as the MCP server took
  `---` since 1.7) and the writer writes a page break as `---`; a block quote is an indented paragraph, and an indented
  paragraph at the top is written as a block quote (as pandoc reads indentation); a code block is a paragraph in a
  monospaced font and a paragraph in a monospaced font is written as a code block (its language is not kept); images
  are read from `data:` URIs only, nothing is fetched (others leave their alt text and a warning); an ordered list
  starts at 1 (its start number is not kept). The HTML reader now reads `page-break-before/after` (and `break-*`) as
  page breaks and keeps a heading's style name, so an HTML or Markdown heading stays a heading in DOCX and ODT.
- **Writer:** emphasis as `**`/`*`/`~~`, or as `<strong>`/`<em>`/`<del>` where punctuation at an end would keep the
  markers from counting; text that looks like markup is escaped (also `#`, `>`, `-`, `+`, `=` and `1.` at a line
  start); links with `<…>` when the target needs it; images as `data:` URIs (`MarkdownWriteOptions.EmbedImages`);
  footnotes in GFM syntax; tables as pipe tables (an empty header row when the table has none, merged cells and blocks
  other than paragraphs in cells reported); headers, footers and other content without Markdown form reported.
- **Plain text** as Word reads and saves it: a line per paragraph, an empty line an empty paragraph, a form feed a
  page break; list items with `•` or their number and a tab, table cells separated by tabs. The character set: a byte
  order mark, else UTF-8, else Windows-1252 (reported).
- **Limits:** the reader limits of the other formats (input size, blocks, nesting depth, text length of 10 million characters for Markdown and plain text, table cells counted with the rows a wide header fills up); code spans
  find their closer in linear time; the inputs of cmark's pathological tests (nested brackets, emphasis openers,
  backtick runs, reference chains, deep quotes and lists, many tags), several hundred kilobytes each, read in under a second; damaged input
  is a `DocumentValidationException`. An extended autolink whose domain was found invalid is not searched again from a
  later `www.` inside the same domain (after an underscore), which keeps the search linear; GFM would link such a rare
  inner domain.
- **Audit** (after the phase, by an independent review): nine findings fixed with a test each: a table with a wide
  header and many rows filled memory, two autolink cases and long plain text were slow or large, and the writer lost
  structure in five cases (two lists in one item, two adjacent lists of one kind, `!` before a link, a heading ending in
  `#`, a line starting with `|`); also a pipe in code in a table cell, a character reference in a link target and a code
  span of spaces.
- **Audit of the Swift port** (byte-identical output to .NET on 12,000 fuzzed inputs, so the findings held for both):
  three more quadratic cases (many `[` before many links, delimiter-like lines under a paragraph, unclosed inline
  `<!…` declarations and comments), escaped brackets read as a task item, a line break in a table cell, bold around
  strikethrough after a letter, and plain text that looks like a URL or e-mail address read back as a link (the writer
  escapes the `.` of `www.`, the `:` of `http://` and the `@`; escaped characters never join an autolink). Fixed in both
  with tests.

## Phase 2: Flat OPC (2026-12-05)

- **`DocxFlatOpc`** in `Reglet.Docx` converts between a DOCX package and Flat OPC (Word's "Word XML Document", one
  `pkg:package` with a `pkg:part` per part, its name and content type; XML parts inline in `pkg:xmlData`, others in
  Base64 in `pkg:binaryData`; the `mso-application` instruction lets Windows open it with Word). The conversion is part by
  part, without the model: every part comes back (XML parts equal as XML, binary parts byte for byte).
- **Reading:** the DOCX reader recognises Flat OPC by its content (XML instead of a ZIP or compound file) and reads the
  package it describes, which is also the preserved source: an unchanged document is written back as that package.
  `DocumentFormat.FlatOpc` with the extension `.xml` in the facade.
- **Writing:** `DocxWriteOptions.FlatOpc` writes the package as Flat OPC. Not with encryption or a signature: the parts
  are XML that a reader serializes again, so a signature over their bytes would not hold.
- **Checks:** part names absolute without empty or dot segments, no part twice, at most 10,000 parts, the decoded size
  limit of the other packages, no DTD, the XML depth limit; malformed and damaged files are a
  `DocumentValidationException`. LibreOffice has no Flat OPC import, so there is no foreign reader here; the restored
  package passes the validator, and Word is left to the product owner's check.
- **Audit:** namespaces declared above a part's root (on `pkg:package` or `pkg:xmlData`) are carried into the part, so
  `mc:Ignorable` keeps its prefixes; a part with more than one element is a validation error; the file is refused
  beyond the decoded limit plus Base64 and markup before it is parsed; signature parts and their origin are left out
  of Flat OPC (they cover part bytes that Flat OPC does not keep); line ends in text are written as character
  references; duplicate content type entries are taken as the reader takes them; UTF-16 files are recognised. Comments
  and processing instructions outside a part's root element cannot be held by `pkg:xmlData` and are lost.


## Phase 3: BMP, GIF and TIFF (2026-12-05)

- **`ImageConversion.ToPng(bytes)`** in `Reglet.Core` (not a package of its own as planned: every reader needs it, and
  the readers depend on Core only) decodes by signature: BMP (core and info headers up to V5; 1, 4, 8 bits with a
  palette, 16, 24, 32 bits, bit fields with alpha, RLE4/RLE8, top-down), GIF (87a/89a; the first frame on the logical
  screen, LZW, interlacing, the transparent colour; further frames reported) and baseline TIFF plus its common
  extensions (the first page; none, PackBits, LZW, Deflate, the horizontal predictor; strips or tiles; white- and
  black-is-zero grey, palette, RGB, CMYK; 1 to 16 bits; extra alpha samples, associated alpha un-multiplied; both byte
  orders). The PNG encoder moved from the PDF reader to Core and is shared.
- **Readers:** DOCX and ODT convert media parts named `.gif`, `.bmp`, `.dib`, `.tif`, `.tiff` (decided by the bytes'
  signature), HTML (and so Markdown) `data:` URIs of `image/gif`, `image/bmp`, `image/tiff`. A picture that cannot be
  decoded is reported and left out, as other unreadable pictures.
- **Not decoded** (an `ImageException`): TIFF with JPEG, fax or other compression, separate planes, floating-point
  samples, YCbCr; BMP with embedded JPEG or PNG.
- **Checks:** 29 fixtures written by Pillow, libtiff (`tiffcp`: predictor, tiles, big-endian) and macOS `sips`, plus
  hand-made BMPs (RLE, 16-bit bit fields, V5 alpha), decode to the pixels those decoders see
  (`tools/generate-image-fixtures.py`); sizes beyond `MaxImagePixels` (also of a GIF frame or a TIFF tile) are refused
  before anything is allocated; damaged copies of every fixture give an `ImageException` or a picture.
- **Audit:** a zlib error (preset dictionary) escaped as `ZLibException` and stopped a reader — now an
  `ImageException`; only the TIFF tags the decoder uses are read, the first of each (thousands of large arrays cost
  gigabytes); tiles far larger than the image are refused and only the rows inside the image are decoded; a GIF frame
  below its screen decodes only the screen's rows; the PNG encoder writes from the pixels without further copies; the
  readers take a picture's type from its bytes (a JPEG named `.gif` was typed PNG and made writing fail; bytes of no
  picture are reported and left out); FillOrder 2, the Orientation tag, strips without byte counts, a GIF without a
  colour table (grey levels) and 16-bit palettes are decoded as libtiff and Pillow do; an HTML `data:` image that cannot
  be read is reported once.
- **Audit of the Swift port** (same pixels as .NET on 89 inputs): strips that share their bytes and run to the end
  of the file were copied per strip for Deflate and fill order 2 (quadratic; now read in place, copies bounded); a GIF
  frame far off a zero-size screen wrapped to a 1 × 1 picture (now refused by the pixel limit); a GIF, BMP or TIFF
  preview of an embedded object or raster fallback of an SVG in DOCX was typed PNG without being converted.

## Consequences

- Reglet becomes a converter between the common office formats without a new repository, package line or license.
- The model will grow where RTF, DOC and EMF need what it lacks; such changes go into the phase that needs them.
- The facade grows by the small packages only; the size of an application that writes PDFs stays as it is.
- Every phase adds work to the Swift port; it follows each release as before.
