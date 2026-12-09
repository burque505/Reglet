using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Reglet;

/// <summary>Form fields (ADR-0024): model rules, the AcroForm in the PDF and the warnings of DOCX and ODT.</summary>
internal static class PdfFormChecks
{
    internal static int Run()
    {
        try
        {
            RejectsInvalidFields();
            WritesAcroForm();
            ReportsProblems();
            WorksWithSignature();
            RoundTripsDocx();
            RoundTripsOdt();
            ReadsLibreOfficeMultiline();
            OdtBandsReport();
            ReadsFillsAndFlattensOwnForm();
            ReadsForeignFieldTree();
            FillsWithEmbeddedFont();
            FillsCombsRichTextAndLists();
            FillsEncryptedForm();
            FillsReviewCases();
            FillsAuditCases();
            FillsLegacyEncryptionForPoppler();
            RejectsMalformedFormsCleanly();
            TagsFields();
            WritesFieldsInBands();
            Console.WriteLine("Form fields: all checks passed.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("Form fields: " + exception);
            return 1;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static Paragraph Text(string text) => new(new Inline[] { new TextRun(text) });

    private static byte[] Pdf(PortableDocument document)
    {
        using var output = new MemoryStream();
        DocumentWriter.WriteAsync(document, output, DocumentFormat.Pdf).GetAwaiter().GetResult();
        return output.ToArray();
    }

    private static (byte[] Bytes, WriteResult Result) Fill(byte[] pdf, Dictionary<string, string> values)
    {
        using var output = new MemoryStream();
        var result = PdfForm.Fill(new MemoryStream(pdf), output, values);
        return (output.ToArray(), result);
    }

    private static (byte[] Bytes, WriteResult Result) Flatten(byte[] pdf, IEnumerable<string>? names = null)
    {
        using var output = new MemoryStream();
        var result = PdfForm.Flatten(new MemoryStream(pdf), output, names);
        return (output.ToArray(), result);
    }

    private static void ReadsFillsAndFlattensOwnForm()
    {
        // ADR-0052 on a form Reglet writes: every kind is read, filled as an update and flattened into the page.
        var document = new PortableDocument(new DocumentMetadata(), new Section(new Block[]
        {
            Text("Form"),
            new FormField(FormFieldKind.Text, "name") { Value = "x", MaxLength = 30 },
            new FormField(FormFieldKind.CheckBox, "news"),
            new FormField(FormFieldKind.RadioButton, "size") { ExportValue = "s" },
            new FormField(FormFieldKind.RadioButton, "size") { ExportValue = "l", Checked = true },
            new FormField(FormFieldKind.DropDown, "country", options: ["DE", "CH"]) { Value = "DE" },
            new FormField(FormFieldKind.Text, "note", height: Length.FromPoints(60)) { Multiline = true, ReadOnly = true },
        }));
        var original = Pdf(document);
        var read = PdfForm.Read(new MemoryStream(original));
        var fields = read.Fields.ToDictionary(field => field.Name);
        Require(fields.Count == 5 && fields["name"] is { Kind: PdfFormFieldKind.Text, Value: "x", MaxLength: 30, Page: 1 }
            && fields["news"] is { Kind: PdfFormFieldKind.CheckBox, Value: "Off" or null } && fields["size"] is { Kind: PdfFormFieldKind.RadioButton, Value: "l" }
            && fields["size"].Options.Select(option => option.ExportValue).SequenceEqual(["s", "l"])
            && fields["country"] is { Kind: PdfFormFieldKind.ComboBox, Value: "DE" } && fields["country"].Options.Select(option => option.Text).SequenceEqual(["DE", "CH"])
            && fields["note"] is { Multiline: true, ReadOnly: true },
            "read: " + string.Join(" | ", read.Fields.Select(field => $"{field.Name} {field.Kind} {field.Value} {field.MaxLength} {field.Page}")));

        var (filled, result) = Fill(original, new()
        {
            ["name"] = "Ada Lovelace", ["news"] = "true", ["size"] = "s", ["country"] = "CH", ["note"] = "First line\nSecond line",
            ["missing"] = "x", ["size2"] = "x",
        });
        Require(filled.AsSpan(0, original.Length).SequenceEqual(original), "an update: the original bytes stay as they are");
        Require(result.Warnings.Count(warning => warning.Message.Contains("no field is named", StringComparison.Ordinal)) == 2, "unknown names are reported");
        var again = PdfForm.Read(new MemoryStream(filled)).Fields.ToDictionary(field => field.Name);
        Require(again["name"].Value == "Ada Lovelace" && again["news"].Value == again["news"].Options[0].ExportValue && again["size"].Value == "s"
            && again["country"].Value == "CH" && again["note"].Value == "First line\nSecond line",
            "filled: " + string.Join(" | ", again.Values.Select(field => $"{field.Name}={field.Value}")));
        var (_, wrong) = Fill(original, new() { ["country"] = "FR", ["size"] = "m", ["news"] = "maybe", ["name"] = new string('a', 31), ["note"] = "Ω" });
        Require(wrong.Warnings.Count == 5, "a value that is no option, no button, no state, too long or not in WinAnsi: " + string.Join(" | ", wrong.Warnings.Select(warning => warning.Message)));

        // Flattened: the values are page content, the form is gone.
        var (flat, flatResult) = Flatten(filled);
        Require(flatResult.Warnings.Count == 0 && PdfForm.Read(new MemoryStream(flat)).Fields.Count == 0, "no field is left: " + string.Join(" | ", flatResult.Warnings.Select(warning => warning.Message)));
        var text = DocumentReader.ReadPdfPages(new MemoryStream(flat))[0];
        Require(text.Contains("Ada Lovelace", StringComparison.Ordinal) && text.Contains("CH", StringComparison.Ordinal) && text.Contains("Second line", StringComparison.Ordinal),
            "the values are on the page: " + text);

        // Only some fields: the others stay fillable.
        var (partly, _) = Flatten(filled, ["name"]);
        Require(PdfForm.Read(new MemoryStream(partly)).Fields.Select(field => field.Name).Order().SequenceEqual(["country", "news", "note", "size"]), "the other fields stay");
        // Review: a page flattened in two steps keeps both values (the second step took the first one's form name).
        var (twice, _) = Flatten(partly, ["country"]);
        var twiceText = DocumentReader.ReadPdfPages(new MemoryStream(twice))[0];
        Require(twiceText.Contains("Ada Lovelace", StringComparison.Ordinal) && twiceText.Contains("CH", StringComparison.Ordinal), "two flattening steps on one page: " + twiceText);
    }

    private static void FillsWithEmbeddedFont()
    {
        // ADR-0052: a value Helvetica cannot show is drawn in an embedded font of the options (a subset with ToUnicode).
        var original = Pdf(new PortableDocument(new DocumentMetadata(), new Section(new Block[]
        {
            new FormField(FormFieldKind.Text, "name"), new FormField(FormFieldKind.Text, "city"),
        })));
        var greek = FontFace.Load(PdfAChecks.Font("GreekSans", ('Ω', 1), ('μ', 2), ('ε', 3), (' ', 4)));
        var options = new PdfFormFillOptions { Fonts = FontCollection.Empty.Add(greek) };
        using var filled = new MemoryStream();
        var result = PdfForm.Fill(new MemoryStream(original), filled, new Dictionary<string, string> { ["name"] = "Ωμε με", ["city"] = "Bern" }, options);
        Require(result.Warnings.Count == 0, "filled with the embedded font: " + string.Join(" | ", result.Warnings.Select(warning => warning.Message)));
        var appended = Encoding.Latin1.GetString(filled.ToArray().AsSpan(original.Length));
        Require(appended.Contains("/Type0", StringComparison.Ordinal) && appended.Contains("/FontFile2", StringComparison.Ordinal) && appended.Contains("(Bern) Tj", StringComparison.Ordinal),
            "the Greek value embeds the font, the Latin one stays Helvetica");
        Require(PdfForm.Read(new MemoryStream(filled.ToArray())).Fields.Single(field => field.Name == "name").Value == "Ωμε με", "the value");
        using var flat = new MemoryStream();
        PdfForm.Flatten(new MemoryStream(filled.ToArray()), flat);
        var text = DocumentReader.ReadPdfPages(new MemoryStream(flat.ToArray()))[0];
        Require(text.Contains("Ωμε με", StringComparison.Ordinal) && text.Contains("Bern", StringComparison.Ordinal), "the page text through ToUnicode: " + text);

        // One family for every value: a value it cannot show is reported; without fonts the Greek value is not filled.
        using var forced = new MemoryStream();
        var only = PdfForm.Fill(new MemoryStream(original), forced, new Dictionary<string, string> { ["name"] = "Ωμ", ["city"] = "Bern" },
            options with { FontFamily = "GreekSans" });
        Require(only.Warnings.Count == 1 && only.Warnings[0].Message.Contains("\"city\"", StringComparison.Ordinal), "Bern has no glyphs in the family: "
            + string.Join(" | ", only.Warnings.Select(warning => warning.Message)));
        using var plain = new MemoryStream();
        Require(PdfForm.Fill(new MemoryStream(original), plain, new Dictionary<string, string> { ["name"] = "Ωμ" }).Warnings.Count == 1, "without fonts it is reported");
    }

    private static byte[] Handmade(params string[] objects)
    {
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(index + 1).Append(" 0 obj\n").Append(objects[index]).Append("\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    private static void FillsCombsRichTextAndLists()
    {
        // ADR-0052: a comb field draws a character per cell, a rich text field drops its stale rich value, a list box
        // with multiple selection takes several entries (an array value, /I) and shows all entries with the chosen ones.
        var form = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R 5 0 R 6 0 R] /DA (/Helv 10 Tf 0 g) >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [4 0 R 5 0 R 6 0 R] >>",
            "<< /T (zip) /FT /Tx /Ff 16777216 /MaxLen 5 /Subtype /Widget /Rect [10 250 110 270] >>",
            "<< /T (rich) /FT /Tx /Ff 33554432 /V (old) /RV (<body>old</body>) /Subtype /Widget /Rect [10 220 150 240] >>",
            "<< /T (colors) /FT /Ch /Ff 2097152 /Opt [(Red) (Green) (Blue)] /Subtype /Widget /Rect [10 150 150 210] >>");
        var (filled, result) = Fill(form, new() { ["zip"] = "12345", ["rich"] = "new", ["colors"] = "Red\nBlue" });
        var appended = Encoding.Latin1.GetString(filled.AsSpan(form.Length));
        var read = PdfForm.Read(new MemoryStream(filled)).Fields.ToDictionary(field => field.Name, field => field.Value);
        Require(result.Warnings.Count == 0 && read["zip"] == "12345" && read["rich"] == "new" && read["colors"] == "Red, Blue",
            "filled: " + string.Join(" | ", read.Select(pair => $"{pair.Key}={pair.Value}")) + " " + string.Join(" | ", result.Warnings.Select(warning => warning.Message)));
        Require(appended.Contains("(1) Tj", StringComparison.Ordinal) && appended.Contains("(5) Tj", StringComparison.Ordinal), "a comb draws each character");
        Require(!appended.Contains("/RV", StringComparison.Ordinal) && appended.Contains("/I [0 2 ]", StringComparison.Ordinal)
            && appended.Contains("(Green) Tj", StringComparison.Ordinal) && appended.Contains("0.6 0.75 0.85 rg", StringComparison.Ordinal), "no rich value; the list with its indexes and highlight: " + appended);
        var (_, single) = Fill(Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] >> >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [4 0 R] >>",
            "<< /T (one) /FT /Ch /Opt [(A) (B)] /Subtype /Widget /Rect [10 150 150 210] >>"), new() { ["one"] = "A\nB" });
        Require(single.Warnings.Count == 1 && single.Warnings[0].Message.Contains("takes one entry", StringComparison.Ordinal), "a list without multiple selection takes one entry");

        // Flatten draws a value the form leaves to the viewer in a font of the options.
        var greek = FontFace.Load(PdfAChecks.Font("GreekSans", ('Ω', 1), ('μ', 2)));
        var viewer = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] /NeedAppearances true >> >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [4 0 R] >>",
            "<< /T (name) /FT /Tx /V <FEFF03A903BC> /Subtype /Widget /Rect [10 250 150 270] >>");
        using var flat = new MemoryStream();
        var flatResult = PdfForm.Flatten(new MemoryStream(viewer), flat, options: new PdfFormFillOptions { Fonts = FontCollection.Empty.Add(greek) });
        Require(flatResult.Warnings.Count == 0 && DocumentReader.ReadPdfPages(new MemoryStream(flat.ToArray()))[0].Contains("Ωμ", StringComparison.Ordinal),
            "flattened in the font of the options: " + string.Join(" | ", flatResult.Warnings.Select(warning => warning.Message)));
    }

    private static void WritesFieldsInBands()
    {
        // A field of a header is drawn on every page: one field with a widget per page, filled and flattened on all.
        var body = Enumerable.Range(0, 3).SelectMany(page => new Block[] { Text("Page " + (page + 1)), new PageBreak() }).ToArray();
        var section = new Section(body[..^1]) { Header = new HeaderFooter(new FormField(FormFieldKind.Text, "reference") { Value = "R-1" }) };
        using var output = new MemoryStream();
        var written = DocumentWriter.WriteAsync(new PortableDocument(new DocumentMetadata(), section), output, DocumentFormat.Pdf).GetAwaiter().GetResult();
        var pdf = output.ToArray();
        var fields = PdfForm.Read(new MemoryStream(pdf)).Fields;
        Require(written.Warnings.Count == 0 && fields.Count == 1 && fields[0] is { Name: "reference", Value: "R-1", Page: 1 },
            "one field for the header: " + string.Join(" | ", fields.Select(field => field.Name)) + " " + string.Join(" | ", written.Warnings.Select(warning => warning.Message)));
        Require(System.Text.RegularExpressions.Regex.IsMatch(Encoding.Latin1.GetString(pdf), @"/Kids \[\d+ 0 R \d+ 0 R \d+ 0 R \]"), "a widget on each page");
        Require(Encoding.Latin1.GetString(pdf).Split("/S /Form", StringSplitOptions.None).Length == 4, "each widget of the header is tagged");
        var (filled, _) = Fill(pdf, new() { ["reference"] = "R-2" });
        var (flat, _) = Flatten(filled);
        var pages = DocumentReader.ReadPdfPages(new MemoryStream(flat));
        Require(pages.Count == 3 && pages.All(page => page.Contains("R-2", StringComparison.Ordinal)), "the value on every page: " + string.Join(" / ", pages));

        // The same name in the first page's own header is the same field, not a duplicate.
        var first = section with { FirstHeader = new HeaderFooter(new FormField(FormFieldKind.Text, "reference") { Value = "R-1" }) };
        using var both = new MemoryStream();
        var bothWritten = DocumentWriter.WriteAsync(new PortableDocument(new DocumentMetadata(), first), both, DocumentFormat.Pdf).GetAwaiter().GetResult();
        Require(bothWritten.Warnings.Count == 0 && PdfForm.Read(new MemoryStream(both.ToArray())).Fields.Count == 1
            && System.Text.RegularExpressions.Regex.IsMatch(Encoding.Latin1.GetString(both.ToArray()), @"/Kids \[\d+ 0 R \d+ 0 R \d+ 0 R \]"),
            "first and other headers share the field: " + string.Join(" | ", bothWritten.Warnings.Select(warning => warning.Message)));
    }

    private static void TagsFields()
    {
        // PDF/UA: each widget has a Form element in the reading order, which references it (OBJR), and a /StructParent key
        // that the parent tree maps to that element; a skipped field leaves no element behind.
        var pdf = Encoding.Latin1.GetString(Pdf(new PortableDocument(new DocumentMetadata(), new Section(new Block[]
        {
            Text("Before"),
            new FormField(FormFieldKind.Text, "name") { ToolTip = "Your name" },
            new FormField(FormFieldKind.Text, "name"),
            Text("After"),
        }))));
        var forms = System.Text.RegularExpressions.Regex.Matches(pdf, @"/S /Form /P (\d+) 0 R /Pg \d+ 0 R /Alt \(Your name\) /K <</Type /OBJR /Obj (\d+) 0 R");
        Require(forms.Count == 1, "one Form element for the written widget: " + forms.Count);
        var widget = forms[0].Groups[2].Value;
        var key = System.Text.RegularExpressions.Regex.Match(pdf, widget + @" 0 obj\n<</Type /Annot /Subtype /Widget [^>]*?/StructParent (\d+)").Groups[1].Value;
        var element = System.Text.RegularExpressions.Regex.Match(pdf, @"(\d+) 0 obj\n<</Type /StructElem /S /Form").Groups[1].Value;
        var nums = pdf[pdf.IndexOf("/Nums [", StringComparison.Ordinal)..];
        nums = nums[..nums.IndexOf(">>", StringComparison.Ordinal)];
        Require(key.Length > 0 && nums.Contains("]" + key + " " + element + " 0 R", StringComparison.Ordinal),
            "the parent tree maps the widget's key " + key + " to its element " + element);
        Require(pdf.Split("/S /Form", StringSplitOptions.None).Length == 2, "the skipped second field left no element");

        // Review: a field in a table cell is a kid of the cell's paragraph, next to its content, so the tree reaches it.
        var cell = Encoding.Latin1.GetString(Pdf(new PortableDocument(new DocumentMetadata(), new Section(new Block[]
        {
            new TableBlock([new TableRow(new TableCell([new FormField(FormFieldKind.Text, "inCell")]))]),
        }))));
        var form = System.Text.RegularExpressions.Regex.Match(cell, @"(\d+) 0 obj\n<</Type /StructElem /S /Form /P (\d+) 0 R");
        var parentObject = System.Text.RegularExpressions.Regex.Match(cell, form.Groups[2].Value + @" 0 obj\n<</Type /StructElem [^\n]*");
        Require(form.Success && parentObject.Value.Contains(form.Groups[1].Value + " 0 R", StringComparison.Ordinal), "the Form element is reachable: " + parentObject.Value);
    }

    private static void FillsLegacyEncryptionForPoppler()
    {
        // RC4 128 bit and AES-128 forms, filled and flattened with the user password, as poppler reads them: the update's
        // strings and streams use the form's own method. Skipped without pdftotext.
        foreach (var aes in new[] { false, true })
        {
            var form = LegacyEncryptedForm(aes);
            var options = new PdfFormFillOptions { Password = "user" };
            using var filled = new MemoryStream();
            Require(PdfForm.Fill(new MemoryStream(form), filled, new Dictionary<string, string> { ["enc"] = "Poppler reads me" }, options).Warnings.Count == 0, "filled");
            using var flat = new MemoryStream();
            PdfForm.Flatten(new MemoryStream(filled.ToArray()), flat, options: options);
            Require(PdfForm.Read(new MemoryStream(flat.ToArray()), new PdfReadOptions { Password = "user" }).Fields.Count == 0, "flattened");
            if (Poppler(flat.ToArray(), "user") is { } text)
            {
                Require(text.Contains("Poppler reads me", StringComparison.Ordinal), (aes ? "AES-128" : "RC4") + " update read by poppler: " + text);
            }
        }
    }

    /// <summary>A one-field form encrypted with RC4 128 bit (V2 R3) or AES-128 (V4 R4), user password "user".</summary>
    private static byte[] LegacyEncryptedForm(bool aes)
    {
        var id = Enumerable.Range(1, 16).Select(value => (byte)value).ToArray();
        var revision = aes ? 4 : 3;
        var owner = PdfStandardSecurity.ComputeOwnerEntry("owner", "user", revision, 16);
        var key = PdfStandardSecurity.ComputeEncryptionKey(PdfStandardSecurity.PadPassword("user"), owner, -4, id, revision, 16);
        var user = PdfStandardSecurity.ComputeUserEntry(key, id, revision);
        var objectKey = PdfStandardSecurity.ComputeObjectKey(key, 4, 0, aes);
        var name = Encoding.ASCII.GetBytes("enc");
        byte[] encryptedName;
        if (aes)
        {
            using var cipher = System.Security.Cryptography.Aes.Create();
            cipher.Key = objectKey;
            var iv = new byte[16];
            encryptedName = [.. iv, .. cipher.EncryptCbc(name, iv)];
        }
        else
        {
            encryptedName = PdfStandardSecurity.Rc4(objectKey, name);
        }

        var filters = aes ? "/V 4 /R 4 /CF << /StdCF << /CFM /AESV2 /Length 16 >> >> /StmF /StdCF /StrF /StdCF" : "/V 2 /R 3";
        var plain = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Annots [4 0 R] >>",
            $"<< /T <{Convert.ToHexString(encryptedName)}> /FT /Tx /Subtype /Widget /Rect [20 300 380 330] /P 3 0 R >>",
            $"<< /Filter /Standard {filters} /Length 128 /P -4 /O <{Convert.ToHexString(owner)}> /U <{Convert.ToHexString(user)}> >>");
        var hex = Convert.ToHexString(id);
        return Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(plain).Replace("/Root 1 0 R", $"/Root 1 0 R /Encrypt 5 0 R /ID [<{hex}><{hex}>]", StringComparison.Ordinal));
    }

    /// <summary>The text pdftotext reads, or null when poppler is not installed.</summary>
    private static string? Poppler(byte[] pdf, string password)
    {
        var path = Path.Combine(Path.GetTempPath(), $"reglet-form-{Guid.NewGuid():N}.pdf");
        try
        {
            File.WriteAllBytes(path, pdf);
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pdftotext", ["-upw", password, path, "-"])
                { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit(60_000);
            return process.ExitCode == 0 ? text : "pdftotext failed: " + process.StandardError.ReadToEnd();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // not installed
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void RejectsMalformedFormsCleanly()
    {
        // Damaged copies of a filled form: reading, filling and flattening either work or fail with a Reglet error.
        var form = Pdf(Document(Text("x"), new FormField(FormFieldKind.Text, "name") { Value = "Ada" }, new FormField(FormFieldKind.CheckBox, "ok")));
        var random = new Random(7);
        for (var round = 0; round < 150; round++)
        {
            var damaged = (byte[])form.Clone();
            for (var flip = 0; flip < 8; flip++)
            {
                damaged[random.Next(damaged.Length)] = (byte)"0123456789/<>[]() R"[random.Next(19)];
            }

            foreach (var action in new Action[]
            {
                () => PdfForm.Read(new MemoryStream(damaged)),
                () => PdfForm.Fill(new MemoryStream(damaged), new MemoryStream(), new Dictionary<string, string> { ["name"] = "x", ["ok"] = "true" }),
                () => PdfForm.Flatten(new MemoryStream(damaged), new MemoryStream()),
            })
            {
                try
                {
                    action();
                }
                catch (Exception exception) when (exception is IRegletError)
                {
                }
            }
        }
    }

    private static void FillsReviewCases()
    {
        // The form's /DA is the default of a field without one; a password field shows stars; nothing to fill writes nothing.
        var form = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R 5 0 R] /DA (/Helv 20 Tf 1 0 0 rg) >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [4 0 R 5 0 R] >>",
            "<< /T (plain) /FT /Tx /Subtype /Widget /Rect [10 250 150 280] >>",
            "<< /T (pw) /FT /Tx /Ff 8192 /Subtype /Widget /Rect [10 200 150 230] >>");
        var (filled, _) = Fill(form, new() { ["plain"] = "Big", ["pw"] = "s3cret" });
        var appended = Encoding.Latin1.GetString(filled.AsSpan(form.Length));
        var plainStream = appended[..appended.IndexOf("(Big) Tj", StringComparison.Ordinal)];
        plainStream = plainStream[plainStream.LastIndexOf("stream", StringComparison.Ordinal)..];
        Require(plainStream.Contains("/Helv 20 Tf", StringComparison.Ordinal) && plainStream.Contains("1 0 0 rg", StringComparison.Ordinal), "the form's /DA: " + plainStream);
        Require(!appended.Contains("s3cret", StringComparison.Ordinal) || appended.Contains("(******) Tj", StringComparison.Ordinal), "stars for a password");
        Require(appended.Contains("(******) Tj", StringComparison.Ordinal), "a password field draws stars");
        var (same, _) = Fill(form, new() { ["missing"] = "x" });
        Require(same.AsSpan().SequenceEqual(form), "nothing to fill: the file unchanged");

        // An object of another generation is reported (the update writes generation 0).
        var text = Encoding.Latin1.GetString(form).Replace("4 0 obj", "4 1 obj", StringComparison.Ordinal);
        var lines = text.Split('\n').ToList();
        var entry = lines.FindIndex(line => line == "xref") + 2 + 4;
        lines[entry] = lines[entry].Replace(" 00000 n", " 00001 n", StringComparison.Ordinal);
        var (_, generation) = Fill(Encoding.Latin1.GetBytes(string.Join('\n', lines)), new() { ["plain"] = "x" });
        Require(generation.Warnings.Any(warning => warning.Message.Contains("generation 1", StringComparison.Ordinal)), "another generation is reported: "
            + string.Join(" | ", generation.Warnings.Select(warning => warning.Message)));
    }

    private static void FillsAuditCases()
    {
        const string Page = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [5 0 R] >>";
        const string Pages = "<< /Type /Pages /Kids [3 0 R] /Count 1 >>";
        static string Tail(byte[] original, byte[] result) => "\n" + Encoding.Latin1.GetString(result, original.Length, result.Length - original.Length);

        // A trailer whose /Size is below the objects of the table: the new objects get numbers above all of them, not
        // the page's.
        var small = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] >> >>", Pages, Page, "<< >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [100 700 300 720] >>")).Replace("/Size 6", "/Size 3", StringComparison.Ordinal));
        var (smallFilled, smallResult) = Fill(small, new() { ["name"] = "Hello" });
        var smallTail = Tail(small, smallFilled);
        Require(smallResult.Warnings.Count == 0 && smallTail.Contains("\n6 0 obj\n", StringComparison.Ordinal)
            && !smallTail.Contains("\n3 0 obj\n", StringComparison.Ordinal) && !smallTail.Contains("\n4 0 obj\n", StringComparison.Ordinal),
            "a small /Size does not make the update replace objects");
        Require(PdfForm.Read(new MemoryStream(smallFilled)).Fields.Single().Value == "Hello", "the form with a small /Size is filled");

        // A check box whose on states are named like the words for true: the named state is set, not the first one.
        var boxes = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] >> >>", Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [5 0 R 6 0 R] >>",
            "<< /FT /Btn /T (choice) /V /Off /Kids [5 0 R 6 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /Parent 4 0 R /Rect [10 180 22 192] /AS /Off /AP << /N << /0 7 0 R /Off 7 0 R >> >> >>",
            "<< /Type /Annot /Subtype /Widget /Parent 4 0 R /Rect [30 180 42 192] /AS /Off /AP << /N << /1 7 0 R /Off 7 0 R >> >> >>",
            "<< /Type /XObject /Subtype /Form /BBox [0 0 12 12] /Length 0 >>\nstream\n\nendstream");
        var (boxFilled, _) = Fill(boxes, new() { ["choice"] = "1" });
        Require(Tail(boxes, boxFilled).Contains("/V /1", StringComparison.Ordinal), "the state \"1\" of a check box is that state");
        var (boxTrue, _) = Fill(boxes, new() { ["choice"] = "true" });
        Require(Tail(boxes, boxTrue).Contains("/V /0", StringComparison.Ordinal), "true is the first state of a check box");

        // Two fields of one name: both get the value.
        var twins = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R 4 0 R] >> >>", Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [5 0 R 4 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [100 600 300 620] >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [100 700 300 720] >>");
        var (twinsFilled, _) = Fill(twins, new() { ["name"] = "Hello" });
        Require(PdfForm.Read(new MemoryStream(twinsFilled)).Fields.Select(field => field.Value).SequenceEqual(["Hello", "Hello"]), "fields of one name are all filled");

        // One widget listed many times, among the kids and the annotations: one appearance, not one for each mention.
        const int Times = 300;
        var repeated = string.Join(" ", Enumerable.Repeat("5 0 R", Times));
        var list = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] >> >>", Pages,
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [{repeated}] >>",
            $"<< /FT /Ch /T (list) /Opt [{string.Join(" ", Enumerable.Range(0, Times).Select(index => $"(o{index})"))}] /V (o1) /Kids [{repeated}] >>",
            "<< /Type /Annot /Subtype /Widget /Parent 4 0 R /Rect [100 600 300 700] >>");
        var (listFilled, _) = Fill(list, new() { ["list"] = "o2" });
        var (listFlat, _) = Flatten(list);
        Require(listFilled.Length < 10 * list.Length && listFlat.Length < 10 * list.Length, $"a repeated widget is drawn once ({list.Length} -> {listFilled.Length} and {listFlat.Length} bytes)");

        // A long value in a very wide multiline field: wrapped in linear time (it took twelve seconds).
        var wide = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] >> >>", Pages, Page, "<< >>",
            $"<< /Type /Annot /Subtype /Widget /FT /Tx /Ff 4096 /T (note) /Rect [0 0 1000000000 50] /V ({string.Join(' ', Enumerable.Repeat("a", 80_000))}) >>");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Flatten(wide);
        Require(watch.Elapsed < TimeSpan.FromSeconds(4), $"a long line is wrapped in linear time ({watch.ElapsedMilliseconds} ms)");
        var (wrapped, _) = Fill(Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] >> >>", Pages, Page, "<< >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /Ff 4096 /T (note) /DA (/Helv 10 Tf 0 g) /Rect [0 0 60 100] >>"), new() { ["note"] = "aaaa bbbb cccc  dddd\neeee" });
        var wrappedText = Encoding.Latin1.GetString(wrapped);
        Require(wrappedText.Contains("(aaaa bbbb) Tj", StringComparison.Ordinal) && wrappedText.Contains("(cccc  dddd) Tj", StringComparison.Ordinal)
            && wrappedText.Contains("(eeee) Tj", StringComparison.Ordinal), "a multiline value breaks at the spaces that fit");

        // A null value is the caller's mistake, not a damaged file.
        try
        {
            PdfForm.Fill(new MemoryStream(twins), new MemoryStream(), new Dictionary<string, string> { ["name"] = null! });
            Require(false, "a null value is refused");
        }
        catch (ArgumentException exception)
        {
            Require(exception is not IRegletError && exception.ParamName == "values", "a null value is not reported as a damaged file");
        }

        // A certified file (/Perms /DocMDP): filling says that the values are changes after the signature.
        var certified = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] >> /Perms << /DocMDP 4 0 R >> >>", Pages, Page, "<< /Type /Sig >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /Rect [100 700 300 720] >>");
        var (_, certifiedResult) = Fill(certified, new() { ["name"] = "Hello" });
        Require(certifiedResult.Warnings.Single().Message.Contains("signed or certified", StringComparison.Ordinal), "filling a certified form is reported");

        // A signed signature field (/V): flattening the other fields changes the pages the signature covers.
        var signed = Handmade(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R 4 0 R] /SigFlags 3 >> >>", Pages,
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [5 0 R 4 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /FT /Sig /T (sig) /Rect [0 0 0 0] /V << /Type /Sig >> >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (Ada) /Rect [100 700 300 720] >>");
        var (_, signedFlat) = Flatten(signed);
        Require(signedFlat.Warnings.Single().Message.Contains("report the signature as broken", StringComparison.Ordinal), "flattening a signed form is reported");
        var (_, untouched) = Fill(certified, new() { ["other"] = "Hello" });
        Require(untouched.Warnings.Single().Message.Contains("no field is named", StringComparison.Ordinal), "a certified form that stays as it is has no signature warning");
    }

    private static void FillsEncryptedForm()
    {
        // ADR-0052: an encrypted form is filled and flattened with its password; the update is encrypted with its key.
        var document = new PortableDocument(new DocumentMetadata(), new Section(new Block[] { new FormField(FormFieldKind.Text, "name"), new FormField(FormFieldKind.CheckBox, "ok") }));
        using var encrypted = new MemoryStream();
        new PdfDocumentWriter().WriteAsync(document, encrypted, new PdfWriteOptions { Encryption = new PdfEncryptionOptions { UserPassword = "user", OwnerPassword = "owner" } })
            .GetAwaiter().GetResult();
        var source = encrypted.ToArray();
        using var filled = new MemoryStream();
        var result = PdfForm.Fill(new MemoryStream(source), filled, new Dictionary<string, string> { ["name"] = "Secret Agent", ["ok"] = "true" },
            new PdfFormFillOptions { Password = "user" });
        Require(result.Warnings.Count == 0, "filled: " + string.Join(" | ", result.Warnings.Select(warning => warning.Message)));
        var appended = Encoding.Latin1.GetString(filled.ToArray().AsSpan(source.Length));
        Require(!appended.Contains("Secret Agent", StringComparison.Ordinal) && appended.Contains("/Encrypt", StringComparison.Ordinal), "the update is encrypted and names its handler");
        var read = PdfForm.Read(new MemoryStream(filled.ToArray()), new PdfReadOptions { Password = "owner" }).Fields.ToDictionary(field => field.Name, field => field.Value);
        Require(read["name"] == "Secret Agent" && read["ok"] != "Off", "read back with the owner password: " + string.Join(" | ", read.Select(pair => $"{pair.Key}={pair.Value}")));
        using var flat = new MemoryStream();
        PdfForm.Flatten(new MemoryStream(filled.ToArray()), flat, options: new PdfFormFillOptions { Password = "user" });
        Require(DocumentReader.ReadPdfPages(new MemoryStream(flat.ToArray()), "user")[0].Contains("Secret Agent", StringComparison.Ordinal), "flattened in the encrypted file");
        var wrong = false;
        try
        {
            PdfForm.Fill(new MemoryStream(source), new MemoryStream(), new Dictionary<string, string> { ["name"] = "x" }, new PdfFormFillOptions { Password = "wrong" });
        }
        catch (DocumentValidationException)
        {
            wrong = true;
        }

        Require(wrong, "a wrong password is an error before anything is written");

        // Review: the permissions of the user password hold; the owner password may do all.
        using var locked = new MemoryStream();
        new PdfDocumentWriter().WriteAsync(document, locked, new PdfWriteOptions
        {
            Encryption = new PdfEncryptionOptions { UserPassword = "user", OwnerPassword = "owner", Permissions = PdfPermissions.Print },
        }).GetAwaiter().GetResult();
        var refused = 0;
        foreach (var flatten in new[] { false, true })
        {
            try
            {
                if (flatten)
                {
                    PdfForm.Flatten(new MemoryStream(locked.ToArray()), new MemoryStream(), options: new PdfFormFillOptions { Password = "user" });
                }
                else
                {
                    PdfForm.Fill(new MemoryStream(locked.ToArray()), new MemoryStream(), new Dictionary<string, string> { ["name"] = "x" }, new PdfFormFillOptions { Password = "user" });
                }
            }
            catch (DocumentValidationException exception) when (exception.Message.Contains("permissions", StringComparison.Ordinal))
            {
                refused++;
            }
        }

        Require(refused == 2, "filling and flattening are refused by the permissions: " + refused);
        Require(PdfForm.Fill(new MemoryStream(locked.ToArray()), new MemoryStream(), new Dictionary<string, string> { ["name"] = "x" },
            new PdfFormFillOptions { Password = "owner" }).Warnings.Count == 0, "the owner may fill");
    }

    private static void ReadsForeignFieldTree()
    {
        // A form as other programs write it: a parent with kids (names joined by periods), entries inherited from the
        // parent, a radio group with /Opt, the AcroForm in the catalog itself with an XFA entry and a calculation order.
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R 7 0 R] /DA (/Helv 0 Tf 0 0 1 rg) /XFA 9 0 R /CO [5 0 R] >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Annots [5 0 R 6 0 R 8 0 R 10 0 R] /Resources << >> >>",
            "<< /T (person) /FT /Tx /Kids [5 0 R 6 0 R] >>",
            "<< /T (name) /Type /Annot /Subtype /Widget /Rect [10 250 150 270] /P 3 0 R /Parent 4 0 R /Q 1 >>",
            "<< /T (city) /Type /Annot /Subtype /Widget /Rect [10 220 150 240] /P 3 0 R /Parent 4 0 R /V (Bern) >>",
            "<< /T (choice) /FT /Btn /Ff 49152 /Opt [(yes) (no)] /V /1 /Kids [8 0 R 10 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /Rect [10 180 22 192] /Parent 7 0 R /AS /Off /AP << /N << /0 11 0 R /Off 11 0 R >> >> >>",
            "<< /Length 0 >>\nstream\n\nendstream",
            "<< /Type /Annot /Subtype /Widget /Rect [30 180 42 192] /Parent 7 0 R /AS /1 /AP << /N << /1 11 0 R /Off 11 0 R >> >> >>",
            "<< /Type /XObject /Subtype /Form /BBox [0 0 12 12] /Length 0 >>\nstream\n\nendstream",
        };
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var index = 0; index < objects.Length; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(index + 1).Append(" 0 obj\n").Append(objects[index]).Append("\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append(offset.ToString("D10", System.Globalization.CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        var bytes = Encoding.Latin1.GetBytes(pdf.ToString());
        var read = PdfForm.Read(new MemoryStream(bytes));
        Require(read.Fields.Select(field => $"{field.Name}:{field.Kind}:{field.Value}").SequenceEqual(["person.name:Text:", "person.city:Text:Bern", "choice:RadioButton:1"]),
            "the tree: " + string.Join(" | ", read.Fields.Select(field => $"{field.Name}:{field.Kind}:{field.Value}")));
        Require(read.Warnings.Any(warning => warning.Message.Contains("XFA", StringComparison.Ordinal)) && read.Warnings.Any(warning => warning.Message.Contains("JavaScript", StringComparison.Ordinal)),
            "XFA and calculations are reported");

        var (filled, result) = Fill(bytes, new() { ["person.name"] = "Grace", ["choice"] = "yes" });
        var after = PdfForm.Read(new MemoryStream(filled));
        Require(after.Fields.Select(field => $"{field.Name}:{field.Value}").SequenceEqual(["person.name:Grace", "person.city:Bern", "choice:0"])
            && !after.Warnings.Any(warning => warning.Message.Contains("XFA", StringComparison.Ordinal))
            && result.Warnings.Any(warning => warning.Message.Contains("XFA form is removed", StringComparison.Ordinal)),
            "filled through the inline AcroForm, the radio button by its /Opt value, XFA removed: " + string.Join(" | ", after.Fields.Select(field => $"{field.Name}:{field.Value}")));
        var appearance = Encoding.Latin1.GetString(filled.AsSpan(bytes.Length));
        Require(appearance.Contains("0 0 1 rg", StringComparison.Ordinal) && appearance.Contains("(Grace) Tj", StringComparison.Ordinal), "the appearance takes the colour of the inherited /DA: " + appearance);

        var (flat, _) = Flatten(filled);
        Require(PdfForm.Read(new MemoryStream(flat)).Fields.Count == 0 && DocumentReader.ReadPdfPages(new MemoryStream(flat))[0].Contains("Grace", StringComparison.Ordinal), "flattened, the form is gone");

        // Review: one kid flattened leaves its sibling in the parent; both flattened, the parent goes too.
        var (one, _) = Flatten(filled, ["person.name"]);
        Require(PdfForm.Read(new MemoryStream(one)).Fields.Select(field => field.Name).SequenceEqual(["person.city", "choice"]), "a flattened kid leaves the tree: "
            + string.Join(", ", PdfForm.Read(new MemoryStream(one)).Fields.Select(field => field.Name)));
        var (both, _) = Flatten(one, ["person.city"]);
        Require(PdfForm.Read(new MemoryStream(both)).Fields.Select(field => field.Name).SequenceEqual(["choice"]), "a parent without kids leaves the tree");
    }

    private static PortableDocument Document(params Block[] blocks) => new(new DocumentMetadata(), new Section(blocks));

    private static (string Pdf, IReadOnlyList<WriteWarning> Warnings) Write(PortableDocument document, PdfWriteOptions? options = null)
    {
        using var buffer = new MemoryStream();
        var result = new PdfDocumentWriter().WriteAsync(document, buffer, options ?? new PdfWriteOptions()).GetAwaiter().GetResult();
        return (Encoding.Latin1.GetString(buffer.ToArray()), result.Warnings);
    }

    private static int Count(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static void RejectsInvalidFields()
    {
        foreach (var make in new Func<FormField>[]
        {
            () => new FormField(FormFieldKind.Text, ""),
            () => new FormField(FormFieldKind.Text, "a.b"),
            () => new FormField(FormFieldKind.DropDown, "d"),
            () => new FormField(FormFieldKind.DropDown, "d", options: Array.Empty<string>()),
            () => new FormField(FormFieldKind.DropDown, "d", options: new[] { "a", "" }),
            () => new FormField(FormFieldKind.Text, "t", options: new[] { "a" }),
            () => new FormField(FormFieldKind.Text, "t", width: Length.Zero),
            () => new FormField(FormFieldKind.DropDown, "d", options: new[] { "a" }) { Value = "b" },
            () => new FormField(FormFieldKind.Text, "t") { MaxLength = 0 },
            () => new FormField((FormFieldKind)9, "t"),
        })
        {
            var threw = false;
            try
            {
                make();
            }
            catch (Exception exception) when (exception is ArgumentException or ArgumentOutOfRangeException)
            {
                threw = true;
            }

            Require(threw, "An invalid form field is rejected.");
        }

        var box = new FormField(FormFieldKind.CheckBox, "c");
        Require(box.Width.Points == 12 && box.Height.Points == 12, "A check box is 12 pt by default.");
        var text = new FormField(FormFieldKind.Text, "t");
        Require(text.Width.Points == 150 && text.Height.Points == 20, "A text field is 150 by 20 pt by default.");
    }

    private static void WritesAcroForm()
    {
        var (pdf, warnings) = Write(Document(
            Text("Form"),
            new FormField(FormFieldKind.Text, "name") { Value = "Maik", MaxLength = 20, Required = true, ToolTip = "Your name" },
            new FormField(FormFieldKind.Text, "note") { Multiline = true, ReadOnly = true },
            new FormField(FormFieldKind.DropDown, "country", options: new[] { "DE", "AT" }) { Value = "AT" },
            new FormField(FormFieldKind.CheckBox, "agree") { Checked = true },
            new FormField(FormFieldKind.RadioButton, "pay") { ExportValue = "card" },
            new FormField(FormFieldKind.RadioButton, "pay") { ExportValue = "bank", Checked = true },
            new TableBlock(new[] { new TableRow(new TableCell(new Block[] { new FormField(FormFieldKind.Text, "cell") })) })));
        Require(warnings.Count == 0, "No warning: " + string.Join("|", warnings.Select(w => w.Message)));
        Require(Count(pdf, "/Subtype /Widget") == 7, "Seven widgets: " + Count(pdf, "/Subtype /Widget"));
        Require(pdf.Contains("/AcroForm") && pdf.Contains("/DA (/Helv 0 Tf 0 g)") && pdf.Contains("/DA (0 g /Helv 10 Tf)"), "AcroForm and fields name the same default font (Helvetica).");
        Require(Count(pdf, "/FT /Tx") == 3 && Count(pdf, "/FT /Ch") == 1, "Three text fields and one choice.");
        Require(Count(pdf, "/FT /Btn") == 2, "A check box and the radio group (one parent).");
        Require(pdf.Contains("/T (name)") && pdf.Contains("/T (pay)") && pdf.Contains("/Kids ["), "Names and the kids of the radio group.");
        Require(pdf.Contains("/V /bank") && pdf.Contains("/AS /bank") && pdf.Contains("/AS /Off"), "The radio group holds the chosen value.");
        Require(pdf.Contains("/Opt [(DE) (AT) ]") && pdf.Contains("/MaxLen 20") && pdf.Contains("/TU (Your name)"), "Options, maximum length and tool tip.");
        Require(pdf.Contains("/Ff 2 "), "Required flag is set.");
    }

    private static void ReportsProblems()
    {
        var (pdf, warnings) = Write(Document(
            new FormField(FormFieldKind.Text, "a"),
            new FormField(FormFieldKind.CheckBox, "a"),
            new FormField(FormFieldKind.RadioButton, "r"),
            new FormField(FormFieldKind.RadioButton, "g") { ExportValue = "x" },
            new FormField(FormFieldKind.RadioButton, "g") { ExportValue = "x" }));
        var messages = string.Join("|", warnings.Select(w => w.Message));
        Require(messages.Contains("'a' is used twice"), "Duplicate name reported: " + messages);
        Require(messages.Contains("'r' has no export value"), "Radio button without export value reported: " + messages);
        Require(messages.Contains("value 'x' of 'g' is used twice"), "Duplicate radio value reported: " + messages);
        Require(Count(pdf, "/Subtype /Widget") == 2, "Only the first field of a name and the first radio button are written.");
    }

    private static void WorksWithSignature()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Forms", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var buffer = new MemoryStream();
        new PdfDocumentWriter().WriteAsync(
            Document(Text("x"), new FormField(FormFieldKind.Text, "name")),
            buffer,
            new PdfWriteOptions { Signature = new PdfSignatureOptions(certificate) }).GetAwaiter().GetResult();
        var bytes = buffer.ToArray();
        var pdf = Encoding.Latin1.GetString(bytes);
        Require(pdf.Contains("/SigFlags 3") && pdf.Contains("/FT /Tx"), "A signed document keeps the signature field and the form field.");
        Require(PdfSignatureReader.Read(bytes).Single().IsValid, "The signature of a document with a form field is valid.");

        // Review: flattening every field keeps the signature (it is no field to draw); named, it is reported and kept.
        var (flat, all) = Flatten(bytes);
        Require(PdfSignatureReader.Read(flat).Count == 1 && all.Warnings.Single().Message.Contains("report the signature as broken", StringComparison.Ordinal), "flattening keeps the signature and says that it breaks");
        var signatureName = PdfForm.Read(new MemoryStream(bytes)).Fields.Single(field => field.Kind == PdfFormFieldKind.Signature).Name;
        var (_, named) = Flatten(bytes, [signatureName]);
        Require(named.Warnings.Any(warning => warning.Message.Contains("is a signature", StringComparison.Ordinal)), "a named signature is reported");

        // A form field updated after signing: the signature stays valid over its revision.
        var (filled, afterSigning) = Fill(bytes, new() { ["name"] = "Ada" });
        Require(afterSigning.Warnings.Any(warning => warning.Message.Contains("changes after the signature", StringComparison.Ordinal)), "filling a signed form is reported");
        Require(PdfSignatureReader.Read(filled).Single().IsValid && PdfForm.Read(new MemoryStream(filled)).Fields.Single(field => field.Name == "name").Value == "Ada", "filled after signing");
    }

    private static void RoundTripsDocx()
    {
        var document = Document(
            Text("before"),
            new FormField(FormFieldKind.Text, "name") { Value = "Maik & <Co>", ToolTip = "Your name", FontSize = Length.FromPoints(12) },
            new FormField(FormFieldKind.Text, "note") { Multiline = true, Value = "one\ntwo", ReadOnly = true },
            new FormField(FormFieldKind.Text, "empty"),
            new FormField(FormFieldKind.DropDown, "country", options: new[] { "DE", "AT" }) { Value = "AT" },
            new FormField(FormFieldKind.CheckBox, "agree") { Checked = true },
            new FormField(FormFieldKind.CheckBox, "later"),
            new FormField(FormFieldKind.RadioButton, "pay") { ExportValue = "card" },
            new FormField(FormFieldKind.RadioButton, "pay") { ExportValue = "bank", Checked = true },
            new TableBlock(new[] { new TableRow(new TableCell(new Block[] { new FormField(FormFieldKind.CheckBox, "cell") { Checked = true } })) }),
            Text("after"));
        using var buffer = new MemoryStream();
        var result = DocumentWriter.WriteAsync(document, buffer, DocumentFormat.Docx).GetAwaiter().GetResult();
        Require(result.Warnings.Count(w => w.Message.Contains("radio button")) == 2, "Each radio button is reported: " + string.Join("|", result.Warnings.Select(w => w.Message)));
        var bytes = buffer.ToArray();
        using (var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes)))
        {
            using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
            var xml = reader.ReadToEnd();
            System.Xml.Linq.XDocument.Parse(xml);
            Require(Count(xml, "<w:sdt>") == 9, "Nine content controls: " + Count(xml, "<w:sdt>"));
            Require(xml.Contains("<w:dropDownList>") && xml.Contains("w14:checkbox") && xml.Contains("<w:text w:multiLine=\"1\"") && xml.Contains("sdtContentLocked") && xml.Contains("<w:showingPlcHdr"), "Control types, lock and placeholder.");
        }

        var read = DocumentReader.Read(new MemoryStream(bytes), DocumentFormat.Docx).Document.Sections[0].Blocks;
        var fields = read.OfType<FormField>().ToList();
        Require(fields.Count == 8, "Eight fields at the top level: " + fields.Count);
        var name = fields.Single(f => f.Name == "name");
        Require(name.Kind == FormFieldKind.Text && name.Value == "Maik & <Co>" && name.ToolTip == "Your name" && name.FontSize?.Points == 12, "Text field with value, tool tip and size.");
        var note = fields.Single(f => f.Name == "note");
        Require(note.Multiline && note.ReadOnly && note.Value == "one\ntwo", "Multi-line, read-only text: " + note.Value);
        Require(fields.Single(f => f.Name == "empty").Value is null, "A placeholder is not read as the value.");
        var country = fields.Single(f => f.Name == "country");
        Require(country.Kind == FormFieldKind.DropDown && country.Options!.SequenceEqual(new[] { "DE", "AT" }) && country.Value == "AT", "Drop-down with options and value.");
        Require(fields.Single(f => f.Name == "agree").Checked && !fields.Single(f => f.Name == "later").Checked, "Check boxes.");
        var radios = fields.Where(f => f.Name == "pay").ToList();
        Require(radios.Count == 2 && radios.All(f => f.Kind == FormFieldKind.RadioButton)
            && radios[0].ExportValue == "card" && !radios[0].Checked && radios[1].ExportValue == "bank" && radios[1].Checked, "The radio group is restored.");
        Require(read.OfType<Paragraph>().Count() == 2, "Only the two real paragraphs remain: " + read.OfType<Paragraph>().Count());
        Require(read.OfType<TableBlock>().Single().Rows[0].Cells[0].Blocks.Single() is FormField { Name: "cell", Checked: true }, "A control in a table cell.");

        using var again = new MemoryStream();
        DocumentWriter.WriteAsync(new PortableDocument(new DocumentMetadata(), new Section(read)), again, DocumentFormat.Docx).GetAwaiter().GetResult();
        again.Position = 0;
        Require(DocumentReader.Read(again, DocumentFormat.Docx).Document.Sections[0].Blocks.OfType<FormField>().Count() == 8, "The second round trip keeps the fields.");

        // A date control and a control without type stay text.
        var date = System.Xml.Linq.XElement.Parse(
            "<w:sdt xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:sdtPr><w:date/></w:sdtPr>"
            + "<w:sdtContent><w:r><w:t>2026-11-17</w:t></w:r></w:sdtContent></w:sdt>");
        Require(DocxFormControls.TryRead(date) is null, "A date control is not a form field (it stays text).");
    }

    private static void RoundTripsOdt()
    {
        var document = Document(
            Text("before"),
            new FormField(FormFieldKind.Text, "name", Length.FromCentimeters(5), Length.FromCentimeters(0.8)) { Value = "Maik & <Co>", ToolTip = "Your name", MaxLength = 30 },
            new FormField(FormFieldKind.Text, "note") { Multiline = true, Value = "one\ntwo", ReadOnly = true },
            new FormField(FormFieldKind.Text, "empty"),
            new FormField(FormFieldKind.DropDown, "country", options: new[] { "DE", "AT" }) { Value = "AT" },
            new FormField(FormFieldKind.CheckBox, "agree") { Checked = true },
            new FormField(FormFieldKind.CheckBox, "later"),
            new FormField(FormFieldKind.RadioButton, "pay") { ExportValue = "card" },
            new FormField(FormFieldKind.RadioButton, "pay") { ExportValue = "bank", Checked = true },
            new TableBlock(new[] { new TableRow(new TableCell(new Block[] { new FormField(FormFieldKind.CheckBox, "cell") { Checked = true } })) }),
            Text("after"));
        using var buffer = new MemoryStream();
        var result = DocumentWriter.WriteAsync(document, buffer, DocumentFormat.Odt).GetAwaiter().GetResult();
        Require(!result.HasWarnings, "ODT writes every kind without a warning: " + string.Join("|", result.Warnings.Select(w => w.Message)));
        var bytes = buffer.ToArray();
        using (var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes)))
        {
            using var reader = new StreamReader(zip.GetEntry("content.xml")!.Open());
            var xml = reader.ReadToEnd();
            System.Xml.Linq.XDocument.Parse(xml);
            Require(xml.Contains("<office:forms") && Count(xml, "<draw:control ") == 9, "Forms and nine placements: " + Count(xml, "<draw:control "));
            Require(xml.Contains("<form:textarea") && xml.Contains("<form:listbox") && xml.Contains("<form:checkbox") && xml.Contains("<form:radio"), "Control kinds.");
        }

        var read = DocumentReader.Read(new MemoryStream(bytes), DocumentFormat.Odt).Document.Sections[0].Blocks;
        var fields = read.OfType<FormField>().ToList();
        Require(fields.Count == 8, "Eight fields at the top level: " + fields.Count);
        var name = fields.Single(f => f.Name == "name");
        Require(name.Value == "Maik & <Co>" && name.ToolTip == "Your name" && name.MaxLength == 30, "Text field with value, tool tip and maximum length.");
        Require(Math.Abs(name.Width.Points - Length.FromCentimeters(5).Points) < 0.5 && Math.Abs(name.Height.Points - Length.FromCentimeters(0.8).Points) < 0.5, "The size comes back.");
        var note = fields.Single(f => f.Name == "note");
        Require(note.Multiline && note.ReadOnly && note.Value == "one\ntwo", "Multi-line, read-only text: " + note.Value);
        Require(fields.Single(f => f.Name == "empty").Value is null, "An empty text field has no value.");
        var country = fields.Single(f => f.Name == "country");
        Require(country.Kind == FormFieldKind.DropDown && country.Options!.SequenceEqual(new[] { "DE", "AT" }) && country.Value == "AT", "List box with options and value.");
        Require(fields.Single(f => f.Name == "agree").Checked && !fields.Single(f => f.Name == "later").Checked, "Check boxes.");
        var radios = fields.Where(f => f.Name == "pay").ToList();
        Require(radios.Count == 2 && radios[0].ExportValue == "card" && !radios[0].Checked && radios[1].ExportValue == "bank" && radios[1].Checked, "The radio group.");
        Require(read.OfType<Paragraph>().Count() == 2, "Only the two real paragraphs remain: " + read.OfType<Paragraph>().Count());
        Require(read.OfType<TableBlock>().Single().Rows[0].Cells[0].Blocks.Single() is FormField { Name: "cell", Checked: true }, "A control in a table cell.");

        using var again = new MemoryStream();
        DocumentWriter.WriteAsync(new PortableDocument(new DocumentMetadata(), new Section(read)), again, DocumentFormat.Odt).GetAwaiter().GetResult();
        again.Position = 0;
        Require(DocumentReader.Read(again, DocumentFormat.Odt).Document.Sections[0].Blocks.OfType<FormField>().Count() == 8, "The second round trip keeps the fields.");
    }

    // LibreOffice writes a multi-line text as form:text with the line breaks in the value (checked 2026-11-17).
    private static void ReadsLibreOfficeMultiline()
    {
        using var source = new MemoryStream();
        DocumentWriter.WriteAsync(
            Document(new FormField(FormFieldKind.Text, "note") { Multiline = true, Value = "a\nb" }), source, DocumentFormat.Odt).GetAwaiter().GetResult();
        string Content(byte[] odt)
        {
            using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(odt));
            using var reader = new StreamReader(archive.GetEntry("content.xml")!.Open());
            return reader.ReadToEnd();
        }

        // LibreOffice reads a text area as one line (and exports it to PDF so) unless the control says MultiLine.
        Require(Content(source.ToArray()).Contains("form:property-name=\"MultiLine\"", StringComparison.Ordinal), "a text area carries MultiLine for LibreOffice");

        // LibreOffice saves it as form:text: with line breaks in the value, or with the MultiLine property.
        FormField Patched(string replacement)
        {
            using var patched = new MemoryStream();
            using (var input = new System.IO.Compression.ZipArchive(new MemoryStream(source.ToArray())))
            using (var output = new System.IO.Compression.ZipArchive(patched, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var entry in input.Entries)
                {
                    using var reader = new StreamReader(entry.Open());
                    var data = reader.ReadToEnd();
                    if (entry.FullName == "content.xml")
                    {
                        var start = data.IndexOf("<form:textarea", StringComparison.Ordinal);
                        var end = data.IndexOf("</form:textarea>", StringComparison.Ordinal) + "</form:textarea>".Length;
                        var element = data[start..end];
                        var attributes = "<form:text" + element["<form:textarea".Length..element.IndexOf('>', StringComparison.Ordinal)];
                        data = data[..start] + attributes + replacement + data[end..];
                    }

                    var created = output.CreateEntry(entry.FullName);
                    using var writer = new StreamWriter(created.Open());
                    writer.Write(data);
                }
            }

            patched.Position = 0;
            return DocumentReader.Read(patched, DocumentFormat.Odt).Document.Sections[0].Blocks.OfType<FormField>().Single();
        }

        var broken = Patched(" form:current-value=\"a&#10;b\"/>");
        Require(broken.Multiline && broken.Value == "a\nb", "A form:text with a line break in the value is a multi-line field.");
        var marked = Patched(" form:current-value=\"ab\"><form:properties><form:property form:property-name=\"MultiLine\" office:value-type=\"boolean\" office:boolean-value=\"true\"/></form:properties></form:text>");
        Require(marked.Multiline && marked.Value == "ab", "A form:text with the MultiLine property is a multi-line field.");
    }

    private static void OdtBandsReport()
    {
        using var plain = new MemoryStream();
        var reported = DocumentWriter.WriteAsync(
            Document(new FormField(FormFieldKind.Text, "r") { Required = true }), plain, DocumentFormat.Odt).GetAwaiter().GetResult();
        Require(reported.Warnings.Any(w => w.Message.Contains("'Required' and 'FontSize' of the form field 'r'")), "ODT: Required is reported.");

        var document = new PortableDocument(new DocumentMetadata(), new Section(Text("body")) { Header = new HeaderFooter(new Block[] { new FormField(FormFieldKind.Text, "h") }) });
        using var buffer = new MemoryStream();
        var result = DocumentWriter.WriteAsync(document, buffer, DocumentFormat.Odt).GetAwaiter().GetResult();
        Require(result.Warnings.Any(w => w.Message.Contains("form fields in the header")), "ODT: a form field in a header is reported.");
    }
}
