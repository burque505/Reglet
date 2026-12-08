using Reglet;

/// <summary>
/// Transparency on PDF pages as PNG (ADR-0053 phase 7c, third step): the sixteen blend modes, soft masks in the graphics
/// state (luminosity and alpha, backdrop colour, transfer function) and transparency groups (isolated or not, with
/// opacity, blend mode and soft mask); hostile groups and masks; with REGLET_PDFTOPPM, pages of each compared with poppler.
/// </summary>
internal static partial class RasterChecks
{
    private const string BlendStates = "/ExtGState << /M << /BM /Multiply >> /S << /BM /Screen >> /D << /BM /Difference >> /L << /BM /Luminosity >> /U << /BM [/Unknown /Darken] >> /H << /ca 0.5 >> >>";

    private const string Form = "/Type /XObject /Subtype /Form";

    private static void Transparency()
    {
        BlendModesPaint();
        SoftMasksPaint();
        GroupsPaint();
        KnockoutPaint();
        HostileTransparency();
        TransparencyMatchesPoppler();
    }

    /// <summary>A 0.5 grey drawn in each mode over 0.8 grey (204): Splash's integer formulas.</summary>
    private static void BlendModesPaint()
    {
        var page = Draw("0.8 g 0 0 100 100 re f 0.5 g q /M gs 0 0 20 100 re f Q q /S gs 20 0 20 100 re f Q q /D gs 40 0 20 100 re f Q q /U gs 60 0 20 100 re f Q q /M gs 80 50 20 50 re f Q",
            $"/Resources << {BlendStates} >>");
        Require(page.Is(10, 50, 102, 102, 102, 0) && page.Is(30, 50, 230, 230, 230, 0) && page.Is(50, 50, 76, 76, 76, 0) && page.Is(70, 50, 128, 128, 128, 0), "multiply, screen, difference and an array's first known mode");

        // Over nothing (the page is transparent there) a blend mode paints the colour itself.
        var bare = Draw("0.5 g /M gs 0 0 50 100 re f", $"/Resources << {BlendStates} >>");
        Require(bare.Is(25, 50, 128, 128, 128, 0), "a blend mode over nothing");

        // Luminosity: the backdrop's hue with the source's luminosity.
        var luminosity = Draw("1 0 0 rg 0 0 100 100 re f 0.5 g /L gs 0 0 100 100 re f", $"/Resources << {BlendStates} >>");
        Require(luminosity.Is(50, 50, 255, 74, 74, 0), "the luminosity mode");
        Require(!luminosity.Image.Warnings.Any(), "blend modes are drawn without a warning");
    }

    private static void SoftMasksPaint()
    {
        // A luminosity mask whose group paints its left half white on a black backdrop: red shows only there.
        var resources = "/Resources << /ExtGState << /G 5 0 R >> >>";
        var luminosity = Draw("/G gs 1 0 0 rg 0 0 100 100 re f", resources,
            ["<< /SMask << /S /Luminosity /G 6 0 R >> >>", Stream("1 g 0 0 50 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency /CS /DeviceRGB /I true >>")]);
        Require(luminosity.Is(25, 50, 255, 0, 0, 0) && luminosity.Is(75, 50, 255, 255, 255, 0), "a luminosity soft mask");

        // The same with a white backdrop and a transfer function that inverts it.
        var inverted = Draw("/G gs 1 0 0 rg 0 0 100 100 re f", resources,
            ["<< /SMask << /S /Luminosity /G 6 0 R /BC [1 1 1] /TR << /FunctionType 2 /Domain [0 1] /C0 [1] /C1 [0] /N 1 >> >> >>",
             Stream("0 g 0 0 50 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency /CS /DeviceRGB /I true >>")]);
        Require(inverted.Is(25, 50, 255, 0, 0, 0) && inverted.Is(75, 50, 255, 255, 255, 0), "a backdrop colour and a transfer function");

        // An alpha mask: the group's opacity (0.5) becomes the mask; outside its box the backdrop's grey (black: none).
        var alpha = Draw("/G gs 0 0 1 rg 0 0 100 100 re f", resources,
            ["<< /SMask << /S /Alpha /G 6 0 R >> >>", Stream("/H gs 0 g 0 0 100 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 50] /Group << /S /Transparency /I true >> /Resources << /ExtGState << /H << /ca 0.5 >> >> >>")]);
        Require(alpha.Is(50, 75, 127, 127, 255, 1) && alpha.Is(50, 25, 255, 255, 255, 0), "an alpha soft mask within its box");

        // /SMask /None takes the mask away again; q and Q keep it with the state.
        var cleared = Draw("q /G gs Q 1 0 0 rg 0 0 100 100 re f", resources,
            ["<< /SMask << /S /Luminosity /G 6 0 R >> >>", Stream("1 g 0 0 50 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency /CS /DeviceRGB /I true >>")]);
        Require(cleared.Is(75, 50, 255, 0, 0, 0), "a soft mask restored away by Q");
    }

    private static void GroupsPaint()
    {
        // Two overlapping black squares in a group drawn at half opacity: the overlap no darker (one alpha for the group).
        var forms = "/Resources << /XObject << /F 5 0 R >> /ExtGState << /H << /ca 0.5 >> /M << /BM /Multiply >> >> >>";
        var group = Draw("/H gs /F Do", forms, [Stream("0 g 10 10 50 50 re f 40 40 50 50 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency >>")]);
        Require(group.Is(20, 80, 127, 127, 127, 1) && group.Is(50, 50, 127, 127, 127, 1) && group.Is(95, 5, 255, 255, 255, 0), "a group's opacity applied once");
        var direct = Draw("/H gs /F Do", forms, [Stream("0 g 10 10 50 50 re f 40 40 50 50 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100]")]);
        Require(direct.Is(50, 50, 63, 63, 63, 1), "a form that is no group: each square at half opacity");

        // A non-isolated group sees what lies under it: multiply inside it darkens the page's red; an isolated one does not.
        var inner = "1 g 0 0 100 100 re f /M gs 0.5 g 20 20 60 60 re f";
        var resources = "/Resources << /ExtGState << /M << /BM /Multiply >> >> >>";
        var nonIsolated = Draw("1 0 0 rg 0 0 100 100 re f 0.5 g /F Do", forms.Replace("/ca 0.5", "/ca 1"),
            [Stream("/M gs 0.5 g 20 20 60 60 re f", $"/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency >> {resources}")]);
        Require(nonIsolated.Is(50, 50, 128, 0, 0, 1), "a non-isolated group's blend mode over the page");
        var isolated = Draw("1 0 0 rg 0 0 100 100 re f /H gs /F Do", forms,
            [Stream(inner, $"/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency /I true >> {resources}")]);
        Require(isolated.Is(50, 50, 191, 64, 64, 1), "an isolated group: its own white under the multiply, then laid on at half opacity");
    }

    /// <summary>Knockout groups: each element replaces what the group drew before it, and blends with what lies under the group.</summary>
    private static void KnockoutPaint()
    {
        // Red, then blue over it, both at half opacity: where they overlap only the blue shows, over white.
        var squares = "/H gs 1 0 0 rg 10 10 50 50 re f 0 0 1 rg 40 40 50 50 re f";
        var states = "/ExtGState << /H << /ca 0.5 >> /M << /BM /Multiply >> >>";
        var isolated = Draw("/F Do", "/Resources << /XObject << /F 5 0 R >> >>",
            [Stream(squares, $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency /I true /K true >> /Resources << {states} >>")]);
        Require(isolated.Is(50, 50, 127, 127, 255, 1) && isolated.Is(20, 80, 255, 127, 127, 1), "an isolated knockout group: the blue alone where they overlap");
        Require(!isolated.Image.Warnings.Any(), "knockout groups are drawn without a warning");
        var ordinary = Draw("/F Do", "/Resources << /XObject << /F 5 0 R >> >>",
            [Stream(squares, $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency /I true >> /Resources << {states} >>")]);
        Require(ordinary.Is(50, 50, 127, 63, 191, 1), "without knockout the red shows through the blue");

        // A transparent shape knocks out too: the blue at opacity 0 clears the red under it.
        var cleared = Draw("/F Do", "/Resources << /XObject << /F 5 0 R >> >>",
            [Stream("1 0 0 rg 10 10 50 50 re f /Z gs 0 0 1 rg 40 40 50 50 re f", $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency /I true /K true >> /Resources << /ExtGState << /Z << /ca 0 >> >> >>")]);
        Require(cleared.Is(50, 50, 255, 255, 255, 0) && cleared.Is(20, 80, 255, 0, 0, 0), "a transparent shape in a knockout group clears");

        // Non-isolated, multiply: the blue blends with the grey under the group, not with the red before it.
        var blended = Draw("0.5 g 0 0 100 100 re f /F Do", "/Resources << /XObject << /F 5 0 R >> >>",
            [Stream("/M gs 1 0 0 rg 10 10 50 50 re f 0 0 1 rg 40 40 50 50 re f", $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency /K true >> /Resources << {states} >>")]);
        Require(blended.Is(50, 50, 0, 0, 128, 1) && blended.Is(20, 80, 128, 0, 0, 1) && blended.Is(95, 5, 128, 128, 128, 1), "a non-isolated knockout group blends with its backdrop");
    }

    private static void HostileTransparency()
    {
        var group = Stream("0 g 0 0 1000 1000 re f", "/Type /XObject /Subtype /Form /BBox [0 0 1000 1000] /Group << /S /Transparency /I true >>");
        Timed(Page(string.Concat(Enumerable.Repeat("/F Do ", 100_000)), "/Resources << /XObject << /F 5 0 R >> >>", [group]), "100,000 page-sized groups");
        Timed(Page("0.5 g 0 0 100 100 re f " + string.Concat(Enumerable.Repeat("/F Do ", 100_000)), "/Resources << /XObject << /F 5 0 R >> >>", [group.Replace("/I true", "/K true")]), "100,000 page-sized knockout groups");
        Timed(Page(string.Concat(Enumerable.Repeat("/G gs ", 100_000)) + "0 0 100 100 re f", "/Resources << /ExtGState << /G 5 0 R >> >>",
            ["<< /SMask << /S /Luminosity /G 6 0 R >> >>", Stream("1 g 0 0 50 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 1000 1000] /Group << /S /Transparency /I true >>")]), "a soft mask set 100,000 times");
        Timed(Page(string.Concat(Enumerable.Repeat("/G gs ", 100_000)) + "0 0 100 100 re f", "/Resources << /ExtGState << /G 5 0 R >> >>",
            ["<< /SMask << /S /Luminosity /G 6 0 R >> >>", Stream("1 g 0 0 50 100 re f", "/Type /XObject /Subtype /Form /BBox [0 0 1000 1000] /Group << /S /Transparency >>")]), "a non-isolated soft mask set 100,000 times");

        // A mask whose group sets masks ten times each, sixteen deep; groups nested sixteen deep.
        Timed(Page("/G gs 0 0 100 100 re f", "/Resources << /ExtGState << /G 5 0 R >> >>",
            ["<< /SMask << /S /Alpha /G 6 0 R >> >>", Stream(string.Concat(Enumerable.Repeat("/G gs 0 0 10 10 re f ", 10)), "/Type /XObject /Subtype /Form /BBox [0 0 1000 1000] /Group << /S /Transparency >> /Resources << /ExtGState << /G 5 0 R >> >>")]), "a soft mask drawn within itself");
        Timed(Page("/F Do", "/Resources << /XObject << /F 5 0 R >> >>",
            [Stream("/F Do /F Do 0 0 10 10 re f", "/Type /XObject /Subtype /Form /BBox [0 0 1000 1000] /Group << /S /Transparency /I true >> /Resources << /XObject << /F 5 0 R >> >>")]), "groups nested within themselves");

        // Damaged soft masks and groups draw what they can: no group stream, a group without a box, a box of NaN size.
        foreach (var mask in new[] { "<< /SMask << /S /Luminosity /G 99 0 R >> >>", "<< /SMask 7 >>", "<< /SMask << /S /Alpha /G 6 0 R >> >>" })
        {
            var page = Draw("/G gs 1 0 0 rg 0 0 100 100 re f", "/Resources << /ExtGState << /G 5 0 R >> >>", [mask, Stream("0 g 0 0 10 10 re f", "/Type /XObject /Subtype /Form /Group << /S /Transparency >>")]);
            Require(page.Is(50, 50, 255, 0, 0, 0), $"a damaged soft mask is not applied: {mask}");
        }

        // Seventy masks that hide everything, then one that shows everything: masks are not held against the page's memory.
        var many = Draw(string.Concat(Enumerable.Repeat("/G gs ", 70)) + "/Z gs 1 0 0 rg 0 0 100 100 re f", "/Resources << /ExtGState << /G 5 0 R /Z 7 0 R >> >>",
            ["<< /SMask << /S /Alpha /G 6 0 R >> >>", Stream("", $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency >>"),
             "<< /SMask << /S /Alpha /G 8 0 R >> >>", Stream("0 g 0 0 100 100 re f", $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency >>")]);
        Require(many.Is(50, 50, 255, 0, 0, 0), "the last of 71 soft masks applies");

        // A long /BM array costs its names; a mask drawn under many matrices is kept 16 times at most.
        Timed(Page(string.Concat(Enumerable.Repeat("/B gs ", 100_000)), "/Resources << /ExtGState << /B << /BM [" + string.Concat(Enumerable.Repeat("/X ", 200_000)) + "] >> >> >>"), "a blend mode array of 200,000 names");
        Timed(Page(string.Concat(Enumerable.Repeat("1 0 0 1 0.001 0 cm /G gs ", 2000)) + string.Concat(Enumerable.Repeat("/G gs ", 300_000)), "/Resources << /ExtGState << /G 5 0 R >> >>",
            ["<< /SMask << /S /Luminosity /G 6 0 R >> >>", Stream("1 g 0 0 5 5 re f", $"{Form} /BBox [0 0 10 10] /Group << /S /Transparency /I true >>")]), "a soft mask under 2,000 matrices, then set 300,000 times");

        var huge = Draw("/H gs /F Do", "/Resources << /XObject << /F 5 0 R >> /ExtGState << /H << /ca 0.5 >> >> >>",
            [Stream("0 g 0 0 100 100 re f", "/Type /XObject /Subtype /Form /BBox [-1000000000000 -1000000000000 1000000000000 1000000000000] /Group << /S /Transparency >>")]);
        Require(huge.Is(50, 50, 127, 127, 127, 1), "a group with a huge box");
    }

    /// <summary>With REGLET_PDFTOPPM set: every blend mode, soft masks and groups close to what poppler draws.</summary>
    private static void TransparencyMatchesPoppler()
    {
        var pdftoppm = Environment.GetEnvironmentVariable("REGLET_PDFTOPPM");
        if (string.IsNullOrEmpty(pdftoppm))
        {
            return;
        }

        // Each mode in a cell: over an opaque colour, a half-transparent one and nothing; opaque and at 0.7.
        var modes = new[] { "Normal", "Multiply", "Screen", "Overlay", "Darken", "Lighten", "ColorDodge", "ColorBurn", "HardLight", "SoftLight", "Difference", "Exclusion", "Hue", "Saturation", "Color", "Luminosity" };
        var cells = string.Concat(modes.Select((mode, index) =>
            $"q 1 0 0 1 {index % 4 * 50} {index / 4 * 50} cm 0.9 0.3 0.1 rg 0 0 25 40 re f q /H gs 0.2 0.5 0.8 rg 25 0 25 40 re f Q " +
            $"q /B{index} gs 0.4 0.7 0.3 rg 5 5 40 25 re f /A gs 0.8 0.2 0.9 rg 10 20 30 25 re f Q Q "));
        var states = string.Concat(modes.Select((mode, index) => $"/B{index} << /BM /{mode} >> ")) + "/H << /ca 0.5 >> /A << /ca 0.7 >>";
        var gradient = "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 200 0] /Function << /FunctionType 2 /Domain [0 1] /C0 [0 0 0] /C1 [1 1 1] /N 1 >> /Extend [true true] >>";
        var pages = new (string Name, string Content, string Resources, string[] Objects)[]
        {
            ("blends", cells, $"/ExtGState << {states} >>", []),
            ("softmasks", "q /L gs 1 0 0 rg 0 100 200 100 re f Q q /A gs 0 0 1 rg 0 0 100 100 re f Q q /T gs 0 0.6 0 rg 100 0 100 100 re f Q",
                "/ExtGState << /L 5 0 R /A 7 0 R /T 9 0 R >>",
                ["<< /SMask << /S /Luminosity /G 6 0 R >> >>",
                 Stream("/S sh", $"/Type /XObject /Subtype /Form /BBox [0 100 200 200] /Group << /S /Transparency /CS /DeviceRGB /I true >> /Resources << /Shading << /S {gradient} >> >>"),
                 "<< /SMask << /S /Alpha /G 8 0 R >> >>",
                 Stream("q /H gs 0 g 10 10 60 60 re f Q 0 g 40 40 50 50 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency /I true >> /Resources << /ExtGState << /H << /ca 0.4 >> >> >>"),
                 "<< /SMask << /S /Luminosity /G 10 0 R /BC [0.7] /TR << /FunctionType 2 /Domain [0 1] /C0 [1] /C1 [0] /N 1 >> >> >>",
                 Stream("0.2 g 120 20 40 40 re f", "/Type /XObject /Subtype /Form /BBox [110 10 190 90] /Group << /S /Transparency /CS /DeviceGray /I true >>")]),
            ("groups", "0.9 0.6 0.1 rg 0 0 200 200 re f q /H gs /I Do Q q /M gs 1 0 0 1 100 0 cm /N Do Q q /H gs 1 0 0 1 0 100 cm /N Do Q q /K gs 1 0 0 1 100 100 cm /I Do Q",
                "/XObject << /I 5 0 R /N 6 0 R >> /ExtGState << /H << /ca 0.5 >> /M << /BM /Multiply >> /K << /SMask << /S /Luminosity /G 7 0 R >> /BM /Screen >> >>",
                [Stream("0.1 0.2 0.8 rg 10 10 50 50 re f /S gs 0.9 0.9 0.2 rg 30 30 60 50 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency /I true >> /Resources << /ExtGState << /S << /BM /Screen /ca 0.8 >> >> >>"),
                 Stream("0.3 0.8 0.4 rg 10 10 50 70 re f /D gs 0.8 0.1 0.6 rg 30 20 60 60 re f", "/Type /XObject /Subtype /Form /BBox [0 0 100 100] /Group << /S /Transparency >> /Resources << /ExtGState << /D << /BM /Difference >> >> >>"),
                 Stream("/S sh", $"/Type /XObject /Subtype /Form /BBox [0 0 200 200] /Group << /S /Transparency /CS /DeviceRGB /I true >> /Resources << /Shading << /S {gradient} >> >>")]),

            // Found by the audit: groups and masks within smaller groups and tiles, masks over inherited patterns, a group's line settings.
            ("nested", "0.9 0.6 0.1 rg 0 0 200 200 re f q /H gs /F Do Q /M gs /L Do",
                "/XObject << /F 5 0 R /L 7 0 R >> /ExtGState << /H << /ca 0.5 >> /M << /BM /Multiply >> >>",
                [Stream("0 g 20 20 30 30 re f /N Do", $"{Form} /BBox [20 20 60 60] /Group << /S /Transparency /I true >> /Resources << /XObject << /N 6 0 R >> >>"),
                 Stream("/M gs 0.2 0.4 0.9 rg 0 0 200 200 re f", $"{Form} /BBox [0 0 200 200] /Group << /S /Transparency >> /Resources << /ExtGState << /M << /BM /Multiply >> >> >>"),
                 Stream("0 1 0 rg 100 100 50 50 re f /N Do", $"{Form} /BBox [100 100 150 150] /Group << /S /Transparency >> /Resources << /XObject << /N 8 0 R >> >>"),
                 Stream("/M gs 0.2 0.4 0.9 rg 0 0 120 120 re f", $"{Form} /BBox [0 0 120 120] /Group << /S /Transparency >> /Resources << /ExtGState << /M << /BM /Multiply >> >> >>")]),
            ("maskingroup", "0.9 0.6 0.1 rg 0 0 200 200 re f /H gs /F Do", "/XObject << /F 5 0 R >> /ExtGState << /H << /ca 0.5 >> >>",
                [Stream("/G gs 0 0 1 rg 0 0 200 200 re f", $"{Form} /BBox [50 50 100 100] /Group << /S /Transparency /I true >> /Resources << /ExtGState << /G 6 0 R >> >>"),
                 "<< /SMask << /S /Luminosity /G 7 0 R >> >>",
                 Stream("1 g 0 0 100 200 re f", $"{Form} /BBox [0 0 200 200] /Group << /S /Transparency >>")]),
            ("tilegroup", "/Pattern cs /P scn 0 0 200 200 re f", "/Pattern << /P 5 0 R >>",
                [Stream("/F Do", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 40 40] /XStep 40 /YStep 40 /Resources << /XObject << /F 6 0 R >> >>"),
                 Stream("/G gs 1 0 0 rg 0 0 40 40 re f /N Do", $"{Form} /BBox [0 0 30 30] /Group << /S /Transparency /I true >> /Resources << /ExtGState << /G 7 0 R >> /XObject << /N 9 0 R >> >>"),
                 "<< /SMask << /S /Luminosity /G 8 0 R >> /BM /Multiply >>",
                 Stream("1 g 0 0 20 40 re f", $"{Form} /BBox [0 0 40 40] /Group << /S /Transparency >>"),
                 Stream("/G gs 0 0 1 rg 0 0 40 40 re f", $"{Form} /BBox [0 0 40 40] /Group << /S /Transparency >> /Resources << /ExtGState << /G 7 0 R >> >>")]),
            ("inherited", "q /Pattern cs /W scn /G gs 1 0 0 rg 0 0 200 100 re f Q q /Pattern cs /K scn /G gs 0 0 1 rg 0 100 200 100 re f Q 20 w [4 4] 0 d /H gs /F Do",
                "/ExtGState << /G 5 0 R /H << /ca 0.5 >> >> /Pattern << /W 7 0 R /K 8 0 R >> /XObject << /F 9 0 R >>",
                ["<< /SMask << /S /Luminosity /G 6 0 R >> >>", Stream("0 0 200 200 re f", $"{Form} /BBox [0 0 200 200] /Group << /S /Transparency /CS /DeviceRGB /I true >>"),
                 Stream("1 g 0 0 10 10 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << >>"),
                 Stream("0 g 0 0 10 10 re f", "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << >>"),
                 Stream("0 G 0 0 m 200 200 l S", $"{Form} /BBox [0 0 200 200] /Group << /S /Transparency >>")]),

            // Knockout: isolated and not, with opacity, blend modes, a round edge, a nested group and a soft mask's group. poppler
            // knocks out only on its general pipe: a plain fill in an isolated group takes its fast way and is laid over as in an
            // ordinary group. So the isolated groups here blend (Multiply, which knockout reduces to Normal), and plain fills
            // in isolated knockout groups are checked by KnockoutPaint against the specification.
            ("knockout", "0.9 0.6 0.1 rg 0 0 200 200 re f /I Do q 1 0 0 1 100 0 cm /N Do Q q /H gs 1 0 0 1 0 100 cm /N Do Q q /G gs 0 0 1 rg 100 100 100 100 re f Q",
                "/XObject << /I 5 0 R /N 6 0 R >> /ExtGState << /H << /ca 0.5 >> /G 8 0 R >>",
                [Stream("/H gs 1 0 0 rg 10 10 50 50 re f 0 0 1 rg 40 40 50 50 re f 0 g 50 50 m 90 50 l 90 90 70 90 50 50 c f", $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency /I true /K true >> /Resources << /ExtGState << /H << /ca 0.5 /BM /Multiply >> >> >>"),
                 Stream("/M gs 0.1 0.8 0.3 rg 10 10 60 60 re f /S gs 0.8 0.1 0.6 rg 30 30 60 60 re f /T Do", $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency /K true >> /Resources << /ExtGState << /M << /BM /Multiply >> /S << /BM /Screen /ca 0.7 >> >> /XObject << /T 7 0 R >> >>"),
                 Stream("0.2 0.3 0.9 rg 50 5 40 30 re f", $"{Form} /BBox [0 0 100 100] /Group << /S /Transparency >> /Resources << >>"),
                 "<< /SMask << /S /Alpha /G 9 0 R >> >>",
                 Stream("/H gs 0 g 110 110 60 60 re f 140 140 50 50 re f", $"{Form} /BBox [100 100 200 200] /Group << /S /Transparency /I true /K true >> /Resources << /ExtGState << /H << /ca 0.5 /BM /Multiply >> >> >>")]),
        };

        foreach (var (name, content, resources, objects) in pages)
        {
            var all = new List<string>
            {
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << {resources} >> >>",
                Stream(content),
            };
            all.AddRange(objects);
            var directory = Directory.CreateTempSubdirectory("reglet-transparency");
            var file = Path.Combine(directory.FullName, name + ".pdf");
            File.WriteAllBytes(file, Pdf([.. all]));
            var ours = PdfRasterizer.RenderPage(new MemoryStream(File.ReadAllBytes(file)), 1, new PdfRasterOptions { Resolution = 72 });
            var mean = AgainstPoppler(pdftoppm, file, 1, ours, 72);
            Console.WriteLine($"Raster: {name} against poppler, mean difference {mean:0.000} ({string.Join(" | ", ours.Warnings.Select(warning => warning.Message))}).");
            // In the tile, the mask's edge at a pixel boundary switches red to white: poppler's group edge without stroke
            // adjustment (an eighth of a pixel further) shows as one column a tile.
            Require(mean < (name == "tilegroup" ? 4.5 : 1.5), $"{name} close to poppler (mean {mean:0.000})");
            directory.Delete(recursive: true);
        }
    }
}
