using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using Reglet;
using Reglet.Mcp;

// Checks of the Reglet MCP server (ADR-0045): the tools in-process, the path policy, and one session over stdio.
var root = Directory.CreateTempSubdirectory("reglet-mcp-");
var outside = Directory.CreateTempSubdirectory("reglet-mcp-outside-");
var failures = 0;
void Check(bool condition, string message)
{
    if (!condition)
    {
        failures++;
        Console.Error.WriteLine("FAIL: " + message);
    }
}

void Throws(Action action, string expected, string message)
{
    try
    {
        action();
        Check(false, message + " (no error)");
    }
    catch (McpException exception)
    {
        Check(exception.Message.Contains(expected, StringComparison.Ordinal), $"{message}: {exception.Message}");
    }
}

try
{
    var tools = new DocumentTools(new PathPolicy([root.FullName]));

    // Markdown in, every format out; the text comes back with its structure from DOCX and ODT.
    const string Markdown = "# Status\n\nAll **good**, *on time* and `ok`.\n\n- one\n- two\n\n1. first\n2. second\n\n| A | B |\n|---|---|\n| 1 | 2 |\n\n---\n\nNext page.";
    foreach (var extension in new[] { "docx", "xml", "odt", "pdf", "html", "md", "txt" })
    {
        var result = await tools.CreateDocumentAsync($"report.{extension}", Markdown, "Report");
        Check(result.StartsWith("Wrote ", StringComparison.Ordinal) && File.Exists(Path.Combine(root.FullName, $"report.{extension}")), $"create_document writes {extension}: {result}");
    }

    foreach (var extension in new[] { "docx", "odt", "xml" })
    {
        var text = tools.ReadDocument($"report.{extension}");
        Check(text.Contains("# Status", StringComparison.Ordinal) && text.Contains("All good, on time and ok.", StringComparison.Ordinal)
            && text.Contains("- one", StringComparison.Ordinal) && text.Contains("| A | B |", StringComparison.Ordinal) && text.Contains("| 1 | 2 |", StringComparison.Ordinal)
            && text.Contains("Next page.", StringComparison.Ordinal), $"read_document of {extension} keeps the structure:\n{text}");
        // The validator reads packages, not Flat OPC (convert it with DocxFlatOpc.ToDocx first).
        if (extension != "xml")
        {
            var report = tools.ValidateFile($"report.{extension}");
            Check(report.Contains(": valid,", StringComparison.Ordinal), $"Created {extension} is valid: {report}");
        }
    }

    var cut = tools.ReadDocument("report.docx", max_characters: 100);
    Check(cut.Contains("[… cut at 100", StringComparison.Ordinal), "read_document cuts long text with a note.");

    // Conversion, template, workbook, PDF pages.
    Check((await tools.ConvertDocumentAsync("report.docx", "converted.odt")).StartsWith("Wrote ", StringComparison.Ordinal), "convert_document DOCX → ODT.");
    Check((await tools.ConvertDocumentAsync("report.docx", "converted.xps")).StartsWith("Wrote ", StringComparison.Ordinal)
        && File.ReadAllBytes(Path.Combine(root.FullName, "converted.xps")).AsSpan(0, 2).SequenceEqual("PK"u8), "convert_document DOCX → XPS.");

    // HTML to PDF and its rendering go through the CSS layout: the page size of @page, a header from a margin box.
    File.WriteAllText(Path.Combine(root.FullName, "page.html"), "<html lang='en'><head><style>@page { size: 200pt 200pt; margin: 20pt; @top-center { content: 'Page ' counter(page) } } "
        + ".box { float: right; width: 50pt; height: 50pt; background: #c00 }</style></head><body><div class='box'></div><p>Hello CSS</p><img src='file:///etc/hosts'></body></html>");
    var css = await tools.ConvertDocumentAsync("page.html", "page.pdf");
    var cssPdf = File.ReadAllBytes(Path.Combine(root.FullName, "page.pdf"));
    Check(css.Contains("laid out with CSS", StringComparison.Ordinal) && PdfInspection.Read(new MemoryStream(cssPdf)).Pages[0].Width == 200
        && string.Join(" ", new PdfDocumentReader().ReadPageTexts(new MemoryStream(cssPdf))).Contains("Page 1", StringComparison.Ordinal)
        && css.Contains("layout: HTML to PDF: an image that is not a data: URI is not loaded.", StringComparison.Ordinal), "convert_document HTML → PDF with the CSS layout: " + css);
    tools.RenderPage("page.html", "html.png", resolution: 72);
    var htmlPng = File.ReadAllBytes(Path.Combine(root.FullName, "html.png"));
    Check(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(htmlPng.AsSpan(16)) == 200, "render_page draws HTML with the CSS layout (200 pt page at 72 dpi).");
    Check((await tools.ConvertDocumentAsync("page.html", "page.docx")).StartsWith("Wrote ", StringComparison.Ordinal), "HTML to DOCX still reads into the model.");
    await tools.CreateDocumentAsync("template.docx", "Dear {{Name}},\n\nyour order {{Order}} ships today.");
    await tools.FillTemplateAsync("template.docx", "letter.docx", new() { ["Name"] = "Ms Jansen", ["Order"] = "A-1001" });
    Check(tools.ReadDocument("letter.docx").Contains("Dear Ms Jansen,", StringComparison.Ordinal) && tools.ReadDocument("letter.docx").Contains("A-1001", StringComparison.Ordinal), "fill_template fills the placeholders.");
    Throws(() => tools.FillTemplateAsync("template.docx", "letter.pdf", new() { ["Name"] = "x" }).GetAwaiter().GetResult(), "same format", "fill_template keeps the template's format.");

    await tools.CreateWorkbookAsync("sums.xlsx", [new SheetInput { Name = "Items", Rows = [["Item", "Qty", "Price", "Total"], ["Arm", "4", "89.9", "=B2*C2"], ["Note", "n/a", null, ""]] }]);
    var sheet = tools.ReadWorkbook("sums.xlsx");
    Check(sheet.Contains("## Items", StringComparison.Ordinal) && sheet.Contains("2\tArm\t4\t89.9\t=B2*C2", StringComparison.Ordinal) && sheet.Contains("3\tNote\tn/a", StringComparison.Ordinal), $"create_workbook and read_workbook: numbers, formulas, text:\n{sheet}");
    Check(tools.ValidateFile("sums.xlsx").Contains("XLSX: valid", StringComparison.Ordinal), "The workbook is valid.");
    Throws(() => tools.CreateWorkbookAsync("bad.xlsx", [new SheetInput { Name = "a/b", Rows = [] }]).GetAwaiter().GetResult(), "not a valid sheet name", "create_workbook rejects a sheet name Excel refuses.");
    Throws(() => tools.CreateWorkbookAsync("bad.docx", [new SheetInput { Name = "S" }]).GetAwaiter().GetResult(), ".xlsx or .ods", "create_workbook writes .xlsx or .ods only.");
    await tools.CreateWorkbookAsync("sums.ods", [new SheetInput { Name = "Items", Rows = [["Item", "Qty", "Price", "Total"], ["Arm", "4", "89.9", "=B2*C2"], ["Note", "n/a", null, ""]] }]);
    var odsSheet = tools.ReadWorkbook("sums.ods");
    Check(odsSheet == sheet, $"create_workbook and read_workbook give the same for .ods as for .xlsx:\n{odsSheet}");
    Check(tools.ValidateFile("sums.ods").Contains("ODS: valid", StringComparison.Ordinal), "The ODS workbook is valid.");

    // Long cells: read_workbook returns at most max_characters and says that it cut.
    await tools.CreateWorkbookAsync("long.xlsx", [new SheetInput { Name = "Long", Rows = [.. Enumerable.Range(0, 30).Select(_ => Enumerable.Repeat(new string('A', 2000), 5).ToList<string?>())] }]);
    var longSheet = tools.ReadWorkbook("long.xlsx");
    Check(longSheet.Length < 20_100 && longSheet.EndsWith("[… cut at 20000 characters]", StringComparison.Ordinal), $"read_workbook cuts long sheets with a note ({longSheet.Length} characters).");
    Check(tools.ReadWorkbook("long.xlsx", max_characters: 100).EndsWith("[… cut at 100 characters]", StringComparison.Ordinal), "read_workbook takes max_characters.");

    tools.MergePdfs(["report.pdf", "report.pdf"], "both.pdf");
    var pages = DocumentReader.ReadPdfPages(File.OpenRead(Path.Combine(root.FullName, "both.pdf"))).Count;
    tools.ExtractPdfPages("both.pdf", $"2-{pages}", "rest.pdf");
    Check(DocumentReader.ReadPdfPages(File.OpenRead(Path.Combine(root.FullName, "rest.pdf"))).Count == pages - 1, "merge_pdfs and extract_pdf_pages.");
    Throws(() => tools.MergePdfs(["report.pdf"], "hook.sh"), "must end in .pdf", "merge_pdfs writes .pdf only.");
    Throws(() => tools.ExtractPdfPages("both.pdf", "1", ".pdf"), "must end in .pdf", "extract_pdf_pages writes a named .pdf only.");
    Throws(() => tools.RenderPage("report.pdf", ".gitignore", overwrite: true), "must end in .png", "render_page writes .png only.");
    var rendered = tools.RenderPage("report.pdf", "page.png", page: 1, resolution: 50);
    var png = File.ReadAllBytes(Path.Combine(root.FullName, "page.png"));
    Check(rendered.StartsWith("Wrote ", StringComparison.Ordinal) && png.AsSpan(1, 3).SequenceEqual("PNG"u8), "render_page writes a PNG: " + rendered);
    var docxPage = tools.RenderPage("report.docx", "docx.png", page: 1, resolution: 50);
    Check(docxPage.StartsWith("Wrote ", StringComparison.Ordinal) && File.ReadAllBytes(Path.Combine(root.FullName, "docx.png")).AsSpan(1, 3).SequenceEqual("PNG"u8), "render_page draws a DOCX page: " + docxPage);
    Throws(() => tools.RenderPage("report.docx", "other.png", page: 99), "pageNumber", "render_page refuses a DOCX page beyond the last.");
    Throws(() => tools.RenderPage("report.pdf", "page.png", page: 1, overwrite: false), "exists", "render_page does not overwrite silently.");
    Throws(() => tools.RenderPage("report.pdf", "other.png", page: 99), "pageNumber", "render_page refuses a page beyond the last.");
    Throws(() => tools.RenderPage("report.pdf", "other.png", resolution: 5000), "resolution", "render_page refuses a resolution out of range.");
    Check(DocumentTools.PageList("1-3,7,5").SequenceEqual([1, 2, 3, 7, 5]), "Page lists keep their order.");
    foreach (var bad in new[] { "0", "3-1", "x", "1-20000", "" })
    {
        Throws(() => DocumentTools.PageList(bad), bad.Length == 0 ? "No pages" : "not a page", $"'{bad}' is not a page list.");
    }

    // The path policy: nothing outside the roots, also not through .. or a symbolic link; no silent overwrite.
    File.WriteAllText(Path.Combine(outside.FullName, "secret.docx"), "secret");
    Throws(() => tools.ReadDocument(Path.Combine(outside.FullName, "secret.docx")), "outside", "An absolute path outside the root is refused.");
    Throws(() => tools.ReadDocument("../" + outside.Name + "/secret.docx"), "outside", "A relative path out of the root is refused.");
    try
    {
        Directory.CreateSymbolicLink(Path.Combine(root.FullName, "link"), outside.FullName);
        File.CreateSymbolicLink(Path.Combine(root.FullName, "file-link.docx"), Path.Combine(outside.FullName, "secret.docx"));
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        // Windows without the right to create links: the link cases cannot be set up here.
        Console.WriteLine("note: symbolic links cannot be created here; the link checks are skipped.");
    }

    if (Directory.Exists(Path.Combine(root.FullName, "link")))
    {
        Throws(() => tools.ReadDocument("link/secret.docx"), "outside", "A symbolic link out of the root is refused.");
        Throws(() => tools.CreateDocumentAsync("link/new.docx", "x").GetAwaiter().GetResult(), "outside", "Writing through a link out of the root is refused.");
        Throws(() => tools.ReadDocument("file-link.docx"), "outside", "A file link out of the root is refused.");
    }
    Throws(() => tools.CreateDocumentAsync("report.docx", "x").GetAwaiter().GetResult(), "overwrite", "An existing file is not replaced without overwrite.");
    Check((await tools.CreateDocumentAsync("report.docx", "x", overwrite: true)).StartsWith("Wrote ", StringComparison.Ordinal), "overwrite: true replaces it.");
    Throws(() => tools.ReadDocument("missing.docx"), "does not exist", "A missing file is reported.");
    Throws(() => tools.ReadDocument("sums.xlsx"), "", "A workbook is not a document.");
    File.WriteAllBytes(Path.Combine(root.FullName, "broken.docx"), [1, 2, 3]);
    Throws(() => tools.ReadDocument("broken.docx"), "", "A broken file is a tool error, not a crash.");
    Check(tools.ValidateFile("broken.docx").Contains("not valid", StringComparison.Ordinal), "validate_file reports a broken file.");
    try
    {
        _ = new PathPolicy([Path.Combine(root.FullName, "no-such-folder")]);
        Check(false, "A missing root is refused at start.");
    }
    catch (ArgumentException exception)
    {
        Check(exception.Message.Contains("does not exist", StringComparison.Ordinal), "A missing root is refused at start: " + exception.Message);
    }

    // Audit 2026-11-24: a failed overwrite keeps the old file; a dangling link out of the root is refused; codes stay
    // text; a far-right column does not blow up the text.
    var before = File.ReadAllBytes(Path.Combine(root.FullName, "rest.pdf"));
    Throws(() => tools.ExtractPdfPages("both.pdf", "900", "rest.pdf", overwrite: true), "", "Extracting a page that does not exist fails.");
    Check(File.ReadAllBytes(Path.Combine(root.FullName, "rest.pdf")).SequenceEqual(before), "A failed overwrite leaves the old file as it was.");
    Check(!Directory.GetFiles(root.FullName, "*.tmp").Any(), "A failed write leaves no temporary file.");
    try
    {
        File.CreateSymbolicLink(Path.Combine(root.FullName, "dangling.docx"), Path.Combine(outside.FullName, "created-through-link.docx"));
        Throws(() => tools.CreateDocumentAsync("dangling.docx", "x", overwrite: true).GetAwaiter().GetResult(), "outside", "A dangling link out of the root is refused.");
        Check(!File.Exists(Path.Combine(outside.FullName, "created-through-link.docx")), "Nothing was written outside the root.");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine("note: symbolic links cannot be created here; the dangling link check is skipped.");
    }

    // Audit 2026-11-28: a link whose target runs through another link out of the root is refused too, for reading,
    // writing and a dangling target; a link loop is an error, not a hang.
    try
    {
        Directory.CreateDirectory(Path.Combine(root.FullName, "folder"));
        Directory.CreateSymbolicLink(Path.Combine(root.FullName, "folder", "out"), Path.Combine("..", "..", outside.Name));
        File.CreateSymbolicLink(Path.Combine(root.FullName, "chain.docx"), Path.Combine("folder", "out", "secret.docx"));
        File.CreateSymbolicLink(Path.Combine(root.FullName, "chain-new.docx"), Path.Combine("folder", "out", "chained.docx"));
        File.CreateSymbolicLink(Path.Combine(root.FullName, "loop-a.docx"), Path.Combine(root.FullName, "loop-b.docx"));
        File.CreateSymbolicLink(Path.Combine(root.FullName, "loop-b.docx"), Path.Combine(root.FullName, "loop-a.docx"));
        Throws(() => tools.ReadDocument("chain.docx"), "outside", "A link chain out of the root is refused for reading.");
        Throws(() => tools.CreateDocumentAsync("chain-new.docx", "x", overwrite: true).GetAwaiter().GetResult(), "outside", "A link chain out of the root is refused for writing.");
        Check(!File.Exists(Path.Combine(outside.FullName, "chained.docx")), "Nothing was written outside the root through a link chain.");
        Throws(() => tools.CreateDocumentAsync("loop-a.docx", "x", overwrite: true).GetAwaiter().GetResult(), "symbolic links", "A link loop is refused.");
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine("note: symbolic links cannot be created here; the link chain checks are skipped.");
    }

    // The check compares the spelling on disk: on a case-insensitive volume a differently written root is still inside.
    var upper = Path.Combine(root.Parent!.FullName, root.Name.ToUpperInvariant(), "report.docx");
    if (File.Exists(upper))
    {
        Check(tools.ReadDocument(upper).Length > 0, "A differently written path to the root is inside on a case-insensitive volume.");
    }

    foreach (var (value, number) in new[] { ("01234", false), ("+4930123", false), ("-012", false), ("0", true), ("0.5", true), ("-0.5", true), ("1e3", true), (" 5 ", true), ("12,5", false), ("NaN", false) })
    {
        Check(DocumentTools.IsNumber(value, out _) == number, $"'{value}' is {(number ? "a number" : "text")}.");
    }

    await tools.CreateWorkbookAsync("codes.xlsx", [new SheetInput { Name = "S", Rows = [["Postcode", "Phone"], ["01067", "+49 351 1234"]] }]);
    Check(tools.ReadWorkbook("codes.xlsx").Contains("2\t01067\t+49 351 1234", StringComparison.Ordinal), "Codes and phone numbers stay text in the workbook.");
    var wide = new Workbook();
    wide.AddWorksheet("W").Cell(1, 500).Value = "far";
    await using (var file = File.Create(Path.Combine(root.FullName, "wide.xlsx")))
    {
        await new XlsxWorkbookWriter().WriteAsync(wide, file);
    }

    var wideText = tools.ReadWorkbook("wide.xlsx");
    Check(wideText.Contains("[columns after 200 are not shown]", StringComparison.Ordinal) && wideText.Length < 2000, "A far-right column is cut, not padded out.");

    // One session over stdio, as a client runs the server.
    failures += await StdioSession(root.FullName);
}
catch (Exception exception)
{
    failures++;
    Console.Error.WriteLine("FAIL: " + exception);
}
finally
{
    root.Delete(recursive: true);
    outside.Delete(recursive: true);
}

Console.WriteLine(failures == 0 ? "Reglet MCP server: all checks passed." : $"Reglet MCP server: {failures} check(s) failed.");
return failures == 0 ? 0 : 1;

static async Task<int> StdioSession(string root)
{
    var server = Path.Combine(AppContext.BaseDirectory, "Reglet.Mcp.dll");
    using var process = Process.Start(new ProcessStartInfo("dotnet", [server, "--root", root])
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    })!;
    var id = 0;
    async Task<JsonNode> Send(string method, object? parameters)
    {
        var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++id, ["method"] = method };
        if (parameters is not null)
        {
            request["params"] = JsonSerializer.SerializeToNode(parameters);
        }

        await process.StandardInput.WriteLineAsync(request.ToJsonString());
        await process.StandardInput.FlushAsync();
        while (await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) is { } line)
        {
            if (JsonNode.Parse(line) is { } response && response["id"]?.GetValue<int>() == id)
            {
                return response;
            }
        }

        throw new InvalidOperationException("The server closed the connection: " + await process.StandardError.ReadToEndAsync());
    }

    var failed = 0;
    var initialized = await Send("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "tests", version = "1" } });
    if (initialized["result"]?["serverInfo"]?["name"]?.GetValue<string>() != "reglet")
    {
        failed++;
        Console.Error.WriteLine("FAIL: initialize: " + initialized);
    }

    await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    var list = await Send("tools/list", null);
    var names = list["result"]?["tools"]?.AsArray().Select(tool => tool?["name"]?.GetValue<string>()).ToList() ?? [];
    string[] expected = ["create_document", "convert_document", "read_document", "fill_template", "validate_file", "read_workbook", "create_workbook", "merge_pdfs", "extract_pdf_pages", "render_page"];
    if (!expected.All(names.Contains))
    {
        failed++;
        Console.Error.WriteLine("FAIL: tools/list: " + string.Join(", ", names));
    }

    var call = await Send("tools/call", new { name = "read_document", arguments = new { path = "letter.docx" } });
    if (call["result"]?["content"]?[0]?["text"]?.GetValue<string>()?.Contains("Ms Jansen", StringComparison.Ordinal) != true)
    {
        failed++;
        Console.Error.WriteLine("FAIL: tools/call read_document: " + call);
    }

    var refused = await Send("tools/call", new { name = "read_document", arguments = new { path = "/etc/hosts" } });
    if (refused["result"]?["isError"]?.GetValue<bool>() != true)
    {
        failed++;
        Console.Error.WriteLine("FAIL: a path outside the root is a tool error over stdio: " + refused);
    }

    process.StandardInput.Close();
    if (!process.WaitForExit(10_000))
    {
        process.Kill();
        failed++;
        Console.Error.WriteLine("FAIL: the server does not end when stdin closes.");
    }

    return failed;
}
