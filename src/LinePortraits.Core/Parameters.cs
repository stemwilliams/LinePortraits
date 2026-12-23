namespace LinePortraits.Core;

/// <summary>One adjustable setting: its slider range and its help text.</summary>
/// <param name="What">What the setting is, in one or two sentences.</param>
/// <param name="Lower">What you see when you lower it.</param>
/// <param name="Higher">What you see when you raise it.</param>
public sealed record ParamSpec(string Group, string Property, string Label, double Min, double Max,
    string What, string Lower, string Higher, bool IsInt = false, double Unit = 1, int Decimals = -1, bool Redraws = true)
{
    // Unit: displayed value per stored value (0.1 shows a margin stored in mm as cm).
    // Redraws: false for settings that don't change the drawing (plotter speed), so changing them doesn't regenerate.
    public System.Reflection.PropertyInfo Prop { get; } = typeof(WalkerSettings).GetProperty(Property)!;
    public double Default => Get(new WalkerSettings());
    public double Get(WalkerSettings s) => Convert.ToDouble(Prop.GetValue(s), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A stored value as shown to the user, in display units.</summary>
    public string Format(double stored)
    {
        int dp = Decimals >= 0 ? Decimals : IsInt ? 0 : 2;
        return (stored * Unit).ToString("F" + dp, System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// The parameter list: drives the generated sliders, their tooltips and the Help window,
/// so the help can't drift away from the controls.
/// </summary>
public static class Parameters
{
    public static readonly (string Group, string About)[] Groups =
    [
        ("Minimal", "Minimal mode only. It keeps the lines and deep shadows that carry the likeness and leaves lit skin as bare paper. Of the other settings, only the face models, the paper and pen and the plotter apply to it."),
        ("Walk", "How the line moves: step length, turning and steering. These set the character of the scribble."),
        ("Tone", "How much ink goes where. These set how dark the drawing is and how closely it follows the photo's tones."),
        ("Face", "How the face is treated differently from the rest. They need an importance map (Face landmarks or Edge density)."),
        ("Colour", "CMYK mode only: how the photo's colour is split between the four pens."),
        ("Paper & pen", "The physical plot. Set these to match your paper and pen: the tone model uses them to decide how many passes the line needs."),
        ("Plotter", "Your AxiDraw: its size, and how fast it draws. These don't change the drawing, only the plot time estimate and the plot simulation."),
    ];

    public static readonly ParamSpec[] All =
    [
        // ---- Minimal
        new("Minimal", nameof(WalkerSettings.MinimalDetail), "Detail", 0, 1,
            "How much of the photo is kept, from the fewest marks to soft shading as well.",
            "Eyes, mouth, hair and outline, with the skin left white. Quicker to plot.",
            "Fuller lips and hair, creases, and light strokes that model the cheeks and jaw. Can look busier."),

        // ---- Walk
        new("Walk", nameof(WalkerSettings.BaseStep), "Base step", 0.5, 5,
            "Length of each step of the line, in working pixels. Dark areas shorten it, light areas lengthen it.",
            "A finer, more detailed and wigglier line. Slower to generate and more points to plot.",
            "A coarser, more open line with angular corners in tight curves. Faster."),
        new("Walk", nameof(WalkerSettings.LightStepMultiplier), "Light-area stride", 1, 8,
            "How much longer the steps get in light areas than in dark ones.",
            "Light areas get the same short, busy steps as the shadows: more even texture, more ink in the highlights.",
            "Long sweeping runs across the highlights: crisper contrast, but can look streaky."),
        new("Walk", nameof(WalkerSettings.TurnNoise), "Turn noise", 0, 1,
            "How much the line turns at random in dark areas.",
            "Smoother, flowing curves; shadows are built from long strokes.",
            "A tighter, more nervous scribble; shadows look busier and darker locally."),
        new("Walk", nameof(WalkerSettings.Momentum), "Momentum", 0, 0.98,
            "How long a turn keeps going once it starts.",
            "Jittery, zig-zag line.",
            "Round loops and spirals (a lap limit still stops the line circling the same ring)."),
        new("Walk", nameof(WalkerSettings.LightDamping), "Light damping", 0, 0.95,
            "How quickly the turning dies away in light areas.",
            "The line keeps curling in light areas, so highlights get loops too.",
            "Straight, calm sweeps through the highlights between dark areas."),
        new("Walk", nameof(WalkerSettings.Attraction), "Attraction", 0, 1.5,
            "Pull towards nearby darkness that still needs ink.",
            "The line wanders more freely; dark shapes have softer, less faithful edges.",
            "The line hugs dark areas and fills them more cleanly, but can orbit them."),
        new("Walk", nameof(WalkerSettings.Containment), "Containment", 0, 1,
            "How firmly the line turns back at the edge of a dark area instead of looping out over the lighter skin around it.",
            "Loops swing out of dark features: pupils and nostrils spread into blobs, and thin lighter strips such as eyelids fill in.",
            "Dark shapes stay tight and light strips stay light, with hairpin turns at the edges; can look angular."),
        new("Walk", nameof(WalkerSettings.FormFlow), "Form flow", 0, 1,
            "Outside the hair, how strongly the line follows the form of the face and body (along the cheek, round the nose, down the neck) in long, overlapping strokes, instead of round loops. Small dark features (pupils, nostrils) keep their tight loops. Shows most with a fine pen (0.1–0.2 mm) and a larger working size.",
            "Round loops everywhere: a scribbled texture that ignores the form.",
            "Long strokes that wrap round the face, like a hatched drawing; the shape of cheeks and smile lines shows more."),
        new("Walk", nameof(WalkerSettings.LineVariety), "Line variety", 0, 1,
            "How different the line is in the face and outside it. Clothes and background are drawn in long, open strokes set further apart, and the face in smaller, closer work, so the face stands out. Needs a face to be found.",
            "The same kind of line everywhere; at 0 clothes and background are worked as closely as the face.",
            "A lighter, airier background and a quicker plot. Near 1 clothes and background come out paler than the photo."),
        new("Walk", nameof(WalkerSettings.HideTrips), "Hide trips", 0, 1,
            "How far the pen goes out of its way to stay under existing shading when it moves from one area to another. It finishes everything it can reach under cover first, goes along earlier lines where it can, and leaves out scraps that aren't worth a trip across bare paper.",
            "More direct trips, with more lines straight across the forehead and cheeks; at 0 the pen heads straight for its next area.",
            "Cleaner pale skin. A few crossings always remain, because each pen draws one continuous line."),
        new("Walk", nameof(WalkerSettings.LongStrokes), "Long strokes", 0, 1,
            "How far Form flow favours long, unbroken strokes: the line holds to the form more firmly, turns aside less for nearby darkness, and carries on the way it is going when it needs a new area. Has no effect when Form flow is 0.",
            "Shorter strokes with more curls and turns: a livelier, more scribbled texture.",
            "Long, sweeping strokes that flow across the face and clothes. Near 1, strokes gather along folds and creases, which exaggerates them and can cost some likeness."),

        // ---- Tone
        new("Tone", nameof(WalkerSettings.BackgroundKeep), "Background", 0, 1,
            "How much of the photo's background is drawn. Needs the portrait-matting model (see models\\README.md), which separates the person, hair and clothes included, from everything behind them. 1 = the background as in the photo; 0 = removed, leaving white paper around the person.",
            "Less background: at 0 the line stays on the person, and the plot is shorter. Soft edges such as wispy hair fade out rather than being cut.",
            "More background, as in the photo: a busy or dark backdrop takes ink and plot time."),
        new("Tone", nameof(WalkerSettings.DarknessGamma), "Darkness gamma", 0.5, 3,
            "Shapes the photo's tones before drawing. 1 = as photographed.",
            "Mid-tones get more ink: a flatter, darker, softer drawing.",
            "Ink is concentrated in the shadows: more contrast, lighter mid-tones."),
        new("Tone", nameof(WalkerSettings.LightCutoff), "Light cutoff", 0, 0.7,
            "Tones lighter than this are left as bare paper.",
            "Pale skin gets some line too: softer shading, darker overall.",
            "More white paper and a more graphic look; subtle shading is lost."),
        new("Tone", nameof(WalkerSettings.Density), "Density", 0.3, 3,
            "Overall darkness. At 1 the plotted tone matches the photo for the pen width and paper size set below.",
            "Lighter drawing, shorter line, quicker plot.",
            "Darker drawing, longer line, longer plot."),
        new("Tone", nameof(WalkerSettings.PenRadius), "Coverage radius", 0.7, 5,
            "How wide a band of darkness each pass of the line uses up, in working pixels.",
            "Lines pack closer together: denser, darker and more detailed, with a longer path.",
            "Lines are spaced further apart: a more open, lighter drawing."),
        new("Tone", nameof(WalkerSettings.PathLength), "Max path length", 50, 2000,
            "Safety cap on each pen's line, in multiples of the image's long side. It only matters if a pen hits it (completion in the stats stays low).",
            "Pens may stop before the drawing is finished: lighter, patchy result.",
            "Lets pens finish; only slower if they were hitting the cap.", true),
        new("Tone", nameof(WalkerSettings.ToneSeparation), "Tone separation", 0, 1,
            "Pulls apart neighbouring areas of the person that have nearly the same tone, such as jaw and neck, nose and cheek, or forehead and hair. Works mostly on the middle tones; the background is left alone.",
            "Truer to the photo's own tones, but similar areas can merge into one even grey; at 0 the tones are left as they are.",
            "Clearer shapes and stronger modelling, like harder light on the face. Near 1 light skin can lose its shading and colour."),
        new("Tone", nameof(WalkerSettings.CompletionThreshold), "Stop at remaining", 0.01, 0.3,
            "Each pen stops when this fraction of its darkness is still un-inked.",
            "Pens chase the last scraps: slightly darker, but more travel lines across the page.",
            "Pens stop sooner: lighter and cleaner, but some areas stay under-drawn."),

        // ---- Face
        new("Face", nameof(WalkerSettings.ImportanceStrength), "Legibility", 0, 1,
            "How differently important areas (the face, eyes, mouth) are drawn: shorter steps, calmer turns, edge following and extra passes on dark features.",
            "Everything is drawn alike: a pure scribble that can lose the likeness.",
            "A crisper, more recognisable face, with denser detail at the eyes and mouth."),
        new("Face", nameof(WalkerSettings.FaceBudget), "Face budget", 0.1, 0.9,
            "Target share of the line spent inside the face. Each pen's share is capped by how much of its darkness is in the face.",
            "More of the line goes to hair, clothes and background.",
            "More of the line goes to the face."),
        new("Face", nameof(WalkerSettings.FeatureDetail), "Feature detail", 0, 1,
            "How clearly the eyes, nostrils and mouth are picked out. The contrast around them is raised before drawing, and the drawing ends by going over the dark lines the photo has there (lids, lip line, nostrils), still as part of the one continuous line. Needs a face to be found.",
            "Softer features that blend into the shading; at 0 they are drawn like the rest of the face.",
            "Firm, dark lids and lip line and whiter teeth: easier to recognise from across a room. Near 1 they can look drawn on."),
        new("Face", nameof(WalkerSettings.EdgeFollow), "Edge following", 0, 1,
            "Tendency to run along edges (eyelids, lips, nose) in important areas.",
            "The line crosses features at random: softer, more painterly features.",
            "Features are traced: crisper eyes and mouth, but they can look outlined."),
        new("Face", nameof(WalkerSettings.CatchlightMm), "Catchlight size (mm)", 0, 3,
            "Minimum size of the white spot kept at each eye highlight; the line steers around it. 0 = the size detected in the photo.",
            "Smaller highlights; at 0 a tiny catchlight may vanish in the line.",
            "Bigger white spots: livelier, glassier eyes; too big looks odd."),

        new("Face", nameof(WalkerSettings.HairFlow), "Hair flow", 0, 1,
            "In hair, how strongly the line runs along the strands instead of scribbling. Needs the face-parsing model, which finds the hair.",
            "Hair is drawn like everything else: dense loops and curls.",
            "Long, calm strokes that follow the way the hair lies; at the top end, hair can look combed."),

        // ---- Colour
        new("Colour", nameof(WalkerSettings.BlackGeneration), "Black generation", 0, 1,
            "How much of the grey in each colour is drawn with the black pen instead of cyan, magenta and yellow together.",
            "Shadows are built from C, M and Y: warmer and more colourful, less black line.",
            "The black pen does more of the dark work: neutral, punchier shadows, less colour."),
        new("Colour", nameof(WalkerSettings.ColourStrength), "Colour strength", 0, 1,
            "How far muted colours are brought out instead of being drawn in black: blue or green eyes, lips and fair hair most, skin a little. Eyes are drawn as blue, green or brown, whichever the photo is nearest. Greys and near-blacks stay as they are.",
            "Colours as the photo records them, so soft ones turn grey or black; at 0 they are left alone.",
            "Brighter eyes and lips, more golden hair and less black line. Near 1 it can look like heavy make-up."),
        new("Colour", nameof(WalkerSettings.LayerVariation), "Layer variation", 0, 0.5,
            "How differently each of the four pens walks (step, turn noise, momentum, attraction).",
            "The four pens move alike, so their lines look similar.",
            "Each pen has its own character, so the colours look more varied."),

        // ---- Paper & pen
        new("Paper & pen", nameof(WalkerSettings.PenWidthMm), "Pen width (mm)", 0.1, 1.5,
            "Width of the line your pen actually draws on your paper. Drives the preview and the tone model. Pick your pen from the list above the sliders, or measure a test line: the same pen draws wider on soft or absorbent paper and at low speed.",
            "A finer pen: more passes and a longer plot for the same tone.",
            "A bolder pen: fewer passes, a more open, graphic line."),
        new("Paper & pen", nameof(WalkerSettings.PaperWidthMm), "Paper width (mm)", 100, 900,
            "Paper width. Pick a standard size from the list above the sliders. A4 = 210, A3 = 297.",
            "A smaller drawing: each pen line covers more of it, so fewer passes.",
            "A larger drawing: more passes and a longer plot.", true),
        new("Paper & pen", nameof(WalkerSettings.PaperHeightMm), "Paper height (mm)", 100, 900,
            "Paper height. A4 = 297, A3 = 420.",
            "A smaller drawing: fewer passes.",
            "A larger drawing: more passes and a longer plot.", true),
        new("Paper & pen", nameof(WalkerSettings.MarginMm), "Border (cm)", 0, 60,
            "Blank border between the edge of the paper and the drawing, on the tighter side (the drawing keeps the photo's shape, so the other side gets more). Leave room for tape or clips holding the paper down.",
            "The drawing fills more of the sheet.",
            "A wider white border and a smaller drawing.", true, Unit: 0.1, Decimals: 1),
        new("Paper & pen", nameof(WalkerSettings.WorkingSize), "Working size (px)", 300, 1600,
            "Long side of the image the line is simulated on. Steps and coverage radius are measured in these pixels.",
            "Faster to generate, but coarser: fewer, larger loops relative to the face.",
            "Finer detail and smaller loops relative to the face (sharper eyes), but slower.", true),

        // ---- Plotter (doesn't change the drawing, only the plot time and the simulation)
        new("Plotter", nameof(WalkerSettings.PenDownSpeed), "Pen-down speed (%)", 5, 100,
            "Drawing speed as a percentage of the AxiDraw's top speed (about 220 mm/s); the same number as “Pen-down speed” in the AxiDraw software, where 25 is the default. Only changes the plot time estimate and the simulation: set the same value in the AxiDraw software.",
            "Slower, more even lines; felt and fibre tips lay down more ink. Longer plot.",
            "Faster plot, but lines can skip or thin out, especially with gel and ballpoint pens.", true, Redraws: false),
        new("Plotter", nameof(WalkerSettings.PlotAcceleration), "Acceleration (%)", 10, 100,
            "How hard the AxiDraw speeds up and slows down, as in its software (default 75). A scribble is all curves, so the plotter spends most of its time slowing for them: this matters about as much as the speed.",
            "Gentler, smoother motion; a longer plot.",
            "Quicker through the curves; the machine may shake on a light table.", true, Redraws: false),
    ];
}
