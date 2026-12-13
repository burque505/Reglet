namespace Reglet;

/// <summary>
/// A structure element described before anything is drawn for it (the tagged PDF of the CSS layout, ADR-0053 step
/// 10e): its parent, role and key. The structure tree makes the element when content is first drawn for it or for an
/// element inside it, and orders the kids of an element by their keys, the order of the document, whatever order the
/// drawings come in.
/// </summary>
/// <param name="parent">The element it stands in; null for the document.</param>
/// <param name="role">The standard structure type (<c>P</c>, <c>H1</c>, <c>Table</c>, <c>Link</c>, ...).</param>
/// <param name="key">Its place in the document: kids are ordered by it.</param>
/// <param name="alt">The alternate text (a figure's).</param>
/// <param name="scope">The scope of a header cell (<c>Column</c>, <c>Row</c>), written as its table attribute.</param>
internal sealed class PdfTag(PdfTag? parent, string role, long key, string? alt = null, string? scope = null)
{
    public string? Scope { get; } = scope;

    public PdfTag? Parent { get; } = parent;

    public string Role { get; } = role;

    public long Key { get; } = key;

    public string? Alt { get; } = alt;
}
