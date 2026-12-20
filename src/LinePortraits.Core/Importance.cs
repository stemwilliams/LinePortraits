namespace LinePortraits.Core;

/// <summary>
/// Where the likeness lives. Importance w is 0..1 per pixel; Protect marks pixels that must stay
/// un-inked (eye catchlights). Either may come from face landmarks, an edge-density fallback, or a PNG.
/// </summary>
public sealed class ImportanceMap
{
    public Raster Weight { get; }
    public Raster? Protect { get; }
    public string Source { get; }

    public ImportanceMap(Raster weight, Raster? protect, string source)
    {
        Weight = weight; Protect = protect; Source = source;
    }

    /// <summary>Flat map: every pixel equally (un)important. Strength then does nothing.</summary>
    public static ImportanceMap Uniform(int w, int h) => new(new Raster(w, h, 0f), null, "none");

    /// <summary>
    /// Fallback when no face is found: blurred edge density, rescaled so the busiest areas reach ~1
    /// and the quietest ~0.05.
    /// </summary>
    public static ImportanceMap EdgeDensity(Raster luminance)
    {
        var (gx, gy) = Gradients.Sobel(luminance);
        var mag = new Raster(luminance.Width, luminance.Height);
        for (int i = 0; i < mag.Data.Length; i++)
            mag.Data[i] = MathF.Sqrt(gx.Data[i] * gx.Data[i] + gy.Data[i] * gy.Data[i]);
        var blurred = mag.Blur(Math.Max(luminance.Width, luminance.Height) * 0.03);
        var sorted = (float[])blurred.Data.Clone();
        Array.Sort(sorted);
        float lo = sorted[(int)(sorted.Length * 0.05)], hi = sorted[(int)(sorted.Length * 0.98)];
        float range = Math.Max(1e-6f, hi - lo);
        for (int i = 0; i < blurred.Data.Length; i++)
            blurred.Data[i] = 0.05f + 0.95f * Math.Clamp((blurred.Data[i] - lo) / range, 0f, 1f);
        return new ImportanceMap(blurred, null, "edge-density");
    }
}

public static class Gradients
{
    public static (Raster gx, Raster gy) Sobel(Raster src)
    {
        int w = src.Width, h = src.Height;
        var gx = new Raster(w, h); var gy = new Raster(w, h);
        Parallel.For(0, h, y =>
        {
            int ym = Math.Max(y - 1, 0), yp = Math.Min(y + 1, h - 1);
            for (int x = 0; x < w; x++)
            {
                int xm = Math.Max(x - 1, 0), xp = Math.Min(x + 1, w - 1);
                float tl = src[xm, ym], t = src[x, ym], tr = src[xp, ym];
                float l = src[xm, y], r = src[xp, y];
                float bl = src[xm, yp], b = src[x, yp], br = src[xp, yp];
                gx[x, y] = ((tr + 2 * r + br) - (tl + 2 * l + bl)) / 8f;
                gy[x, y] = ((bl + 2 * b + br) - (tl + 2 * t + tr)) / 8f;
            }
        });
        return (gx, gy);
    }
}
