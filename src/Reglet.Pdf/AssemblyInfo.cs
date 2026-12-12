using System.Runtime.CompilerServices;

// Internal PDF building blocks (token, registry, ...) are visible to the tests.
[assembly: InternalsVisibleTo("Reglet.CompatibilityTests")]

// The validator reads the cross-reference data without the reader's repair.
[assembly: InternalsVisibleTo("Reglet.Validation")]

// The rasterizer reads pages with the PDF reader's parser.
[assembly: InternalsVisibleTo("Reglet.Imaging")]

// The CSS layout draws its boxes with the page renderer and measures with the canvas fonts.
[assembly: InternalsVisibleTo("Reglet.Css")]
