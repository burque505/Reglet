using System.Runtime.CompilerServices;

// The Markdown reader hands its HTML to the HTML converter; the tests reach the parser directly.
[assembly: InternalsVisibleTo("Reglet.Markdown")]

// The CSS layout parses with the same parser and style sheet.
[assembly: InternalsVisibleTo("Reglet.Css")]
[assembly: InternalsVisibleTo("Reglet.CompatibilityTests")]
