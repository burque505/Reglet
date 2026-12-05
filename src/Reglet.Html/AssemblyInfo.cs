using System.Runtime.CompilerServices;

// The Markdown reader hands its HTML to the HTML converter; the tests reach the parser directly.
[assembly: InternalsVisibleTo("Reglet.Markdown")]
[assembly: InternalsVisibleTo("Reglet.CompatibilityTests")]
