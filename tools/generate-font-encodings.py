"""Generates src/Reglet.Imaging/FontEncodings.cs (and the Swift port's FontEncodings.swift) from fontTools' data.

Usage: python3 tools/generate-font-encodings.py <dir> <FontEncodings.cs> <FontEncodings.swift>, where <dir> holds these files
of https://github.com/fonttools/fonttools: Lib/fontTools/cffLib/__init__.py, Lib/fontTools/encodings/StandardEncoding.py,
Lib/fontTools/encodings/MacRoman.py, Lib/fontTools/agl.py and Lib/fontTools/ttLib/standardGlyphOrder.py.
"""
import ast
import os
import re
import sys

ref = sys.argv[1]
out_cs = sys.argv[2]
out_swift = sys.argv[3]


def literal(path, name):
    text = open(os.path.join(ref, path), encoding="utf-8").read()
    match = re.search(r"^" + name + r" = (\[.*?^\])", text, re.S | re.M)
    return ast.literal_eval(match.group(1))


standard = literal("StandardEncoding.py", "StandardEncoding")
mac = literal("MacRoman.py", "MacRoman")
strings = literal("__init__.py", "cffStandardStrings")
mac_glyphs = literal("standardGlyphOrder.py", "standardGlyphOrder")
assert len(mac_glyphs) == 258
assert len(standard) == 256 and len(mac) == 256 and len(strings) == 391, (len(standard), len(mac), len(strings))

# The Adobe Glyph List: name;hex lines.
agl_text = open(os.path.join(ref, "agl.py"), encoding="utf-8").read()
block = re.search(r'_aglText = """\\\n(.*?)"""', agl_text, re.S).group(1)
name_to_uv = {}
uv_to_name = {}
for line in block.splitlines():
    if not line or line.startswith("#"):
        continue
    name, codes = line.split(";")[:2]
    parts = codes.split()
    if len(parts) != 1:
        continue
    uv = int(parts[0], 16)
    name_to_uv.setdefault(name, uv)
    uv_to_name.setdefault(uv, name)

# WinAnsi (cp1252) names; codes 0x80-0x9F without a character stay .notdef, as do controls.
winansi = []
for code in range(256):
    if code < 32:
        winansi.append(".notdef")
        continue
    try:
        char = bytes([code]).decode("cp1252")
    except UnicodeDecodeError:
        char = None
    # ISO 32000-1, D.2, note 3: unused codes above 040 show the bullet.
    if char is None or code == 127:
        winansi.append("bullet")
        continue
    uv = ord(char)
    # PDF 32000-1, D.2: WinAnsi gives 0xA0 the name space and 0xAD hyphen.
    if code == 0xA0:
        winansi.append("space")
    elif code == 0xAD:
        winansi.append("hyphen")
    else:
        winansi.append(uv_to_name.get(uv, ".notdef"))

# Names used by the tables, with their code points, for looking glyphs up in a Unicode cmap.
used = sorted({n for n in standard + mac + winansi + strings if n != ".notdef" and n in name_to_uv})


def cs_list(values):
    lines = []
    row = []
    for value in values:
        row.append('"' + value + '"')
        if len(row) == 10:
            lines.append("        " + ", ".join(row) + ",")
            row = []
    if row:
        lines.append("        " + ", ".join(row) + ",")
    return "\n".join(lines)


def swift_list(values):
    return cs_list(values).replace("        ", "        ")


header_note = "Generated from the data of fontTools (MIT) and the Adobe Glyph List (BSD); see THIRD-PARTY-NOTICES.md."

with open(out_cs, "w", encoding="utf-8") as f:
    f.write("namespace Reglet;\n\n")
    f.write("/// <summary>\n/// The standard encodings of PDF simple fonts (ISO 32000-1, annex D), the CFF standard strings (CFF spec, appendix A)\n")
    f.write("/// and the code points of their glyph names. " + header_note + "\n/// </summary>\n")
    f.write("internal static class FontEncodings\n{\n")
    for title, name, values in (("StandardEncoding", "Standard", standard), ("MacRomanEncoding", "MacRoman", mac), ("WinAnsiEncoding", "WinAnsi", winansi)):
        f.write(f"    /// <summary>{title}: a glyph name per code.</summary>\n")
        f.write(f"    public static readonly string[] {name} =\n    [\n{cs_list(values)}\n    ];\n\n")
    f.write("    /// <summary>The 391 standard strings of CFF; a SID below 391 names one of them.</summary>\n")
    f.write(f"    public static readonly string[] CffStrings =\n    [\n{cs_list(strings)}\n    ];\n\n")
    f.write("    /// <summary>The 258 standard Macintosh glyph names a TrueType <c>post</c> table of format 2 counts from.</summary>\n")
    f.write(f"    public static readonly string[] MacGlyphs =\n    [\n{cs_list(mac_glyphs)}\n    ];\n\n")
    f.write("    /// <summary>The code point of each glyph name in the tables above (Adobe Glyph List).</summary>\n")
    f.write("    public static readonly Dictionary<string, int> CodePoints = new()\n    {\n")
    for name in used:
        f.write(f'        ["{name}"] = 0x{name_to_uv[name]:04X},\n')
    f.write("    };\n}\n")

with open(out_swift, "w", encoding="utf-8") as f:
    f.write("/// The standard encodings of PDF simple fonts (ISO 32000-1, annex D), the CFF standard strings (CFF spec, appendix A)\n")
    f.write("/// and the code points of their glyph names. " + header_note + "\n")
    f.write("enum FontEncodings {\n")
    for title, name, values in (("StandardEncoding", "standard", standard), ("MacRomanEncoding", "macRoman", mac), ("WinAnsiEncoding", "winAnsi", winansi)):
        f.write(f"    /// {title}: a glyph name per code.\n")
        f.write(f"    static let {name}: [String] = [\n{swift_list(values)}\n    ]\n\n")
    f.write("    /// The 391 standard strings of CFF; a SID below 391 names one of them.\n")
    f.write(f"    static let cffStrings: [String] = [\n{swift_list(strings)}\n    ]\n\n")
    f.write("    /// The 258 standard Macintosh glyph names a TrueType `post` table of format 2 counts from.\n")
    f.write(f"    static let macGlyphs: [String] = [\n{swift_list(mac_glyphs)}\n    ]\n\n")
    f.write("    /// The code point of each glyph name in the tables above (Adobe Glyph List).\n")
    f.write("    static let codePoints: [String: Int] = [\n")
    for name in used:
        f.write(f'        "{name}": 0x{name_to_uv[name]:04X},\n')
    f.write("    ]\n}\n")

print(len(used), "names;", sum(1 for n in winansi if n != ".notdef"), "WinAnsi codes")
