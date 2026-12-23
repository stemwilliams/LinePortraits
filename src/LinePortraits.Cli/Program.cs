using System.Diagnostics;
using System.Globalization;
using LinePortraits.Core;
using LinePortraits.Vision;

// Batch / reproducible renders without the UI.
// Writes <out>.svg, <out>.png (preview), <out>.json (plot log) and <out>_importance.png.

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        Usage: LinePortraits.Cli <photo> [options]
          --seed "text"         message the drawing is seeded from (default: file name)
          --mode X              mono (default) | cmyk | minimal (only the lines and deep shadows)
          --detail 0..1         how much a minimal drawing keeps (default 0.3)
          --settings file.json  walker settings (as saved by the app); later options override it
          --importance X        face (default) | edges | none | path to a greyscale PNG
          --strength 0..1       legibility dial
          --out name            output base name (default: <photo>_line)
          --scale n             preview pixels per working pixel (default 2)
          --layers a,b          preview only these pens (e.g. black); the SVG keeps all
          --survey              measure the photo, print the advice for it, and exit
          --analyse             after drawing, compare it with the photo and print suggestions (writes <out>_suggested.json)
          --advice              apply the advice for this photo before drawing
          --estimate            first search tone settings that match the photo (writes <out>_estimate.json)
          --booklet file        write a proof booklet instead: file.pdf (print) or file.html (screen)
          --steps 3|5           values per setting in the booklet (default 5)
          --params a,b          only these settings in the booklet (e.g. TurnNoise,Momentum)
          --movie file.mp4      also save a movie of the drawing being plotted
          --seconds n           length of the movie (default 30)
          --finder X            face finder: auto (default, best installed) | yunet | haar
          --parsing X           face parsing: auto (default) | resnet34 | resnet18 | off
          --models              list the face and background models, best first, and exit
        """);
    return 1;
}

if (args[0] == "--models") { PrintModels(); return 0; }

string photo = args[0];
string seedText = Path.GetFileNameWithoutExtension(photo);
string importanceArg = "face";
string outBase = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(photo))!, Path.GetFileNameWithoutExtension(photo) + "_line");
double scale = 2;
string[]? onlyLayers = null; // preview only these pens, e.g. "black" or "cyan,magenta"
bool estimate = false, survey = false, advise = false, analyse = false;
string? booklet = null;
int steps = 5;
string[]? bookletParams = null;
string? movie = null;
double movieSeconds = 30;
var settings = new WalkerSettings();

for (int i = 1; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value after {args[i]}");
    switch (args[i])
    {
        case "--seed": seedText = Next(); break;
        case "--mode": settings.Mode = Enum.Parse<ColourMode>(Next(), ignoreCase: true); break;
        case "--detail": settings.MinimalDetail = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--settings": settings = WalkerSettings.FromJson(File.ReadAllText(Next())); break;
        case "--importance": importanceArg = Next(); break;
        case "--strength": settings.ImportanceStrength = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--out": outBase = Next(); break;
        case "--scale": scale = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--layers": onlyLayers = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
        case "--survey": survey = true; break;
        case "--analyse": analyse = true; break;
        case "--advice": advise = true; break;
        case "--estimate": estimate = true; break;
        case "--booklet": booklet = Next(); break;
        case "--steps": steps = int.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--movie": movie = Next(); break;
        case "--seconds": movieSeconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--finder": settings.FaceFinder = Next(); break;
        case "--parsing": settings.FaceParsing = Next(); break;
        case "--models": PrintModels(); return 0;
        case "--params": bookletParams = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
        default: Console.Error.WriteLine($"Unknown option {args[i]}"); return 1;
    }
}

bool minimal = settings.Mode == ColourMode.Minimal;
if (minimal && (estimate || survey || advise || analyse || booklet is not null))
{
    Console.Error.WriteLine("--estimate, --survey, --advice, --analyse and --booklet compare tone with the photo, which a minimal drawing doesn't try to match. Use them with --mode mono or cmyk.");
    return 1;
}
var sw = Stopwatch.StartNew();
using var img = ImageLoader.Load(photo, settings.DrawingSize);
Console.WriteLine($"Loaded {photo} at {img.Width}x{img.Height}");

ImportanceMap importance;
switch (importanceArg.ToLowerInvariant())
{
    case "none": importance = ImportanceMap.Uniform(img.Width, img.Height); break;
    case "edges": importance = ImportanceMap.EdgeDensity(img.Source.Luminance()); break;
    case "face":
        var fa = FaceImportance.Analyse(img, settings.FaceFinder, settings.FaceParsing);
        Console.WriteLine(fa.Message);
        importance = fa.Map;
        if (fa.Parts is { } parts)
        {
            using var ov = FaceParser.Overlay(img.Bgr, parts);
            OpenCvSharp.Cv2.ImWrite(outBase + "_parts.png", ov);
        }
        break;
    default: importance = FaceImportance.FromPng(importanceArg, img.Width, img.Height); break;
}
if (importance.Source != "none") Overlays.SaveImportancePng(importance, outBase + "_importance.png");
if (Matting.Attach(img, importance) is { Length: > 0 } matteNote)
{
    Console.WriteLine(matteNote.Trim());
    var fgMask = importance.Foreground!;
    var mbuf = new byte[fgMask.Width * fgMask.Height * 4];
    for (int i = 0; i < fgMask.Data.Length; i++) { byte v = (byte)(fgMask.Data[i] * 255); mbuf[i * 4] = mbuf[i * 4 + 1] = mbuf[i * 4 + 2] = v; mbuf[i * 4 + 3] = 255; }
    Overlays.SaveBgra(mbuf, fgMask.Width, fgMask.Height, outBase + "_matte.png");
}
else if (settings.BackgroundKeep < 1) Console.WriteLine("Warning: Background needs the matting model (models\\README.md); drawing the background.");
if (importance.Protect is { } prot)
    Console.WriteLine($"Catchlights: {prot.Data.Count(v => v > 0.5f)} protected pixels");

if (survey || advise)
{
    var facts = PhotoSurvey.Measure(img.Source, importance);
    if (survey)
        foreach (var (name, what) in PhotoSurvey.Facts)
            Console.WriteLine($"  {name,-16} {(facts.TryGetValue(name, out double v) ? v.ToString("0.00", CultureInfo.InvariantCulture) : "-"),6}  {what}");
    var advice = PhotoAdvice.For(facts, settings);
    foreach (var c in advice.Changes) Console.WriteLine($"Advice: {c.Spec.Label} {c.Spec.Format(c.From)} -> {c.Spec.Format(c.To)}");
    foreach (string line in advice.Reasons.Concat(advice.Hints).Concat(advice.Problems)) Console.WriteLine("Because: " + line);
    if (advice.IsEmpty) Console.WriteLine("No advice for this photo.");
    if (survey) return 0;
    advice.ApplyTo(settings);
}

if (estimate)
{
    var est = SettingsEstimator.Estimate(img.Source, importance, settings, seedText,
        new EstimateProgress(p => Console.Write($"\r{p.stage,-16} {p.done}/{p.total} renders   ")));
    Console.WriteLine();
    foreach (var s in est.Steps) Console.WriteLine("  " + s);
    Console.WriteLine($"Tone score {est.Before.Score:F1} -> {est.After.Score:F1} ({est.Renders} renders, {sw.Elapsed.TotalSeconds:F0}s)");
    Console.WriteLine("Before:\n" + est.Before.Describe());
    Console.WriteLine("After:\n" + est.After.Describe());
    settings = est.Settings;
    File.WriteAllText(outBase + "_estimate.json", settings.ToJson());
}

if (booklet is not null)
{
    var bk = ProofBooklet.Build(img.Source, importance, settings, seedText, Path.GetFileName(photo), steps, bookletParams,
        new EstimateProgress(p => Console.Write($"\r{p.stage} {p.done}/{p.total}   ")));
    Console.WriteLine($"  drawings done at {sw.Elapsed.TotalSeconds:F0}s");
    BookletWriter.Write(bk, booklet, new EstimateProgress(p => Console.Write($"\r{p.stage} {p.done}/{p.total}   ")));
    Console.WriteLine();
    Console.WriteLine($"Wrote {booklet}: {bk.Pages.Count} settings, {bk.Pages.Sum(p => p.Variants.Count - 1) + 1} drawings, in {sw.Elapsed.TotalSeconds:F0}s");
    return 0;
}

int lastPct = -1;
var progress = new ConsoleProgress(p =>
{
    int pct = (int)(100 * (p.layer + Math.Min(1, p.f)) / p.layers);
    if (pct != lastPct && pct % 10 == 0) { lastPct = pct; Console.Write($"{pct}% "); }
});
Drawing drawing;
try
{
    drawing = minimal ? MinimalPortrait.Generate(img.Source, importance, settings, seedText, photo, progress)
        : PortraitGenerator.Generate(img.Source, importance, settings, seedText, photo, progress);
}
catch (MinimalNotPossibleException ex) { Console.Error.WriteLine(ex.Message); return 1; }
Console.WriteLine();

if (importance.Protect is { } pr && pr.Data.Any(v => v > 0.5f))
{
    // Verify: how many line samples land on a catchlight pixel?
    int hits = 0;
    foreach (var l in drawing.Layers)
        for (int i = 1; i < l.Points.Count; i++)
            for (int k = 0; k <= 4; k++)
            {
                var q = System.Numerics.Vector2.Lerp(l.Points[i - 1], l.Points[i], k / 4f);
                if (pr.At(q.X, q.Y) > 0.5f) hits++;
            }
    Console.WriteLine($"Line samples on catchlights: {hits}");
}

foreach (var l in drawing.Layers)
    Console.WriteLine($"  {l.Ink.Name,-8} points {l.Points.Count,8:N0}  length {l.LengthPx,10:N0}px  completion {l.Completion:P0}  face share {l.FaceShare:P0} (target {l.FaceBudget:P0})  on bare paper {l.BarePx:N0}px");
if (!minimal)
{
    var tone = ToneScore.Measure(ToneScore.DrawingDarkness(drawing),
        ToneScore.PhotoDarkness(PortraitGenerator.Target(img.Source, importance, settings)),
        importance.Regions ?? ToneScore.DefaultRegions(img.Width, img.Height));
    Console.WriteLine($"Tone error {tone.Score:F1} (0 = matches the photo)");
}
if (analyse)
{
    var analysis = PhotoAnalysis.Run(Path.GetFileName(photo), img.Source, importance, drawing);
    Console.WriteLine(analysis.ToText());
    var suggested = settings.Clone();
    analysis.ForDrawing.ApplyTo(suggested);
    File.WriteAllText(outBase + "_suggested.json", suggested.ToJson());
}
var plotTime = PlotSimulator.Time(drawing);
Console.WriteLine($"Plot time ≈ {PlotTiming.Duration(plotTime.TotalSeconds)} at {settings.PenDownSpeed:0}% speed ({plotTime.DrawMm / 1000:0} m of line" + (plotTime.PenChanges > 0 ? $", plus {plotTime.PenChanges} pen changes)" : ")"));
if (PlotterSpec.Find(settings.Plotter).Check(settings, drawing.Width, drawing.Height) is { } fit) Console.WriteLine("Warning: " + fit);

File.WriteAllText(outBase + ".svg", SvgExporter.ToSvg(drawing));
File.WriteAllText(outBase + ".json", drawing.ToLogJson());
var r = InkRenderer.ForDrawing(drawing, scale);
foreach (var l in drawing.Layers)
    if (onlyLayers is null || onlyLayers.Contains(l.Ink.Name, StringComparer.OrdinalIgnoreCase))
        r.DrawRange(l.Ink, l.Points, 0, l.Points.Count - 1);
var buf = new byte[r.Width * r.Height * 4];
r.CopyToBgra(buf);
Overlays.SaveBgra(buf, r.Width, r.Height, outBase + ".png");
Console.WriteLine($"Wrote {outBase}.svg/.png/.json in {sw.Elapsed.TotalSeconds:F1}s");
if (movie is not null)
{
    sw.Restart();
    PlotMovie.Write(drawing, movie, movieSeconds, new MovieProgress(f => Console.Write($"\rMovie {f:P0}   ")));
    Console.WriteLine($"\rWrote {movie} ({new FileInfo(movie).Length / 1e6:F1} MB) in {sw.Elapsed.TotalSeconds:F1}s");
}
return 0;

static void PrintModels()
{
    foreach (var kind in Enum.GetValues<ModelKind>())
    {
        Console.WriteLine(kind switch { ModelKind.FaceFinder => "Face finder", ModelKind.Landmarks => "Landmarks", ModelKind.Parsing => "Face parsing", _ => "Background" } + ", best first:");
        foreach (var m in FaceModels.Ranked(kind))
            Console.WriteLine($"  {m.Rank}. {m.Name,-18} {m.Id,-9} {(m.Installed ? "installed" : "not installed"),-14} {m.Size,7}  {m.Strengths}");
    }
}

sealed class MovieProgress(Action<double> a) : IProgress<double>
{
    public void Report(double value) => a(value);
}

sealed class EstimateProgress(Action<(int done, int total, string stage)> a) : IProgress<(int done, int total, string stage)>
{
    public void Report((int done, int total, string stage) value) => a(value);
}

sealed class ConsoleProgress(Action<(int layer, int layers, double f)> a) : IProgress<(int layer, int layers, double f)>
{
    public void Report((int layer, int layers, double f) value) => a(value);
}