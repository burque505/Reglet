# Reglet MCP server

<!-- mcp-name: io.github.m-rehder/reglet -->

`reglet-mcp` lets AI agents (Claude, Copilot, Cursor and any other MCP client) create, convert, read, fill and validate
office documents: DOCX, ODT, PDF, HTML, Markdown, plain text, RTF (written), and Excel or LibreOffice workbooks. It runs locally over stdio and needs neither Office nor
LibreOffice; it is built on [Reglet](https://github.com/m-rehder/Reglet).

## Install

```
dotnet tool install -g Reglet.Mcp
```

It needs the .NET 10 runtime. With the .NET 10 SDK it also runs without installing, as nuget.org shows on the
package's "MCP Server" tab:

```
dnx Reglet.Mcp --yes
```

## Configure

The server may read and write files only inside the directories given with `--root` (several allowed); without one
it uses the directory it is started in. Paths the agent passes are relative to the first root.

Claude Code:

```
claude mcp add reglet -- reglet-mcp --root ~/Documents/reports
```

Claude Desktop and other clients (`mcpServers` in their JSON configuration):

```json
{
  "mcpServers": {
    "reglet": { "command": "reglet-mcp", "args": ["--root", "/Users/me/Documents/reports"] }
  }
}
```

## Tools

| Tool | What it does |
| --- | --- |
| `create_document` | Writes DOCX, ODT, PDF, HTML, Markdown, text or RTF from Markdown (CommonMark with GitHub tables: headings, emphasis, links, lists, quotes, code, tables, page breaks). |
| `convert_document` | Converts between DOCX, ODT, PDF, HTML, Markdown, RTF and plain text, reads Word 97–2003 (.doc), writes XPS. HTML to PDF is laid out with CSS as a browser prints it. |
| `read_document` | Returns a document's content as Markdown-like text. |
| `fill_template` | Fills the `{{Name}}` placeholders of a DOCX or ODT template; its styles stay. |
| `validate_file` | Checks DOCX, XLSX, ODT/ODS or PDF against the standards, with part and line of each finding. |
| `create_workbook` | Writes an Excel (.xlsx) or LibreOffice (.ods) workbook from rows of values; `=` starts a formula. |
| `read_workbook` | Returns each sheet of an .xlsx or .ods as rows of the values the spreadsheet shows. |
| `merge_pdfs` | Merges PDFs into one. |
| `extract_pdf_pages` | Writes chosen pages of a PDF into a new one. |
| `render_page` | Draws a page of a PDF, DOCX, DOC, ODT, HTML (laid out with CSS), Markdown, RTF or text file as a PNG image (shapes, text, images, shadings, patterns, transparency). |

## Safety

- No path outside the roots is used, also not through `..` or a symbolic link.
- An existing file is replaced only when the agent passes `overwrite: true`, and only after the new file was written
  completely; a failed write leaves the old file as it was.
- In workbooks, values with leading zeros or a leading `+` (postcodes, phone numbers) stay text.
- The readers are hardened against hostile files (size, depth and decoding budgets); a broken file is a tool error,
  not a crash.
- Nothing is fetched from the network, and no other program is started.

MIT licensed. The assemblies the tool carries (the MCP C# SDK under Apache 2.0, Microsoft.Extensions under MIT) are
listed in `THIRD-PARTY-NOTICES.md` in the package.
