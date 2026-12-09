using System.Globalization;
using System.Text;

namespace Reglet;

/// <summary>The terminal fields of <c>/AcroForm /Fields</c> with their inherited entries and widgets (ADR-0052).</summary>
internal sealed class PdfAcroFormTree
{
    private const int MaxDepth = 32;

    internal sealed class Widget(int? number, PdfDictionary dictionary)
    {
        internal int? Number { get; } = number;

        internal PdfDictionary Dictionary { get; } = dictionary;
    }

    internal sealed class Field
    {
        internal required string Name { get; init; }

        internal required int? Number { get; init; }

        internal required PdfDictionary Dictionary { get; init; }

        internal required int Top { get; init; }

        internal string? Type { get; init; }

        internal long Flags { get; init; }

        internal PdfValue? Value { get; init; }

        internal PdfArray? Options { get; init; }

        internal string? Appearance { get; init; }

        internal int Alignment { get; init; }

        internal long? MaxLength { get; init; }

        internal List<Widget> Widgets { get; } = [];

        internal PdfFormFieldKind Kind => Type switch
        {
            "Btn" when (Flags & (1 << 16)) != 0 => PdfFormFieldKind.PushButton,
            "Btn" when (Flags & (1 << 15)) != 0 => PdfFormFieldKind.RadioButton,
            "Btn" => PdfFormFieldKind.CheckBox,
            "Ch" when (Flags & (1 << 17)) != 0 => PdfFormFieldKind.ComboBox,
            "Ch" => PdfFormFieldKind.ListBox,
            "Sig" => PdfFormFieldKind.Signature,
            _ => PdfFormFieldKind.Text,
        };

        internal bool Multiline => Type == "Tx" && (Flags & (1 << 12)) != 0;

        internal bool Editable => Type == "Ch" && (Flags & (1 << 18)) != 0;

        /// <summary>The entries of a choice field: a string, or an array of export value and text.</summary>
        internal List<PdfFormOption> ChoiceOptions(PdfFile file)
        {
            var result = new List<PdfFormOption>();
            foreach (var item in file.Array(Options)?.Items ?? [])
            {
                if (file.Resolve(item) is PdfString text)
                {
                    var decoded = PdfTextString.Decode(text.Bytes);
                    result.Add(new PdfFormOption(decoded, decoded));
                }
                else if (file.Array(item) is { Items.Count: >= 2 } pair && file.Resolve(pair.Items[0]) is PdfString export
                    && file.Resolve(pair.Items[1]) is PdfString shown)
                {
                    result.Add(new PdfFormOption(PdfTextString.Decode(shown.Bytes), PdfTextString.Decode(export.Bytes)));
                }
            }

            return result;
        }

        /// <summary>The on state of a widget: the name of its normal appearance other than <c>Off</c>.</summary>
        internal static string? OnState(PdfFile file, Widget widget)
            => file.Dictionary(file.Dictionary(widget.Dictionary.Get("AP"))?.Get("N")) is { } normal
                ? normal.Entries.Keys.FirstOrDefault(key => key != "Off")
                : null;

        internal PdfFormField Describe(PdfFile file, PdfAcroFormTree tree)
        {
            var kind = Kind;
            string? value = file.Resolve(Value) switch
            {
                PdfString text => PdfTextString.Decode(text.Bytes),
                PdfName name => name.Name,
                PdfArray array => string.Join(", ", array.Items.Select(file.Resolve).OfType<PdfString>().Select(text => PdfTextString.Decode(text.Bytes))),
                _ => null,
            };
            var options = kind switch
            {
                PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox => ChoiceOptions(file),
                PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton => [.. Widgets.Select(widget => OnState(file, widget)).OfType<string>()
                    .Distinct(StringComparer.Ordinal).Select(state => new PdfFormOption(state, state))],
                _ => [],
            };
            var page = Widgets.Select(widget => widget.Number is { } number && tree._pages.TryGetValue(number, out var index) ? index : (int?)null)
                .FirstOrDefault(index => index is not null);
            return new PdfFormField(Name, kind, value, options, (Flags & 1) != 0, (Flags & 2) != 0, Multiline,
                Type == "Tx" && MaxLength is { } max ? (int)Math.Min(max, int.MaxValue) : null, page);
        }
    }

    private readonly PdfFile _file;
    private readonly HashSet<int> _visited = [];
    private readonly Dictionary<int, int> _pages = [];

    /// <summary>The parent object of each node of the field tree that is an object of its own (null at the top).</summary>
    internal Dictionary<int, int?> Parents { get; } = [];

    private PdfAcroFormTree(PdfFile file) => _file = file;

    internal List<Field> Fields { get; } = [];

    /// <summary>The catalog's AcroForm dictionary, null without a form.</summary>
    internal PdfDictionary? AcroForm { get; private set; }

    /// <summary>The widget object numbers by 1-based page index; the page objects in order.</summary>
    internal List<(int Page, PdfDictionary Inherited)> Pages { get; private set; } = [];

    internal static PdfAcroFormTree Load(PdfFile file, List<string> warnings)
    {
        var tree = new PdfAcroFormTree(file);
        tree.Pages = PdfPageOperations.CollectPages(file);
        for (var index = 0; index < tree.Pages.Count; index++)
        {
            foreach (var annotation in tree.Annotations(tree.Pages[index].Page))
            {
                if (annotation is PdfReference reference)
                {
                    tree._pages.TryAdd(reference.ObjectNumber, index + 1);
                }
            }
        }

        var catalog = file.Dictionary(file.Trailer.Get("Root"));
        tree.AcroForm = file.Dictionary(catalog?.Get("AcroForm"));
        if (tree.AcroForm is null)
        {
            return tree;
        }

        var fields = file.Array(tree.AcroForm.Get("Fields"))?.Items ?? [];
        for (var top = 0; top < fields.Count; top++)
        {
            // The form's own /DA and /Q are the defaults of every field (ISO 32000-1, 12.7.3.3).
            var formAppearance = file.Resolve(tree.AcroForm.Get("DA")) is PdfString da ? Encoding.Latin1.GetString(da.Bytes) : null;
            var formAlignment = (int)(file.Integer(tree.AcroForm.Get("Q")) ?? 0);
            tree.Visit(fields[top], null, null, new Inherited(null, 0, null, null, formAppearance, formAlignment, null), 0, top, warnings);
        }

        if (tree.AcroForm.Get("XFA") is not null)
        {
            warnings.Add("PDF: the form also has an XFA form; viewers that know XFA show its data, not the AcroForm fields.");
        }

        if (tree.AcroForm.Get("CO") is not null || tree.Fields.Any(field => file.Dictionary(field.Dictionary.Get("AA"))?.Get("C") is not null))
        {
            warnings.Add("PDF: the form calculates fields with JavaScript; Reglet does not run it, so computed fields keep their value.");
        }

        return tree;
    }

    /// <summary>The annotations of a page object.</summary>
    internal IReadOnlyList<PdfValue> Annotations(int page) => _file.Array(_file.Dictionary(_file.GetObject(page))?.Get("Annots"))?.Items ?? [];

    private sealed record Inherited(string? Type, long Flags, PdfValue? Value, PdfArray? Options, string? Appearance, int Alignment, long? MaxLength);

    private void Visit(PdfValue value, string? parent, int? parentNumber, Inherited inherited, int depth, int top, List<string> warnings)
    {
        int? number = value is PdfReference reference ? reference.ObjectNumber : null;
        if (depth > MaxDepth || number is { } seen && !_visited.Add(seen) || _file.Dictionary(value) is not { } dictionary)
        {
            return;
        }

        if (number is { } own)
        {
            Parents[own] = parentNumber;
        }

        inherited = new Inherited(
            _file.Name(dictionary.Get("FT")) ?? inherited.Type,
            _file.Integer(dictionary.Get("Ff")) ?? inherited.Flags,
            dictionary.Get("V") ?? inherited.Value,
            _file.Array(dictionary.Get("Opt")) ?? inherited.Options,
            _file.Resolve(dictionary.Get("DA")) is PdfString appearance ? Encoding.Latin1.GetString(appearance.Bytes) : inherited.Appearance,
            (int)(_file.Integer(dictionary.Get("Q")) ?? inherited.Alignment),
            _file.Integer(dictionary.Get("MaxLen")) ?? inherited.MaxLength);
        var partial = _file.Resolve(dictionary.Get("T")) is PdfString title ? PdfTextString.Decode(title.Bytes) : null;
        var name = partial is null ? parent ?? string.Empty : parent is null ? partial : parent + "." + partial;
        var kids = _file.Array(dictionary.Get("Kids"))?.Items ?? [];
        if (kids.Any(kid => _file.Dictionary(kid)?.Get("T") is not null))
        {
            foreach (var kid in kids)
            {
                Visit(kid, name, number, inherited, depth + 1, top, warnings);
            }

            return;
        }

        var field = new Field
        {
            Name = name,
            Number = number,
            Dictionary = dictionary,
            Top = top,
            Type = inherited.Type,
            Flags = inherited.Flags,
            Value = inherited.Value,
            Options = inherited.Options,
            Appearance = inherited.Appearance,
            Alignment = inherited.Alignment,
            MaxLength = inherited.MaxLength,
        };
        if (kids.Count == 0)
        {
            field.Widgets.Add(new Widget(number, dictionary));
        }
        else
        {
            // A widget listed twice is one widget: each gets an appearance of its own when the field is filled.
            var listed = new HashSet<int>();
            foreach (var kid in kids)
            {
                int? kidNumber = kid is PdfReference widgetReference ? widgetReference.ObjectNumber : null;
                if ((kidNumber is not { } repeated || listed.Add(repeated)) && _file.Dictionary(kid) is { } widget)
                {
                    field.Widgets.Add(new Widget(kidNumber, widget));
                }
            }
        }

        Fields.Add(field);
    }
}

/// <summary>Fills and flattens the fields of an existing PDF as an incremental update (ADR-0052).</summary>
internal sealed class PdfFormEditor
{
    private const string FontResource = "Helv";
    private static readonly PdfStandardFontMetrics Helvetica = new("Helvetica");

    private readonly PdfFile _file;
    private readonly PdfIncrementalUpdate _update;
    private readonly List<string> _warnings;
    private readonly PdfAcroFormTree _tree;
    private readonly Dictionary<int, Dictionary<string, PdfValue?>> _changes = [];
    private int? _font;
    private Dictionary<string, PdfValue>? _inlineForm;

    /// <summary>The bounding boxes of the appearances this update writes (they are not in the file yet).</summary>
    private readonly Dictionary<int, double[]> _ownForms = [];

    private readonly PdfFormFillOptions _options;

    /// <summary>The fonts embedded for values outside WinAnsi, written with their used glyphs at the end.</summary>
    private readonly Dictionary<FontFace, PdfEmbeddedFont> _embedded = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<FontFace> _restricted = new(ReferenceEqualityComparer.Instance);

    private PdfFormEditor(byte[] bytes, List<string> warnings, PdfFormFillOptions options, bool flatten)
    {
        _options = options;
        _flatten = flatten;
        _original = bytes;
        _file = PdfFile.Load(bytes, options.Password);

        // An encrypted file opened with the user password keeps its permissions (/P, ISO 32000-1 table 22): filling needs
        // bit 6 (annotations and forms) or 9 (fill forms), flattening bit 4 (change the contents). The owner may do all.
        if (_file.IsEncrypted && _file.Encryptor is { Owner: false } user)
        {
            var allowed = flatten ? (user.Permissions & (1 << 3)) != 0 : (user.Permissions & ((1 << 5) | (1 << 8))) != 0;
            if (!allowed)
            {
                throw new DocumentValidationException(flatten
                    ? "PDF: the form does not allow changing its contents (its permissions); open it with the owner password to flatten it."
                    : "PDF: the form does not allow filling its fields (its permissions); open it with the owner password to fill it.");
            }
        }

        _warnings = warnings;
        _tree = PdfAcroFormTree.Load(_file, warnings);
        if (_tree.AcroForm is null)
        {
            throw new DocumentValidationException("PDF: the file has no form (no /AcroForm in the catalog).");
        }

        _update = new PdfIncrementalUpdate(_file, bytes);
    }

    internal static (byte[] Result, List<string> Warnings) Fill(byte[] bytes, IReadOnlyDictionary<string, string> values, PdfFormFillOptions options)
    {
        var warnings = new List<string>();
        var editor = new PdfFormEditor(bytes, warnings, options, flatten: false);
        if (options.FontFamily is { } family && (options.Fonts is null || !options.Fonts.Contains(family)))
        {
            warnings.Add($"PDF: the font family \"{family}\" is not in the fonts of the options; values are drawn without it.");
        }

        // Fields of one name are one field to the form's user (ISO 32000-1, 12.7.3.2): each gets the value.
        var fields = editor._tree.Fields.ToLookup(field => field.Name, StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            if (!fields.Contains(name))
            {
                warnings.Add($"PDF: no field is named \"{name}\"; its value is not filled.");
                continue;
            }

            foreach (var field in fields[name])
            {
                editor.FillField(field, value);
            }
        }

        editor.DropXfa();
        return (editor.Complete(), warnings);
    }

    internal static (byte[] Result, List<string> Warnings) Flatten(byte[] bytes, HashSet<string>? names, PdfFormFillOptions options)
    {
        var warnings = new List<string>();
        var editor = new PdfFormEditor(bytes, warnings, options, flatten: true);
        // A signature stays: flattening it would remove the signature from the file. Named, it is reported and kept.
        var chosen = editor._tree.Fields.Where(field => (names is null || names.Contains(field.Name)) && field.Kind != PdfFormFieldKind.Signature).ToList();
        foreach (var signature in editor._tree.Fields.Where(field => field.Kind == PdfFormFieldKind.Signature && names?.Contains(field.Name) == true))
        {
            warnings.Add($"PDF: the field \"{signature.Name}\" is a signature; it is not flattened, so the signature stays.");
        }

        foreach (var name in names?.Where(name => editor._tree.Fields.All(field => field.Name != name)) ?? [])
        {
            warnings.Add($"PDF: no field is named \"{name}\"; nothing is flattened for it.");
        }

        editor.FlattenFields(chosen);
        return (editor.Complete(), warnings);
    }

    // --- Filling ---------------------------------------------------------------------------------------------------

    private void FillField(PdfAcroFormTree.Field field, string value)
    {
        switch (field.Kind)
        {
            case PdfFormFieldKind.PushButton or PdfFormFieldKind.Signature:
                _warnings.Add($"PDF: the field \"{field.Name}\" is a {(field.Kind == PdfFormFieldKind.Signature ? "signature" : "push button")}; it takes no value.");
                return;
            case PdfFormFieldKind.CheckBox:
                FillCheckBox(field, value);
                return;
            case PdfFormFieldKind.RadioButton:
                FillRadio(field, value);
                return;
        }

        if (field.Kind == PdfFormFieldKind.ListBox)
        {
            FillList(field, value);
            return;
        }

        var shown = value;
        if (field.Kind is PdfFormFieldKind.ComboBox)
        {
            var options = field.ChoiceOptions(_file);
            var match = options.FirstOrDefault(option => option.ExportValue == value) ?? options.FirstOrDefault(option => option.Text == value);
            if (match is null && !field.Editable)
            {
                _warnings.Add($"PDF: \"{value}\" is not an option of the field \"{field.Name}\"; it is not filled.");
                return;
            }

            value = match?.ExportValue ?? value;
            shown = match?.Text ?? value;
        }

        if (field.Kind == PdfFormFieldKind.Text && field.MaxLength is { } max && value.Length > max)
        {
            _warnings.Add($"PDF: the value of the field \"{field.Name}\" is longer than its {max} characters; it is not filled.");
            return;
        }

        var face = FaceFor(shown, field.Name);
        if (face is null && !PdfWinAnsi.CanEncode(shown))
        {
            _warnings.Add($"PDF: the value of the field \"{field.Name}\" has characters Helvetica (WinAnsi) cannot show and no font of the options has them all; it is not filled.");
            return;
        }

        if (!Revisable(field))
        {
            return;
        }

        Change(field.Number!.Value, "V", new PdfString(PdfTextString.Encode(value)));
        if ((field.Flags & (1 << 25)) != 0)
        {
            // A rich text field: its rich value would show the old text in viewers that read it; the plain value wins.
            Change(field.Number!.Value, "RV", null);
        }

        foreach (var widget in field.Widgets)
        {
            var appearance = WriteTextAppearance(field, widget, shown, face);
            Change(widget.Number!.Value, "AP", new PdfDictionary(new Dictionary<string, PdfValue> { ["N"] = new PdfReference(appearance) }));
        }
    }

    /// <summary>
    /// A list box: one entry, or with the multiple-selection flag several separated by line breaks; the value is the
    /// export value (an array for several), <c>/I</c> the indexes, and the appearance shows all entries with the chosen
    /// ones highlighted.
    /// </summary>
    private void FillList(PdfAcroFormTree.Field field, string value)
    {
        var options = field.ChoiceOptions(_file);
        var multiple = (field.Flags & (1 << 21)) != 0;
        var wanted = value.Split('\n').Select(entry => entry.Trim('\r')).Where(entry => entry.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count > 1 && !multiple)
        {
            _warnings.Add($"PDF: the list box \"{field.Name}\" takes one entry; it is not filled.");
            return;
        }

        var chosen = new List<int>();
        foreach (var entry in wanted)
        {
            var index = options.FindIndex(option => option.ExportValue == entry);
            index = index >= 0 ? index : options.FindIndex(option => option.Text == entry);
            if (index < 0)
            {
                _warnings.Add($"PDF: \"{entry}\" is not an option of the field \"{field.Name}\"; it is not filled.");
                return;
            }

            chosen.Add(index);
        }

        chosen.Sort();
        var texts = string.Join("\n", options.Select(option => option.Text));
        var face = FaceFor(texts, field.Name);
        if (face is null && !PdfWinAnsi.CanEncode(texts))
        {
            _warnings.Add($"PDF: the entries of the list box \"{field.Name}\" have characters Helvetica (WinAnsi) cannot show and no font of the options has them all; it is not filled.");
            return;
        }

        if (!Revisable(field))
        {
            return;
        }

        PdfValue Text(int index) => new PdfString(PdfTextString.Encode(options[index].ExportValue));
        Change(field.Number!.Value, "V", chosen.Count switch
        {
            0 => null,
            1 => Text(chosen[0]),
            _ => new PdfArray([.. chosen.Select(Text)]),
        });
        Change(field.Number!.Value, "I", chosen.Count == 0 ? null : new PdfArray([.. chosen.Select(index => (PdfValue)new PdfInteger(index))]));
        var selected = chosen.Select(index => options[index].Text).ToHashSet(StringComparer.Ordinal);
        foreach (var widget in field.Widgets)
        {
            Change(widget.Number!.Value, "AP", new PdfDictionary(new Dictionary<string, PdfValue> { ["N"] = new PdfReference(WriteTextAppearance(field, widget, string.Empty, face, selected)) }));
        }
    }

    private void FillCheckBox(PdfAcroFormTree.Field field, string value)
    {
        var states = field.Widgets.Select(widget => PdfAcroFormTree.Field.OnState(_file, widget)).OfType<string>().ToList();
        // A state of the box first: boxes with the states "0" and "1" exist, and "1" then means that state.
        var on = states.FirstOrDefault(state => state == value)
            ?? (value.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on" or "x" ? states.FirstOrDefault() : null);
        if (on is null && value.Trim().ToLowerInvariant() is not ("false" or "0" or "no" or "off" or ""))
        {
            _warnings.Add($"PDF: \"{value}\" is no state of the check box \"{field.Name}\" (true, false or {string.Join(", ", states)}); it is not filled.");
            return;
        }

        SetButtons(field, on);
    }

    private void FillRadio(PdfAcroFormTree.Field field, string value)
    {
        // With /Opt the states are numbers and the options their export values.
        var options = field.ChoiceOptions(_file);
        var states = field.Widgets.Select(widget => PdfAcroFormTree.Field.OnState(_file, widget)).ToList();
        string? on = states.FirstOrDefault(state => state == value);
        if (on is null && options.FindIndex(option => option.ExportValue == value) is var index and >= 0 && index < states.Count)
        {
            on = states[index];
        }

        if (on is null && value.Trim().Length > 0 && !value.Trim().Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            _warnings.Add($"PDF: \"{value}\" is no button of the radio group \"{field.Name}\" ({string.Join(", ", states.OfType<string>())}); it is not filled.");
            return;
        }

        SetButtons(field, on);
    }

    /// <summary>Sets the field's value to a state and each widget to that state when it has it, else to Off.</summary>
    private void SetButtons(PdfAcroFormTree.Field field, string? on)
    {
        if (!Revisable(field))
        {
            return;
        }

        Change(field.Number!.Value, "V", new PdfName(on ?? "Off"));
        foreach (var widget in field.Widgets)
        {
            Change(widget.Number!.Value, "AS", new PdfName(on is not null && PdfAcroFormTree.Field.OnState(_file, widget) == on ? on : "Off"));
        }
    }

    /// <summary>Whether the field and its widgets are objects of their own, which an update can revise.</summary>
    private bool Revisable(PdfAcroFormTree.Field field)
    {
        if (field.Number is not null && field.Widgets.All(widget => widget.Number is not null))
        {
            return true;
        }

        _warnings.Add($"PDF: the field \"{field.Name}\" or one of its widgets is not an object of its own and cannot be revised; it is not filled.");
        return false;
    }

    /// <summary>
    /// A normal appearance for a text or choice value: Helvetica in the size and colour of <c>/DA</c> (a size of 0 fits
    /// the height), aligned by <c>/Q</c>, one line in the middle or several lines from the top, clipped to the box.
    /// </summary>
    /// <summary>
    /// The font that draws a value: the family of the options when one is set, else none (Helvetica) for a value WinAnsi
    /// can show, else the first embeddable font of the options that has all its characters.
    /// </summary>
    private FontFace? FaceFor(string text, string field)
    {
        if (_options.Fonts is not { } fonts)
        {
            return null;
        }

        if (_options.FontFamily is { } family && fonts.Contains(family))
        {
            if (Covering(fonts.GetFaces(family), text) is { } chosen)
            {
                return chosen;
            }

            _warnings.Add($"PDF: the font family \"{family}\" lacks characters of the value of the field \"{field}\"; it is drawn in another font.");
        }

        if (PdfWinAnsi.CanEncode(text))
        {
            return null;
        }

        var candidates = new List<FontFace>();
        if (fonts.Match(null, bold: false, italic: false) is { } match)
        {
            candidates.Add(match.Face);
        }

        candidates.AddRange(fonts.Families.SelectMany(fonts.GetFaces));
        return Covering(candidates, text);
    }

    /// <summary>The first embeddable face that has every character of the text (line breaks aside).</summary>
    private FontFace? Covering(IEnumerable<FontFace> candidates, string text)
    {
        foreach (var face in candidates.Distinct(ReferenceEqualityComparer.Instance).Cast<FontFace>())
        {
            if (face.Embedding == FontEmbeddingPermission.Restricted)
            {
                if (_restricted.Add(face))
                {
                    _warnings.Add($"PDF: the font '{face.PostScriptName}' does not permit embedding according to its license (OS/2 fsType) and is not used.");
                }

                continue;
            }

            if (text.EnumerateRunes().All(rune => rune.Value is '\n' or '\r' || face.Font.GetGlyphId(rune.Value) != 0))
            {
                return face;
            }
        }

        return null;
    }

    /// <summary>The embedded font for a face; its objects are reserved now and written with the used glyphs at the end.</summary>
    private PdfEmbeddedFont Embedded(FontFace face)
    {
        if (_embedded.TryGetValue(face, out var embedded))
        {
            return embedded;
        }

        var font = face.Font;
        var layout = OpenTypeLayout.TryCreate(font);
        embedded = new PdfEmbeddedFont
        {
            Face = face,
            Font = font,
            Layout = layout,
            Shaper = new TextShaper(font, layout, kerning: true, ligatures: true),
            Type0Object = _update.Reserve(),
            CidFontObject = _update.Reserve(),
            DescriptorObject = _update.Reserve(),
            FontFileObject = _update.Reserve(),
            ToUnicodeObject = _update.Reserve(),
            ResourceName = "RgltF" + _embedded.Count.ToString(CultureInfo.InvariantCulture),
        };
        _embedded[face] = embedded;
        return embedded;
    }

    /// <summary>The glyphs of a line in an embedded font: shaped (ligatures, kerning, right-to-left order), else by the cmap.</summary>
    private static IReadOnlyList<ShapedGlyph> Shape(PdfEmbeddedFont embedded, string line)
    {
        if (embedded.Shaper?.Shape(line) is { } shaped)
        {
            return shaped;
        }

        var scale = 1000.0 / embedded.Font.UnitsPerEm;
        var glyphs = new List<ShapedGlyph>();
        var cluster = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            var glyph = embedded.Font.GetGlyphId(rune.Value);
            glyphs.Add(new ShapedGlyph(glyph, embedded.Font.GetAdvanceWidth(glyph) * scale, 0, 0, 0, cluster++));
        }

        return glyphs;
    }

    /// <param name="field">The field.</param>
    /// <param name="widget">The widget whose rectangle and look the appearance takes.</param>
    /// <param name="text">The value as shown.</param>
    /// <param name="face">The embedded font that draws it; null for Helvetica.</param>
    /// <param name="selected">The chosen entries of a list box, which is drawn with all its entries; null for other fields.</param>
    private int WriteTextAppearance(PdfAcroFormTree.Field field, PdfAcroFormTree.Widget widget, string text, FontFace? face = null, IReadOnlySet<string>? selected = null)
    {
        var (width, height) = RectSize(widget.Dictionary);
        if (_file.Number(_file.Dictionary(widget.Dictionary.Get("MK"))?.Get("R")) is { } rotation && rotation % 360 != 0)
        {
            _warnings.Add($"PDF: a widget of the field \"{field.Name}\" is rotated; its value is drawn unrotated.");
        }

        var (size, color) = ParseAppearance(field.Appearance);
        if (size <= 0)
        {
            size = field.Multiline ? 10 : Math.Clamp((height - 4) / 1.15, 4, 12);
        }

        // Background and border as the widget asks for them (/MK BG and BC, /BS W), as a viewer draws a field.
        var look = _file.Dictionary(widget.Dictionary.Get("MK"));
        var border = Color(look?.Get("BC"), stroke: true) is { } stroke ? Math.Max(0, _file.Number(_file.Dictionary(widget.Dictionary.Get("BS"))?.Get("W")) ?? 1) : 0;
        var content = new StringBuilder();
        if (Color(look?.Get("BG"), stroke: false) is { } fill)
        {
            content.Append(Invariant($"q {fill} 0 0 {width:0.###} {height:0.###} re f Q\n"));
        }

        if (border > 0)
        {
            content.Append(Invariant($"q {Color(look!.Get("BC"), stroke: true)} {border:0.###} w {border / 2:0.###} {border / 2:0.###} {Math.Max(0, width - border):0.###} {Math.Max(0, height - border):0.###} re S Q\n"));
        }

        var inset = 1 + border;
        var embedded = face is null ? null : Embedded(face);
        var line = size * 1.15;

        // A list box shows its entries from the top, the chosen ones on a highlight (as viewers draw it).
        var entries = field.Kind == PdfFormFieldKind.ListBox ? field.ChoiceOptions(_file).Select(option => option.Text).ToList() : null;
        if (entries is not null && selected is not null)
        {
            for (var row = 0; row < entries.Count; row++)
            {
                if (selected.Contains(entries[row]))
                {
                    var top = height - inset - row * line;
                    content.Append(Invariant($"q 0.6 0.75 0.85 rg {inset:0.###} {top - line:0.###} {Math.Max(0, width - 2 * inset):0.###} {line:0.###} re f Q\n"));
                }
            }
        }

        content.Append("/Tx BMC\nq\n");
        var resource = embedded?.ResourceName ?? FontResource;
        Func<string, double> measure = embedded is null ? line => TextWidth(line, size)
            : line => Shape(embedded, line).Sum(glyph => glyph.Advance + glyph.Kern) * size / 1000;
        content.Append(Invariant($"{inset:0.###} {inset:0.###} {Math.Max(0, width - 2 * inset):0.###} {Math.Max(0, height - 2 * inset):0.###} re W n\nBT\n/{resource} {size:0.###} Tf\n{color}\n"));
        void Show(string piece, double x, double y)
        {
            content.Append(Invariant($"1 0 0 1 {x:0.###} {y:0.###} Tm\n"));
            if (embedded is null)
            {
                content.Append(Literal(piece)).Append(" Tj\n");
                return;
            }

            var glyphs = Shape(embedded, piece);
            embedded.RecordShaped(piece, glyphs);
            content.Append(Encoding.ASCII.GetString(new PdfContentWriter().ShowShapedGlyphs(glyphs).ToArray()));
        }

        // A password field shows a star for each character, never the value.
        var single = (field.Flags & (1 << 13)) != 0 && field.Type == "Tx"
            ? new string('*', text.EnumerateRunes().Count())
            : text.Replace('\n', ' ').Replace('\r', ' ');
        var middle = (height - size) / 2 + size * 0.22;
        if ((field.Flags & (1 << 24)) != 0 && field.MaxLength is > 0 and var cells && !field.Multiline && entries is null)
        {
            // A comb field: each character in the middle of its own cell of the width divided by the maximum length.
            var cell = Math.Max(0, width - 2 * inset) / cells;
            var index = 0;
            foreach (var rune in single.EnumerateRunes())
            {
                var piece = rune.ToString();
                Show(piece, inset + index++ * cell + (cell - measure(piece)) / 2, middle);
            }
        }
        else
        {
            var lines = entries ?? (field.Multiline ? Wrap(text, width - 2 * (inset + 1), measure) : [single]);
            var y = entries is not null || field.Multiline ? height - inset - 1 - size * 0.905 : middle;
            foreach (var piece in lines)
            {
                var lineWidth = measure(piece);
                var x = field.Alignment switch
                {
                    1 => (width - lineWidth) / 2,
                    2 => width - inset - 1 - lineWidth,
                    _ => inset + 1,
                };
                Show(piece, x, y);
                y -= line;
            }
        }

        content.Append("ET\nQ\nEMC\n");
        var form = _update.Reserve();
        _ownForms[form] = [0, 0, width, height];
        _update.WriteStreamObject(form, Encoding.Latin1.GetBytes(content.ToString()),
            Invariant($"/Type /XObject /Subtype /Form /BBox [0 0 {width:0.###} {height:0.###}] /Resources << /Font << /{resource} {(embedded is null ? Font() : embedded.Type0Object)} 0 R >> >>"));
        return form;
    }

    /// <summary>A colour of /MK (1 gray, 3 RGB or 4 CMYK numbers) as a fill or stroke operator; null for none (an empty array).</summary>
    private string? Color(PdfValue? value, bool stroke)
    {
        var numbers = _file.Array(value)?.Items.Select(item => _file.Number(item) ?? 0).ToArray() ?? [];
        var text = string.Join(" ", numbers.Select(number => Math.Clamp(number, 0, 1).ToString("0.###", CultureInfo.InvariantCulture)));
        return numbers.Length switch
        {
            1 => text + (stroke ? " G" : " g"),
            3 => text + (stroke ? " RG" : " rg"),
            4 => text + (stroke ? " K" : " k"),
            _ => null,
        };
    }

    private int Font()
    {
        if (_font is { } font)
        {
            return font;
        }

        _font = _update.Reserve();
        _update.WriteObject(_font.Value, tokens => tokens.WriteDictionary(dictionary =>
        {
            dictionary.WriteName("Type");
            dictionary.WriteName("Font");
            dictionary.WriteName("Subtype");
            dictionary.WriteName("Type1");
            dictionary.WriteName("BaseFont");
            dictionary.WriteName("Helvetica");
            dictionary.WriteName("Encoding");
            dictionary.WriteName("WinAnsiEncoding");
        }));
        return _font.Value;
    }

    /// <summary>The font size and the colour operator of a default appearance such as <c>/Helv 0 Tf 0 g</c>.</summary>
    internal static (double Size, string Color) ParseAppearance(string? appearance)
    {
        var tokens = (appearance ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var size = 0.0;
        var color = "0 g";
        for (var index = 0; index < tokens.Length; index++)
        {
            double Number(int at) => at >= 0 && double.TryParse(tokens[at], NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : double.NaN;
            switch (tokens[index])
            {
                case "Tf" when !double.IsNaN(Number(index - 1)):
                    size = Math.Clamp(Number(index - 1), 0, 300);
                    break;
                case "g" when !double.IsNaN(Number(index - 1)):
                    color = Invariant($"{Number(index - 1):0.###} g");
                    break;
                case "rg" when index >= 3 && !new[] { 1, 2, 3 }.Any(back => double.IsNaN(Number(index - back))):
                    color = Invariant($"{Number(index - 3):0.###} {Number(index - 2):0.###} {Number(index - 1):0.###} rg");
                    break;
                case "k" when index >= 4 && !new[] { 1, 2, 3, 4 }.Any(back => double.IsNaN(Number(index - back))):
                    color = Invariant($"{Number(index - 4):0.###} {Number(index - 3):0.###} {Number(index - 2):0.###} {Number(index - 1):0.###} k");
                    break;
            }
        }

        return (size, color);
    }

    private static double TextWidth(string text, double size) => text.Sum(character => Helvetica.GetWidth(character)) * size / 1000;

    /// <summary>Lines of at most <paramref name="width"/>: the paragraphs of the text broken at spaces (a long word stays whole).</summary>
    private static List<string> Wrap(string text, double width, Func<string, double> measure)
    {
        var lines = new List<string>();
        var space = measure(" ");
        foreach (var paragraph in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            // The width of the line is kept, not measured again for each word: a long line in a wide field stays linear.
            var line = new StringBuilder();
            var lineWidth = 0.0;
            foreach (var word in paragraph.Split(' '))
            {
                var wordWidth = measure(word);
                if (line.Length > 0 && lineWidth + space + wordWidth > width)
                {
                    lines.Add(line.ToString());
                    line.Clear().Append(word);
                    lineWidth = wordWidth;
                }
                else
                {
                    if (line.Length > 0)
                    {
                        line.Append(' ');
                        lineWidth += space;
                    }

                    line.Append(word);
                    lineWidth += wordWidth;
                }
            }

            lines.Add(line.ToString());
        }

        return lines;
    }

    private static string Literal(string text)
    {
        var builder = new StringBuilder("(");
        foreach (var value in PdfWinAnsi.Encode(text))
        {
            if (value is (byte)'(' or (byte)')' or (byte)'\\')
            {
                builder.Append('\\').Append((char)value);
            }
            else if (value is < 32 or > 126)
            {
                builder.Append('\\').Append(Convert.ToString(value, 8).PadLeft(3, '0'));
            }
            else
            {
                builder.Append((char)value);
            }
        }

        return builder.Append(')').ToString();
    }

    private (double Width, double Height) RectSize(PdfDictionary widget)
    {
        var rect = Rect(widget);
        return (Math.Max(1, rect[2] - rect[0]), Math.Max(1, rect[3] - rect[1]));
    }

    /// <summary>The widget's rectangle, normalised so the first corner is the lower left one.</summary>
    private double[] Rect(PdfDictionary widget)
    {
        var values = _file.Array(widget.Get("Rect"))?.Items.Select(item => _file.Number(item) ?? 0).ToArray() ?? [];
        return values.Length == 4
            ? [Math.Min(values[0], values[2]), Math.Min(values[1], values[3]), Math.Max(values[0], values[2]), Math.Max(values[1], values[3])]
            : [0, 0, 0, 0];
    }

    // --- Flattening ------------------------------------------------------------------------------------------------

    private void FlattenFields(List<PdfAcroFormTree.Field> fields)
    {
        var widgets = new Dictionary<int, (PdfAcroFormTree.Field Field, PdfAcroFormTree.Widget Widget)>();
        foreach (var field in fields)
        {
            foreach (var widget in field.Widgets)
            {
                if (widget.Number is { } number)
                {
                    widgets[number] = (field, widget);
                }
                else
                {
                    _warnings.Add($"PDF: a widget of the field \"{field.Name}\" is not an object of its own; it stays a field.");
                }
            }
        }

        foreach (var (page, inherited) in _tree.Pages)
        {
            var annotations = _tree.Annotations(page);
            var ours = annotations.OfType<PdfReference>().Where(reference => widgets.ContainsKey(reference.ObjectNumber)).Select(reference => reference.ObjectNumber).ToHashSet();
            if (ours.Count == 0)
            {
                continue;
            }

            // The names of the drawn forms are new on the page: a page flattened before already has some.
            var taken = _file.Dictionary(_file.Dictionary(_file.Dictionary(_file.GetObject(page))?.Get("Resources") ?? inherited.Get("Resources"))?.Get("XObject"))
                ?.Entries.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
            var next = 0;
            var drawing = new StringBuilder("Q\n");
            var forms = new Dictionary<string, PdfValue>(StringComparer.Ordinal);
            foreach (var number in annotations.OfType<PdfReference>().Select(reference => reference.ObjectNumber).Where(ours.Contains).Distinct())
            {
                var (field, widget) = widgets[number];
                if (Appearance(field, widget) is { } form)
                {
                    string name;
                    do
                    {
                        name = "RgltFlat" + (next++).ToString(CultureInfo.InvariantCulture);
                    }
                    while (taken.Contains(name));

                    forms[name] = form;
                    drawing.Append("q\n").Append(Placement(form, widget)).Append(" cm\n/").Append(name).Append(" Do\nQ\n");
                }
            }

            RewritePage(page, inherited, annotations.Where(annotation => !(annotation is PdfReference reference && ours.Contains(reference.ObjectNumber))).ToList(), drawing.ToString(), forms);
        }

        RemoveFromTree(fields);
    }

    /// <summary>
    /// Removes the flattened fields from the field tree: from the kids of their parents, and a parent left without kids
    /// from its own parent in turn, up to <c>/Fields</c>; the whole form goes when no field is left.
    /// </summary>
    private void RemoveFromTree(List<PdfAcroFormTree.Field> fields)
    {
        var removed = new HashSet<int>();
        foreach (var field in fields)
        {
            if (field.Number is { } number)
            {
                removed.Add(number);
            }
            else
            {
                _warnings.Add($"PDF: the field \"{field.Name}\" is not an object of its own; it stays in the form without its widgets.");
            }
        }

        var kids = new Dictionary<int, List<PdfValue>>();
        var queue = new Queue<int>(removed);
        while (queue.TryDequeue(out var node))
        {
            if (!_tree.Parents.TryGetValue(node, out var parentNumber) || parentNumber is not { } parent || removed.Contains(parent))
            {
                continue;
            }

            if (!kids.TryGetValue(parent, out var left))
            {
                left = [.. _file.Array(_file.Dictionary(_file.GetObject(parent))?.Get("Kids"))?.Items ?? []];
                kids[parent] = left;
            }

            left.RemoveAll(kid => kid is PdfReference reference && removed.Contains(reference.ObjectNumber));
            if (left.Count == 0)
            {
                removed.Add(parent);
                kids.Remove(parent);
                queue.Enqueue(parent);
            }
        }

        foreach (var (parent, left) in kids.Where(entry => !removed.Contains(entry.Key)))
        {
            Change(parent, "Kids", new PdfArray(left));
        }

        var tops = (_file.Array(_tree.AcroForm!.Get("Fields"))?.Items ?? []).Where(top => !(top is PdfReference reference && removed.Contains(reference.ObjectNumber))).ToList();
        if (tops.Count == 0)
        {
            Change(((PdfReference)_file.Trailer.Get("Root")!).ObjectNumber, "AcroForm", null);
            if (_tree.AcroForm.Get("XFA") is not null)
            {
                _warnings.Add("PDF: the XFA form is removed with the AcroForm.");
            }

            return;
        }

        ChangeForm("Fields", new PdfArray(tops));
        DropXfa();
    }

    /// <summary>
    /// The normal appearance to draw: the stream of the widget's state for a button, the stream for any other field;
    /// a text or choice field without one (or in a form that asks viewers to make them) gets one from its value. Null
    /// for a hidden widget or one without an appearance.
    /// </summary>
    private PdfReference? Appearance(PdfAcroFormTree.Field field, PdfAcroFormTree.Widget widget)
    {
        var flags = _file.Integer(widget.Dictionary.Get("F")) ?? 0;
        if ((flags & (2 | 32)) != 0)
        {
            return null; // hidden or not shown
        }

        var normal = _file.Dictionary(widget.Dictionary.Get("AP"))?.Get("N");
        var needAppearances = _file.Resolve(_tree.AcroForm!.Get("NeedAppearances")) is PdfBoolean { Value: true };
        if (field.Kind == PdfFormFieldKind.ListBox && (normal is null || needAppearances))
        {
            // A list box draws all its entries with the chosen ones (its value, one or an array) highlighted.
            var values = _file.Resolve(field.Value) switch
            {
                PdfString one => [PdfTextString.Decode(one.Bytes)],
                PdfArray many => many.Items.Select(_file.Resolve).OfType<PdfString>().Select(item => PdfTextString.Decode(item.Bytes)).ToList(),
                _ => new List<string>(),
            };
            var options = field.ChoiceOptions(_file);
            var selected = options.Where(option => values.Contains(option.ExportValue)).Select(option => option.Text).ToHashSet(StringComparer.Ordinal);
            var texts = string.Join("\n", options.Select(option => option.Text));
            var listFace = FaceFor(texts, field.Name);
            if (listFace is not null || PdfWinAnsi.CanEncode(texts))
            {
                return new PdfReference(WriteTextAppearance(field, widget, string.Empty, listFace, selected));
            }
        }

        if (field.Kind is PdfFormFieldKind.Text or PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox
            && (normal is null || needAppearances) && _file.Resolve(field.Value) is PdfString value)
        {
            var text = PdfTextString.Decode(value.Bytes);
            if (field.ChoiceOptions(_file).FirstOrDefault(option => option.ExportValue == text) is { } option)
            {
                text = option.Text;
            }

            var face = FaceFor(text, field.Name);
            if (face is not null || PdfWinAnsi.CanEncode(text))
            {
                return new PdfReference(WriteTextAppearance(field, widget, text, face));
            }

            _warnings.Add($"PDF: the value of the field \"{field.Name}\" has characters Helvetica cannot show and no font of the options has them all; its own appearance is drawn.");
        }

        if (normal is PdfReference stream && _file.GetStream(stream) is not null)
        {
            return stream;
        }

        if (_file.Dictionary(normal) is { } states)
        {
            var state = _file.Name(widget.Dictionary.Get("AS")) ?? "Off";
            return states.Get(state) is PdfReference chosen && _file.GetStream(chosen) is not null ? chosen : null;
        }

        return null;
    }

    /// <summary>
    /// The matrix that places a form XObject in the widget's rectangle (ISO 32000-1, 12.5.5): its bounding box,
    /// transformed by its own matrix, is scaled and moved onto the rectangle.
    /// </summary>
    private string Placement(PdfReference form, PdfAcroFormTree.Widget widget)
    {
        var dictionary = _ownForms.ContainsKey(form.ObjectNumber) ? null : _file.GetStream(form)!.Dictionary;
        var box = _ownForms.TryGetValue(form.ObjectNumber, out var own) ? own
            : _file.Array(dictionary!.Get("BBox"))?.Items.Select(item => _file.Number(item) ?? 0).ToArray() is { Length: 4 } b ? b : [0, 0, 1, 1];
        var matrix = _file.Array(dictionary?.Get("Matrix"))?.Items.Select(item => _file.Number(item) ?? 0).ToArray() is { Length: 6 } m ? m : [1, 0, 0, 1, 0, 0];
        var corners = new[] { (box[0], box[1]), (box[2], box[1]), (box[0], box[3]), (box[2], box[3]) }
            .Select(point => (X: matrix[0] * point.Item1 + matrix[2] * point.Item2 + matrix[4], Y: matrix[1] * point.Item1 + matrix[3] * point.Item2 + matrix[5])).ToList();
        var (left, bottom, right, top) = (corners.Min(point => point.X), corners.Min(point => point.Y), corners.Max(point => point.X), corners.Max(point => point.Y));
        var rect = Rect(widget.Dictionary);
        var scaleX = right - left > 1e-9 ? (rect[2] - rect[0]) / (right - left) : 1;
        var scaleY = top - bottom > 1e-9 ? (rect[3] - rect[1]) / (top - bottom) : 1;
        return Invariant($"{scaleX:0.######} 0 0 {scaleY:0.######} {rect[0] - left * scaleX:0.###} {rect[1] - bottom * scaleY:0.###}");
    }

    /// <summary>
    /// A new revision of a page: its content wrapped in q…Q with the drawing after it, the forms among its XObjects
    /// (its resources written into the page, also when inherited), the widgets left out of its annotations.
    /// </summary>
    private void RewritePage(int page, PdfDictionary inherited, List<PdfValue> annotations, string drawing, Dictionary<string, PdfValue> forms)
    {
        var dictionary = _file.Dictionary(_file.GetObject(page))!;
        var open = _update.Reserve();
        _update.WriteStreamObject(open, "q\n"u8);
        var close = _update.Reserve();
        _update.WriteStreamObject(close, Encoding.ASCII.GetBytes(drawing));
        var contents = new List<PdfValue> { new PdfReference(open) };
        switch (dictionary.Get("Contents"))
        {
            case PdfReference single when _file.GetStream(single) is not null:
                contents.Add(single);
                break;
            case var other when _file.Array(other) is { } array:
                contents.AddRange(array.Items);
                break;
        }

        contents.Add(new PdfReference(close));
        var resources = _file.Dictionary(dictionary.Get("Resources") ?? inherited.Get("Resources"));
        var entries = new Dictionary<string, PdfValue>(resources?.Entries ?? new Dictionary<string, PdfValue>(), StringComparer.Ordinal);
        var xobjects = new Dictionary<string, PdfValue>(_file.Dictionary(entries.GetValueOrDefault("XObject"))?.Entries ?? new Dictionary<string, PdfValue>(), StringComparer.Ordinal);
        foreach (var (name, form) in forms)
        {
            xobjects[name] = form;
        }

        entries["XObject"] = new PdfDictionary(xobjects);
        Change(page, "Contents", new PdfArray(contents));
        Change(page, "Resources", new PdfDictionary(entries));
        Change(page, "Annots", annotations.Count == 0 ? null : new PdfArray(annotations));
    }

    // --- The update ------------------------------------------------------------------------------------------------

    /// <summary>The XFA form would win over the filled fields in viewers that know it: it is removed and reported.</summary>
    private void DropXfa()
    {
        if (_tree.AcroForm!.Get("XFA") is not null)
        {
            ChangeForm("XFA", null);
            _warnings.Add("PDF: the XFA form is removed, so viewers show the AcroForm fields.");
        }
    }

    /// <summary>A change of the AcroForm: in its own object, or in the catalog when it stands there directly.</summary>
    private void ChangeForm(string key, PdfValue? value)
    {
        var catalog = _file.Dictionary(_file.Trailer.Get("Root"))!;
        if (catalog.Get("AcroForm") is PdfReference form)
        {
            Change(form.ObjectNumber, key, value);
            return;
        }

        // A form in the catalog itself: its entries collect the changes and the catalog gets the whole form anew.
        _inlineForm ??= new Dictionary<string, PdfValue>(_tree.AcroForm!.Entries, StringComparer.Ordinal);
        Apply(_inlineForm, key, value);
        Change(((PdfReference)_file.Trailer.Get("Root")!).ObjectNumber, "AcroForm", new PdfDictionary(new Dictionary<string, PdfValue>(_inlineForm)));
    }

    private static void Apply(Dictionary<string, PdfValue> entries, string key, PdfValue? value)
    {
        if (value is null)
        {
            entries.Remove(key);
        }
        else
        {
            entries[key] = value;
        }
    }

    private void Change(int number, string key, PdfValue? value)
        => (_changes.TryGetValue(number, out var changes) ? changes : _changes[number] = [])[key] = value;

    private readonly byte[] _original;
    private readonly bool _flatten;

    private byte[] Complete()
    {
        // Nothing to change (no value filled, nothing flattened): the file as it is, without an empty revision.
        if (_changes.Count == 0 && _embedded.Count == 0)
        {
            return _original;
        }

        // The signed bytes stay, but the update changes what the signature covered: said here, not found in a viewer.
        if (_file.Dictionary(_file.Dictionary(_file.Trailer.Get("Root"))?.Get("Perms"))?.Get("DocMDP") is not null
            || _tree.Fields.Any(field => field.Kind == PdfFormFieldKind.Signature && field.Value is not null))
        {
            _warnings.Add(_flatten
                ? "PDF: the file is signed or certified; flattening changes its pages, so viewers will report the signature as broken."
                : "PDF: the file is signed or certified; the filled values are changes after the signature, which viewers report and a certification or a field lock may forbid.");
        }

        foreach (var embedded in _embedded.Values)
        {
            PdfTrueTypeFontManager.Write(_update, embedded);
        }

        // The update writes revisions with generation 0 and refers to objects as generation 0, as Reglet parses them; a
        // form whose objects have another generation may then be read differently by strict readers.
        if (_changes.Keys.FirstOrDefault(number => _file.GenerationOf(number) != 0) is var other and > 0)
        {
            _warnings.Add($"PDF: object {other} of the form has generation {_file.GenerationOf(other)}; the update writes generation 0, which strict readers may not match.");
        }

        foreach (var (number, changes) in _changes)
        {
            var original = _file.Dictionary(_file.GetObject(number))
                ?? throw new DocumentValidationException($"PDF: object {number} is not a dictionary.");
            var entries = new Dictionary<string, PdfValue>(original.Entries, StringComparer.Ordinal);
            foreach (var (key, value) in changes)
            {
                Apply(entries, key, value);
            }

            _update.WriteObject(number, tokens => PdfPageOperations.WriteValue(tokens, new PdfDictionary(entries)));
        }

        return _update.Complete();
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
