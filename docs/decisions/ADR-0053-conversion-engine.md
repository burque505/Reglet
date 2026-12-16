# ADR-0053: Conversion engine, more formats in small phases

Status: Accepted (2026-12-05, product owner: "fang an"; after each phase a code audit); moves the row "Conversion
engine: other formats" of the feature matrix's [Out of scope](../feature-matrix.md#out-of-scope) into scope, phase by
phase. Phases 1 to 9 done; phase 10 in steps (10a to 10e done). Amended 2026-12-15: flexbox (phase 14) is in
scope, see [Phase 14](#phase-14-flexbox-amendment-2026-12-15); grid stays out until an amendment of its own.

## Context

Reglet reads and writes DOCX, ODT, PDF and HTML through one format-neutral model, so it already converts between
them (ADR-0032, ADR-0033). The feature matrix lists the rest of a conversion engine as out of scope (size XL):
Markdown beyond the MCP server's subset, TXT, RTF, XPS, DOC, flat OPC, the images EMF/WMF/TIFF/GIF/BMP, HTML to PDF
with a CSS layout, DOCX to image and a layout engine that follows Word. Taken as one piece this is larger than the
library so far; taken as phases most of it is small, because each new format only needs a reader or a writer of the
model that is already there.

## Decision

1. **The engine stays in this repository and under the MIT license.** New formats are new packages beside the
   existing ones (`Reglet.Markdown`, `Reglet.Rtf`, `Reglet.Imaging`, `Reglet.Doc`), with access to the internals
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
   | 10 | HTML to PDF with a CSS layout: CSS 2.1 block, inline, tables, floats, positioning and paged media; no flexbox or grid (flexbox added by phase 14) | L–XL |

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

## Phase 4: RTF written (2026-12-07)

- **Package `Reglet.Rtf`** (Core only, in the facade) with `RtfDocumentWriter` and `RtfWriteOptions`;
  `DocumentFormat.Rtf` (`.rtf`). Reading followed in phase 5. The MCP tools `create_document` and `convert_document` write `.rtf`.
- **The file** is RTF 1.9 in ASCII: `\ansicpg1252`, everything beyond ASCII as `\uN?` (`\uc1`), so readers without
  Unicode show `?` instead of wrong characters. Fonts, colours, lists and revision authors are collected while the body
  is written, and the header tables hold what the body used.
- **Formatting is stated in full.** Every paragraph starts with `\pard\plain` and states its resolved formatting
  (named style, direct formatting, document defaults, as the PDF writer resolves them), every run its resolved character
  formatting: RTF readers do not apply the style sheet to the text. The style sheet names Normal, `heading 1`–`6` (with
  their outline level) and the document's paragraph styles, with their formatting for Word's style list; character
  styles are resolved into the runs and not named.
- **Mapping choices:** lists through the list table, one list per numbering definition with its nine levels (format,
  start, suffix, bold or coloured number), the number also as `\listtext` for readers without list tables; lists of one
  definition continue each other's numbers, as in DOCX. Tables as rows with `\cellx` edges from the shared column
  layout; a horizontal merge is one wider cell, a vertical one `\clvmgf`/`\clvmrg`; nested tables with `\itap`,
  `\nestcell` and `\nestrow`; an empty paragraph between two tables keeps them apart; cell padding in Word's reading
  (`\clpadl` is the top). PNG and JPEG pictures as `\pngblip`/`\jpegblip`, an SVG through its raster fallback. A page
  or column break starts the next paragraph, as Word writes it. Fields (`PAGE`, `NUMPAGES`, `DATE`, `DOCPROPERTY`,
  `DOCVARIABLE`, `PAGEREF`, general fields with their result), links as `HYPERLINK` fields (`\l` for `#bookmark`),
  bookmarks, index entries, footnotes and endnotes, comments as annotations over their range, tracked insertions and
  deletions with author and date, headers and footers (first page, even pages), sections with page size, orientation,
  margins, columns, line numbers, page number start and start type; title, subject, author, keywords, creation date,
  custom properties and document variables.
- **Reported:** a table of contents is a `TOC` field without entries (Word fills it when fields are updated); a floating
  picture is written in line; comment replies are comments of their own and the resolved state is lost. Not written
  (reported): page borders, picture cropping, SVG without a fallback, alignment tabs (a plain tab), charts, equations,
  shapes, positioned areas, form fields, diagrams, canvases, embedded objects, rounded table corners.
- **Checks:** `RtfChecks` (escaping, well-formed groups, facade); LibreOffice opens a document with every mapped
  feature and saves it as DOCX, and Reglet reads back the heading, character formatting, Unicode, alignment and indent,
  link, footnote, bookmark, numbered and nested list, header row, merged and nested cells, cell background, picture,
  comment, insertion and deletion, header with page number, landscape section, margins and title; macOS reads the text
  (TextEdit's reader). The 41 DOCX files of the example gallery, written as RTF and read by LibreOffice, give the same
  words as the plain text writer, apart from footnote numbers and a date field the text writer leaves out. The writer
  fuzzer covers RTF (5,000 seeds: ASCII, balanced groups); 200,000 paragraphs and a table of 20,000 rows are written in
  0.7 s. Word (checked by the product owner on 2026-12-07) shows the sample as written: heading, character
  formatting, Unicode and emoji, tab and line break, footnote, page reference, nested list, merged, coloured and nested
  cells, picture, comment and tracked changes, header with page number, footnote text, footer, landscape section
  and title. A link keeps the formatting of its runs, as in
  DOCX: neither writer adds Word's blue underlined link style.
- **Found on the way:** the plain text writer numbered every list `1.`, `2.` … whatever its format, start and level; it
  now follows the level's format and start, a nested list its own level, and lists of one definition continue (as Word
  saves plain text). List number formatting moved from the PDF renderer to Core (`ListNumbers`, `ListCounters`) and is
  shared.
- **Audit** (after the phase, by an independent review, each case checked in LibreOffice): eight findings fixed with a
  test each: a run that switched off what its paragraph switched on (bold, hidden …) kept it, as the paragraph mark's
  formatting reached the run (every run now starts with `\plain`); a section without a header showed the previous
  section's (it now gets an empty one, as in DOCX); with even pages on, a section without even bands lost its header on
  even pages (it repeats its default one); two tables in a list item or a cell joined into one; a nested table was as
  wide as the whole outer table; index entries came back with an empty subentry (now `XE` fields); a field argument
  with a backslash was cut; a semicolon in a font, style or author name ended its entry. Also: a list in a table cell
  starts at the top level again, overlapping tracked changes give a run to the change opened last, and the plain text
  writer keeps writing a list without a numbering definition as bullets.

## Phase 5: RTF read (2026-12-07)

- **`RtfDocumentReader`** in `Reglet.Rtf`; `DocumentReader` reads `.rtf` and the MCP tools `read_document` and
  `convert_document` take it. One pass over the bytes with a stack of group states (character and paragraph formatting,
  destination, the context: body, note or header), no tree of the file in memory; a second pass only when the file
  has comments with a range, to know each comment before its range starts.
- **Text:** `\ansicpg`, the font's `\fcharset` and `\mac` pick the code page for `\'hh` (Windows code pages through
  `CodePagesEncodingProvider`, double-byte ones included); `\u` with the fallback skipped by `\uc`, surrogate pairs;
  `\upr` takes its Unicode part; special characters (`\~`, `\-`, `\_`, dashes, quotes, `\tab`, `\line`); control
  characters are dropped, a lone surrogate becomes U+FFFD.
- **Formatting:** runs with font, size, colour, bold, italic, underline, strike, caps, small caps, hidden, super- and
  subscript, raised and lowered text, spacing, highlight and language; a value equal to the document default
  (`\deff`, `\defchp`) is not repeated in every run. Paragraphs with alignment, indents, spacing, line spacing, keep
  options, tab stops, borders and shading; a heading by `\outlinelevel`, the style's outline level or a style named
  `heading N`; the paragraph's style name.
- **Lists** from the list and override tables (format, start, level text, indent per level), and WordPad's older
  `\pn` lists; a paragraph after an item with the item's text indent continues it. **Tables:** the grid is the union of
  all `\cellx` edges, so a wider cell spans columns; `\clmgf`/`\clmrg` and `\clvmgf`/`\clvmrg` merge; nested tables
  from `\itap`, `\nestcell`, `\nestrow` and `\nesttableprops`; header rows, row heights, cell backgrounds, vertical
  alignment and borders (one table border when all cells agree); Word's default position (`\trleft` = -gap) is no
  indent. **Pictures:** PNG and JPEG from `\pict` in hex or `\bin`, with size and scale; the `\shppict` picture wins
  over its `\nonshppict` fallback; WMF, EMF and other kinds are reported (phase 6).
- **Fields:** `HYPERLINK` (with `\l`) becomes a link if the target is allowed (as the other readers decide), `PAGE`,
  `NUMPAGES`, `DATE` without a picture switch, `PAGEREF`, `DOCPROPERTY`, `DOCVARIABLE` and `XE` their inlines, any
  other field keeps its code and result. A `TOC` field without entries becomes a table of contents; one with entries
  stays as their text, with a warning. Bookmarks (a range or a point), footnotes and endnotes, comments with author,
  initials, text and range (`\atrfstart`/`\atrfend`) or at a point, tracked insertions and deletions with author and
  date (`\revtbl`, DTTM). Headers and footers (first page with `\titlepg`, even pages with `\facingp`) carry over
  to the next section as in Word, an empty one ends them; sections with page size, orientation, margins, columns,
  line numbers, page numbering and start type; title, subject, author, keywords, creation date, language, custom
  properties (`\userprops`) and document variables.
- **Limits** (`docs/hardening.md`): source size as for every reader, groups 1024 deep, tables 64 deep, text, blocks
  and table cells as `ResourceLimits`, pictures by the media budget; a file that does not start with `{\rtf` is
  refused. Everything else damaged is read as far as it goes: a missing `}` closes at the end.
- **Checks:** `RtfReadChecks`: the phase 4 sample written by Reglet, by LibreOffice (from the DOCX) and by macOS
  (`textutil`, from the DOCX) read back with its features (LibreOffice's RTF drops the header row mark, its DOCX keeps
  it); hand-written RTF for code pages and Shift-JIS, `\u`/`\uc`, special characters, paragraph formatting, Word's
  table layout, WordPad lists, a list continuation, fields, a point comment, header inheritance and first-page headers,
  `\bin` pictures and a metafile; 1,500 damaged copies of the sample (bytes changed, cut, pieces of RTF inserted)
  each read or refused with a `DocumentValidationException` in under 2 s; 200,000 paragraphs in 0.3 s and 20,000 rows
  in 0.2 s. The writer fuzzer reads every RTF it writes (3,000 seeds, no finding); its documents keep their words
  through RTF except where the writer reports or cannot place content (nested notes, comments in notes, a cell beyond
  the grid) and where RTF has no grid of its own (a span over columns no row splits reads as one column). The gallery's
  37 readable DOCX files written as RTF by Reglet read back with the same words as the DOCX; written by LibreOffice,
  36 do (LibreOffice writes the form example's fields as plain text). RTF saved by Word itself is not checked yet.
- **Found on the way:** the writer now writes `\defchp` with the default font size (readers otherwise assume 12 pt)
  and drops a page or column break left at the end of a footnote instead of moving it into the text after it. The
  list collector of the DOCX reader moved to Core (`BlockCollector`) and is shared.
- **Audit** (after the phase, by an independent review with 30,000 mutated files): seven findings fixed with a test
  each: row definitions with thousands of `\cellx` edges made every row that wide outside the cell limit (now at most
  1,000 edges a row, and the cells they add count, as do the tables nested cells open); each `\tx` copied the tab stops
  before it (at most 64 a paragraph, as in Word); a group inside a style or font entry (Word's `\keycode`, `\panose`)
  started a new entry, so a style with a keyboard shortcut made body text a heading and a Japanese font lost its
  character set; page and column breaks and sections did not count against the block limit; an index entry the model
  refuses, a negative space before and more than 12 columns rejected the whole file (now a warning or the nearest
  value); a picture in a field result (`INCLUDEPICTURE`) was replaced by the field. Not changed: a field nested in a
  field's code joins its result into the outer code.

## Phase 6: EMF and WMF (2026-12-07)

- **Translated to SVG, not to a new drawing model.** SVG is the vector picture the model already has: the PDF writer
  draws it as vectors through its SVG converter, and DOCX, ODT and HTML write it. A metafile therefore becomes an
  `ImageBlock` of type SVG when it is read, sized in points as its frame (EMF) or placeable bounds (WMF) say.
  `ImageConversion.ToSvg(bytes, warnings)` and `IsMetafile` (Core: `Metafile`, `MetafileCanvas`, `EmfPlayer`,
  `WmfPlayer`) are public, as `ToPng` is.
- **The translation** plays the GDI records into a device context: map modes (fixed, isotropic, anisotropic), window
  and viewport, world transformations, SaveDC/RestoreDC; pens (cosmetic and geometric, styles, user dashes, caps,
  joins, miter limit), solid and hatched brushes (an SVG pattern), pattern brushes as the average colour of their
  bitmap (reported unless it is one colour), palettes; lines, polylines, polygons, poly-polygons, Béziers, PolyDraw,
  rectangles, round rectangles, ellipses, arcs, chords, pies, AngleArc (arcs become Bézier curves before the
  transformation, so a sheared mapping stays exact); path brackets filled, stroked or used as a clip; clipping by
  rectangles, excluded rectangles, regions and paths (nested `<g clip-path>`); text (ExtTextOut, TextOut,
  SmallTextOut) with font, weight, italic, underline, strike-out, escapement, alignment, the current position, cell
  widths (one `<text>` stretched to their sum, or one a character when the widths jump or ETO_PDY moves glyphs up),
  an opaque or clipping rectangle, the code page of the font's character set and the Symbol font's Greek letters;
  bitmaps (StretchDIBits, BitBlt, StretchBlt, SetDIBitsToDevice, AlphaBlend with the bitmap's alpha, WMF StretchDIB,
  DIBBitBlt, DIBStretchBlt, PatBlt) as embedded PNG, JPEG or PNG bits as they are; SRCAND and SRCPAINT stand in as
  white and black made clear.
- **Not translated (reported once a kind):** EMF+ records (a dual picture is drawn from its GDI records; one that only
  EMF+ draws is refused), gradient fills, other raster operations, framed and inverted regions, flood fills,
  PolyTextOut, WMF device-dependent bitmaps and region clips, text given as glyph numbers, widened paths. A hatched
  pen is drawn in its colour.
- **Readers:** DOCX and ODT parts named `.emf`/`.wmf` (the bytes decide), RTF `\emfblip` and `\wmetafile` (sized by
  `\picwgoal`/`\pichgoal`), and the preview of an embedded object in DOCX and ODT. `EmbeddedObject.Preview` may now be
  an SVG: ODT writes it as the object's replacement, DOCX writes a placeholder and reports it (Word shows no SVG in
  the VML picture of an object). The PDF draws an inline SVG as vectors now too, its raster fallback only standing in
  when it cannot be converted.
- **Sizes:** an EMF without a frame takes its bounds; a WMF without a placeable header takes its first window in
  screen pixels (96 an inch), or else what its records draw; a window with a negative extent turns its axis round.
- **Checks:** `MetafileChecks`: a picture drawn by LibreOffice (`--convert-to emf|wmf` from an SVG) keeps its shapes,
  colours and text; hand-built records for each feature (mappings, world transformation, arc directions, pies, round
  rectangles, hatches, geometric pens, clipping with SaveDC, path brackets, rotated and stretched text, bitmaps with
  source rectangles and alpha, PatBlt, palettes, PolyDraw, SmallTextOut, pattern brushes, EMF+); the DOCX, ODT and
  RTF readers; the PDF draws without image objects. Compared by eye with LibreOffice on the 84 EMF and WMF files of
  its own test suite: the same pictures except where LibreOffice draws EMF+ or what is reported above (and
  AngleArc, which LibreOffice turns by SetArcDirection and GDI does not).
- **Limits:** the translation is bounded by `MaxImageBytes` (an SVG beyond it is refused) and the bitmaps of one
  picture by `MaxImagePixels` together; 1,024 saved device contexts and 16 nested clips; damaged records are skipped
  and reported, a record size past the end stops the picture. 1,200 damaged copies give an SVG that parses or an
  `ImageException`.
- **Found on the way:** the SVG converter ignores `transform` on `<image>` (the translation places pictures through a
  group); `-0` no longer appears in numbers it writes. The RTF reader dropped a damaged metafile without a word; it
  reports it now.
- **Audit** (after the phase, by an independent review): six findings fixed with a test each: an overflowing
  character count, an `int.MinValue` source size and a short font record escaped as other exceptions (every damage
  is now reported and the record skipped, or an `ImageException`); text placed a character at a time summed its
  widths again for each character (quadratic, now running sums and the size checked per character); an open path did
  not count against the size limit; a full WMF object table was searched for each new object (now a set of free
  slots). The PDF also converted an object's SVG preview again each time it was laid out. Not changed: an ODT
  preview is parsed as SVG before it is decoded.

## Phase 7a: Rasterizer, paths (2026-12-07)

- **Package `Reglet.Imaging`** (Core, Fonts, Pdf; not in the facade) with `PdfRasterizer.RenderPage`, `RenderPages`
  and `CountPages` (a `Stream`, `PdfRasterOptions` with resolution and password) and `PdfPageImage` (PNG, size,
  warnings). It draws the content stream of a page, so it takes any PDF, not only Reglet's; DOCX, ODT and HTML follow
  in 7c through the PDF writer. The MCP server gets a tool then, when a page shows its text.
- **The rasterizer** is a scanline coverage rasterizer: 16 sample lines a pixel row, each crossed exactly in x, the
  non-zero and even-odd rules, so edges are anti-aliased in both directions. Curves are flattened to 0.2 pixels.
  Strokes are outlined in user space (a stretched mapping stretches the line) as polygons that all turn the same way
  and are united by the non-zero rule: butt, round and square caps, miter (with the limit), round and bevel joins,
  dash patterns with phase. As in Acrobat and poppler no line is thinner than a pixel, and lines up to 1.5 pixels are
  drawn one pixel wide through pixel centres (stroke adjustment). Colours are composited over white in RGB.
- **The content:** `q`/`Q`, `cm`, line state, `gs` (line state, dashes, constant opacity `CA`/`ca`), path operators,
  all fill and stroke operators, `W`/`W*` (a rectangle clips by its box, any other shape by a coverage mask), grey,
  RGB, CMYK, ICC-based (by component count), Cal, indexed, separation and DeviceN (grey by ink, reported) colours,
  form XObjects (matrix, box, resources) and the normal appearance of visible annotations (form fields, stamps).
  The page is the crop box, else the media box, turned by `/Rotate`; one pixel more where the size has a fraction, as
  poppler counts.
- **Not drawn yet (reported):** text (7b), images, shadings and patterns (7c); blend modes are drawn as Normal and
  soft masks are not applied (7c).
- **Limits** (`docs/hardening.md`): the image within `MaxImagePixels`; a page may cost a billion units of work
  (a pixel or an edge crossing one, an operator 16, a form 10,000 and its bytes; then the rest is left out with a
  warning, about 2.5 seconds on a laptop), a path a million points, a fill or stroke four million points once
  flattened and outlined, clip masks 256 MB a page (cut to the shape's box; beyond that a clip stands in by its box),
  1,024 saved states, forms 16 deep, dash patterns of 64 entries and 200,000 pieces a subpath.
- **Checks:** `RasterChecks`: pixels of hand-made pages for fills, both rules, anti-aliasing, curves, colours,
  opacity, widths, caps, joins, the miter limit, dashes, stretched and hair lines, clips, forms, annotations, rotated
  and cropped pages, resolution; hostile pages (200,000 full-page fills, 100,000 `q`, a path of 1.1 million points,
  3,000 shaped clips, forms drawing themselves a hundred times each, 1,024 nested shaped clips, a dashed stroke of
  500,000 subpaths, a million annotations) end within the limits in under three seconds each; 1,500 damaged pages give an image or a `DocumentValidationException`.
  With `REGLET_PDFTOPPM` a page of curves, rules, joins, dashes, clips and a rotation matches poppler (mean
  difference 1.4 of 255). The 84 metafile pages of phase 6 drawn in 2 to 35 ms each at 50 dpi, their shapes as
  poppler draws them.
- **Audit:** six findings, all fixed: operators, forms, annotations and lookups decoded did not count as work (forms
  drawing themselves ran exponentially); a clip mask of the whole page for each saved state; strokes and flattening
  unbounded before the fill; the hairline test used the mean scale (a line stretched 100 times across drew one pixel
  wide); a zero-area path of straight sides clipped as its box; coordinates near 1e308 gave NaN coverage. Smaller:
  empty rows counted nothing, the crop box was not cut to the media box, a form without a box took the caller's
  pending `W`. The work weights were measured in the Release build that CI runs (Debug is five times slower).
- **Found on the way:** `PdfDocumentReader.ReadContents` is shared with the rasterizer.

## Phase 7b: Rasterizer, text (2026-12-08)

- **Fonts:** the outlines come from the embedded program: TrueType (`glyf`, also inside OpenType; simple and composite
  glyphs), CFF (Type 2 charstrings, name-keyed with charset and encoding or CID-keyed with FDSelect, also inside
  OpenType) and Type 1 (`FontFile`, PFB or not: eexec, Subrs, flex, `seac`; beyond the TrueType and CFF this phase
  named, since TeX output carries it), or from a Type 3 glyph procedure, run like a form through the font matrix.
  Glyphs are unhinted outlines filled with the rasterizer's coverage, as poppler draws them.
- **Finding the glyph:** a simple font by the glyph names of its encoding (a base encoding or the font's own, with
  `/Differences`; StandardEncoding, WinAnsi, MacRoman, the CFF standard strings and the Macintosh glyph order are
  generated from the tables of fontTools): CFF and Type 1 by name, then by the built-in code; TrueType as ISO 32000-1,
  9.6.6.4 says (the name's character in the (3,1) or (3,10) cmap, its Mac Roman code in (1,0), the `post` names), then
  the symbolic (3,0) cmap with 0xF000, and the code as glyph id in a subset without a cmap, as viewers do. A composite
  font reads codes by the code space ranges of an embedded CMap (Identity-H/V without one; another predefined CMap is
  read as two-byte codes and reported), CIDs by its `cidrange` and `cidchar`, glyphs by `/CIDToGIDMap` or the CFF
  charset. Widths come from `/Widths`, `/W` and `/DW`, for the standard 14 fonts from their metrics.
- **Fonts that are not embedded** (Reglet's own PDFs use Helvetica, Times and Courier so): an installed font stands
  in, chosen from the new `PdfRasterOptions.FontCollection` by the base font's family (also spaced, `TimesNewRoman` as
  `Times New Roman`), else by its class (for Helvetica and Arial: Helvetica, Arial, Liberation Sans, Arimo, Nimbus
  Sans, DejaVu Sans, Noto Sans; Times, Courier, fixed-pitch, serif and other fonts likewise), bold and italic from
  the name, weight, angle and flags. It is stretched across to the PDF's widths, as poppler does, and slanted when only
  an upright face is installed; a bold face is not made up. The default is `FontCollection.FromSystem()`, read once
  a process (491 fonts in 0.25 s on a Mac); `FontCollection.Empty` leaves such text out with a warning. The stand-in's
  characters come from `/ToUnicode` or the glyph names; one it lacks (a Japanese CID font without ToUnicode, say) is
  left out and reported.
- **Text state and operators:** `BT`/`ET`, `Tf`, `Tc`, `Tw` (on the single-byte code 32), `Tz`, `TL`, `Ts`, `Td`,
  `TD`, `Tm`, `T*`, `Tj`, `TJ`, `'` and `"`; the eight rendering modes, the glyphs of one operator filled and stroked
  together (stroked in user space, so the line width follows the CTM) or gathered for the clip `ET` sets (nothing
  shown leaves the clip as it is); vertical writing (Identity-V, `/WMode 1`): glyphs hang from their vertical origin
  by `/DW2`, a glyph's own `/W2` is not read.
- **Limits** (`docs/hardening.md`): a glyph has at most 65,536 points; composite glyphs nest 8 deep with 1,024
  components; a charstring runs 100,000 operators at most, subroutines 10 deep; an embedded CMap keeps 65,536
  mappings and 256 code space ranges. Loading a font costs 10,000 units of work, a glyph 16, and each charstring
  operator, point and component read one more; a font program is read once a page however many fonts share it, a
  glyph once a font.
- **Checks:** `RasterChecks` (`RasterChecks.Text.cs`): fonts made in the test whose pixels are known: TrueType
  squares, a contour of off-curve points only, a composite of scaled copies, CID glyphs; CFF and Type 1 glyphs, one from
  a subroutine and an accented character by `seac`; Type 3 glyphs in the fill colour; a stand-in stretched to the
  widths, none installed, Helvetica by its class; `TJ`, `Tc`, `Tz`, `Ts`, `TL`; stroked, invisible and clipping text;
  vertical text; damaged programs, an unknown font, composites and subroutines that call themselves, 1,500 mutated
  fonts; hostile pages (300,000 glyphs in one `TJ`, a Type 3 glyph showing itself, 20,000 font names, composites of
  65,025 components, 65,535 costly CFF glyphs, which the work limit stops after two seconds). With `REGLET_PDFTOPPM`
  the three program fonts match poppler (mean difference 1.3 to 1.4 of 255). `REGLET_RASTER_CORPUS` draws a folder of
  PDFs, compares each page with poppler and, with `REGLET_RASTER_WRITE=1`, writes the reference images the Swift port
  is compared with: the 42 gallery files and third-party ones (Word TrueType subsets, TeX Type 1C fonts, CID TrueType,
  Type 3) come within a mean of 0 to 6 where no picture is missing; the larger differences are poppler's: its stand-in
  for Helvetica-Bold has regular weight, and it rounds the edges of hairlines (a 0.35-pixel table rule lands a row
  lower).
- **MCP:** `render_pdf_page` draws a page as a PNG (1 to 600 dpi), as phase 7a planned once pages show their text.
- **Audit** (an independent review of the font code): five findings, all fixed: the points of a cached glyph were
  copied for every use without counting (invisible or clipping text of a large glyph ran on; now four units a point,
  and appending stops at the path's limit); Type 1 subroutines were decrypted again on every call (now once); CID
  fonts read the subroutines of a shared Private dict once per font dict (up to 256 copies); matching a code against
  the code space ranges cost far more than it counted (now by length and binary search); a four-byte code beyond any
  CID and a glyph name for a lone surrogate (`uniD800`) failed the whole page (CIDs are 16-bit, beyond is CID 0;
  `PdfGlyphNames` gives no character for a surrogate, which also mends text extraction). Smaller: a font dict's
  `/FontMatrix` in a CID-keyed CFF font is applied. Type 3 glyphs in a clipping mode are drawn but do not clip.
- **Found on the way:** `PdfFontDecoder.SimpleWidths` and `CidWidths` are shared with the rasterizer; text in a font
  missing from the resources is reported.

## Phase 7c, first step: images (2026-12-08)

- **Steps:** 7c is split in four, each with its Swift port: images (this step), shadings and patterns, transparency
  (blend modes, soft masks in the graphics state, groups), then DOCX, ODT and HTML as images.
- **Images:** image XObjects and inline images (abbreviations spelled out, data up to `EI`, unfiltered data by its
  length), 1 to 16 bits a sample (16-bit by the high byte, as poppler reads them), every colour space the rasterizer
  knows, `/Decode` arrays, stencil masks in the fill colour, colour-key masks, explicit masks (`/Mask` as a stream) and
  soft masks (`/SMask`, with `/Matte`). Decoded images are kept for the page (256 MB).
- **JPEG:** an own decoder: baseline and progressive Huffman coding, 8 bits, any sampling factors, restarts, the
  Adobe and JFIF colour conventions and `/ColorTransform`. It decodes as libjpeg-turbo does by default (the integer
  inverse DCT, triangle upsampling of 2:1 components, the integer YCbCr tables), so that pages match the viewers built
  on it: 15 fixtures made by PIL and `cjpeg` (4:4:4, 4:2:2, 4:2:0, 1×2, 4×2 and mixed sampling, restarts, grey, RGB
  without transform, CMYK, YCCK) decode identically to libjpeg-turbo 3.2, sample for sample. Arithmetic, lossless,
  hierarchical and 12-bit JPEGs are reported as images that cannot be decoded; JPEG 2000 and JBIG2 as not drawn (JBIG2
  since phase 7d drawn).
- **CCITT fax:** an own decoder for Group 3 one-dimensional (with or without EOLs, byte-aligned or not), Group 3
  two-dimensional (with fill bits too) and Group 4, from the code tables of ITU-T T.4 and T.6: five fixtures libtiff
  encoded decode identically. Damaged data ends the image there; the rows not decoded stay white.
- **Placed as poppler's Splash places them** (measured with `pdftoppm`; pages should look as a common viewer shows
  them): an upright image covers the pixels from the floor of one corner to one past the floor of the other, with hard
  edges; shrinking averages the source samples of Bresenham steps (the sum times ⌊2²³/n⌋, shifted back), growing
  four times or more repeats samples, growing less interpolates bilinearly (the position accumulated step by step,
  truncated across and then down; `/Interpolate` always); upside-down images likewise. Any other placement scales the
  image to its bounding box and fills each row from the floor of the left edge to one past the floor of the right edge,
  taking the scaled pixel under each pixel centre. A clip box clips an image by whole rows, and across by quarter
  pixels with Splash's anti-aliasing gamma of 1.5.
- **The page as pdftoppm composes it:** the page now has an alpha channel and starts transparent; every paint goes
  through Splash's pipe (the source's alpha over the page's, the colour divided by the resulting alpha, truncated), and
  the page is laid on white at the end (rounded). Colour components are quantized as poppler quantizes them (16.16
  fixed point, truncated, then rounded to a byte: 0.1 is 25). Device CMYK becomes RGB through the RGB of the sixteen
  ink combinations as the U.S. Web Coated (SWOP) profile shows them (cyan 0/173/239, black 35/31/32; the values xpdf
  and poppler use) instead of (1 − c)(1 − k); images truncate after it, as poppler does. Paths and text change by at
  most one step where pixels are partly covered; CMYK black is now the press black.
- **Limits** (`docs/hardening.md`): 50 million pixels an image; a JPEG 128 million samples before anything is
  allocated, its scans together sixteen times its blocks plus a million; decoding costs an image's pixels and bytes,
  drawing it the pixels painted and the samples averaged; a rotated image's box above 65,536 pixels a side or 64
  million in all is sampled straight from the source.
- **Checks:** `RasterChecks.Images`: the JPEG and fax fixtures against libjpeg-turbo and libtiff; placement, columns
  and rows of Bresenham steps, bilinear values, box averages, rotated, flipped and mirrored images, a clip box; a Decode
  array, 4-bit indexed, 1-bit and 16-bit images, CMYK; stencil, soft, colour-key and explicit masks, fill opacity,
  inline images (abbreviations, a hex filter, a named colour space); a JPEG and a Group 4 image at one pixel a sample,
  identical to the decoders' references; warnings; 1,500 damaged JPEGs, 1,000 damaged fax streams and 300 damaged pages;
  hostile pages (an image drawn 200,000 times, a million pixels shrunk 2,000 times, an image turned and enlarged ten
  million times, an inline image without `EI`, a soft mask that is its own image, 50,000 progressive scans) end in time.
  With `REGLET_PDFTOPPM` four pages (placement, JPEG, masks, fax) match poppler to a mean difference of at most 0.001
  (a few samples one step off). The corpus keeps its means; `REGLET_RASTER_DPI` sets its resolution.
- **Audit** (an independent review of the image code): four serious findings, all fixed with a test each: sides whose
  product overflows passed the pixel limit and divided by zero (each side is checked first); an image zoomed a billion
  times built its scaling maps from its origin, gigabytes per draw (now for the visible pixels only, and counted); the
  fax decoder searched the reference line from its start at every code, quadratic in a row of many changes (now a
  running index, and a row has at most a change a pixel); JPEG scans of no components looped over every block for free
  (refused). Smaller: a JPEG's pixels are checked in its frame and its decoding counted twice its samples; the colour
  conversion of many-component images and the maps of rotated images count; a fax is decoded at its own width and
  cut to the image's, rows beyond the data stay white; an indexed image of spot colours warns once. Found by the
  tests: an image without alpha averaged a constant 255 to 254 when shrunk (it has no alpha to average).
- **Not drawn yet (reported):** JPEG 2000 and JBIG2 images, shadings, patterns, blend modes, soft masks in the graphics
  state (shadings and patterns since the second step).
- **Found on the way:** `PdfFile.BuildFilters` is shared with the rasterizer, which decodes a stream's filters up to
  its image filter. A table page of the gallery differs from poppler by a mean of 21 since 7b; its text lands a pixel
  apart (poppler's own stand-in font), which images do not change.

## Phase 7c, second step: shadings and patterns (2026-12-08)

- **Functions** (`PdfFunction`): sampled (type 0, 1 to 32 bits, multilinear between the samples as poppler
  interpolates; `/Order 3` is read as linear), exponential (type 2), stitching (type 3) and the PostScript calculator
  (type 4: the operators of ISO 32000-1 table 42, `if`/`ifelse` compiled to forward jumps, a stack of 100). Inputs are
  clipped to `/Domain`, outputs to `/Range`; a function that cannot be read is null and its user falls back.
- **Spot colours:** Separation and DeviceN now go through their tint transform into the alternate space, as viewers
  show them, instead of a grey by ink; `/None` paints nothing. A space is read once a page (a tint transform may be a
  large sampled function). Lab stays grey (phase 7c-3 or later).
- **Shadings** (`sh`, and patterns of type 2), all seven types. As Splash does (measured with `pdftoppm`): an axial,
  radial or function-based shading takes its colour at each pixel's top left corner mapped back into shading space;
  outside its extent (no `/Extend`, outside the domain) it paints nothing; `/BBox` clips it. Univariate shadings
  sample their function at 1,024 places along the axis and interpolate (poppler caches likewise). The radial parameter
  is the largest s whose circle passes through the point with a radius of at least 0. Meshes (4 and 5) and patches (6
  Coons, 7 tensor; the Coons inner points by the formula of 8.7.4.5.8, patches cut into a grid of triangles of about
  two pixels, 64 a side at most, the colour bilinear in u and v) are filled triangle by triangle into a buffer over the
  visible pixels: every pixel a triangle touches, from the floor of its extent to the floor of the other end (as images
  are placed), the colour affine across it at the pixel's corner, kept within the triangle. Each vertex of types 4 and
  5 starts on a byte, and each patch, as poppler reads them. `/Background` and `/AntiAlias` are ignored, as poppler
  ignores them for `sh`.
- **Patterns:** `scn` with a pattern name keeps the pattern (looked up in the resources where it is set) and, for an
  uncoloured one, the colour in the underlying space; fills, strokes and text paint with them through the clip, the
  shape's anti-aliasing and the fill opacity. Pattern space is the page's default space, or a form's space when the
  pattern is used in a form (and an annotation's appearance). A tiling pattern's cell is drawn by a painter of its own
  into one tile at the page's resolution along the pattern's axes (copies of the cell whose box reaches into the
  period included, 8 a side at most), and each pixel samples the tile bilinearly, wrapping around. poppler lays its tiles one
  pixel row lower than the pattern's place; this renderer does the same, so that upright tiles match. Turned tiles
  differ in phase and smoothing (poppler draws them as a turned image); their colours and period are the same.
- **Limits** (`docs/hardening.md`): functions nest 8 deep, take 8 inputs and give 32 outputs, a sampled function
  holds 4 million samples, a calculator program 10,000 tokens; each evaluation costs its steps (a calculator step, a
  sample corner); a pixel painted from a pattern or shading costs four units, a mesh pixel two, a patch its grid; a
  tile has at most 4 million pixels and its drawing costs its pixels per copy; patterns nest 3 deep; tiles and mesh
  buffers are kept for reuse for 64 MB a page; tile painters share the page's work and mask limits.
- **Checks:** `RasterChecks.Shading`: the four function types (values, operators, stack operators, refused damage);
  axial (extended, within its box), radial, function-based shadings, a triangle mesh and a Coons patch at known pixels;
  coloured and uncoloured tiling patterns filled and stroked, a shading pattern, a pattern in a form's space; spot
  colours through tint transforms, `/None`, DeviceN; hostile pages (a calculator program of 4,000 steps at every pixel,
  300,000 triangles, a pattern painting itself, a tiny tile with a huge box, a shading drawn 100,000 times) end in
  time; damaged shadings and cut-short meshes warn or draw what they have. With `REGLET_PDFTOPPM`, six pages match
  poppler to a mean difference of 0.000 (function-based shadings, spot colours) to 0.95 (meshes), and a turned tiling
  pattern shows poppler's share of each colour. The real-world corpus draws its shadings (LaunchIcon as poppler).
- **Audit** (an independent review): five serious findings, all fixed with a test each: a tile whose box was
  1e300 units wide counted its copies for ever (now at most 8 a side, a box of no area paints nothing); a stitching
  function naming one function 64 times on 8 levels was read 64⁸ times (functions are now read once a page, by their
  object, at most 256 anew, the bounds checked before the parts); a lattice row of two billion vertices was allocated
  before the data was read (a row longer than the data is not drawn); a tile was allocated without being charged when
  no copy of its cell reached the period; a calculator program was decoded unpaid on every shading drawn (now charged,
  and read once). Smaller: each function evaluation costs its outputs, a stitching the bounds it passes, `copy`,
  `index` and `roll` the values they move, a sampled function's build its bits; an image of fewer pixels than its
  sample values converts pixel by pixel instead of building a table; cached tiles keep their pixels only, not their
  painter, and the cache's bytes are counted for the page; a mesh buffer cut to one clip is made again under a larger
  one; a pattern space set anew forgets the last pattern; `/None` shadings and uncoloured patterns paint nothing;
  shading patterns fill their `/Background` where the shading does not reach, as poppler does; a tile's content goes
  on counting the nesting of the content that uses it; a colour space cut short by the nesting limit is not kept.
  Found by the tests: once the work limit was reached, a shape's remaining pixels still took their colours from the
  pattern (each row now stops); a test of 7c-1 wrote `1e9`, which PDF does not read as a number.

## Phase 7c, third step: transparency (2026-12-08)

- **Blend modes:** all sixteen of ISO 32000-1, 11.3.5 (`/BM` as a name, or an array whose first known name counts, as
  poppler reads it; an unknown name keeps the mode). Each pixel goes through Splash's general pipe: the blend
  function's integer formulas (poppler's `splashOutBlend…`, the non-separable ones with its rounded luminosity and its
  `setSat` order), then `((αI − αs)·cd + αs·((255 − αIm1)·cs + αIm1·cb) / 255) / αI`, truncated. With `pdftoppm` a page
  of every mode over an opaque colour, a half-transparent one and nothing, opaque and at 0.7, matches to the sample.
- **Soft masks in the graphics state** (`/SMask` with `/S /Alpha` or `/Luminosity`, `/G`, `/BC`, `/TR`), as poppler's
  `setSoftMask`: the group is drawn with the matrix in force when the `gs` operator runs, into a buffer of its box's
  pixels; the mask is its alpha, or the luminosity `0.3 r + 0.59 g + 0.11 b` of its colours laid on the backdrop colour
  (only when the group names its colour space, as poppler does; without one, its colours alone), through the transfer
  function; outside the box the backdrop's grey where the group names its space, else 0. The mask is part of the
  graphics state (kept by `q`, given up by `Q`, removed by `/None`); a mask whose group is missing or not a group leaves
  the state's mask as it is. A mask's value scales each pixel's alpha. Isolated masks are kept for reuse by their
  dictionary and everything their group inherits (matrix, colours, spaces, patterns, text state, resources), 16 each.
- **Transparency groups:** a form with `/Group /S /Transparency` gets a buffer of its own only where poppler gives it
  one (`checkTransparencyGroup`): isolated, knockout, an opacity below 1, a blend mode or a soft mask in force, or one
  of these in its own `ExtGState` resources; else it is drawn straight onto the page, as before. The buffer covers the
  box's pixels as `beginTransparencyGroup` rounds them, within the buffer it is drawn into (the page, an enclosing
  group, a tile); the group's content starts with the caller's colours and text state but Normal, opaque, without a
  mask, without the caller's clip (poppler clips the page, not the group) and with a new Splash's line settings
  (width 1, butt caps, miter joins, no dash). An isolated group
  starts transparent; a non-isolated one starts with the colours under it and keeps their alpha as Splash's alpha0
  (corrected within another non-isolated group). The group is then laid onto the page through the caller's clip (a
  pixel passes or not), its alpha as shape with the fill opacity, soft mask and blend mode in force, a non-isolated
  group's backdrop taken back out first (Splash's correction). Annotations' appearances are not drawn as groups, as in
  poppler.
- **Stroke adjustment:** poppler draws groups, soft masks and pattern tiles in a Splash without stroke adjustment
  (only the page has it). There hairlines are no longer set on pixel centres, as poppler draws them; the edges of
  filled shapes, which poppler's 4 × 4 sampling then lets reach up to an eighth of a pixel further, are covered by
  their exact area as everywhere else. With `pdftoppm`, soft masks and groups therefore match to a mean difference of
  0.2 and 0.15, all of it at such edges (a mask's edge in a tile, switching red to white, 3.9).
- **Not as poppler:** knockout groups were drawn as ordinary groups (with a warning; drawn since, below); `/AIS` (alpha is shape) is
  ignored; a grey soft-mask group is drawn in RGB (its luminosity differs by rounding at most); opaque hairlines and
  images with a blend mode round where poppler's no-transparency formula would, and a mask scales the pixel's
  combined alpha rather than the opacity before the coverage (both at most one step).
- **Limits** (`docs/hardening.md`): a group's buffer is its box's pixels and counts against the page's 256 MB for
  masks while it is drawn; past it a group is drawn without its buffer and a mask is not applied (nor the one before
  kept), with a warning. Finished masks are not counted against it: each pixel of a mask costs work, which bounds
  them. Making a buffer costs its pixels, laying a group on the page two units a pixel, a mask two a pixel; a blend
  mode array costs its names once a page; a cached mask's lookup costs the masks kept for its dictionary.
- **Checks:** `RasterChecks.Transparency`: multiply, screen, difference, an array's first known mode, a mode over
  nothing and luminosity at known pixels; luminosity masks with and without backdrop colour and transfer function, an
  alpha mask within its box, a mask given up by `Q`; a group's opacity applied once, a form that is no group, a
  non-isolated group blending with the page, an isolated one; hostile pages (100,000 page-sized groups, a mask set
  100,000 times isolated and not, a mask drawn within itself, groups nested within themselves) end in time; damaged
  masks are not applied; a group with a huge box. With `REGLET_PDFTOPPM`, three pages (every blend mode, soft masks,
  groups) are compared with poppler. In the corpora only LaunchIcon changes (mean difference from poppler 3.14 to 3.05).
- **Audit** (an independent review): non-isolated groups and masks within a smaller group or a tile were sized to
  the page and read outside the enclosing buffer, which threw for ordinary nested content (now clamped to the buffer
  drawn into, as poppler clamps to its bitmap); a `/BM` array of 200,000 names was scanned on every `gs` unpaid (now
  read once a page and charged); the mask cache's list grew with every new matrix and was scanned unpaid (now 16
  entries, each lookup charged); every mask was held against the page's memory for good, so that after about thirty
  page-sized masks every further one was refused and the old one kept (finished masks are no longer counted, a refused
  one clears the mask, one warning); the cache key missed inherited patterns, spaces and text state; groups kept the
  caller's line width, caps, joins and dashes where poppler's new Splash starts afresh. Each has a check, the nested
  cases and inherited state also against poppler. Found by the checks: hairlines in groups lay half a pixel off
  poppler's (stroke adjustment, above).

## Phase 7c, fourth step: documents as images (2026-12-08)

- **Through the PDF:** `DocumentRasterizer.RenderPagesAsync(document, rasterOptions, writeOptions)` and
  `RenderPageAsync(document, page, …)` write the document with `PdfDocumentWriter` into memory and draw that PDF with
  `PdfRasterizer`, so an image shows exactly the PDF's layout and fonts and every format the readers take (DOCX, ODT,
  HTML, RTF, Markdown, text, or a document built in code) is drawn the same way. No second layout and no second
  drawing of the model. Fonts the writer does not embed (the standard fonts, when `PdfWriteOptions.FontCollection`
  names none) are drawn with the raster options' installed fonts, as for any PDF; embedded fonts are always drawn from
  the PDF. Characters the layout's fonts lack are lost as in the PDF, with the writer's warning.
- **API:** it takes a `PortableDocument`, not a file: `Reglet.Imaging` stays outside the facade and does not depend on
  the readers; a caller reads with `DocumentReader` first. The result, `DocumentPageImages`, holds the pages and the
  writer's warnings (content the layout left out); each page lists what its image left out as before. One page is
  drawn alone, but the whole document is laid out to find it. Encryption and a signature in the write options are
  dropped, as the images need neither; the raster password is not used. The resolution is checked before the layout.
- **MCP:** `render_pdf_page` becomes `render_page` (not yet released under the old name) and takes any document the
  server reads: a PDF is drawn as it is (not through structure recovery), anything else through the layout, with the
  reader's and the writer's warnings in the answer. It checks the page before reading the file.
- **Limits:** those of the PDF writer for the layout and of the rasterizer for each page; the written PDF is read
  back within the reader's 512 MB (beyond it a `DocumentValidationException` that names the laid-out document). In
  the browser the layout yields between pages as the writer does; the drawing after it does not.
- **Checks:** a document of two pages, its Helvetica drawn by a test font standing in, gives the same PNGs as the written PDF drawn directly, alone and together; page and resolution out of range, no document,
  encryption ignored; the document written as DOCX, ODT and HTML, read back and drawn. The MCP check draws a DOCX page.
- **Audit** (an independent review): nothing serious. Taken up: a PDF beyond 512 MB was reported as a damaged PDF file
  (now named as the laid-out document, checked before it is copied again); the exceptions of the layout were not
  documented; the MCP tool read the whole file before it refused page 0; the check of warnings left out the writer's.
  Not changed: a fault while drawing is reported as a damaged PDF, as for any PDF; the PDF is held twice while it is
  read (the rasterizer's bounded copy).

## Phase 7c: knockout groups (2026-12-08)

- **Knocking out:** within a group with `/K true` each element replaces what the group drew before it by its
  shape (its coverage, without opacity or soft mask; with a pattern's tile alpha) instead of laying over it, a
  transparent element too: the alpha becomes the element's plus
  what is left of the group's, `aSrc + aDest·(255 − shape)/255`, and a blend mode blends with what lies under the group,
  not with the group's earlier elements. These are poppler's formulas of its general pipe (`inKnockoutGroup`): an
  isolated group's blend has nothing under it to mix (`alphaIm1` 0), a non-isolated one the alpha under the group.
  An isolated group is so exactly as the specification has it; in a non-isolated one with partial opacity poppler's
  colour formula still weighs in the group's earlier element by the alpha under the group, and Reglet keeps that.
  The buffer under the group stays as it is while the group is drawn, so it serves as the backdrop without a copy.
  A group laid into a knockout group knocks out by its own alpha; soft masks' groups knock out too.
- **Not as poppler:** poppler knocks out only on its general pipe. A plain fill, glyph or image in an isolated
  knockout group (no blend mode, no soft mask, no pattern) takes its fast anti-aliasing pipe and is laid over as in an
  ordinary group, so there the knockout depends on whether a blend mode happens to be set. Reglet knocks out always,
  as Acrobat does. Not taken over either: poppler's `knockoutOpacity` (a non-isolated group laid into a knockout group
  removes what is under it where its alpha reaches the lowest opacity set in the group), which changes only partly
  covered pixels; a line of width 0, which poppler strokes without shape (`strokeNarrow`: there it adds the alphas);
  and a Type 3 glyph, whose fills knock out one by one where poppler fills a cached glyph as one element.
- **Checks:** an isolated knockout group of two half-opaque squares shows the second alone where they overlap, and
  without the flag both, and a shape at opacity 0 clears; a non-isolated one with Multiply blends with the grey under it, not with the red before. With
  `REGLET_PDFTOPPM`, a page of isolated and non-isolated knockout groups with opacity, blend modes, a curve's
  anti-aliased edge, a nested group and a soft mask's group (the isolated ones blending, so that poppler knocks out)
  is compared with poppler: mean difference 0.158. Everything in a knockout group takes the general pipe, so its
  buffer costs its pixels twice (roughly: the cost falls on each pixel drawn); 100,000 page-sized knockout groups then end in 2.6 seconds, as other hostile pages.

## Phase 7d, first step: JBIG2 images (2026-12-08)

- **Scope:** the JBIG2Decode filter (ITU-T T.88) in Reglet's own decoder (`Jbig2Decoder`), as PDF embeds it: the
  segments of the image's stream after those of its `/JBIG2Globals`. Generic regions (arithmetic with the four
  templates, adaptive pixels and typical prediction, or MMR), refinement regions (both templates, typical prediction,
  of a stored region or of the page), symbol dictionaries and text regions (arithmetic or Huffman, refinement and
  aggregation, the standard tables B.1 to B.15 and custom tables, symbol ID tables by run codes, all reference corners,
  transposition, strips, combination operators), pattern dictionaries and halftone regions (grey-scale planes in Gray
  code, skipping, grids at an angle), pages of unknown height that grow by stripe, immediate generic regions of unknown
  length (found by their end marker; their row count shortens them). Extension, profile and colour segments are
  skipped; the page is the image, cut or widened to its `/Width` and `/Height`, black as 0 as PDF wants it.
- **Decisions:** bitmaps hold a byte a pixel (the limits keep them small, and combining and context lookups stay
  simple); context numbers are T.88's own (figures 3 to 6, adaptive pixels at their fixed places), so the typical
  prediction contexts 0x9B25, 0x0795, 0x00E5 and 0x0195 hold with adaptive pixels anywhere; the refinement's is the
  context of the reference pixel alone. Huffman codes are assigned by B.3 from the lines in table order. MMR data goes
  through the CCITT decoder (Group 4 without EOLs, an EOFB skipped, the next plane on the next byte). A symbol
  dictionary that reuses contexts takes the generic and refinement contexts of the last dictionary it refers to, as
  retained. A strip of a text region ends with its OOB after the last instance too: inside a symbol dictionary
  (aggregation) the data goes on. Damaged data keeps the page decoded so far; a limit exceeded leaves the image out.
- **Not as poppler:** poppler's decoder (`JBIG2Stream`) differs from T.88 in some places, and Reglet follows T.88:
  its typical prediction contexts for refinement name another pixel (a refinement with TPGRON goes wrong), table
  B.3's upper range line has a code it can never match, a halftone with skipping is refused ("Bad pattern bitmap"),
  symbol dictionaries that reuse contexts are refused, and tables B.5 and B.3 for heights and widths fail. Of the 116
  SerenityOS test files poppler draws 95 as they are meant; Reglet all of them.
- **Masks shrunk as Splash:** comparing found that a stencil mask shrunk in both directions averages as Splash's
  `scaleMaskYdownXdown` does, its 0s and 1s with `(255 << 23) / count`; Reglet averaged 0 and 255 with
  `(1 << 23) / count` like an image, which makes full coverage 254 where a cell has 5 or 6 pixels. Now as Splash; the
  other corpora draw the same, the fax page of the image corpus now as poppler to the sample.
- **Checks:** the 116 SerenityOS test files (BSD-2-Clause, `fixtures/jbig2`) decode each to the image of their
  `bitmap.bmp`, and T.88's annex H example as poppler decodes it, to the pixel; an image with global segments as a
  stencil mask shows those pixels; a page of a halftone shrunk, a symbol image as a coloured mask and an MMR image
  inverted is compared with poppler: mean difference 0.000. Damaged copies of ten fixtures give the image's size or an
  `ImageException`; page information of 2^31 × 2^31 is refused; 30 regions of 49 million random pixels end in 2.1
  seconds and a halftone of a million cells of the largest pattern in 0.5 seconds (the work limit).
- **Audit (7 severe findings, fixed):** tables B.6 to B.10 and B.15 gave the lower range line the upper one's code (it
  belongs before it; now all fifteen tables have poppler's codes, but for poppler's own B.3 error); the work an image
  spent before a limit stopped it was not counted, so each further image on the page had the whole budget again; a
  halftone grid's size could overflow and a bitmap of no width cost nothing for its rows; aggregation with Huffman built
  a table of every symbol for each symbol; a dictionary's symbol count sized its ID contexts before any check; empty
  height classes and export runs cost nothing. Also fixed: copies of symbol lists cost their length, sizes of
  collective bitmaps and refinements outside the data are damage, regions far outside the page are clamped. Not
  changed: the page's default combination operator (only streams that break T.88 set another on a region). New hostile
  pages: ten costly images on one page (2.1 seconds), a region of no width and 2^31 rows, a halftone grid of
  2^32 × 2^31 cells, a dictionary of 2^32 symbols.

## Phase 7d, second step: JPEG 2000 images (2026-12-09)

- **Scope:** the JPXDecode filter (ISO/IEC 15444-1) in Reglet's own decoder (`JpxDecoder`): JP2 files and bare
  codestreams; tiles and tile-parts, image and tile offsets, up to 16,384 components with subsampling and 1 to 31 bits,
  signed or not; the reversible 5/3 and irreversible 9/7 wavelets with 0 to 32 levels; all five progression orders and
  progression order changes (POC); precincts, layers, code-blocks of every size; all code-block styles (selective
  arithmetic coding bypass, context reset, termination on each pass, vertically causal contexts, predictable
  termination, segmentation symbols); SOP and EPH markers; packed packet headers (PPM, PPT); scalar quantization
  (derived and expounded) and none; regions of interest by max-shift (RGN); the reversible and irreversible component
  transforms; JP2 palettes with their component mapping and channel definitions. TLM, PLM, PLT, CRG and COM are
  skipped. High-throughput codestreams (Part 15, HTJ2K) and Part 2 extensions are refused with the warning that the
  image cannot be decoded.
- **Decisions:** the samples are OpenJPEG 2.5.4's, which poppler decodes with: a coded bit-plane is reconstructed at
  half its next step (values held twice as large), the 9/7 lifting runs in single precision with OpenJPEG's constants
  (K and 2/K, the decoder's sub-band gain of 0 that goes with it) and with fused multiply-adds where clang contracts
  them for arm64 (the irreversible component transform too), level shifting rounds to even (`lrintf`), a lone 5/3
  sample on an odd coordinate is halved towards 0 and a lone 9/7 sample is left as it is, tiles without data stay 0.
  Then the image as poppler's `JPXStream` gives it: 8 bits a component (more bits rounded down by their top bits as
  its `adjustComp`, fewer shifted up), signed samples offset by half the first component's range, the image's own size;
  a palette is applied unless the colour space is Indexed (whose indices are taken as they are); without a
  `/ColorSpace` one component is grey, three RGB, four CMYK. A fourth component of an sRGB or sYCC image, the second of
  two and the last of more than four are alpha, which poppler's Splash drops. The decoder holds a tile-component as
  32-bit integers or floats, so JPEG 2000 images have 64 million samples at most.
- **Not as poppler:** where poppler draws nothing or something wrong, Reglet draws what the file means: components of a
  smaller size (4:2:0) are spread over the first's (poppler leaves such an image out), sYCC is converted to RGB as
  OpenJPEG's tools do (poppler shows the YCC values as RGB), with `/SMaskInData` the alpha component is the image's soft
  mask (poppler keeps it as a colour component and the pixels slide), and a colour space whose component count does
  not match the image's is replaced by the count's (as for JPEG).
- **Checks:** 42 codestreams and JP2 files made with `opj_compress` from synthetic pictures (both wavelets, 1 to 3
  layers, every progression order and a POC, precincts down to 2 × 2, tiles, tile-parts, image and tile offsets, every
  code-block style and all at once, SOP/EPH, PLT/TLM, ROI on either wavelet, 1 to 7 levels, 8, 12 and 16 bits, signed
  12-bit samples, a subsampled component, alpha, four components, one guard bit) and two hand-made JP2 files with a
  palette and with channel definitions decode to the samples `opj_decompress` writes, every one; two pictures of
  2,400 × 1,800 do too (0.4 seconds lossy, 1.9 lossless). A page of eight JPEG 2000 images (JP2 colour, 16 bits,
  signed, palette as RGB and as Indexed, RGBA, CMYK, tiles with a Decode array) matches poppler: mean difference 0.000.
  Damaged copies of ten fixtures give an image or none; under checked arithmetic, 300 damaged copies of each fixture
  raise nothing. SIZ of 2^32 × 2^32 is refused, 49 million precincts and 65,535 layers end at once, 4,096 tiles of
  10,000 components in 0.7 seconds (the work limit).
- **Audit (4 severe findings, fixed):** progression changes with an empty range walked every position without cost (now
  skipped, positions and component steps cost a unit, at most 32 changes as OpenJPEG takes); the set of packets read
  under progression changes cost one unit an entry of some 30 bytes (now 32); a tile-part's COC, QCC or RGN made an
  array of all components for one unit (now a map of those given); a component of no samples (dx 255 over one pixel)
  made the painter read before its data (now damage). Also fixed: COC, QCC and RGN read their component before checking
  the segment's length, palettes with more than 31 bits a channel and palettes larger than the sample limit are
  refused before anything is allocated, the tile count's product could overflow, tile progression changes come after
  the main header's (as OpenJPEG appends them), the image's own size counts against the 50 million pixels of an image,
  tag trees are made when a precinct's first packet comes, and precincts and code-blocks cost 128 units (a grid of two
  million precincts under 31 empty progression changes ends in 2.4 seconds). Not changed: CEpoc 0 means all components
  (the standard; OpenJPEG takes none), precinct exponents above 31 are skipped only above 40, an Indexed space over
  three components gives what the samples give.

## Phase 7d, third step: CIE-based colours (2026-12-09)

- **Scope:** Lab, CalRGB and CalGray, which were drawn grey (Lab, with a warning) or as DeviceRGB and DeviceGray, are
  converted as poppler converts them: its formulas, not a colour management profile. pdftoppm, built with lcms2, still
  takes this path for them (no display profile is set), and a page of Lab, CalRGB and CalGray fills matched the
  formulas to the sample before anything was written.
- **Decisions:** Lab to XYZ by poppler's cube and linear part, times the white point; CalRGB through its gammas and
  matrix, CalGray through its gamma and the white point; then Bradford-adapted to D65 unless the white point is D65
  itself, poppler's XYZ-to-sRGB matrix, clipped to 0..1, and its sRGB curve (the 0.03928 threshold). The values are
  taken as poppler holds them, 16.16 fixed point cut towards zero; Lab's are not clamped, CalRGB's and CalGray's to
  0..1 (poppler would compute powers of negative values). The black point is read and ignored, as poppler does. Lab
  images decode over L* 0 to 100 and a* and b* over the space's `/Range`, and an indexed table over Lab maps its bytes
  over the same ranges; Lab's initial colour is 0 with a* and b* moved into their range. CalRGB images take the
  pixel-by-pixel path (as poppler, which has no lookup for them).
- **Checks:** a page of Lab fills (D65 and D50 white points, a narrow range), CalRGB and CalGray fills, a Lab stroke, a
  Lab axial shading and Lab, CalRGB, CalGray and indexed-over-Lab images is compared with poppler: mean difference
  0.012, the fills and the images to the sample but one, the shading within 1 (poppler interpolates its function
  through a cache) and its unextended end on a pixel edge. The raster corpora name no CIE-based space in plain text
  (their pages are compared again under the fourth step).

## Phase 7d, fourth step: tiling patterns as poppler lays them out (2026-12-09)

- **Scope:** tiling patterns were drawn from one tile sampled bilinearly at every pixel, which blurred scaled tiles
  and put turned ones out of phase (a page of tiles at 0.7 times differed from pdftoppm by 84 on average). They are now
  drawn by poppler's own procedure (Gfx::doTilingPatternFill, SplashOutputDev::tilingPatternFill).
- **Decisions:** the cells come from the clip's box once the shape clips (GfxState's box: the path's points, for a
  stroke widened by half the line width as poppler widens it), taken to pattern space by the inverse of PTM·BTM. Where
  the step equals the pattern's box and more than four tiles are needed, one tile is drawn into a bitmap of poppler's
  size (the pattern matrix's larger entry an axis at the output's resolution, rescaled to the cells, at most 0x800000
  pixels and 16384 a side), unclipped and without stroke adjustment as poppler's tile Splash draws it, repeated into
  an image as tilingBitmapSrc fills it (a coloured tile's last alpha column copied from the one before, an uncoloured
  tile drawn grey in a fresh state and mixed with the colour, its last row past 50 taking the alpha above) and placed
  through poppler's image matrix with Splash::drawImage's rules (no interpolation when upright; the tiling size rule
  when turned), or copied pixel for pixel when that matrix is upright and unscaled. Otherwise each cell is drawn as a
  form clipped to its box. Everything is drawn into a layer over the shape's pixels, which the shape's coverage then
  paints, as poppler clips to the shape and draws. The pattern matrix is multiplied out as poppler does it,
  PTM·BTM·CTM⁻¹ then the CTM, with each a·b + c·d fused as clang contracts it on arm64 (the pdftoppm the checks use):
  on a turned page this leaves the upright matrix 2.6e-17 from zero and Splash draws the tiles as a turned image,
  which the renderer must do too to match. Two rules of Splash's page drawing came with it: a filled axis-aligned
  rectangle has its edges rounded to the pixels while stroke adjustment is on (the page; 10.5 to 11), and lines are
  widened to a pixel only then (tiles and groups keep their width). Tiling patterns are no longer cached between
  fills, since their layout depends on each shape's box.
- **Limits:** the repeated image has at most 16 million pixels, larger ones go cell by cell; each cell costs 10,000
  units and its content, the tile its pixels, the image twice its pixels, the layer its pixels.
- **Checks:** a corpus of 16 tiling pages (scaled, enlarged, offset, flipped, sheared, turned, turned by 45°, on a
  turned page, uncoloured, stroked, a step larger and a box larger than the period, a thin line) at 72 and 150 dpi:
  mean difference from pdftoppm 0.0 to 3.6 (was up to 87); the rest is Splash's own edge smoothing (4 × 4 samples,
  a gamma of 1.5, without stroke adjustment the right and bottom quarter-pixel counted), which this renderer does not
  copy. Six of these pages join the poppler comparison (`ShadingsMatchPoppler`, mean under 4), hostile pages (a tile
  repeated a hundred million times, 160,000 cells drawn one by one, a tile enlarged 100,000 times) end within 75 ms.
  Over the six raster corpora 37 pages changed (with the CIE colours of the third step), 20 nearer to poppler, the
  sum of their mean differences from 126.7 to 81.0; one is farther (1.07 to 1.90: a soft mask's rectangle, whose edge
  Splash's smoothing covers fully, against the now rounded fill).
- **Audit** (an independent review): one severe finding, fixed with a test: a pattern laid out from 1e19 units away
  made the copied tiles' origin overflow and the page fail (an origin beyond 1e9 pixels now puts nothing down, and a
  matrix that is not finite goes cell by cell, as poppler checks it). Also fixed: the layer, the tile and the image of
  tiles count against the page's 256 MB for masks while they are made (patterns within patterns hold several); cells
  drawn as forms start in the filling state (line width 0 for a fill, the stroke's dashes, caps and joins), as Gfx
  draws them; a stroke's layer reaches as far as its miters and a line of no width keeps a pixel; tiles are kept for
  the page by pattern and scale (within the 64 MB of patterns), since every fill lays its tiles out anew; a pattern's
  rectangle is not rounded to the pixels (poppler clips to it, and clips are not adjusted). Not changed: the area takes
  a clip mask's whole pixels, not poppler's fractional box, and a text clip's box is not taken; an uncoloured tile
  drawn as one image ignores colours its content sets.

## Phase 8: XPS written (2026-12-10)

- **From the PDF, as the images are (phase 7c):** `XpsDocumentWriter.WriteAsync(document, stream, pdfWriteOptions)`
  writes the document with `PdfDocumentWriter` into memory and translates each page into an XPS fixed page (ECMA-388).
  The page is run by the rasterizer's `PdfPagePainter` in a vector mode: no second layout and no second interpreter,
  so colours, fonts, forms, annotation appearances and the crop box come out as they are drawn. It implements
  `IDocumentWriter` but stays in `Reglet.Imaging`, outside the facade, like the images; the package keeps its name.
- **What becomes XPS:** filled paths (`Path` with their geometry through the CTM), strokes (drawn in user space
  through the CTM, so that a stretched mapping widens them as in the PDF; dashes in line widths, the miter limit doubled
  as XPS measures it against half the width; a width of 0 a quarter point), clips (nested `Canvas` elements, shared by the
  elements that follow under the same clip, 64 deep, the deepest the box of the rest), images (decoded as the rasterizer decodes them, written as PNG on
  the unit square), constant opacity. Text in a TrueType font becomes `Glyphs`, one element a string, each glyph
  placed where the PDF puts it: the PDF's embedded font as it is (the PDF writer subset it), or an installed font
  standing in for a font that is not embedded, subset to the glyphs shown with their numbers kept, stretched to the
  PDF's widths as the rasterizer stretches it (glyphs stretched alike share an element) and slanted for a missing
  italic; a font that does not allow embedding is drawn as outlines. Invisible text stays as transparent glyphs.
  The text comes from ToUnicode or the glyph names, so the XPS can be searched.
- **What XPS cannot draw** (shadings, patterns, soft masks, transparency groups, and anything inside them) the painter
  draws as pixels at 192 pixels an inch (fewer on a page too large for that within the pixel limit); before the next XPS element those pixels go into the page as an image in their
  place, so the order stays. A blend mode is drawn without blending with what lies under it and reported.
- **Around the pages:** link annotations become transparent areas with `FixedPage.NavigateUri`: a web address as it
  is, a bookmark as a named element at the start of its line, listed as a link target of its page; the outline becomes
  the document structure (`DocumentOutline`), its entries named elements too; title, author, subject and keywords as
  core properties, the language as `xml:lang`. Images and fonts are written once by their content (every page reads
  them anew).
- **Not carried over:** XPS has no blend modes; text in CFF, Type 1 and Type 3 fonts is outlines (not searchable); a
  stand-in's TrueType collection that the subsetter refuses is embedded whole. XPS is not read (as decided above).
- **Checks:** `RasterChecks.Xps`: a document with a heading, links to the web and to a bookmark, an image and two
  pages, its standard fonts drawn by a test font: the package's content types, relationships and required resources,
  the text as glyphs of one subset font, both links, the outline, the title; hand-made pages: a shading as an image
  between the shapes around it, dashes, a clip, a blend mode reported, clips 64 deep, invisible text; 300 damaged
  copies of a written PDF give a package or are refused as damaged. The MCP check writes an `.xps`. Compared with
  MuPDF 1.28: the gallery's 33 documents read back from DOCX, drawn from their PDF and their XPS, differ in at most
  0.4 % of pixels, where MuPDF's Helvetica and the stand-in font differ.
- **Found on the way:** MuPDF reports an advance on the last glyph of a `Glyphs` element as a damaged mapping (the
  last glyph keeps the font's own); a stand-in wider than the PDF's width (the euro sign) overlapped the next glyph
  until it was stretched as in the images; page sizes are written from the page's box, not its rounded pixels.
- **Audit** (an independent review): one serious finding and four of weight, fixed: the digests that tell images and
  fonts apart kept every page's decoded samples to the end (now cleared after each page); a page's markup had no bound
  (now a unit of work a character, at most 64 million characters); clips past 64 were dropped instead of standing in by
  their box (now the deepest is the box of all of them, with a test); a page larger than the pixel limit at 192 dpi was
  refused (now drawn at a lower resolution); and small ones: no font lookup in raster mode, the frame's warning in XPS
  words, widths above 0 kept as they are, a page-less PDF refused. Added tests: glyph origins with kerning, an image's
  placement. Not changed: a stand-in from a TrueType collection that the subsetter refuses is embedded whole (marked).

## Phase 9: DOC read (2026-12-12)

- **Through RTF:** `DocDocumentReader` in a new package `Reglet.Doc` parses the MS-DOC file (compound file, FIB, piece
  table, CHPX and PAPX pages, style sheet, sprms, the PLCs of notes, comments, bookmarks, sections and headers) and
  writes the RTF Word would write for it, every paragraph and run fully resolved (style chain, character style, direct
  formatting and the piece's own sprms). The RTF reader of phase 5 maps that RTF to the model, so the mapping of
  formatting, lists, tables, fields, notes, comments, revisions and bands exists once; the DOC code only reads the
  binary structures. Its warnings are reported as `DOC:`.
- **In the facade, unlike decided above:** reusing the RTF reader keeps the package small (about 2,700 lines, no
  layout), so it joins the facade as RTF did; `DocumentReader.Read("x.doc")` works without another package.
  `CompoundFile` moved from `Reglet.Docx` (encrypted DOCX) to `Reglet.Core` to serve both.
- **What is read:** text from compressed (cp1252) and Unicode pieces; character formatting (fonts from the font
  table, size, bold, italic, underline kinds, strike, caps, hidden, colours from `ico` and `cv`, highlight, shading,
  super- and subscript, position, spacing, emboss, imprint) with Word's toggle rules against the style; paragraph
  formatting (alignment, indents, spacing, line spacing, keep, widow control, page break before, outline level, tabs
  with `sprmPChgTabs`, borders, shading, the huge PAPX); lists from `PlfLst` and `PlfLfo`; tables from the TAP
  (`sprmTDefTable` with merges, vertical alignment and cell borders, row height, header rows, indent, shading in all
  its sprms, table borders) including nested tables; pictures inline (PICF and its BLIP) and floating (`PlcSpaMom`
  through the drawing group), EMF and WMF inflated, DIB and TIFF as PNG; fields with their result, links, bookmarks,
  footnotes and endnotes, comments with their range and author, tracked changes with author and date, headers and
  footers (first page, even pages with facing pages), sections (page size, orientation, margins, columns, start,
  header distance), title, subject, author and keywords from the summary information.
- **Refused** with a message: encrypted files (`fEncrypted`), Word 6.0/95 (`nFib` below 0xC0, another format), and
  compound files with 4096-byte sectors (version 4, which Word does not write for DOC). DOC is not written: writing
  `DocumentFormat.Doc` throws `UnsupportedFeatureException` (as decided above).
- **Shortcuts, marked:** list level overrides in the LFO are not read (the RTF reader ignores `\lfolevel`), comment
  dates are not read (`ATRDPost10` is not parsed); text boxes and shapes other than pictures are left out.
- **Checks:** `DocChecks`: the RTF phase's sample, written as DOCX and saved as DOC by LibreOffice 26.8, read back with the
  same number of blocks and all the features `RtfChecks` asks of it (sections, heading, formatting, link, footnote, bookmark, lists, table with
  merges, shading and a nested table, picture, comment, tracked changes, header with page number, margins, title) and
  no warning (the same sample saved by Word for Microsoft 365 was checked alike, its one warning for text boxes Word's
  settings added to the header; it stays out of the repository as it carries the account's name); refused files (encrypted, Word 95, not a compound file, version 4); 1500 damaged copies read (most of them) or are refused
  within two seconds; the facade by extension and the refusal to write.
- **Found on the way:** each header story ends with an extra guard paragraph mark (a story of only that mark is an
  empty header, one of length zero inherits); `sprmTDefTable` counts its operand with a two-byte length plus one; as
  the DOCX reader does, an empty paragraph that only ends a section is dropped and a paragraph that only holds a page
  break becomes the break (Word keeps both from Reglet's DOCX); shapes in headers have their own list (`PlcSpaHdr`,
  counted from the header story), and a shape that is not a picture is reported wherever it stands. Found while porting to Swift: a note or comment
  whose damaged text range reaches its own reference was written inside itself until the stack overflowed (a crash no
  catch survives); a note or comment now holds no other, with a test that builds such a file.
- **Audit** (an independent review, five serious findings and seven of weight, all fixed, each with a check on a DOC
  built for it that fails without the fix): a picture was decoded and written again for every character that shows
  it (a 7 KB file took 7 GB; now decoded once, and all pictures together are charged against the decoded-size limit,
  the size of the RTF checked after each); table paragraphs without a row end each scanned to the end of the text
  (40 s for 1 MB; the last scan is kept); section ends, colours and floating shapes were looked up in lists (now sets
  and dictionaries: two million page breaks in 200,000 sections went from 22 s to about one); a row end whose
  properties did not fit its page (sprmPHugePapx) lost its cell definitions, as only the paragraph properties followed
  it into the Data stream (now the PAPX is replaced by the Data grpprl for every reader); `CompoundFile.Read` took the
  first entry of the name anywhere in the file, so an embedded object's `WordDocument` or summary could stand in for
  the document's own (now only the root storage's child streams, its tree walked once). Of weight: a symbol (Insert >
  Symbol) showed in the run's font instead of its own; tab stops had no bound (now Word's 64); a piece property with
  the operand 0 (bold off in a fast-saved file) was dropped; the last row took the inside border at its bottom; a field
  left open in a note or header swallowed the main text after it (now a story's fields end with it); and Swift read on
  where .NET refused a damaged range (both now keep text, note and comment ranges and FKP entries inside their bounds).
  Character scaling is now written; the run properties the RTF reader does not carry (language,
  right-to-left runs, the East Asian and other fonts, the page-number format) are no longer read.

## Phase 10: HTML to PDF with a CSS layout (from 2026-12-12)

- **Its own layout, not the model:** the HTML reader maps a page to the model, whose blocks follow Word (paragraphs,
  tables, sections), so a CSS box with padding, a border and a background, a float or a positioned box has no place in
  it. Phase 10 lays HTML out as CSS 2.1 says, from the box tree straight onto PDF pages, in a new package `Reglet.Css`
  (optional, not in the facade, as decided above for a CSS layout). It reuses the HTML parser and the style sheet of
  `Reglet.Html` (ADR-0049) and draws through `PdfCanvas`, so fonts, embedding, PDF/A, encryption and the other
  `PdfWriteOptions` are those of every PDF. Entry: `HtmlPdfWriter.WriteAsync(html, output, options)`; the reading of
  HTML into the model (ADR-0032) stays as it is.
- **Steps**, each with its own checks and Swift port:

  | Step | Content |
  | --- | --- |
  | 10a | Cascade and computed values, block and inline layout, the box model (margins with collapsing, padding, borders, backgrounds), text, lists, images, pages (`@page` size and margins, page breaks) |
  | 10b | Tables (automatic and fixed layout, separated and collapsed borders, header rows repeated on each page) |
  | 10c | Floats, `clear`, `inline-block` |
  | 10d | Positioning (`relative`, `absolute`, `fixed` on each page), `z-index` within a stacking context, `overflow: hidden` |
  | 10e | Paged media beyond 10a: margin boxes (`@top-center` and the others) with `counter(page)` and `counter(pages)`, named pages, a tagged PDF |

- **Decided for all steps:** CSS pixels are 0.75 pt (96 per inch); without `@page` a page is A4 (or
  `HtmlPdfOptions.PageSize`) with 10 mm margins, as Chrome prints; a default style sheet gives the elements the margins,
  sizes and displays of a browser (`body` 8 px, `p` 1em, `h1` 2em, lists 40 px). Nothing is fetched: images come from
  `data:` URIs, fonts from `PdfWriteOptions.FontCollection` (else the standard fonts), external style sheets and
  `@import` are left out. Media `print` and `all` apply. No flexbox, grid, transforms, columns or right-to-left text.

### Step 10a (2026-12-12)

- **Cascade:** a browser's default style sheet (by element, with nested lists), the presentational attributes of
  HTML 4 (`align`, `bgcolor`, `width`/`height` of images, `font`, list `type`), then the author's declarations (the
  `<style>` rules merged into `style` by the reader's style sheet, ADR-0049), over the inherited properties; the font
  size first, as every em of the element is its own; `inherit`, `initial` and `unset`; links blue and underlined
  unless styled. `html` and `body` are implied when the document leaves them out, as a browser does.
- **Block layout** in one flow through the pages: margins collapse between siblings, between a box and its first or
  last child without border or padding between them, and through empty boxes; a margin reaching over a page break ends
  there. Width and height with min and max, `box-sizing`, percentages of the containing block, auto margins (centring).
  Backgrounds and borders (solid; dashed and dotted with the PDF's dash patterns; double; groove, ridge, inset and
  outset as solid; a uniform `border-radius`) are drawn slice by slice: the top border on the first page, the bottom
  border on the last. The background of `html`, else `body`, covers each page (a PDF converter prints backgrounds).
- **Inline layout:** atoms (words, spaces, images, anchors) broken at spaces and around images; `white-space` (normal,
  pre, nowrap, pre-wrap, pre-line); the strut and each atom's half-leading give the line height; alignment, justification
  (spaces widened; each justified run draws its space, so extracted text keeps it), `text-indent`, sub and super
  (a fifth and a third of the parent's size), letter and word spacing, `text-transform`, decorations of the box and
  its ancestors, backgrounds of inline elements behind their text, links as annotations (web addresses and `#id` as
  named destinations of the element's id or name).
- **Lists:** outside markers end one space before the content (bullets as shapes, a third of an em), inside markers
  open the first line; counters from `start`, `value` and the order of the items; a list item without a line has its
  marker at its top.
- **Pages:** `@page` without a selector (`size` by name, two lengths or orientation; `margin`); `break-before`,
  `break-after` (also `page-break-*`) force a page, a break after the last box adds none; `break-inside: avoid` moves a
  box that fits on a page to the next one; orphans and widows (2 by default) move lines; a line that would cross a page
  break starts the next page, and so does a picture.
- **Shortcuts, marked:** a box that avoids breaks inside resolves its top margin first (its first child's margin no
  longer collapses through it); `vertical-align` other than baseline, sub, super and lengths stays on the baseline;
  tables, `inline-block`, flex and grid are laid out as blocks, floats and positioned boxes in the flow, all reported;
  form controls, inline `<svg>`, background images, `@page` selectors and margin boxes are reported and not drawn.
- **Found on the way:** drawing must take the font from the page's own catalog: the canvas's measuring handles carry no
  resource on the page (text vanished in viewers); an end position that falls exactly on a page break belongs to the page
  before it; a line that starts a page exactly where the previous one ended is a break for orphans and widows too.
- **Checks:** `CssChecks` draws each page with the rasterizer at 72 dpi, so a pixel is a point: the box model, margin
  collapsing (siblings, parent and child, empty boxes, a border between), centring and sizes, page breaks (forced, at
  the end, sliced backgrounds), orphans and widows, `break-inside: avoid`, list markers, alignment and justification,
  inline backgrounds and links (also to `#id`), images, `@page`, the warnings, hostile values and 300 random documents.
- **Compared with Chrome** (a delivery note with headings, boxes, a note bar, justified text, inline backgrounds, links
  and nested lists, printed by Chrome headless): the same lines, breaks, boxes and colours, the words within 4 pt
  over the page (Chrome's Helvetica has a line height of about 1.12, the standard font here 1.15). Taken from it:
  `line-height: normal` is 1.15 for a standard font, as browsers give Arial, Helvetica, Times and Courier (an embedded
  font keeps its own); a bullet list inside any list takes circles, inside two lists squares.
- **Audit** (an independent review, each finding checked with the input that showed it): an empty element with an id
  after a forced break named a page that was never made (now counted); a JPEG header claiming 65535 × 65535 pixels
  escaped as an image error (now left out with a warning); nested percentages grew to NaN and Infinity in the content
  stream (resolved lengths are cut at the largest length); warnings were de-duplicated and inline spans found by linear
  scans, quadratic in distinct warnings and spans on a line (now a set and a dictionary); the first line ignored
  `text-indent` when breaking; a link inside `<sup>` stayed on the baseline (an inline box now adds its parent's shift);
  `font: 700 14px Arial` took the weight for the size; word spacing was measured but not drawn (a widened space ends a
  run); one auto margin could go negative; a later sibling's background covered earlier text (all backgrounds and
  borders now come before the content, as Appendix E paints without positioned boxes); a list item starting with
  another list lost its marker (pending markers all stand at the first line); a transparent border lost its width; a
  picture taller than the page ran off it (shortcut: scaled down to the page area); `@page` inside `@media screen`
  applied; Roman and alphabetic markers now come from the list numbers of Core; the first element with an id is the
  target of its links, as in a browser. Left as is: a decoration takes the colour of the text it underlines, not of
  the box that set it.

### Step 10b (2026-12-12)

- **Boxes:** `display: table` and its parts make a table box (`CssTable`: captions, columns with their groups, row
  groups, rows, cells); content outside its parent gets anonymous rows and cells (CSS 2.1 §17.2.1: cells without a
  row share one, consecutive other content shares one cell). A table part outside a table is laid out as a block and
  reported (shortcut: CSS would wrap it in an anonymous table). `inline-table` is a block-level table until 10c.
- **Grid:** the first header group comes first, the first footer group last; cells take the first free slots from the
  left, `rowspan` 0 reaches the end of its group and no span leaves it; at most 1,000 columns and 4,000,000 slots, cells
  counted against `MaxTableCells`.
- **Widths (§17.5.2):** each box has a min-content width (its widest unbreakable piece) and a max-content width (its
  lines unbroken), kept per box so nested tables are measured once. The automatic layout takes the columns' min and
  max widths from the cells (spanning cells spread what their columns lack, by max width), percentages and fixed
  widths from the cells and `col`; the table is as wide as given (at least its min), else as wide as its max up to the
  room. Percentages and fixed widths are met first, auto columns sit between min and max; room left goes to the auto
  columns by their max widths. `table-layout: fixed` with a width takes the columns from `col` and the first row and
  shares the rest. Decided: a table's `width` is its border box, as browsers treat it.
- **Borders:** separated with `border-spacing` (each cell its own borders, `empty-cells: hide`), or collapsed (§17.6.2.1:
  hidden wins, then the wider, then double > solid > dashed > dotted, then cell, row, row group, column, column group,
  table; the cell above or left wins a tie); collapsed edges are centred on the grid lines, the table taking half of its
  outer borders. Backgrounds lie in layers under each cell: column group, column, row group, row, cell.
- **Rows over pages (decided):** a row that fits on a page moves to the next one whole, as the moved row of most PDF
  converters; rows joined by cells spanning rows move as one block; a taller row or block breaks inside its cells, line
  by line. When the first row moves, the whole table starts again on the next page (captions, top border and
  background go along), as does a table with `break-inside: avoid` that fits on a page. The header group repeats at
  the top of every page the table continues on when it takes at most a quarter of the page (as Firefox); a row that
  does not fit after a repeated header breaks there instead of leaving the header alone. `break-before` and
  `break-after: page` on rows start a page. Shortcuts: the footer group stands once at the end; a row broken inside
  does not repeat the header on its continuation page.
- **Cells:** each is a block formatting context (margins stay inside, forced page breaks do not apply). `vertical-align`
  middle (the default from the style sheet of HTML) and bottom lower a cell shorter than its row: only those cells are
  laid out again, their drawings taken out first (laying out the whole row again doubled the work with every nesting
  level: 22 nested tables took 23 s, now 0.5 s). A cell spanning rows is aligned in its last row, its box staying on one page.
  Shortcuts: `baseline` stands at the top; a cell holding a table is lowered in the two outer table levels only, which keeps nested tables bounded.
- **Attributes of HTML 4:** `border` (outset table border, inset cell borders in grey), `cellpadding`, `cellspacing`,
  `width`, `height`, `align` on tables (centre and right by auto margins) and on rows and cells, `valign`, `nowrap`,
  `bgcolor`, `span`, `colspan`, `rowspan`.
- Shortcut: a table's `height` beyond its rows leaves the room at its bottom (a browser gives it to the rows).
- **Audit** (an independent review, seven findings shown with a probe, all fixed with a check each): the grid of
  slots (used to find a cell's neighbours) was taken for every table and kept, so a hundred tables of 1,000 columns and
  4,000 empty rows took 2.5 GB (now only for collapsing borders, all tables sharing one budget of 4,000,000 slots); a
  cell aligned again lost the list marker its first line had drawn (each cell now starts from the markers as they stood
  before it); `break-inside: avoid` on a table did nothing; a moved first row left the table's top border and
  background on the old page; rows under a `rowspan` never moved and stopped the header from repeating; a `<form>`
  between table and rows broke the table up (now its children stand in its place, as a browser's parser moves the
  form out); a header taller than the page repeated on every page (4,002 pages); a moved row could leave a page with
  only the header. Also: `rem` in `<col>` took a fixed root size. Left as they are: the footer is not repeated; column
  backgrounds under a cell spanning columns take the first column's; for collapsing borders a cell spanning columns or
  rows meets the neighbours of its first column or row only.
- **Compared with Chrome** (an invoice table with collapsed borders, header, spans and footer, a separated table with
  attributes, and a 60-row table over three pages, printed by Chrome headless): the same pages, rows, breaks and
  repeated headers; every word on the same page, across within 0.5 pt, down within 3.7 pt (the line height of the
  standard fonts, as in 10a). Taken from it: a cell spanning rows stands in their middle, as Chrome puts it. Tried and
  left: rounding ascent, descent and gap to whole pixels as Chrome does brought one document closer and two further.

### Step 10c (2026-12-12)

- **Boxes:** `float: left|right` makes a block box whatever its display (CSS 2.1 §9.7), standing in the inline content
  where it appears; `align="left|right"` on `img` and `table` floats them (HTML 4; a right table no longer takes auto
  margins), `hspace`/`vspace` become margins, `<br clear>` gives `clear`. `display: inline-block` and `inline-table` stand
  on the line like a picture; `flow-root` and `overflow` other than visible make a block formatting context. Floats on
  `html` and `body` and floats of positioned boxes do not float. A floating list item keeps no marker (shortcut).
- **Contexts:** each block formatting context (the page, a table cell, a float, an inline-block, a box with its own
  context) keeps the floats placed in it, in flow coordinates; a plain block does not hold its floats (they reach out
  below it, as in CSS), a context does, and the page grows to hold the last one.
- **Placing (§9.5.1):** a float stands as high as it fits, not above an earlier float, at the left or right of what the
  floats before it leave free, else lower at the next float bottom; `clear` on a float moves it below those of its side.
  A float that fits on a page and would cross a page break moves to the next page whole (as a picture). Decided: a float
  met before the first content of a line stands at that line's top; one met after it at the next line's top (Chrome puts
  it on the current line when it still fits beside it: shortcut).
- **Lines beside floats:** the line breaking became a line-by-line `Next` (atoms up to the last break opportunity before
  the one that does not fit), used by the block of a fixed width as before and by the lines beside floats, which take
  the width free at their height (judged with the block's strut). A line whose first piece does not fit beside the
  floats goes below them; a `clear` on a `br` moves the next line below the floats. Shortcut: orphans and widows do not
  apply to lines beside floats.
- **Beside floats:** a table, a picture and a box with its own context do not overlap floats: they stand beside them in
  the room left (shrinking an auto width) or below them when their narrowest width does not fit. `clear` on a block
  moves it below the floats of that side (shortcut: its top margin is taken into the clearance).
- **Widths and heights:** a float or inline-block without a width shrinks to fit (§10.3.5: its max-content width, at
  most the room, at least its min-content width); its height comes from laying out its content once at that width,
  kept per box and width, so nested ones are measured once and drawn once (inside a measurement, floats are only placed
  and inline-blocks not drawn). An inline-block's baseline is its last line's, an inline table's its first row's, the
  bottom margin edge without a line or with `overflow` other than visible (§10.8.1). In the widths of what holds them,
  a float or inline-block counts with its margin box.
- **Painting (Appendix E):** backgrounds and borders of floats and inline-blocks, and of everything inside them, paint
  above those of the blocks in the flow and below all text.
- **Compared with Chrome** (a page with a left float in a paragraph, a right float between paragraphs, a box with
  `overflow: hidden` beside it, `clear`, inline-blocks with and without text, `<br clear>` and a right-aligned table,
  printed by Chrome headless on the same paper): every float, inline-block and line beside a float within 2 pt across;
  down the known drift of the line height of the standard fonts (10a). Taken from it: floats in a block of their own
  stand below the margins waiting above, which then collapse with the next block (they had added up); a line breaks
  after a hyphen that follows a letter (UAX #14), which the inline layout of 10a lacked. Left: Chrome fits a word that
  ends a pixel past the line where Reglet breaks before it.
- **Audit (10c)** (an independent review, five findings shown with a probe, all fixed with a check each; the line breaking
  rendered ten documents the same as before): every float was compared with all others of its context, on every line
  and block, so 100,000 floats took 58 s (now at most 1,000 floats, the others in the flow and reported, and each context
  keeps its lowest float bottom per side, so a block beside no float checks nothing: 0.8 s); an outside list marker was
  drawn in a float at the start of the item, and an inside marker went into the measurement of an inline-block (both
  now wait for the flow's next line); anchors alone beside a float took a line's height; a table restarted on the next
  page kept the narrow room it had beside a float. Left as before this step: lengths are not cut for a float either
  (`height: 1e308pt` runs long as on any block), and a line taller than a page is drawn off it.

### Step 10d (2026-12-12)

- **Relative (§9.4.3):** the box is laid out in the flow, then its drawings and those of everything inside it move by
  `left`/`right` and `top`/`bottom` on their page (links and named destinations along); the flow does not move.
  `sticky` keeps its place (a printed page does not scroll) but is positioned for its children and stacking. Shortcuts: percentages of `top` and
  `bottom` count as 0 (the containing block's height is not known yet); a relatively positioned inline element is not
  offset (reported).
- **Absolute (§10.3.7, §10.6.4):** taken out of the flow; where it appears in the content gives its static position
  (shortcut: across, the left content edge of its block). It is laid out when its containing block closes, the padding
  box of the nearest relatively or absolutely positioned ancestor, else the page area of the first page: `left` and
  `right`, else the static position; a width if given, else what `left` and `right` leave, else shrink-to-fit; `top`
  and `bottom` likewise, a height from both when it has none. It is a block formatting context, the containing block
  of the absolute boxes inside it, and may reach onto later pages (which it adds).
- **Fixed:** laid out against the page area of the first page and drawn on every page, as Chrome prints a fixed
  header; what reaches past the first page is left out. Copies are bounded: at most 200,000 drawings repeated
  (reported), so 2,000 fixed boxes on 383 pages take 9 s instead of hours.
- **Stacking (Appendix E):** every positioned box is a stacking context (shortcut: also with `z-index: auto`, which
  CSS paints in its parent's context): in each context the children with a negative `z-index`, the backgrounds of
  the blocks, those of floats and inline-blocks, the content, then the children with `z-index` 0 or more by value and
  tree order (the order in which they appear, also for absolute boxes laid out later).
- **Overflow (§11.1.1):** `overflow` other than visible (also on floats, inline-blocks and absolute boxes) clips what is
  inside to the padding box, on each page to the part of the box there. An absolute box is clipped by the clips around
  its containing block, not by those between it and that block, as CSS says.
- **Painting once:** offsets and clips are kept per stacking context and clip, not applied as the layout goes: when the
  pages are painted each drawing gets the sum of its contexts' offsets and the intersection of its clips, each moved
  with its own box, once (200 nested relative clipping boxes with absolute children: 0.4 s).
- **Compared with Chrome** (a card with an absolute badge above its top border and a box at its bottom left, a
  relatively moved paragraph, a clipping box, two absolute boxes with `z-index` 2 over 1, a fixed header and a second
  page, printed by Chrome headless on the same paper): the same two pages, every box and word in the same place, across
  within 1 pt, down within the drift of the line height of the standard fonts (10a); the fixed header on both pages.
- **Audit** (an independent review, five findings shown with a probe, all fixed with a check each; documents without
  positioning paint as before): a fixed box inside a fixed box threw (the list grew while it was walked); percentage
  heights of absolute boxes were left out; auto margins did not centre an absolute box with both insets and a size
  (§10.3.7, §10.6.4); `sticky` was moved like relative; an absolute box in a repeated table header stood on the last
  page (a repeated header no longer notes its boxes again).

### Step 10e, first part: margin boxes and named pages (2026-12-13)

- **Two parts:** 10e is split in two commits: margin boxes, page selectors and named pages first, the tagged PDF
  second (it needs a structure tree built in document order while the drawings come in painting order, a change of its
  own in `Reglet.Pdf`).
- **Page rules (css-page-3 §3):** every `@page` rule is read with its selector list: a page name, `:first`, `:left`,
  `:right` and `:blank` (the first page is a right page; this layout leaves no page blank, so `:blank` matches none;
  `:left:right` matches none). The rules that apply to a page cascade by specificity (a name over `:first` and
  `:blank` over `:left` and `:right`) and then in document order. Shortcut: `size` and the margins of a rule with a
  selector are not applied (reported): every page keeps the size and margins of the rules without one, so the flow
  keeps one page area. The background of `@page` is not drawn (reported).
- **Margin boxes (§5):** the sixteen boxes inside the rules. A box is generated when its `content` is neither `none` nor
  `normal`; `content` takes strings (with CSS escapes), `counter(page)` and `counter(pages)` with a list style
  (decimal, decimal-leading-zero, roman, alpha, none); `string()`, `attr()` and other counters are left out and
  reported (shortcut: no running headers). The declarations of the page context (`font`, `color` and the others in the
  rule itself) are inherited by its margin boxes; they do not inherit from the document's root element.
- **Sizes (§5.3.2):** corners take the square of their two margins; the boxes of a row (top, bottom) share its width
  by their min-content and max-content widths: without a middle box the two outer ones by their content (by max-content
  when both fit, else by the room between min and max, else by min-content); with one, the middle box is resolved
  against an imagined box twice as wide as the wider outer one and centred, and the outer boxes take what is left on
  each side. The side columns (left, right) do the same with the heights of their content at the margin's width.
  Shortcut: a margin box's own `width` and `height` are ignored, its auto margins are 0.
- **Layout:** each margin box is a block of the CSS layout in a page context without margins, with the default
  `text-align` and `vertical-align` of §5.3 (`top-left` left, `top-center` centre, the corners towards the page area,
  the side boxes centred; `left-top` at the top, `left-bottom` at the bottom, the others in the middle), its height
  filled (its background and borders reach over the whole box) and its content moved down by `vertical-align`. Boxes
  with the same declarations, text and place are laid out once (a static footer on every page is laid out once; a page
  number once per page). Their drawings are artifacts: a pagination of the page, not content of the document.
- **Named pages (§7.1):** `page: name` on a box in the flow; `auto` takes the name of its parent. A box whose page name
  differs from that of the pages being filled starts a page of that name (also the box after a named one, which goes
  back to its parent's name); a named box that starts the document names the first page without an empty page before
  it. Inside table cells, floats, inline-blocks and absolute boxes, and while measuring, names do nothing. A box laid
  out again (`break-inside: avoid`) takes its names back with the rest. Names are compared in lower case.
- **Checks:** a middle box alone fills the row and a corner its square; two boxes shared by their content; a centred
  middle box; side boxes and `vertical-align` top and bottom; `counter(page)` and `counter(pages)` with roman and alpha
  styles; `:first`, `:left`, `:right`; the page context's colour; named pages (a named box and the box after it each
  start a page, a named first box, a name in a cell, a named box moved by `break-inside: avoid`); a selector with a size
  reported; broken rules, unknown selectors and functions, bad escapes, unclosed blocks and huge values; 1,000 pages
  with a page number and 2,000 named rules.
- **Compared with Chrome** (a report with a header and page numbers on every page, a cover from `:first`, footers from
  `:left` and `:right`, a chapter on a named page; and a page with all kinds of margin boxes: a long and a short box
  sharing a row, corners, side boxes, `vertical-align`, borders and padding, printed by Chrome headless on the same
  paper): the same pages and every word of the margin boxes and the content in the same place, across within 1.6 pt,
  down within 1.1 pt.
- **Audit** (an independent review, each finding shown with a probe and fixed with a check that fails without the fix;
  documents without margin boxes or page names lay out as before): properties of the page context that do not inherit
  (`border`, `padding`, `width`) were applied to every margin box (only inherited ones reach them now); a named first
  child inside a wrapper with padding or a border (`body { padding }` around a cover) left an empty first page (a box
  now starts with the name of its first child in the flow, or a top caption, §7.1); an at-rule without a block inside
  `@page` swallowed the margin box after it (it ends at its semicolon); `!important` in margin boxes was not honoured
  (those declarations now come after the others); a backslash at the end of a `content` string was kept.

### Step 10e, second part: a tagged PDF (2026-12-13)

- **Structure from the boxes:** after the box tree is built, each box gets a structure element described ahead of the
  drawing (`PdfTag`: parent, role, key), in the order of the document: `H1` to `H6`, `P`, `L` with `LI`, `Lbl` (the
  marker) and `LBody`, `Table` with `THead`, `TBody`, `TFoot`, `TR`, `TH` and `TD`, `Caption`, `BlockQuote`, `Sect`
  (`section`, `article`), `Figure` with the `alt` text (an empty `alt` marks a decoration: an artifact), `Link` for the
  outermost element of a link; an anonymous box and any other element with only text is a `P`, other elements a `Div`;
  `html` and `body` are the document itself. A float or absolute box in the text of an anonymous block stands beside
  that text, not inside its paragraph.
- **Drawings in painting order, kids in document order:** the layout paints backgrounds first, floats and positioned
  boxes by their stacking, so the structure tree (`PdfStructureTree`) makes an element only when content is first drawn
  for it or for an element inside it, and orders each element's kids (elements, marked content, link annotations) by
  key. Each run of text is marked content of its element (a run ends where the element changes); a paragraph over two
  pages has marked content on both, the second with its page. A link annotation carries `/StructParent` and is an
  object reference (`OBJR`) of its `Link`, with the parent tree entry.
- **Artifacts:** backgrounds, borders, decorations and bullets as before; the margin boxes; a header repeated on later
  pages and the copies of a fixed box on later pages (pagination: their content is tagged once, where it first stands).
  Inside an artifact the renderer marks nothing (it counts the artifacts it started).
- **Checks:** the structure of a document with a heading, a paragraph with a link, a numbered list, a table with a
  header and a figure (with its alt text, a decoration left out), every text inside marked content or an artifact; kids
  in document order although an absolute box and a float are painted out of it; a paragraph over two pages as one
  element; a repeated header, a fixed box and margin boxes tagged once or not at all; 240 nested boxes and 3,000 links.
- **For PDF/UA:** header cells carry their scope (`/Scope /Column` in the header, `/Row` elsewhere), a tagged link
  describes itself in `/Contents`, a page with tagged links orders its annotations by the structure (`/Tabs /S`), and the
  document's language comes from `<html lang>`. veraPDF (PDF/UA-1) then reports only what concerns the whole file: the
  standard fonts are not embedded (an embedded font from the font collection is), and the PDF/UA identification in
  the XMP metadata.
- **Audit** (an independent review with a checker of the structure against the content and veraPDF; each finding fixed
  with a check that fails without the fix): underlines and inline backgrounds were painted outside any marked content
  (now artifacts); a link in a repeated header, a fixed box or a margin box had no structure parent (an annotation
  cannot be an artifact: it is another object reference of its link); a link split by a block put its later text into
  the first paragraph's link, and its annotations onto the last (each block now has its own link element, and an
  annotation takes the link of its line); row groups were tagged in the order of the source, not the header first and
  the footer last as the table lays them out. A nested link (invalid HTML the parser keeps) stands inside the outer
  one. Left as is: text runs on either side of an absolute box with nothing visible between them form one run, so the
  box reads after them.

### MCP: HTML to PDF with the CSS layout (2026-12-13)

- `convert_document` writes an `.html`/`.htm` file as PDF with `HtmlPdfWriter` (encoding from a byte order mark or
  `<meta charset>`, the input size limit of the server), and `render_page` draws an HTML page from that PDF, so the
  preview is the file. HTML to DOCX, ODT, RTF, Markdown, text or XPS still reads it into the model (XPS is laid out
  from the model's PDF). The CSS layout is optional for applications, not for the server: the tool package references
  `Reglet.Css`.

## Phase 14: flexbox (amendment, 2026-12-15)

Phase 10 lays `display: flex` and `inline-flex` out as blocks and reports it. Page templates for invoices, reports
and letters are mostly written with flexbox today (a header with the logo left and the address right, rows of
labels and values, a footer bar), so they come out stacked. Phase 14 lays flex containers out as css-flexbox-1 says,
inside the CSS layout of phase 10 (`Reglet.Css`), with the same rules: nothing new in the public API, each step
checked against Chrome's print, a counter-check per test, hostile input, an audit and the Swift port.

- **Steps:**

  | Step | Content |
  | --- | --- |
  | 14a | One line: `display: flex`/`inline-flex`, `flex-direction` (also reversed), `flex-grow`, `flex-shrink`, `flex-basis` and the `flex` shorthand, resolving the flexible lengths (§9.7, the loop that freezes items at their limits), `justify-content`, `align-items`/`align-self` (with `stretch`), `gap`/`row-gap`/`column-gap`, auto margins, items made blocks (text directly in a container is an anonymous item) |
  | 14b | Several lines: `flex-wrap` (also reversed), `align-content`, `order`, the automatic minimum size (`min-width`/`min-height: auto` is the content's minimum unless the item clips), `baseline` alignment |
  | 14c | Pages: a column container breaks between its items and inside an item as a block does; a row container breaks between its lines, and a line higher than the rest of the page breaks inside its items as a table row breaks inside its cells; `break-before`/`break-after`/`break-inside` on items |
  | 14d | Chrome comparison over a set of templates, the Swift port, hardening (deep nesting, many items, huge factors) |

- **Decided:**
  - **Sizes from the existing measurement:** an item's min-content and max-content width come from the
    shrink-to-fit measurement floats and inline-blocks use (step 10c), once per box and available width, so nested
    flex containers stay linear as nested floats do. A column container lays each item out once at its final width;
    a row container lays an item out at most twice (for its hypothetical size and once stretched).
  - **Lay out first, then break:** a container is laid out as if the page had no end, then its lines and items are
    placed on the pages as table rows are (10b): grown or stretched sizes do not change at a page break. This keeps
    one layout per container instead of a layout per page.
  - **`order` and `*-reverse` move boxes, not the reading order:** the tagged PDF (10e) and the text order of the
    content stream follow the document, as CSS asks for accessibility.
  - **Baselines:** an item's baseline for `align-items: baseline` is its first line's (an inline-block's is its last,
    10c); an item without a line uses its bottom content edge, a flex container its first item's baseline.
  - **Limits:** items count against `MaxBlocks` as other boxes; `flex-grow` and `flex-shrink` are cut at 10^6 and
    lengths at the phase 10 limits, so a hostile factor gives a big box, not an overflow; each container measures each
    item at most a fixed number of times.
  - **Left out, reported:** `visibility: collapse` on items (laid out as `hidden`), `writing-mode` and right-to-left
    text (not in phase 10 either), `aspect-ratio`, and percentages against an indefinite height (taken as `auto`, as
    in phase 10).

### Step 14a (2026-12-15)

- **Box tree:** the children of a flex container become blocks (`inline`, `inline-block` and `inline-table` are
  blockified, floats do not float); text directly in it is an anonymous item; an anonymous box holding only
  out-of-flow boxes is no item and lays out where the container starts. `min-width` and `min-height` keep `auto`
  (as 0 everywhere but in a flex item), so nothing else changes.
- **Layout:** a flex container is a context of its own; its items are laid out as inline-blocks (`LayoutOwnBox`), at
  the size §9.7 resolves (the freeze loop, stopped after 1,000 rounds), the cross size measured at that width
  (`MeasureContent`, cached per box and width), stretched with `fixedHeight`. A column with an indefinite height takes
  its items' height within its min-height and max-height (§9.2). Its intrinsic widths for an enclosing shrink-to-fit
  are its items' side by side (row) or the widest (column). A list item keeps its marker as a flex item.
- **Checks:** grow, shrink weighed by the basis, all `justify-content` values, gaps, auto margins, `row-reverse`,
  `align-items`/`align-self`, a column, `inline-flex`, text items, list markers, a move to the next page, and hostile
  input (20,000 items with limits, 200 nested containers in rows and in columns, huge factors and lengths), each
  failing without its part (five counter-checks). Chrome comparison on a page of invoice and report patterns: all 113
  words in the same order, horizontally within 1.8 pt; vertically Chrome's whole-pixel borders and margins add about
  a point per row, and one word that fits Chrome's line by a fraction of a point wraps here.
- **Audit** (an independent review with probes; each fix with a check that fails without it): a table as an item lost
  its content (now wrapped like a floated table, the box taking the item's flex properties); a link as an item lost
  its link (a block-level `<a>` now carries it on its text, also outside flex containers); an item holding only an
  absolute box or an anchor, and white space around an absolute child, were taken for non-items or phantom items;
  `inline-flex` stood on its bottom edge (now on its first item's baseline, kept across nested containers);
  `column-reverse` overlapped items when moving one to the next page (pages are now taken in visual order); `max-height`
  did not hold a row item and its line; a percentage `row-gap` was of the width (now of a definite height, else 0);
  `justify-content: start | end | left | right` now stay physical in reversed directions. Left for 14c (solved there):
  an item higher than a page is measured as if unbroken, so its later content can overlap what follows it. Left as in phase 10: a
  percentage height inside a stretched item is taken as auto.
- **Audit of the Swift port** (no difference to .NET; three faults in both, fixed with checks): a stretched or flexed
  item that is itself a flex container now lays its items out in that height (a card whose foot has `margin-top:
  auto`); white space alone is no item also where `white-space` preserves it, while a no-break space is one; an
  item without a line (a picture, an empty box) gives the container its bottom border edge as baseline instead of
  being passed over.

### Step 14b (2026-12-15)

- **Lines:** a wrapping container breaks its items into lines by their hypothetical outer sizes and the gap (at least
  one item a line); each line resolves its flexible lengths on its own and is as high as its highest item, or as its
  baseline-aligned items above and below their shared baseline. A single line fills a definite cross size; several
  share it by `align-content` (stretch by default; `start`/`end` stay at the container's sides, `flex-start`/`flex-end`
  turn with `wrap-reverse`, which stacks the lines from the far side and swaps the items' cross start and end). A
  column wraps at its definite height, else at its max-height. A wrapping row is as narrow as its widest item for an
  enclosing shrink-to-fit box.
- **`order`:** a stable sort of the items for their places; the items are then laid out in document order, so the
  tagged PDF and the drawing order in the content stream keep the document's (as decided).
- **Baselines:** `align-items`/`align-self: baseline` in rows, an item without a line on its bottom border edge; the
  container's baseline is the one its first line's baseline-aligned items share, else its first item's. In a column
  `baseline` is `flex-start`, as the spec falls back.
- **Pages:** a line that crosses a page break moves to the next page whole and pushes the lines below it; a wrapping
  column moves to the next page as a whole when it fits there (breaking it follows in 14c).
- **Checks:** wrap, nowrap, row gaps, `wrap-reverse`, `align-content` (center, space-between, stretch, flex-start and
  start with `wrap-reverse`), cross alignment with `wrap-reverse`, a wrapping column, the minimum width of a wrapping
  row, `order` with reading and drawing order, baseline alignment, hostile input (20,000 wrapping items with `order`,
  200 nested wrapping containers, huge gaps), each failing without its part (twelve counter-checks). Chrome
  comparison on a page of tags, cards, totals, `order`, `wrap-reverse` and wrapping columns: all 95 words on the same
  lines and in the same columns, horizontally within 3.2 pt. Vertically Chrome on macOS takes Helvetica's own line
  height (12 pt for 11 pt text) where Reglet takes the 1.15 browsers give Arial (12.65 pt), so the page drifts by
  about 0.65 pt a line; the flex layout itself adds nothing.
- **Audit** (fixed with checks, in .NET and Swift): `align-items`/`align-self: start | end` stayed with flex-start and
  flex-end under `wrap-reverse` (now the container's own sides); a baseline group stood at the top of a `wrap-reverse`
  line (now at its cross start, the bottom); a wrapping column broke at its max-height below a larger min-height (the
  min wins); `align-content: baseline` falls back to `start`, `last baseline` to `end`. Left: `space-around` and
  `space-evenly` centre lines that overflow, as they centre items (the spec's newer "safe center" fallback is not
  followed); `safe` and `unsafe` prefixes are not read; `order` changes the places, not the painting order of
  overlapping items, as decided for the reading order.

### Step 14c (2026-12-16)

- **Rows:** a line that crosses a page break moves to the next page whole when it fits there. Otherwise it breaks
  inside its items as a table row breaks inside its cells: each item is laid out once at its real place (and undone)
  to see how high it grows across the break, the line takes the highest, and the lines and boxes below move down by
  the difference. In a breaking line the items stand at its top (cross alignment other than baseline would need the
  final height before the break); stretched items fill the grown line, so their backgrounds run across the pages. This
  solves what 14a left: an item higher than a page no longer overlaps what follows it.
- **Columns:** a single column breaks between its items and inside them as blocks do: an image, or an item with
  `break-inside: avoid`, that crosses a break moves to the next page when it fits there; any other item is laid out
  once at its place, and what it grows beyond its measured height (its content measured from a page top) pushes the
  items below. `column-reverse` takes the items top down as well. Shortcut: a wrapping column with several columns side
  by side moves to the next page as a whole when it fits there; breaking its columns apart is left.
- **Forced breaks:** `break-before: page` on an item starts its line (row) or the item (column) on a new page,
  `break-after: page` the next one, between items of a container in the flow (not inside table cells, flex items,
  floats or inline-blocks, as for blocks there). Left: the first item's `break-before` and the last's `break-after`
  are not passed to the container as css-flexbox-1 §10 asks (solved after 14d).
- **Cost:** the trial layouts nest (an item holding a container on a break lays out its own items once more). Their
  heights are kept by box, place, width and depth, since the outer trial and the final layout put an inner item at the
  same place: a chain of nested containers then costs little (200 nested containers over 400 lines: 0.4 s, was 212 s
  without; 30 levels: 0.04 s, was 1.1 s). They stop at a depth of three for where the place differs; deeper items keep
  their measured height, which is right unless their content moves at a break. No trial layout runs while measuring
  (an item's measured height is from a page top).
- **Free space:** in a column the push of a grown or moved item is taken up first by the free space after it
  (justify-content, auto margins, the end of a definite height), so a footer held at the bottom of a stretched card by
  `margin-top: auto` stays there when the row's line grows. A row of definite height does not grow, a max-height
  bounds the growth; a column item held below its content (max-height, shrunk) keeps its height.
- **Checks:** a row item higher than a page with a stretched item beside it, a column item over pages, items growing
  past their measured height (unbreakable blocks from 90 pt down) in rows and columns, `break-inside: avoid` and
  `column-reverse` across a break, forced breaks in a wrapping row and a column, hostile input (30 nested rows and
  columns, 200 nested containers, over 400 lines, under 30 s), each failing without its part (five counter-checks;
  without the cache, depth 1000 did not end within minutes).
- **Audit** (fixed with checks, in .NET and Swift): nested containers on a break cost about the cube of their depth
  (the depth limit bounded only the trials running at once; now the cache); a card's footer held at its bottom left
  the card when its row grew (pushed twice); a row of definite height grew past it; a column item with max-height
  grew past it; an inline-flex box's baseline stayed at a `wrap-reverse` line's height before it grew. The forced
  breaks are documented as they are (above). Left: an item with `overflow: hidden` whose clipped content runs over
  several pages leaves empty pages, as a block does (phase 10; solved after 14d).

### Step 14d (2026-12-16)

- **Chrome comparison** over four templates with flex layouts (an invoice with flex rows as a table, a report with
  KPI cards, two columns and a sidebar over three pages, a letter with sender line, address block, signatures and
  wrapping enclosures, and a page of lines and columns higher than a page with `break-before`): the same page counts,
  4,243 of 4,250 words matched in order, horizontally within 1.9 pt. Vertically the known drift of about 0.65 pt a
  line (Chrome on macOS sets Helvetica at 1.09, Reglet at the 1.15 browsers give Arial) moves the breaks of the long
  breaking page by one or two lines (21 words on the neighbouring page); everything else stands on the same page. The
  flex layout adds nothing.
- **Found on the way:** text after `letter-spacing` was spaced too, as the PDF's character spacing (`Tc`), like
  horizontal scaling (`Tz`) and the stroke-only render mode of synthetic bold, is text state that outlives its text
  object; the page renderer now resets them (also for DOCX to PDF). Check: text after a spaced span ends where it does
  without one (counter-checked).
- **Swift port:** the same code; all eleven pages of the templates are pixel-identical to .NET's.
- **Hardening:** 200 nested containers across pages under a second (14c's cache), 20,000 items, factors cut at 10^6,
  1,000 rounds of the flexible lengths, as recorded in docs/hardening.md.

### After 14d: three faults left open (2026-12-16)

- **`<br>` in a container:** it was made an item of its own, so the text before and after it stood side by side. It now
  stays in the anonymous item of the text around it, as in browsers.
- **Clipped content and pages:** content below the bottom of a box with `overflow` other than visible counted towards
  the pages. After such a box (and the absolute boxes it holds) the last page is the box's own; drawings on pages the
  document does not have are dropped, and a link target among them stands on the last page.
- **Forced breaks inside items:** flex items in the flow keep them (14c switched them off), also between the rows of a
  table in an item. A line with one is not moved whole; it is laid out once to see how high it grows, as a line crossing
  a page break. `break-before` of the first line and `break-after` of the last are the container's (css-flexbox-1 §10).
  Shortcuts: of a wrapping row only the very first and last item count for that, since the lines are not known before
  the layout; in a wrapping column the breaks inside items stay off, as it does not break.
- **Trial layouts:** the depth of three was too small: below four nested containers the box after them kept the place
  of the unbroken height, on an earlier page. Trials now go to any depth, at most 1,000 repeated ones of a box in a document
  deeper than three levels (a place that differs between trial and final layout can double them per level), kept by box
  and place alone.
- **Audit** (before the commit; fixed with checks): a container stretched over a break took the rest of the broken page
  for free space, so `justify-content: center`, auto margins or `column-reverse` pushed its content down, up to blank
  pages: an item's growth across breaks is now handed to it apart from its height and not shared out. A picture (or an
  item with `break-inside: avoid`) beside an item with a break was cut at the page end: the line moves. A break at a
  page top switched the line's alignment off. `wrap-reverse` broke twice. A break before a table's first row or after
  its last counted as one inside. A positioned table with `overflow: hidden` lost its later pages (tables are not
  clipped). Left: in a nested wrapping container every break counts as one inside, so such a line may break where it
  could have moved whole.
- **Checks:** each part with one that fails without it (27 counter-checks); 22 HTML files without such breaks (the 14d
  templates among them) render pixel-identical to 1.16.0.
- **Chrome comparison:** 24 one-case pages: 18 agree (same pages, words within 2 pt). The other six are left as they
  are: Chrome shares out the rest of a page before a break as free space (a centred, end-aligned or reversed stretched
  column starts lower on its first page, a table's rows grow into it, a footer beside a higher neighbour ends three pages
  after it), and it moves a picture that does not fit alone, where here its whole line moves.

## Consequences

- Reglet becomes a converter between the common office formats without a new repository, package line or license.
- The model will grow where RTF, DOC and EMF need what it lacks; such changes go into the phase that needs them.
- The facade grows by the small packages only; the size of an application that writes PDFs stays as it is.
- Every phase adds work to the Swift port; it follows each release as before.
