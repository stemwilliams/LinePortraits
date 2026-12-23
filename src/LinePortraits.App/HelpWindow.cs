using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LinePortraits.Core;

namespace LinePortraits.App;

/// <summary>Getting started, a guide to every control, and a reference for every parameter.</summary>
public sealed class HelpWindow : Window
{
    static HelpWindow? _open;
    readonly Dictionary<string, Block> _anchors = [];
    readonly FlowDocumentScrollViewer _viewer;

    /// <summary>Show the help, reusing the open window; optionally jump to one parameter.</summary>
    public static void Show(Window owner, string? property = null)
    {
        if (_open is null)
        {
            _open = new HelpWindow(owner) { Owner = owner };
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        else _open.Activate();
        if (property is not null) _open.JumpTo(property);
    }

    HelpWindow(Window owner)
    {
        Title = "Line Portraits – Help";
        Width = 760; Height = 820;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        Icon = owner.Icon;
        _viewer = new FlowDocumentScrollViewer { Document = Build(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Content = _viewer;
    }

    void JumpTo(string property)
    {
        if (!_anchors.TryGetValue(property, out var block)) return;
        // Scroll after layout so the block has a position.
        Dispatcher.BeginInvoke(() => block.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ---- Document ------------------------------------------------------------------

    FlowDocument Build()
    {
        var doc = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"), FontSize = 13, PagePadding = new Thickness(28, 20, 28, 28),
            ColumnWidth = double.PositiveInfinity, // one column
            TextAlignment = TextAlignment.Left,
        };

        doc.Blocks.Add(H1("Line Portraits"));
        doc.Blocks.Add(P("Redraws a portrait photo as one continuous line per pen, ready for a pen plotter. " +
                         "In Mono mode it draws one black line; in CMYK mode four lines (cyan, magenta, yellow, black) are plotted on top of each other. " +
                         "Minimal mode draws only the lines and deep shadows that make the likeness, in one black line."));

        // Getting started
        doc.Blocks.Add(H2("Getting started"));
        doc.Blocks.Add(Steps(
            "Open a photo: Open photo… (Ctrl+O), or drop an image file on the window. A front-facing portrait with good light works best.",
            "Wait for the first drawing. With “Redraw on every change” ticked (bottom left), it redraws half a second after every change; Redraw (Ctrl+Enter) does it by hand.",
            "Choose Mono, CMYK or Minimal at the top of the panel. The steps about advice, tone and seed messages are for Mono and CMYK.",
            "Check the face was found: the note in the Face section says so, and the Importance view (top centre) shows it (bright = important, cyan dots = protected catchlights).",
            "Read the card above the Estimate button: it says how the settings were adapted to this photo, and why. Undo puts them back.",
            "Under Paper & pen, pick your paper size, a border in cm and your pen from the lists, so the tone of the plot matches the preview; under Plotter, pick your AxiDraw.",
            "Press Estimate tone settings to let the app find Density, Darkness gamma, Light cutoff and Face budget values that match the photo's tone (a few minutes). Undo estimate goes back.",
            "Adjust the look: start with the sliders at the top (Density, Legibility, Long strokes and Background), then open a section below for more. Four settings do most for the likeness and the finish: Feature detail (eyes and mouth), Tone separation (jaw, nose and neck), Hide trips (fewer lines across pale skin) and Line variety (a lighter background). They are on by default. Hover over any setting for what it does, or click its name for its entry here. To see every style setting's effect side by side on your photo, make a Proof booklet… (in the ⋯ menu, top right).",
            "Try a few seed messages: each gives a different drawing of the same photo with the same settings.",
            "Press Simulate plot to watch the AxiDraw draw it and see how long the plot will take, and check the small thumbnail (bottom right): the likeness should still read when small.",
            "Export SVG… (Ctrl+S) for the plotter. The .json log holds the seed and every setting, so Load settings… (in the ⋯ menu) can recreate the plot exactly."));

        // Controls
        doc.Blocks.Add(H2("Controls"));
        doc.Blocks.Add(Term("Seed message", "Any text. The same photo, settings and message always give the same drawing; change it for a different one."));
        doc.Blocks.Add(Term("Mono and CMYK", "Mono: one black pen, drawn from the photo's brightness. CMYK: the photo is split into four pens; each walks its own continuous line."));
        doc.Blocks.Add(Term("Minimal", "One black line that keeps only what makes the likeness: the dark shapes of the eyes, brows, nose and mouth, creases, the hair in long strands, and the outline. Lit skin stays white paper. It is much quicker to plot than Mono, and takes a few seconds to draw. Its one setting, Detail, goes from the fewest marks to soft shading on the cheeks. It needs a face, with the face-parsing model installed, and works best on a fairly large, evenly lit one. It doesn't match the photo's tone and has no randomness, so the panel hides the tone settings and the seed message, and advice, analysis, Estimate and the booklet are for Mono and CMYK only. The background is never drawn. Export, simulation and movies work as usual."));
        doc.Blocks.Add(Term("Importance map", "In the Face section. Which areas get more care. Face landmarks finds the face, eyes, brows, nose and mouth (it needs the model files in the models folder; see Face models), and falls back to Edge density if no face is found. If the optional face-parsing model is installed, it also outlines the skin exactly and separates hair, ears, neck and clothes (the note under the menu says so), and the hair is drawn with strokes that follow the strands (see Hair flow). Edge density marks busy, detailed areas. None draws everything alike. Load greyscale PNG uses your own map: white = important."));
        doc.Blocks.Add(Term("Face models", "In the Face section, under Importance map: which model does each job, listed best first; models that aren't installed are greyed out. Auto, the default, uses the best installed. Face finder: YuNet (best) also finds turned, tilted and dimly lit faces; the Haar cascade only reliably finds straight-on, evenly lit ones. Try the other one if the note says no face was found. Face parsing: BiSeNet ResNet34 (best) is a little more accurate at hair edges, ears and the neck, and a little slower; ResNet18 is quicker; Off uses the landmarks alone, with no exact skin outline and no hair strokes. Hover over a model for details. The choice is saved with your settings, and the log records which models were used."));
        doc.Blocks.Add(Term("Advice for a photo", "When you open a photo, or switch between Mono and CMYK, the app measures it (tone of the skin and hair, shadows, darkness round the eyes, background, size of the face) and looks for rules that fit in advice\\photo-advice.json, beside the app. If you haven't changed any style settings, the advice is applied before the first drawing; settings you chose or loaded are never overwritten, only offered an Apply button. Undo goes back to the settings from before. Paper, pen and plotter are never touched. The rules come from photos that went wrong before, so they are a starting point, not a verdict. The file is read again for every photo, so new rules work straight away; set autoApply to false in it if you only want suggestions."));
        doc.Blocks.Add(Term("Photo analysis", "In the ⋯ menu. Opens a window that says what the photo is like, how much lighter or darker than the photo each part of the drawing came out, and which settings to try. Suggestions “From this drawing” are small steps: press Apply, look at the new drawing, and repeat until none are left or you like what you see. Undo takes back the last one. A closer match in tone is not always a better picture, so trust your eye over the number. Copy as text puts it all on the clipboard, handy when asking for help with a photo."));
        doc.Blocks.Add(Term("Estimate tone settings", "Draws the photo about 18 times with different tone settings, side by side on all your processor cores, and keeps the one whose drawing best matches the photo's darkness. Regions that matter for a likeness count most: pupils, eyelids, brows, mouth and face skin, then hair, clothes and background (with no face found, a 3×3 grid). The result lists the changes and, for each region, the drawing's darkness against the photo's: + too dark, − too light. The tone error is the weighted average miss, in percentage points; 0 would be a perfect match. Only Density (up to 2, beyond which darks fill in solid and plots get long), Darkness gamma, Light cutoff and Face budget are changed: style settings have no right answer to measure. A good tone match isn't a guarantee of a good drawing, so judge the result, and Undo estimate if you preferred it before. It uses the current seed message, so another seed may favour slightly different values."));
        doc.Blocks.Add(Term("Paper, Pen and Plotter lists", "Paper picks a standard size and its orientation; the width and height sliders follow (move them for a custom size). The preview shows the whole sheet, with the border as a dashed line. Pen picks a pen you can buy and sets the pen width to its typical line on smooth paper; the note under it lists its colours. The widths are approximate: soft paper and slow speeds draw wider, and gel pens thinner at speed, so measure a test plot if the tone matters. Plotter picks your AxiDraw model; a warning appears under the plot time if the drawing won't fit its travel, even turned sideways."));
        doc.Blocks.Add(Term("Save movie", "The camera button beside the speed slider, or in the ⋯ menu: saves the simulation as an MP4 to share. Choose 30, 15 or 60 seconds as the file type. It starts slowly enough to follow the pen, then speeds up, and ends on the finished drawing."));
        doc.Blocks.Add(Term("Simulate plot", "Draws the line as the AxiDraw will: pen by pen, in plotting order, at the plotter's real speed, sped up by the Speed slider (×1 is real time). The ring is the pen: filled while drawing, hollow while lifted and travelling. In CMYK it pauses at each pen change. Skip to end shows the finished drawing. Beside the button is the estimated plot time (hover over it for each pen); it follows Pen-down speed and Acceleration, and is an estimate, likely within 20–30%."));
        doc.Blocks.Add(Term("View", "Drawing, the Photo as it will be drawn (with the background faded if Background is below 1), or the Importance map laid over it."));
        doc.Blocks.Add(Term("Export and the ⋯ menu", "Export SVG writes the plot (.svg in millimetres, one Inkscape layer per pen), the log (.json) and the preview (.png). Save and Load settings keep your favourite settings; Defaults resets the look, keeping the colour mode, face models, paper, pen and plotter. A settings file or log saved before a setting was added loads with that setting at 0, so it still gives the drawing you saved; raise the setting to use it."));
        doc.Blocks.Add(Term("Proof booklet", "Draws your photo again with each style setting varied in turn: its minimum, halfway down, the current value, halfway up and its maximum, with every other setting as it is now. Choose PDF to print it (A4 landscape, a page per setting) or HTML to browse it on screen (a page with a folder of images beside it; each drawing has a settings file you can open with Load settings…). Every drawing has a close-up of the eyes and its tone error and line length; the current drawing is outlined in blue. Settings that don't apply are left out: colour settings in mono, Hair flow without the face-parsing model. The tone settings that Estimate tone settings fits aren't varied. Up to about 90 drawings, so allow a few minutes; Cancel stops it. All drawings use the current seed message, so small differences between them can be chance."));
        doc.Blocks.Add(Term("Drawing details", "The last section: for each pen, its line length, completion (how much of its darkness got inked) and how much of its line fell inside the face. A completion well below 90% means the pen hit Max path length."));

        // Parameters
        doc.Blocks.Add(H2("Settings"));
        doc.Blocks.Add(P("Each setting below lists its default and what to expect when you lower or raise it. Changes interact: if the drawing gets darker or lighter, Density brings it back."));
        foreach (var (group, about) in Parameters.Groups)
        {
            doc.Blocks.Add(H3(group));
            doc.Blocks.Add(P(about, italic: true));
            foreach (var spec in Parameters.All.Where(p => p.Group == group))
            {
                var section = new Section { Margin = new Thickness(0, 4, 0, 10) };
                var title = new Paragraph { Margin = new Thickness(0, 0, 0, 2) };
                title.Inlines.Add(new Run(spec.Label) { FontWeight = FontWeights.SemiBold, FontSize = 14 });
                title.Inlines.Add(new Run($"   default {Fmt(spec, spec.Default)}, range {Fmt(spec, spec.Min)}–{Fmt(spec, spec.Max)}") { Foreground = Brushes.Gray, FontSize = 12 });
                section.Blocks.Add(title);
                section.Blocks.Add(P(spec.What, margin: 2));
                section.Blocks.Add(EffectLine("Lower", spec.Lower));
                section.Blocks.Add(EffectLine("Higher", spec.Higher));
                _anchors[spec.Property] = section;
                doc.Blocks.Add(section);
            }
        }

        // Troubleshooting
        doc.Blocks.Add(H2("If the drawing…"));
        doc.Blocks.Add(Term("is too dark or too light overall", "Try Estimate tone settings. By hand: Density first; Darkness gamma and Light cutoff change the balance between shadows and mid-tones."));
        doc.Blocks.Add(Term("doesn't look like the person", "Raise Feature detail, Legibility and Edge following; check the Importance overlay shows the face. Try a few seeds."));
        doc.Blocks.Add(Term("has a flat, even grey face", "Raise Tone separation, so the jaw, nose, cheeks and neck part from each other."));
        doc.Blocks.Add(Term("has pale skin that turns white or loses its colour", "Lower Tone separation or Light cutoff."));
        doc.Blocks.Add(Term("has stray lines across the forehead or cheeks", "Raise Hide trips. A few always remain, because each pen draws one continuous line; another seed message moves them."));
        doc.Blocks.Add(Term("has a background or clothes that compete with the face", "Raise Line variety, or lower Background."));
        doc.Blocks.Add(Term("has heavy, solid eyes or nostrils", "Lower Feature detail first, most of all when the photo is already dark there. If ink spreads beyond them into blobs, raise Containment or lower Attraction."));
        doc.Blocks.Add(Term("is too loopy or curly", "Lower Momentum or Turn noise; raise Light damping."));
        doc.Blocks.Add(Term("is too scratchy or busy", "Lower Turn noise; raise Base step or Coverage radius."));
        doc.Blocks.Add(Term("has dull, dead eyes", "Raise Catchlight size, and check the Importance overlay shows cyan dots in the eyes."));
        doc.Blocks.Add(Term("has black eyes or lips, or fair hair that comes out dark, in CMYK", "Raise Colour strength. Lower Feature detail for lighter eye make-up, and check Density: at 2 everything goes on twice."));
        doc.Blocks.Add(Term("is muddy in CMYK", "Lower Black generation for more colour, or raise it for cleaner shadows."));
        doc.Blocks.Add(Term("has too little or too much in it, in Minimal", "Raise Detail for more shading and creases, or lower it for a cleaner drawing. A finer pen fits more strokes into the hair and shadows. If a line crosses a cheek, a small change of Detail usually moves it."));
        doc.Blocks.Add(Term("takes too long", "To generate: lower Working size, or raise Base step. To plot: raise Line variety, or lower Density or Background."));

        // Shortcuts
        doc.Blocks.Add(H2("Keyboard"));
        doc.Blocks.Add(Term("Ctrl+O", "Open photo"));
        doc.Blocks.Add(Term("Ctrl+Enter", "Redraw"));
        doc.Blocks.Add(Term("Ctrl+S", "Export SVG"));
        doc.Blocks.Add(Term("F1", "This help"));
        return doc;
    }

    static string Fmt(ParamSpec spec, double v) => spec.Format(v);

    static Paragraph H1(string t) => new(new Run(t)) { FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
    static Paragraph H2(string t) => new(new Run(t)) { FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) };
    static Paragraph H3(string t) => new(new Run(t)) { FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)), Margin = new Thickness(0, 12, 0, 2) };

    static Paragraph P(string t, bool italic = false, double margin = 8) =>
        new(new Run(t)) { Margin = new Thickness(0, 0, 0, margin), FontStyle = italic ? FontStyles.Italic : FontStyles.Normal, Foreground = italic ? Brushes.DimGray : Brushes.Black };

    static Paragraph Term(string term, string text)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 6) };
        p.Inlines.Add(new Run(term + ": ") { FontWeight = FontWeights.SemiBold });
        p.Inlines.Add(new Run(text));
        return p;
    }

    static Paragraph EffectLine(string which, string text)
    {
        var p = new Paragraph { Margin = new Thickness(14, 0, 0, 1) };
        p.Inlines.Add(new Run(which == "Lower" ? "▼ Lower: " : "▲ Higher: ") { Foreground = Brushes.SteelBlue, FontWeight = FontWeights.SemiBold });
        p.Inlines.Add(new Run(text));
        return p;
    }

    static List Steps(params string[] items)
    {
        var list = new List { MarkerStyle = TextMarkerStyle.Decimal, Margin = new Thickness(0, 0, 0, 8) };
        foreach (var s in items) list.ListItems.Add(new ListItem(new Paragraph(new Run(s)) { Margin = new Thickness(0, 0, 0, 4) }));
        return list;
    }
}
