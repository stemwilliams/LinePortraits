using System.Collections.Concurrent;
using System.Globalization;

namespace LinePortraits.Core;

/// <summary>One drawing in the booklet: a setting at one value, everything else at the base settings.</summary>
public sealed record BookletVariant(double Value, WalkerSettings Settings, Drawing Drawing, ToneReport Tone, bool IsBase);

/// <summary>One page: a setting and its drawings, lowest value first.</summary>
public sealed record BookletPage(ParamSpec Spec, IReadOnlyList<BookletVariant> Variants);

/// <summary>Everything a booklet writer needs.</summary>
public sealed record Booklet(
    SourceImage Image,
    string PhotoName,
    string SeedText,
    WalkerSettings Base,
    BookletVariant BaseDrawing,
    IReadOnlyList<BookletPage> Pages,
    (int X, int Y, int W, int H)? EyeBox,
    DateTime Created);

/// <summary>
/// A proof booklet: each style setting varied on its own, everything else held at the current values,
/// so the effect of one setting can be judged by eye. Tone settings (Density, Darkness gamma, Light
/// cutoff, Face budget) are left out, since Estimate tone settings fits those; so are the safety
/// caps and the paper and pen, which describe the plot rather than the look.
/// </summary>
public static class ProofBooklet
{
    /// <summary>The settings a booklet varies, in page order.</summary>
    public static readonly string[] Properties =
    [
        nameof(WalkerSettings.TurnNoise), nameof(WalkerSettings.Momentum), nameof(WalkerSettings.LightDamping),
        nameof(WalkerSettings.FormFlow), nameof(WalkerSettings.LongStrokes), nameof(WalkerSettings.BaseStep), nameof(WalkerSettings.LightStepMultiplier), nameof(WalkerSettings.Attraction),
        nameof(WalkerSettings.Containment), nameof(WalkerSettings.PenRadius),
        nameof(WalkerSettings.ImportanceStrength), nameof(WalkerSettings.FeatureDetail), nameof(WalkerSettings.ToneSeparation), nameof(WalkerSettings.HideTrips), nameof(WalkerSettings.LineVariety), nameof(WalkerSettings.EdgeFollow),
        nameof(WalkerSettings.CatchlightMm), nameof(WalkerSettings.HairFlow),
        nameof(WalkerSettings.BlackGeneration), nameof(WalkerSettings.ColourStrength), nameof(WalkerSettings.LayerVariation),
        nameof(WalkerSettings.BackgroundKeep),
    ];

    /// <summary>
    /// The settings worth a page for this photo and mode: colour settings only in CMYK, Hair flow only
    /// with known hair, catchlights only when some were found, face settings only with a face.
    /// </summary>
    public static List<ParamSpec> Choose(WalkerSettings s, ImportanceMap imp, IEnumerable<string>? only = null)
    {
        var wanted = only?.Select(o => o.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool face = imp.Source != "none";
        var list = new List<ParamSpec>();
        foreach (string p in Properties)
        {
            var spec = Parameters.All.First(x => x.Property == p);
            if (wanted is not null && !wanted.Contains(p) && !wanted.Contains(spec.Label)) continue;
            if (wanted is null)
            {
                if (spec.Group == "Colour" && s.Mode != ColourMode.Cmyk) continue;
                if (p == nameof(WalkerSettings.HairFlow) && imp.Hair is null) continue;
                if (p == nameof(WalkerSettings.CatchlightMm) && (imp.Protect is null || !imp.Protect.Data.Any(v => v > 0.5f))) continue;
                if (spec.Group == "Face" && !face) continue;
                if (p == nameof(WalkerSettings.BackgroundKeep) && imp.Foreground is null) continue;
            }
            list.Add(spec);
        }
        return list;
    }

    /// <summary>
    /// Values to try, lowest first, always including the current one. Five steps: minimum, halfway
    /// down, current, halfway up, maximum. Three: halfway down, current, halfway up. If the current
    /// value sits at an end of the range, the steps are spread evenly instead.
    /// </summary>
    public static double[] Values(ParamSpec spec, double current, int steps)
    {
        double lo = spec.Min, hi = spec.Max, c = Math.Clamp(current, lo, hi);
        double[] v = steps >= 5
            ? [lo, (lo + c) / 2, c, (c + hi) / 2, hi]
            : [(lo + c) / 2, c, (c + hi) / 2];
        double minGap = (hi - lo) * 0.04;
        bool crowded = v.Zip(v.Skip(1)).Any(p => p.Second - p.First < minGap);
        if (crowded)
        {
            int n = steps >= 5 ? 5 : 3;
            v = Enumerable.Range(0, n).Select(i => lo + (hi - lo) * i / (n - 1)).ToArray();
            // Put the current value in place of whichever step is nearest to it.
            int k = Array.IndexOf(v, v.OrderBy(x => Math.Abs(x - c)).First());
            v[k] = c;
        }
        return v.Select(x => spec.IsInt ? Math.Round(x) : Math.Round(x, 3)).Distinct().OrderBy(x => x).ToArray();
    }

    public static Booklet Build(
        SourceImage image,
        ImportanceMap importance,
        WalkerSettings baseSettings,
        string seedText,
        string photoName,
        int steps = 5,
        IEnumerable<string>? only = null,
        IProgress<(int done, int total, string stage)>? progress = null,
        CancellationToken ct = default)
    {
        var specs = Choose(baseSettings, importance, only);
        var regions = importance.Regions ?? ToneScore.DefaultRegions(image.Width, image.Height);
        // The photo as drawn depends on Background, which a page may vary.
        var photos = new ConcurrentDictionary<(double, double), float[]>();
        float[] Photo(WalkerSettings s) =>
            photos.GetOrAdd((importance.Foreground is null ? 1 : s.BackgroundKeep, s.ColourStrength), _ => ToneScore.PhotoDarkness(PortraitGenerator.Target(image, importance, s)));

        // Every (setting, value) to draw; the base drawing is shared by all pages.
        var jobs = new List<(ParamSpec? spec, double value, WalkerSettings s)> { (null, 0, baseSettings.Clone()) };
        foreach (var spec in specs)
        {
            double cur = Convert.ToDouble(spec.Prop.GetValue(baseSettings), CultureInfo.InvariantCulture);
            foreach (double v in Values(spec, cur, steps))
            {
                if (Math.Abs(v - cur) < 1e-9) continue;
                var s = baseSettings.Clone();
                spec.Prop.SetValue(s, spec.Prop.PropertyType == typeof(int) ? (object)(int)Math.Round(v) : v);
                jobs.Add((spec, v, s));
            }
        }

        var results = new ConcurrentDictionary<int, (Drawing d, ToneReport t)>();
        int done = 0;
        var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
        // Slowest first (small steps mean many more points), so the last few don't run alone.
        var order = Enumerable.Range(0, jobs.Count).OrderBy(i => jobs[i].s.BaseStep).ToList();
        Parallel.ForEach(order, opts, i =>
        {
            var d = PortraitGenerator.Generate(image, importance, jobs[i].s, seedText, ct: ct);
            var t = ToneScore.Measure(ToneScore.DrawingDarkness(d), Photo(jobs[i].s), regions);
            results[i] = (d, t);
            progress?.Report((Interlocked.Increment(ref done), jobs.Count, "Drawing"));
        });

        var baseVariant = new BookletVariant(0, jobs[0].s, results[0].d, results[0].t, true);
        var pages = new List<BookletPage>();
        foreach (var spec in specs)
        {
            double cur = Convert.ToDouble(spec.Prop.GetValue(baseSettings), CultureInfo.InvariantCulture);
            var variants = new List<BookletVariant> { baseVariant with { Value = cur } };
            for (int i = 1; i < jobs.Count; i++)
                if (jobs[i].spec == spec)
                    variants.Add(new BookletVariant(jobs[i].value, jobs[i].s, results[i].d, results[i].t, false));
            pages.Add(new BookletPage(spec, variants.OrderBy(v => v.Value).ToList()));
        }

        return new Booklet(image, photoName, seedText, baseSettings.Clone(), baseVariant, pages, EyeBox(regions, image.Width, image.Height), DateTime.Now);
    }

    /// <summary>A box around both eyes and brows (from the tone regions), for the close-up row.</summary>
    static (int, int, int, int)? EyeBox(IReadOnlyList<ToneRegion> regions, int w, int h)
    {
        int x0 = w, y0 = h, x1 = -1, y1 = -1;
        foreach (var r in regions.Where(r => r.Name is "Pupils" or "Eyelids" or "Brows"))
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (r.Mask.Data[y * w + x] > 0.5f)
                    {
                        x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                        y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                    }
        if (x1 < 0) return null;
        // Pad, and give it a fixed 2:1 shape so the close-ups line up.
        double cx = (x0 + x1) / 2.0, cy = (y0 + y1) / 2.0 + (y1 - y0) * 0.15;
        double bw = (x1 - x0) * 1.3, bh = bw / 2;
        int X = (int)Math.Clamp(cx - bw / 2, 0, w - 1), Y = (int)Math.Clamp(cy - bh / 2, 0, h - 1);
        int W = (int)Math.Min(bw, w - X), H = (int)Math.Min(bh, h - Y);
        return (X, Y, W, H);
    }
}
