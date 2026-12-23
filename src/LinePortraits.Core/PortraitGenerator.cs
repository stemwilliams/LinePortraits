using System.Text.Json;

namespace LinePortraits.Core;

/// <summary>A finished drawing: one continuous line per pen, in plotting order.</summary>
public sealed class Drawing
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required List<InkLayer> Layers { get; init; }
    public required WalkerSettings Settings { get; init; }
    public required string SeedText { get; init; }
    public required int Seed { get; init; }
    public required string ImportanceSource { get; init; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public string? SourcePath { get; init; }
    /// <summary>The face and background models used (the settings may just say "auto").</summary>
    public string Models { get; init; } = "";

    /// <summary>The plot log: everything needed to reproduce this drawing.</summary>
    public string ToLogJson() => JsonSerializer.Serialize(new
    {
        CreatedUtc,
        SourcePath,
        SeedText,
        Seed,
        ImportanceSource,
        Models,
        WorkingSize = new { Width, Height },
        Layers = Layers.Select(l => new
        {
            l.Ink.Name,
            l.Seed,
            Points = l.Points.Count,
            LengthPx = Math.Round(l.LengthPx),
            Completion = Math.Round(l.Completion, 3),
            FaceShare = Math.Round(l.FaceShare, 3),
        }),
        Settings,
    }, WalkerSettings.JsonOptions);
}

public static class PortraitGenerator
{
    public static Drawing Generate(
        SourceImage image,
        ImportanceMap importance,
        WalkerSettings settings,
        string seedText,
        string? sourcePath = null,
        IProgress<(int layer, int layers, double fraction)>? progress = null,
        CancellationToken ct = default)
    {
        if (settings.Mode == ColourMode.Minimal) throw new NotSupportedException("Minimal drawings are made by MinimalPortrait.");
        int seed = Seed.FromText(seedText);
        image = Prepare(image, importance, settings);
        var prepared = image;
        var photo = ColourStrength.Apply(image, importance, settings);
        image = ToneSeparation.Apply(image, importance, settings.ToneSeparation);
        image = FeaturePass.Sharpen(image, importance, settings.FeatureDetail);
        image = ColourStrength.Apply(ColourStrength.Restore(image, prepared, importance, settings), importance, settings);
        var lum = image.Luminance().Blur(1.0);
        var (gx, gy) = Gradients.Sobel(lum);
        var separations = Separation.Separate(image, settings);
        // Strand directions, only needed where hair is known.
        var flow = importance.Hair is not null && settings.HairFlow > 0
            ? importance.Flow ?? FlowField.FromGradients(gx, gy, Math.Max(image.Width, image.Height) * 0.012)
            : null;
        var form = settings.FormFlow > 0 ? FlowField.Form(gx, gy) : null;

        // The pens don't depend on each other, so they are drawn side by side.
        var layers = new InkLayer[separations.Count];
        var done = new double[separations.Count];
        Parallel.For(0, separations.Count, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var (ink, amount) = separations[i];
            int layerSeed = Seed.Derive(seed, i);
            var layerSettings = settings.Mode == ColourMode.Cmyk ? Vary(settings, layerSeed) : settings;
            var walker = new Walker(amount, importance, gx, gy, layerSettings, layerSeed, flow, form);
            var p = progress is null ? null : new SyncProgress(f =>
            {
                lock (done)
                {
                    done[i] = Math.Clamp(f, 0, 1);
                    double all = done.Sum();
                    int whole = Math.Min((int)all, separations.Count - 1);
                    progress.Report((whole, separations.Count, all - whole));
                }
            });
            // The darkest pen comes last and finishes the features.
            if (i == separations.Count - 1) walker.FinishFeaturesFrom = photo.Luminance();
            layers[i] = walker.Run(ink, layerSeed, p, ct);
        });

        return new Drawing
        {
            Width = image.Width,
            Height = image.Height,
            Layers = [.. layers],
            Settings = settings.Clone(),
            SeedText = seedText,
            Seed = seed,
            ImportanceSource = importance.Source,
            Models = importance.Models,
            SourcePath = sourcePath,
        };
    }

    /// <summary>
    /// The photo as it will be drawn: with a matte and <see cref="WalkerSettings.BackgroundKeep"/> below 1,
    /// the background is faded towards white paper (0 = removed), following the matte's soft edge so
    /// wispy hair fades out rather than being cut. Otherwise the photo unchanged.
    /// </summary>
    public static SourceImage Prepare(SourceImage image, ImportanceMap importance, WalkerSettings settings)
    {
        var fg = importance.Foreground;
        double keep = Math.Clamp(settings.BackgroundKeep, 0, 1);
        if (fg is null || keep >= 0.999 || fg.Width != image.Width || fg.Height != image.Height) return image;
        int n = image.Width * image.Height;
        var r = new float[n]; var g = new float[n]; var b = new float[n];
        for (int i = 0; i < n; i++)
        {
            // Fraction of the way to white: none on the person, (1 - keep) on full background.
            float t = (1 - fg.Data[i]) * (float)(1 - keep);
            r[i] = image.R.Data[i] + (1 - image.R.Data[i]) * t;
            g[i] = image.G.Data[i] + (1 - image.G.Data[i]) * t;
            b[i] = image.B.Data[i] + (1 - image.B.Data[i]) * t;
        }
        return new SourceImage(new Raster(image.Width, image.Height, r), new Raster(image.Width, image.Height, g), new Raster(image.Width, image.Height, b));
    }

    /// <summary>What the finished drawing is scored against: the prepared photo, with its colours as strong as they are drawn.</summary>
    public static SourceImage Target(SourceImage image, ImportanceMap importance, WalkerSettings settings) =>
        ColourStrength.Apply(Prepare(image, importance, settings), importance, settings);

    /// <summary>Each CMYK pen gets slightly different parameters, so the layers don't move in lockstep.</summary>
    static WalkerSettings Vary(WalkerSettings s, int seed)
    {
        var r = new Rng(seed ^ 0x5bd1e995);
        double v = s.LayerVariation;
        var c = s.Clone();
        c.TurnNoise *= 1 + v * r.Range(-1, 1);
        c.Momentum = Math.Clamp(c.Momentum + 0.5 * v * r.Range(-1, 1) * (1 - c.Momentum), 0, 0.99);
        c.BaseStep *= 1 + v * r.Range(-1, 1);
        c.Attraction *= 1 + v * r.Range(-1, 1);
        return c;
    }

    /// <summary>Progress that reports synchronously on the calling thread (Progress&lt;T&gt; would post).</summary>
    sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
