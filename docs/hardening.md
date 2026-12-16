# Hardening and operational safety (phase J)

## Package paths (J04)

Internal ZIP entry names are checked via `PackagePath.Validate`. Absolute paths, drive
specifiers and parent traversal (`..`) are rejected (`DocumentValidationException`) so that a
package cannot break out of the target tree.

## Resource limits (J05/J06)

`WriteOptions.Limits` (`ResourceLimits`) limits image size (`MaxImageBytes`,
`MaxImagePixels`), blocks (`MaxBlocks`), table cells (`MaxTableCells`), text length
(`MaxTextLength`) and the nesting depth of tables, lists and notes (`MaxNestingDepth`, 256 by
default; deeper content would overflow the stack and end the process) and the pages of a PDF (`MaxPages`,
100,000 by default: a line taller than the page or a large header repeated on every page can make very many).
The PDF writer checks the cancellation token for every new page, so a time limit also stops one long block.
Headers and footers count.
Exceedances lead to an `ImageException` or `DocumentValidationException` before appreciable memory
is consumed.

## Foreign input when reading

The readers treat every file as untrusted:

- **Compression bombs:** source files are limited to 512 MiB (seekable) or 256 MiB
  (non-seekable) before parsing; ZIP entries
  (DOCX/ODT), decoded PDF streams and the joined content of a PDF page are limited to
  256 MiB; a text run in ODT to `ResourceLimits.Default.MaxTextLength` characters. ToUnicode
  ranges are trimmed to the readable 2-byte codes.
- **Media:** images, previews, charts and embedded objects of one DOCX or ODT may decompress to at most
  256 MiB in total, counted per reference (each reference becomes its own copy). Further media are left out
  with a warning; the budget is charged before decompressing, so nothing beyond it is unpacked. BMP, GIF and TIFF
  pictures of one document, including the bitmaps inside EMF and WMF pictures, may decode to at most a billion pixels
  in total (ten pictures at the limit of one); pictures beyond that are left out with a warning. A BMP whose pixel data
  is not in the file is refused before anything is allocated.
- **TIFF:** the bytes of compressed or bit-reversed strips count against four times the file size, so overlapping
  strips are refused; a strip without a byte count ends where the next one begins. Of a tag only the values it can
  mean are read (8, a colour map 3 × 65,536).
- **Cell spans:** a table cell spans at most 1000 columns or rows (`TableCell.MaxSpan`); the readers bound a larger
  span from a file to it, because the writers lay out a span cell by cell.
- **SVG:** one conversion draws at most 250,000 elements, repeated `<use>` references included (each level of
  references can multiply the work tenfold below the depth limit); the rest is left out with a warning.
- **EMF and WMF:** the SVG a metafile becomes is limited to `MaxImageBytes` and the bitmaps of one picture to
  `MaxImagePixels` together; 1,024 saved device contexts and 16 nested clipping regions are kept, damaged records are
  skipped with a warning and a record size past the end stops the picture. A record holds at most a million points
  or region rectangles; a larger one is skipped as damaged.
- **PDF pages as images:** the image is limited to `MaxImagePixels`; one page may cost a billion units of work (a
  pixel or edge crossing one, an operator 16, a form 10,000 plus its bytes), after which the rest is left out with a
  warning; a path keeps a million points, a fill or stroke four million once flattened and outlined, clip masks 256 MB
  a page, 1,024 graphics states are saved, forms nest 16 deep, a dash pattern has at most 64 entries and a subpath at
  most 200,000 dash pieces (more draw it solid); a stroke's outline points are counted as they are made, dots of
  zero-length subpaths included, and the point limit of a path is checked a segment while curves are flattened; a stray
  `]` or `>>` in a content stream is skipped and operands that cannot be read end their stream, each with a warning, and
  what was drawn before stays. Text: loading a font costs 10,000 units and a glyph 16, each
  charstring operator, point and composite component read one more; a glyph has at most 65,536 points, composites
  nest 8 deep with 1,024 components, a charstring runs 100,000 operators with subroutines 10 deep, an embedded CMap
  keeps 65,536 mappings and 256 code space ranges, the widths of a CID font start at CID 0 and the ranges of a ToUnicode
  map write at most 4,194,304 characters (also when text is extracted); a damaged glyph or program is left out (a stand-in or a warning),
  a font program is read once a page and a glyph once a font. Images: one has at most 50 million pixels (more is left
  out with a warning), a JPEG 128 million samples before anything is allocated and its scans together sixteen times
  its blocks plus a million (thousands of progressive scans are refused); decoding an image costs its pixels and
  bytes, drawing it the pixels it paints and the samples it averages, an interpolated image also the steps from its edge
  to the first visible pixel; decoded images are kept for 256 MB a page; a
  rotated image is sampled straight from its source when its box exceeds 65,536 pixels a side or 64 million in all;
  damaged JPEG and fax data give an image or the warning that it cannot be decoded. JBIG2: each bitmap (page, region,
  symbol, pattern, grey-scale plane) has at most 50 million pixels; decoding a pixel costs five units, placing a
  symbol or halftone pattern its pixels, so symbol, halftone and region bombs end at the page's work limit and leave
  the image out with a warning; a bitmap costs 256 units besides its pixels, and a segment may refer to at most four
  million symbols, each reference costing eight units, counted before the list is built; damaged data keeps what was decoded. JPEG 2000: an image has at most 64 million samples
  (all components, checked side by side before anything is allocated) and 65,535 tiles; a tile-component costs 1,000
  units, a precinct and a code-block 128, a packet, a position of a position-driven progression and a segment one, a
  coding pass the code-block's samples, the wavelet two units a sample of each level's own resolution, the data its bytes; a palette is limited by the samples
  of the components its channels map to and a channel definition that swaps costs the entries after it; a code-block has
  at most 30 bit-planes and 256 segments, a length at most 32 bits; damaged or cut data gives an image or none, never
  an exception. Shadings and patterns: functions
  nest 8 deep with 8 inputs and 32 outputs, are read once a page by their object (at most 256 anew for one function),
  a sampled function holds 4 million samples and each costs 64 units (so the work limit bounds what the page keeps of them), a calculator program 10,000 tokens on a stack of 100, each evaluation
  costs its outputs and steps (`copy`, `index`, `roll` the values they move); a pixel painted from a shading or pattern
  costs four units, a mesh pixel two, and past the work limit no further pixel takes a colour; a tile bitmap has 0x800000
  pixels and 16384 a side at most, also once a form's matrix enlarges it (as poppler; larger tiles are drawn cell by cell), the image of repeated tiles 16
  million pixels, each cell drawn costs 10,000 units and its content, a tile its pixels, the image twice its pixels; a lattice row longer
  than its data or of more than 65,536 vertices is not drawn (the second with a warning); patterns nest 3 deep and a tile's content counts the nesting of the content using it; mesh buffers and shading patterns are kept for 64 MB a page; a pattern's tile painter shares the
  page's work and mask limits. Transparency: a group's or soft mask's buffer is its box's pixels within the buffer it
  is drawn into and counts against the page's 256 MB for masks while it is drawn; past it a group is drawn without its
  buffer and a mask is not applied, with a warning; making a buffer costs its pixels (a knockout group's twice), laying a group on the page or
  computing a mask two units a pixel (which bounds the memory of finished masks); a blend mode array is read once a
  page and costs its names; isolated masks are kept 16 times a dictionary and a lookup costs them.
  A document drawn as images is laid out within the PDF writer's limits and its PDF read back within the reader's 512 MB.
- **XPS:** the pages are translated within the limits of PDF pages drawn as images (the same painter, at 192 pixels an
  inch, fewer where a page would exceed `MaxImagePixels`); a page's markup costs a unit of work a character and stops at
  64 million characters with a warning; clips nest 64 deep in the XPS (the deepest clips by the box of all, with a
  warning); what is drawn as pixels in between costs its box once more when it is handed over; images and fonts are written once by
  their content, an installed font subset to the glyphs shown; damage that can only come from the PDF is reported as a
  damaged PDF.
- **PDF page size:** a `/MediaBox` side above 14,400 units (ISO 32000-1, annex C) or an empty one is replaced by A4
  with a warning; the structure recovery walks a page in steps of one point.
- **Cycles and depth:** PDF page trees are checked for cycles and a depth of 256; object
  streams must not themselves be compressed. A stack overflow, which would terminate the
  process, is thereby excluded.
- **RTF:** a file must start with `{\rtf`; groups nest at most 1024 deep and tables 64 deep; text, blocks and
  table cells are bounded as `ResourceLimits` gives them, pictures (hex or `\bin`) by the media budget above. The
  reader keeps no tree of the file, so a damaged file costs one pass: an unclosed group closes at the end of the file.
- **DOC:** the file must be a compound file with 512-byte sectors and a Word 97 or later FIB; encrypted files are
  refused. Every offset of the FIB, piece table, FKP pages, style sheet and property lists is checked against its
  stream; text is bounded by `MaxTextLength`, the translated RTF by `MaxDecodedBytes` (checked after every paragraph
  and picture), style chains by 32, list definitions by 4096, table rows by 63 cells, tab stops by 64, OfficeArt
  records by 100,000 and a nesting of 16. A picture is decoded once however often it is shown, and all pictures
  together are charged against the decoded-size limit; a note or comment holds no other, so a damaged story cannot
  recurse; only the root storage's streams are read. The RTF it becomes passes through the RTF reader's limits.
- **HTML to PDF (CSS layout):** the HTML parser's limits (elements, nesting 256) and the style sheet's budget apply; boxes are bounded by `MaxBlocks`, pages by `MaxPages`, images by the media budget; lengths are cut at about a kilometre and line-height factors at 100, so a hostile size gives many pages (bounded) rather than an overflow. Tables: cells count against `MaxTableCells`, a table has at most 1,000 columns and 4,000,000 slots; widths are measured once per box, and cells are aligned by laying out only the lowered cells again (those holding tables in the two outer table levels only), so nested tables stay linear. Offsets and clips of positioned boxes are applied once per drawing when the pages are painted (not per nesting level); fixed boxes are repeated on every page up to 200,000 drawings (reported). Margin boxes with the same declarations, text and place are laid out once (1,000 pages with a page number and 2,000 named page rules: 0.3 s); page names are kept as one entry per run of pages, so a layout pass taken back restores them in constant time. The structure tree of the tagged PDF makes its elements without recursion over the nesting depth and sorts each element's kids once when it is written. At most 1,000 floats per document (the others stand in the flow, reported), each context keeping its lowest float bottom per side; floats and inline-blocks are measured once per box and width and laid out once; inside a measurement nested ones are not drawn, so nested floats and inline-blocks stay linear (200 levels: 0.4 s). Flex items are measured the same way, once per box and width (200 nested flex containers: well under a second, 20,000 items with limits: under two seconds; 20,000 wrapping items with `order`: under two seconds, 200 nested wrapping containers with baseline alignment: under a second; 200 nested containers over 400 lines across pages: under a second, as the heights of the trial layouts that find how far items grow across a break are kept by place, and at most 1,000 repeated trials are made deeper than three levels); flex factors are cut at 10^6, and resolving the flexible lengths stops after 1,000 rounds (each freezes at least one item; the rest keep their sizes). Nothing is fetched; link targets other than `#id`, http(s), mailto, ftp and tel are dropped.
- **List level text:** a list level's number pattern or bullet (DOCX `w:lvlText`, RTF `\leveltext`, ODT
  `style:num-prefix`/`num-suffix` and `text:bullet-char`) is cut to 255 characters when read, Word's and RTF's own
  limit; a .doc file reaches it through the RTF reader.
- **Style chains:** DOCX `w:basedOn` and ODT `style:parent-style-name` chains are resolved once
  per style, iteratively and memoized, so a file with tens of thousands of chained styles reads in
  linear time without a deep recursion; a missing or cyclic parent ends the chain.
- **PDF object streams:** all object streams of a file may decode to at most 512 MiB in total.
- **Infinite loops:** the PDF lexer advances by at least one byte per token.
- **Error types:** damaged files lead to a `DocumentValidationException` (or
  `UnsupportedFeatureException` for deliberately unsupported features), not to arbitrary
  runtime exceptions such as `IndexOutOfRangeException` or `XmlException`.
- **XML:** DTDs and external entities are disabled (no XXE). Foreign XML may be nested at most
  1024 levels deep, because the cost of loading grows with the square of the depth.
- **Key derivation:** an encrypted file sets how many hash rounds derive its key. DOCX accepts at most
  10,000,000 rounds (the MS-OFFCRYPTO limit), ODT at most 1,000,000 per entry and 50,000,000 for the whole
  package; the writer options have the same limits.
- **Hyperlinks:** DOCX and ODT readers adopt only `http`, `https`, `mailto`, `#bookmark` and relative
  targets; any other scheme or network path is dropped with a warning and the text stays. The model itself
  refuses a script target (`javascript:`, `vbscript:`, `data:`), so no writer can emit one; the HTML writer also
  keeps only the targets the readers adopt.

**PDF forms:** an update that fills or flattens a form is limited to 256 MiB of new objects; a widget listed
several times is drawn once, and new objects are numbered above every object of the file, whatever its `/Size` says.
Filling or flattening a signed or certified file adds a warning.

**Markdown:** the tables of one document together have at most `MaxTableCells` cells (short rows count as full
ones); more is refused with a `DocumentValidationException`.

**Style sheets:** the work limit of an HTML style sheet counts every class of a compound selector.

**MCP server:** `read_workbook` returns at most `max_characters` (20,000 by default, 1,000,000 at most);
`merge_pdfs` and `extract_pdf_pages` write only `.pdf` files and `render_page` only `.png` files.

**Templates:** binding may add at most `ResourceLimits.MaxTemplateCharacters` characters (256 MiB by
default), counted over bound values and repeated regions or rows; invalid XML characters in row values
follow `InvalidXmlCharacters`. Conditions, regions and placeholders are resolved in linear time.

`DocumentSearch` limits a regular expression to one second per match step, so a backtracking pattern
ends with a `DocumentValidationException`.

## Cancellation (J07)

The `CancellationToken` is checked at defined points: DOCX per section and per image, ODT per
section and per image, PDF per section and per block. A cancelled job writes no output into a
stream.

## Temporary files (J08)

For a stream, output is written directly into the stream. For a path, the document is written
into a temporary file next to the target (`.<name>.<random>.tmp`) and moved over the target at
the end. A failed write (validation error, cancellation, full disk) therefore neither leaves a
half-written file behind nor destroys an existing file at the target path; the temporary file
is deleted.

## Non-seekable targets

Seekable targets (files, `MemoryStream`) are written directly; a PDF may thereby also begin
after existing data, the xref offsets count from the start of the PDF. Non-seekable targets
(e.g. an HTTP response body) are built in all three formats in a **memory buffer**
(`MemoryStream`, no temporary file) and then transferred with `CopyToAsync`. This also works
with streams that forbid synchronous writes (ASP.NET Core, `AllowSynchronousIO = false`). An
error or cancellation during the build leaves the target stream unchanged.

## Concurrency (J09)

The writers hold **no global state**; object registries, resource management, font caches and
image management are per call. Several documents can therefore be written in parallel and even
simultaneously to different formats; the output is identical to the sequential case.

## Error texts (J10)

Error messages and warnings name the affected format (prefix `DOCX:`, `ODT:`, `PDF:`) and the
feature or the reason, but contain **no** document content (no texts, no metadata values).
Example: `PDF: characters outside WinAnsi are replaced with '?'.`
They name no values from the file either (EMF record types, font names, MIME types, field names, character sets);
an `<input>` type is named only when it is one HTML defines.
