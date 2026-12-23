using System.Text.Json;
using System.Text.Json.Serialization;

namespace LinePortraits.Core;

/// <summary>Mono and CMYK match the photo's tone (the walker); Minimal draws only its lines and deep shadows.</summary>
public enum ColourMode { Mono, Cmyk, Minimal }

/// <summary>
/// Every knob the walker exposes. Distances are in working-resolution pixels unless noted.
/// Log these (plus the seed text) for every plot so good results are reproducible.
/// </summary>
public sealed class WalkerSettings
{
    // ---- Core walk -------------------------------------------------------------
    /// <summary>Base step length in px. Dark areas shorten it, light areas lengthen it.</summary>
    public double BaseStep { get; set; } = 1.6;
    /// <summary>How much longer steps get in light areas (sweeping runs).</summary>
    public double LightStepMultiplier { get; set; } = 3.5;
    /// <summary>Standard deviation of the per-step turn impulse (radians) at full darkness.</summary>
    public double TurnNoise { get; set; } = 0.28;
    /// <summary>0..0.99: how much angular velocity carries from one step to the next. Higher = smoother, loopier curves.</summary>
    public double Momentum { get; set; } = 0.82;
    /// <summary>
    /// 0..1: how firmly the line turns back at the edge of a dark area that still needs ink, instead of
    /// looping out over the lighter surroundings. Stops small dark features (pupils) spreading into blobs.
    /// </summary>
    public double Containment { get; set; } = 0.7;
    /// <summary>Strength of the pull towards nearby un-inked darkness.</summary>
    public double Attraction { get; set; } = 0.35;
    /// <summary>Darkness = (1 - value)^gamma. Above 1 pushes ink into the shadows.</summary>
    public double DarknessGamma { get; set; } = 1.5;
    /// <summary>Ink amounts below this are treated as paper white (levels). Keeps light skin from being scribbled over.</summary>
    public double LightCutoff { get; set; } = 0.25;
    /// <summary>0..1: how quickly turning settles in light areas. High = long, straight sweeps between dark areas.</summary>
    public double LightDamping { get; set; } = 0.5;
    /// <summary>
    /// Tone density. 1 = each pass erases the darkness the physical pen line actually lays down
    /// (pen width ÷ coverage band width), so the plot's tone matches the photo. Above 1 = darker, more passes.
    /// </summary>
    public double Density { get; set; } = 1.0;
    /// <summary>Radius (px) over which the pen erases darkness from the coverage buffer. Larger = more spread-out line.</summary>
    public double PenRadius { get; set; } = 2.2;
    /// <summary>Maximum path length per layer, in multiples of the image's long side.</summary>
    public double PathLength { get; set; } = 1200;
    /// <summary>Stop a layer when the remaining un-inked darkness falls below this fraction of the start.</summary>
    public double CompletionThreshold { get; set; } = 0.06;
    /// <summary>
    /// 0..1: how much of the background is drawn, with the portrait-matting model installed.
    /// 1 = all of it (as the photo), 0 = removed (white paper around the person).
    /// </summary>
    public double BackgroundKeep { get; set; } = 1.0;

    /// <summary>
    /// 0..1: how far neighbouring areas of similar tone (jaw and neck, nose and cheek) are pulled apart before
    /// drawing. Settings files and logs saved before this setting existed load with 0.
    /// </summary>
    public double ToneSeparation { get; set; } = 0.5;

    /// <summary>
    /// 0..1: how far the line goes out of its way to keep trips between areas under existing tone instead of over
    /// bare paper. Settings files and logs saved before this setting existed load with 0.
    /// </summary>
    public double HideTrips { get; set; } = 0.8;

    /// <summary>
    /// 0..1: contrast in the line itself, open and sweeping in clothes and background, tight in the face.
    /// Settings files and logs saved before this setting existed load with 0.
    /// </summary>
    public double LineVariety { get; set; } = 0.5;

    // ---- Importance map (face) -------------------------------------------------
    /// <summary>The legibility dial: 0 = pure scribble, 1 = crisp likeness.</summary>
    public double ImportanceStrength { get; set; } = 0.6;
    /// <summary>Target share of path length spent inside the face (importance ≥ 0.3).</summary>
    public double FaceBudget { get; set; } = 0.6;
    /// <summary>Tendency to follow image edges (eyelids, lips) in important areas.</summary>
    public double EdgeFollow { get; set; } = 0.45;
    /// <summary>Minimum diameter (mm on paper) of the white spot kept at each detected catchlight. 0 = exact size.</summary>
    public double CatchlightMm { get; set; } = 1.2;
    /// <summary>
    /// 0..1: in hair (needs the face-parsing model), how strongly the line runs along the strands
    /// instead of scribbling. 0 = hair drawn like everything else.
    /// </summary>
    public double HairFlow { get; set; } = 0.8;
    /// <summary>
    /// 0..1: outside the hair, how strongly the line follows the form (the direction of constant
    /// brightness: along the cheek, round the nose, down the neck) in long, overlapping strokes,
    /// instead of round loops. 0 = round scribble everywhere. Settings files and logs saved before this
    /// setting existed load with 0, so they still reproduce their drawings.
    /// </summary>
    public double FormFlow { get; set; } = 1;
    /// <summary>
    /// 0..1: how far Form flow favours long, unbroken strokes: a firmer hold on the form, less curl, less
    /// turning aside for nearby darkness, and new targets chosen ahead of the line rather than behind it.
    /// Needs Form flow. Settings files and logs saved before this setting existed load with 0.
    /// </summary>
    public double LongStrokes { get; set; } = 0.5;

    /// <summary>
    /// 0..1: how clearly the eyes, nostrils and mouth are picked out: more contrast around them, and a last
    /// pass over the dark lines the photo has there. Settings files and logs saved before this setting
    /// existed load with 0.
    /// </summary>
    public double FeatureDetail { get; set; } = 0.6;

    /// <summary>Face finder model id ("yunet", "haar") or "auto" for the best installed.</summary>
    public string FaceFinder { get; set; } = "auto";
    /// <summary>Face parsing model id ("resnet34", "resnet18"), "auto" for the best installed, or "off".</summary>
    public string FaceParsing { get; set; } = "auto";

    // ---- Colour ---------------------------------------------------------------
    public ColourMode Mode { get; set; } = ColourMode.Mono;
    /// <summary>0..1, Minimal mode only: from the fewest marks to soft shading on the cheeks as well.</summary>
    public double MinimalDetail { get; set; } = 0.3;
    /// <summary>0..1: how much grey is moved from C, M, Y into K.</summary>
    public double BlackGeneration { get; set; } = 0.8;
    /// <summary>
    /// 0..1: how far muted colours (eyes, lips, fair hair) are brought out instead of going to the black pen.
    /// Settings files and logs saved before this setting existed load with 0.
    /// </summary>
    public double ColourStrength { get; set; } = 0.5;
    /// <summary>Random per-layer variation of the walk parameters in CMYK mode (0 = identical).</summary>
    public double LayerVariation { get; set; } = 0.12;

    // ---- Resolution & output ----------------------------------------------------
    /// <summary>Long side of the working image in px.</summary>
    public int WorkingSize { get; set; } = 1000;
    /// <summary>The size this mode draws at: Minimal always uses the size its strokes were designed for.</summary>
    [JsonIgnore] public int DrawingSize => Mode == ColourMode.Minimal ? 1500 : WorkingSize;
    /// <summary>Physical pen line width in mm (used by the preview and SVG).</summary>
    public double PenWidthMm { get; set; } = 0.2;
    public double PaperWidthMm { get; set; } = 210;
    public double PaperHeightMm { get; set; } = 297;
    /// <summary>Border between paper edge and drawing, in mm (shown in cm).</summary>
    public double MarginMm { get; set; } = 15;
    /// <summary>Name of the pen picked from <see cref="PenSpec.All"/>, for the log; "" = custom width.</summary>
    public string PenName { get; set; } = "Sakura Pigma Micron 005";

    // ---- Plotter (plot time and simulation only) ------------------------------------
    /// <summary>AxiDraw model, by name from <see cref="PlotterSpec.All"/>.</summary>
    public string Plotter { get; set; } = "AxiDraw V3 or SE/A4";
    /// <summary>Pen-down speed, % of the AxiDraw's top speed (its software's default is 25).</summary>
    public double PenDownSpeed { get; set; } = 25;
    /// <summary>Acceleration, % (the AxiDraw software's default is 75).</summary>
    public double PlotAcceleration { get; set; } = 75;

    public WalkerSettings Clone() => (WalkerSettings)MemberwiseClone();

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static WalkerSettings FromJson(string json)
    {
        var s = JsonSerializer.Deserialize<WalkerSettings>(json, Json) ?? new();
        // Saved before Form flow existed: those drawings were made without it.
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty(nameof(FormFlow), out _))
            s.FormFlow = 0;
        if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty(nameof(LongStrokes), out _))
            s.LongStrokes = 0;
        if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty(nameof(FeatureDetail), out _))
            s.FeatureDetail = 0;
        if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty(nameof(ToneSeparation), out _))
            s.ToneSeparation = 0;
        if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty(nameof(HideTrips), out _))
            s.HideTrips = 0;
        if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty(nameof(LineVariety), out _))
            s.LineVariety = 0;
        if (doc.RootElement.ValueKind == JsonValueKind.Object && !doc.RootElement.TryGetProperty(nameof(ColourStrength), out _))
            s.ColourStrength = 0;
        return s;
    }
    public static JsonSerializerOptions JsonOptions => Json;
}
