namespace Reglet;

/// <summary>The kind of a field of an existing PDF form (ADR-0052).</summary>
public enum PdfFormFieldKind
{
    /// <summary>A text field (<c>/FT /Tx</c>).</summary>
    Text,

    /// <summary>A check box (<c>/FT /Btn</c>).</summary>
    CheckBox,

    /// <summary>A group of radio buttons that share one value (<c>/FT /Btn</c> with the radio flag).</summary>
    RadioButton,

    /// <summary>A drop-down list, editable or not (<c>/FT /Ch</c> with the combo flag).</summary>
    ComboBox,

    /// <summary>A list box (<c>/FT /Ch</c>).</summary>
    ListBox,

    /// <summary>A push button; it has no value.</summary>
    PushButton,

    /// <summary>A signature field; it is not filled here.</summary>
    Signature,
}

/// <summary>An entry of a choice field or a state of a check box or radio group: what it shows and what it stores.</summary>
/// <param name="Text">The text the field shows.</param>
/// <param name="ExportValue">The value the field stores (the same as the text when the form gives no other).</param>
public sealed record PdfFormOption(string Text, string ExportValue);

/// <summary>A field of an existing PDF form (ADR-0052).</summary>
/// <param name="Name">The fully qualified name: the partial names from the top joined by periods.</param>
/// <param name="Kind">The kind.</param>
/// <param name="Value">
/// The value: the text of a text or choice field, the name of the state of a check box (<c>Off</c> when off) or of the
/// chosen radio button; null when the field has none. Several selections of a list box are joined by commas.
/// </param>
/// <param name="Options">The entries of a choice field, the on states of a check box or the buttons of a radio group.</param>
/// <param name="ReadOnly">Whether the user may not change the field.</param>
/// <param name="Required">Whether the form requires a value.</param>
/// <param name="Multiline">Whether a text field takes several lines.</param>
/// <param name="MaxLength">The most characters of a text field; null for no limit.</param>
/// <param name="Page">The 1-based page of the field's first widget; null when it has none on a page.</param>
public sealed record PdfFormField(
    string Name,
    PdfFormFieldKind Kind,
    string? Value,
    IReadOnlyList<PdfFormOption> Options,
    bool ReadOnly,
    bool Required,
    bool Multiline,
    int? MaxLength,
    int? Page);

/// <summary>The fields of an existing PDF form and what the reader noticed (an XFA form, scripts).</summary>
/// <param name="Fields">The terminal fields in the order of the field tree.</param>
/// <param name="Warnings">What a program filling the form should know.</param>
public sealed record PdfFormReadResult(IReadOnlyList<PdfFormField> Fields, IReadOnlyList<ReadWarning> Warnings);

/// <summary>How <see cref="PdfForm.Fill"/> draws the values (ADR-0052).</summary>
public sealed record PdfFormFillOptions
{
    /// <summary>
    /// Fonts to embed for values Helvetica cannot show (Greek, Cyrillic, Chinese…): the first font of the collection
    /// (its default, then its families, then its fallbacks) that has every character of a value draws it, embedded as a
    /// subset. Null: such values are reported and not filled.
    /// </summary>
    public FontCollection? Fonts { get; init; }

    /// <summary>
    /// A family of <see cref="Fonts"/> that draws every value, also those Helvetica could show (for one look across the
    /// form); null to draw values Helvetica can show in Helvetica.
    /// </summary>
    public string? FontFamily { get; init; }

    /// <summary>
    /// The password of an encrypted form (user or owner); null tries the empty password, as forms often have only an
    /// owner password. The update is encrypted with the form's own key and method.
    /// </summary>
    public string? Password { get; init; }
}

/// <summary>
/// Reads, fills and flattens the AcroForm fields of an existing PDF (ADR-0052). Filling and flattening append an
/// incremental update, so the original bytes, and a signature over them, stay as they are.
/// </summary>
public static class PdfForm
{
    /// <summary>Lists the fields of the form.</summary>
    /// <param name="source">The PDF.</param>
    /// <param name="options">The password of an encrypted file.</param>
    /// <exception cref="DocumentValidationException">The file is not a readable PDF.</exception>
    public static PdfFormReadResult Read(Stream source, PdfReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var bytes = ReaderGuard.ReadAllBounded(source, "PDF");

        // A malformed file is a DocumentValidationException, as with the other PDF readers.
        return ReaderGuard.Run("PDF", () =>
        {
            var file = PdfFile.Load(bytes, options?.Password);
            var warnings = new List<string>();
            var tree = PdfAcroFormTree.Load(file, warnings);
            return new PdfFormReadResult([.. tree.Fields.Select(field => field.Describe(file, tree))], [.. warnings.Select(message => new ReadWarning(message))]);
        });
    }

    /// <summary>
    /// Fills fields by their fully qualified names and writes the form with the values and their appearances.
    /// </summary>
    /// <param name="source">The PDF form.</param>
    /// <param name="destination">Receives the filled PDF (the original followed by an update).</param>
    /// <param name="values">
    /// The values by field name: the text of a text field, an option (text or export value) of a choice field,
    /// <c>true</c>/<c>false</c> (or an on state) of a check box, the export value of a radio button.
    /// </param>
    /// <param name="options">Fonts to embed for values outside WinAnsi; null for Helvetica only.</param>
    /// <returns>What could not be filled, and whether the file is signed or certified (the values then are changes after the signature).</returns>
    /// <exception cref="ArgumentException">A value is null.</exception>
    /// <exception cref="DocumentValidationException">The file is not a readable PDF, has no form, or is encrypted and the password is wrong.</exception>
    public static WriteResult Fill(Stream source, Stream destination, IReadOnlyDictionary<string, string> values, PdfFormFillOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(values);

        // Checked here: inside the guard a wrong argument would be reported as a damaged file.
        if (values.Any(entry => entry.Value is null))
        {
            throw new ArgumentException("A value is null; fill an empty string to clear a field.", nameof(values));
        }

        var bytes = ReaderGuard.ReadAllBounded(source, "PDF");
        var (result, warnings) = ReaderGuard.Run("PDF", () => PdfFormEditor.Fill(bytes, values, options ?? new PdfFormFillOptions()));
        destination.Write(result);
        return new WriteResult(warnings.Select(message => new WriteWarning(message)));
    }

    /// <summary>
    /// Draws fields into the page content and removes them from the form, so the values cannot be changed any more.
    /// </summary>
    /// <param name="source">The PDF form.</param>
    /// <param name="destination">Receives the flattened PDF (the original followed by an update).</param>
    /// <param name="names">The fully qualified names of the fields to flatten; null for every field.</param>
    /// <param name="options">
    /// Fonts for the values of fields that have no appearance of their own (the form leaves them to the viewer) and
    /// are drawn here; null for Helvetica only.
    /// </param>
    /// <returns>What could not be flattened, and whether the file is signed or certified (flattening then breaks the signature).</returns>
    /// <exception cref="DocumentValidationException">The file is not a readable PDF, has no form, or is encrypted and the password is wrong.</exception>
    public static WriteResult Flatten(Stream source, Stream destination, IEnumerable<string>? names = null, PdfFormFillOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var bytes = ReaderGuard.ReadAllBounded(source, "PDF");
        var (result, warnings) = ReaderGuard.Run("PDF", () => PdfFormEditor.Flatten(bytes, names?.ToHashSet(StringComparer.Ordinal), options ?? new PdfFormFillOptions()));
        destination.Write(result);
        return new WriteResult(warnings.Select(message => new WriteWarning(message)));
    }
}
