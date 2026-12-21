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

    /// <summary>The plot log: everything needed to reproduce this drawing.</summary>
    public string ToLogJson() => JsonSerializer.Serialize(new
    {
        CreatedUtc,
        SourcePath,
        SeedText,
        Seed,
        ImportanceSource,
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
        int seed = Seed.FromText(seedText);
        var lum = image.Luminance().Blur(1.0);
        var (gx, gy) = Gradients.Sobel(lum);
        var separations = Separation.Separate(image, settings);
        // Strand directions, only needed where hair is known.
        var flow = importance.Hair is not null && settings.HairFlow > 0
            ? importance.Flow ?? FlowField.FromGradients(gx, gy, Math.Max(image.Width, image.Height) * 0.012)
            : null;

        var layers = new List<InkLayer>();
        for (int i = 0; i < separations.Count; i++)
        {
            var (ink, amount) = separations[i];
            int layerSeed = Seed.Derive(seed, i);
            var layerSettings = settings.Mode == ColourMode.Cmyk ? Vary(settings, layerSeed) : settings;
            var walker = new Walker(amount, importance, gx, gy, layerSettings, layerSeed, flow);
            int li = i;
            var p = progress is null ? null : new SyncProgress(f => progress.Report((li, separations.Count, f)));
            layers.Add(walker.Run(ink, layerSeed, p, ct));
        }

        return new Drawing
        {
            Width = image.Width,
            Height = image.Height,
            Layers = layers,
            Settings = settings.Clone(),
            SeedText = seedText,
            Seed = seed,
            ImportanceSource = importance.Source,
            SourcePath = sourcePath,
        };
    }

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
