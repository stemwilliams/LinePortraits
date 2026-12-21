using System.Collections.Concurrent;
using System.Globalization;

namespace LinePortraits.Core;

/// <summary>The outcome of <see cref="SettingsEstimator.Estimate"/>.</summary>
public sealed record EstimateResult(
    WalkerSettings Settings,
    ToneReport Before,
    ToneReport After,
    Drawing BestDrawing,
    int Renders,
    IReadOnlyList<string> Steps);

/// <summary>
/// Finds tone settings that make a drawing's tone match the photo, by rendering candidates and scoring
/// them with <see cref="ToneScore"/>. Only the tone settings are searched (Density, Darkness gamma,
/// Light cutoff and, with a face, Face budget); style settings such as Turn noise or Hair flow have no
/// right answer to measure, so they keep their values.
///
/// Candidates are rendered at full resolution (settings are in working pixels, so a smaller render
/// would mean something else) and in parallel, a batch of them costing about one render's time.
/// One seed is used throughout, so differences of a point or so between candidates are noise.
/// </summary>
public static class SettingsEstimator
{
    /// <summary>The highest Density the search will choose.</summary>
    public const double MaxDensity = 2.0;

    public static EstimateResult Estimate(
        SourceImage image,
        ImportanceMap importance,
        WalkerSettings start,
        string seedText,
        IProgress<(int done, int total, string stage)>? progress = null,
        CancellationToken ct = default)
    {
        var regions = importance.Regions ?? ToneScore.DefaultRegions(image.Width, image.Height);
        bool hasFace = regions.Any(r => r.Name == "Face") && importance.Source != "none";
        // Compared with the photo as drawn: with the background removed, its darkness isn't wanted.
        var photo = ToneScore.PhotoDarkness(PortraitGenerator.Prepare(image, importance, start));
        var cache = new ConcurrentDictionary<string, (ToneReport report, Drawing drawing)>();
        var steps = new List<string>();
        // Renders: 1 start + 5 density + 8 tone curve + 2 density + (2 face budget); more if density extends.
        int total = hasFace ? 18 : 16, done = 0;
        string stage = "";

        static string Key(WalkerSettings s) => string.Join("|",
            new[] { s.Density, s.DarknessGamma, s.LightCutoff, s.FaceBudget }.Select(v => v.ToString("0.###", CultureInfo.InvariantCulture)));

        (ToneReport report, Drawing drawing) Eval(WalkerSettings s) => cache.GetOrAdd(Key(s), _ =>
        {
            var d = PortraitGenerator.Generate(image, importance, s, seedText, ct: ct);
            var r = ToneScore.Measure(ToneScore.DrawingDarkness(d), photo, regions);
            progress?.Report((Interlocked.Increment(ref done), total, stage));
            return (r, d);
        });

        // Render a batch in parallel; return the best (lowest score), keeping the incumbent on ties.
        WalkerSettings Best(WalkerSettings incumbent, IEnumerable<WalkerSettings> candidates, string name)
        {
            stage = name;
            var all = candidates.Prepend(incumbent).GroupBy(Key).Select(g => g.First()).ToList();
            var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
            Parallel.ForEach(all, opts, s => Eval(s));
            var best = incumbent;
            double bestScore = Eval(incumbent).report.Score;
            foreach (var s in all)
            {
                double sc = Eval(s).report.Score;
                if (sc < bestScore - 0.15) { best = s; bestScore = sc; }
            }
            steps.Add($"{name}: score {bestScore:F1} " +
                $"(density {best.Density:0.00}, gamma {best.DarknessGamma:0.00}, cutoff {best.LightCutoff:0.00}, face budget {best.FaceBudget:0.00})");
            return best;
        }

        WalkerSettings With(WalkerSettings s, double? density = null, double? gamma = null, double? cutoff = null, double? budget = null)
        {
            var c = s.Clone();
            // Density is capped at 2: beyond it dark areas fill in solid (the score can't see texture
            // is lost) and the line, so the plot time, keeps growing.
            if (density is { } d) c.Density = Math.Round(Math.Clamp(d, 0.3, MaxDensity), 2);
            if (gamma is { } g) c.DarknessGamma = Math.Round(Math.Clamp(g, 0.5, 3), 2);
            if (cutoff is { } k) c.LightCutoff = Math.Round(Math.Clamp(k, 0, 0.7), 2);
            if (budget is { } b) c.FaceBudget = Math.Round(Math.Clamp(b, 0.1, 0.9), 2);
            return c;
        }

        var cur = start.Clone();
        var before = Eval(cur).report;

        // 1. Overall darkness first: it moves every region.
        double d0 = cur.Density;
        cur = Best(cur, new[] { 0.7, 0.85, 1.2, 1.45, 1.75 }.Select(f => With(cur, density: d0 * f)), "Density");
        // If the best was at either end of the range tried, keep going that way (twice at most).
        double edgeLo = With(start, density: d0 * 0.7).Density, edgeHi = With(start, density: d0 * 1.75).Density;
        for (int ext = 0; ext < 2; ext++)
        {
            double f = Math.Abs(cur.Density - edgeHi) < 1e-6 ? 1.25 : Math.Abs(cur.Density - edgeLo) < 1e-6 ? 0.8 : 0;
            if (f == 0 || cur.Density <= 0.3 || cur.Density >= MaxDensity) break;
            total += 2;
            var ce = cur;
            var tried = new[] { f, f * f }.Select(m => With(ce, density: ce.Density * m)).ToList();
            var next = Best(cur, tried, "Density, further");
            if (Key(next) == Key(cur)) break;
            if (f > 1) edgeHi = tried[^1].Density; else edgeLo = tried[^1].Density;
            cur = next;
        }
        // 2. How the photo's tones map to ink: midtones (gamma) and highlights (cutoff).
        var c2 = cur;
        cur = Best(cur,
            from g in new[] { 0.75, 1.0, 1.3 }
            from k in new[] { -0.12, 0.0, 0.12 }
            select With(c2, gamma: c2.DarknessGamma * g, cutoff: c2.LightCutoff + k),
            "Tone curve");
        // (A second, finer curve round found nothing better on test photos: what's left is a trade-off
        // between regions, e.g. pale skin against dark hair, that these settings can't resolve.)
        // 3. Density again, finer, now the curve has moved.
        var c3 = cur;
        cur = Best(cur, new[] { 0.88, 1.13 }.Select(f => With(c3, density: c3.Density * f)), "Density, finer");
        // 4. How much of the line goes into the face.
        if (hasFace)
        {
            var c4 = cur;
            cur = Best(cur, new[] { -0.15, 0.15 }.Select(b => With(c4, budget: c4.FaceBudget + b)), "Face budget");
        }

        var after = Eval(cur);
        progress?.Report((total, total, "Done"));
        return new EstimateResult(cur, before, after.report, after.drawing, cache.Count, steps);
    }
}
