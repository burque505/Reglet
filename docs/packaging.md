# Packages and release (phase L)

## Packages (L01/L02)

One package per project. Users normally install only the facade `Reglet`; it pulls in the
writers as a dependency. Advanced users can reference individual packages.

| Package | Content |
| --- | --- |
| `Reglet` | Facade and builder (recommended entry) |
| `Reglet.Core` | Model, value types, writer contracts |
| `Reglet.Fonts` | Caller-provided fonts: `FontFace`, `FontCollection` (depends on `Core`; `Pdf` depends on `Fonts`) |
| `Reglet.Docx` | DOCX reader and writer |
| `Reglet.Odt` | ODT reader and writer |
| `Reglet.Pdf` | PDF writer and reader, `PdfCanvas`, the page-faithful HTML preview |
| `Reglet.Html` | HTML reader and writer (simple, editable HTML; depends on `Core`) |
| `Reglet.Markdown` | Markdown (CommonMark with GFM tables, strikethrough, task lists and autolinks) and plain text reader and writer (depends on `Core` and `Html`; ADR-0053) |
| `Reglet.Rtf` | RTF writer and reader (depends on `Core` only; ADR-0053) |
| `Reglet.Doc` | Word 97–2003 (`.doc`) reader (depends on `Core` and `Rtf`; in the facade; ADR-0053) |
| `Reglet.Css` | HTML to PDF with a CSS layout: CSS 2.1 boxes laid out on pages (depends on `Core`, `Fonts`, `Html` and `Pdf`; not in the facade; ADR-0053 phase 10) |
| `Reglet.Imaging` | Rasterizer and XPS writer: PDF pages and documents as PNG, documents as XPS (depends on `Core`, `Fonts` and `Pdf`; not in the facade; ADR-0053) |
| `Reglet.Hyphenation` | Optional: TeX hyphenation patterns, 24 pattern sets for 22 languages (depends on `Core` only; the facade does not pull it in) |
| `Reglet.Mcp` | The MCP server for AI agents as a .NET tool (`reglet-mcp`); an application under `apps/`, not a library: it depends on the MCP C# SDK and Microsoft.Extensions hosting, whose licences ship in the package (ADR-0045) |
| `Reglet.Validation` | Optional: document validator for DOCX, XLSX, ODF and PDF with the embedded ECMA-376 schemas (depends on `Core` and `Pdf`; the facade does not pull it in; ADR-0044) |
| `Reglet.Xlsx` | Optional: Excel workbook writer and reader for the workbook model in `Core` (depends on `Core` only; the facade does not pull it in; ADR-0043) |
| `Reglet.Ods` | Optional: ODS workbook writer and reader for the same workbook model (depends on `Core` only; the facade does not pull it in; ADR-0047) |

```csharp
var document = PortableDocument.Create()
    .Metadata(title: "Report")
    .Heading("Title", level: 1)
    .Paragraph("Text")
    .Build();

await DocumentWriter.WriteAsync(document, "report.docx");
await DocumentWriter.WriteAsync(document, "report.odt");
await DocumentWriter.WriteAsync(document, "report.pdf");
```

## Package validation (L03)

`EnablePackageValidation` is enabled; during packing the public API and the supported target
frameworks are checked.

## Sources and symbols (L04)

Every package contains repository metadata (URL and commit; the URL is the public GitHub remote
`https://github.com/m-rehder/Reglet`), a
`.snupkg` with symbols and embedded sources (`EmbedUntrackedSources`), and the build is
deterministic. An automatic Source Link mapping to online sources would require a build-time
package (`Microsoft.SourceLink.*`); that violates the zero-dependency rule and is therefore
deliberately not used.

## Zero-dependency check of the package (L08)

`build/check-package.sh` packs the library and checks that no package contains foreign
dependencies, foreign DLLs or font files.

## Checksums (L10)

`build/checksums.sh` produces `artifacts/packages/SHA256SUMS` for all `.nupkg`/`.snupkg` after
packing and immediately checks the file against the packages. The file is published together
with the packages; consumers verify with `sha256sum --check SHA256SUMS` (macOS:
`shasum -a 256 --check SHA256SUMS`). No checksums were produced for 1.0.0.

## Beta and release (L09/L10)

`build/check-beta.sh` packs the library into a local feed and builds/runs `smoke/Smoke.Package`,
which references only the NuGet package `Reglet` (local `NuGet.config`). This proves
package consumption without third-party sources; the two examples under `examples/` additionally
build against the library as consumers. A version is released once all gates are green; the package
version lives centrally in `Directory.Build.props`, and the package consumer
`smoke/Smoke.Package` references the same version.

## Automated release (phase V)

The steps above are bundled in scripts; details in [versioning.md](versioning.md):

| Step | Script | Content |
| --- | --- | --- |
| Version (V03) | `build/set-version.sh X.Y.Z` | sets `Directory.Build.props` and `Smoke.Package` |
| Changelog (V03) | `build/release-notes.sh X.Y.Z` | extracts the section from `release-notes.md` |
| Release (V02) | `build/release.sh X.Y.Z` | checks, builds, tests, packs, signs, checksums, optional push |
| Signing (V01) | `build/sign-packages.sh` | optional `dotnet nuget sign` (needs `REGLET_SIGN_CERT`) |

`build/release.sh` runs **every** release through the zero-dependency audit
(`check-zero-dependency.sh` and `check-package.sh`, V04) and signs only when a certificate is
set (`REGLET_SIGN_CERT`). By hand, registry publication happens via
`REGLET_NUGET_SOURCE`/`REGLET_NUGET_TOKEN`. The tag workflow
[.github/workflows/release.yml](../.github/workflows/release.yml) invokes `build/release.sh` without them and
publishes to nuget.org by trusted publishing (see [versioning.md](versioning.md)).

## Publication

A release tag `vX.Y.Z` is pushed to GitHub (`https://github.com/m-rehder/Reglet`):

```bash
build/set-version.sh X.Y.Z        # set the version
build/release.sh X.Y.Z            # check, pack, sign, checksums
git tag -a vX.Y.Z -m "Version X.Y.Z"
git push origin main vX.Y.Z
```

Pushing the tag triggers the release workflow
([.github/workflows/release.yml](../.github/workflows/release.yml)): it publishes the packages to
nuget.org by trusted publishing and creates the GitHub release with the artifacts from
`artifacts/packages/` (one `.nupkg` and one `.snupkg` per package, `SHA256SUMS`, `RELEASE-NOTES.md`).
Maintainers also push the tag to a private mirror; see [versioning.md](versioning.md).

## PDF/A validation (R01)

Archive PDFs can optionally be checked with the external validator **veraPDF**. It is not part
of the offline build; the `PDF/A` suite runs it only when the environment variable
`REGLET_VERAPDF` points to the CLI:

```bash
REGLET_VERAPDF=/path/to/verapdf \
  dotnet run --project tests/Reglet.CompatibilityTests --configuration Release
```

Without the variable the validation step is skipped; CI (`.github/workflows/ci.yml`) installs
veraPDF 1.30.4 and sets it. The structural check (OutputIntent, `/ID`,
XMP, embedded fonts, attachments) always runs.

## Optional external checks

The compatibility suite runs further independent checks only when the matching variable is set:

| Variable | Tool | Check |
| --- | --- | --- |
| `REGLET_SOFFICE` | LibreOffice `soffice` | office smoke, LibreOffice cross-format import and LibreOffice-produced PDF preservation |
| `REGLET_PDFTOPPM` | poppler `pdftoppm` | visual regression (also needs `REGLET_SOFFICE`) |
| `REGLET_VERAPDF` | veraPDF | PDF/A-2b/3b |
| `REGLET_MSOFFCRYPTO` | Python with `msoffcrypto-tool` | DOCX encryption |
| `REGLET_XMLDSIG` | Python with `lxml` and `cryptography` | DOCX XML signature |
| `REGLET_PYHANKO` | Python with `pyHanko` | PDF signatures and timestamps |

The Python variables point to the interpreter, for example
`REGLET_PYHANKO=/path/to/venv/bin/python`.
