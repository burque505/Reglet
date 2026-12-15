namespace Reglet;

/// <summary>
/// inline placeholder for a date. In DOCX/ODT a date field is written (the value
/// serves as a cached result), in PDF the value is rendered directly.
/// </summary>
public sealed class DateField : Inline
{
    /// <summary>Creates a date field.</summary>
    /// <param name="value">The value; <c>null</c> means the current date at runtime.</param>
    public DateField(DateTimeOffset? value = null)
    {
        Value = value;
    }

    /// <summary>The value of the field; <c>null</c> means the current date.</summary>
    public DateTimeOffset? Value { get; }

    /// <summary>
    /// How the date is shown, as a Word date picture (<c>M/d/yy</c>, <c>MMMM d, yyyy</c>, <c>dddd</c>,
    /// <c>h:mm am/pm</c>; text in single quotes). Null: <c>yyyy-MM-dd</c>, and an application that
    /// updates the field shows its own default.
    /// </summary>
    public string? Format { get; init; }
}
