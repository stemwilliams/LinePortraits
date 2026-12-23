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
    /// <summary>0..1 hair mask (from face parsing), where the line follows the strands. Null = no hair known.</summary>
    public Raster? Hair { get; init; }
    /// <summary>Strand directions measured on the full-resolution photo; null = estimate from the working image.</summary>
    public FlowField? Flow { get; init; }
    /// <summary>Regions (pupils, lids, face, hair…) used to score a drawing's tone; null = a plain grid.</summary>
    public IReadOnlyList<ToneRegion>? Regions { get; init; }
    /// <summary>0..1: the eyes, nostrils and mouth, for the Feature detail pass (brows about 0.3: sharpened, not traced). Null = no face.</summary>
    public Raster? Features { get; init; }
    /// <summary>0..1: the eyes between the lids, the iris (with the pupil) and the lips, for Colour strength. Null = no face.</summary>
    public Raster? Eyes { get; init; }
    public Raster? Iris { get; init; }
    public Raster? Lips { get; init; }
    /// <summary>The 68 face landmarks, in px. Null = no face.</summary>
    public System.Numerics.Vector2[]? Landmarks { get; init; }
    /// <summary>One face-part label per pixel, from face parsing. Null = not parsed.</summary>
    public byte[]? Parts { get; init; }
    /// <summary>Width of an eye in px: the scale of the features.</summary>
    public double EyeWidth { get; init; }
    /// <summary>0..1 matte: 1 = the person, 0 = background (from portrait matting). Null = no matte.</summary>
    public Raster? Foreground { get; set; }
    /// <summary>The models that made this map, e.g. "YuNet, LBF 68-point, BiSeNet ResNet34", for the plot log.</summary>
    public string Models { get; set; } = "";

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

/// <summary>
/// Local stroke direction of the image's texture (hair strands), from the smoothed structure tensor
/// of the gradients. Direction is an orientation (0..π): a line may run along it either way.
/// </summary>
public sealed class FlowField
{
    /// <summary>Strand orientation in radians, perpendicular to the dominant gradient.</summary>
    public Raster Angle { get; }
    /// <summary>0..1: how clearly one direction dominates (0 = no clear direction).</summary>
    public Raster Coherence { get; }

    FlowField(Raster angle, Raster coherence) { Angle = angle; Coherence = coherence; }

    /// <summary>From gradients at the working resolution: coarse, finds tone edges more than strands.</summary>
    public static FlowField FromGradients(Raster gx, Raster gy, double sigma)
    {
        int w = gx.Width, h = gx.Height, n = w * h;
        var jxx = new Raster(w, h); var jxy = new Raster(w, h); var jyy = new Raster(w, h);
        for (int i = 0; i < n; i++)
        {
            float x = gx.Data[i], y = gy.Data[i];
            jxx.Data[i] = x * x; jxy.Data[i] = x * y; jyy.Data[i] = y * y;
        }
        return FromTensor(jxx.Blur(sigma), jxy.Blur(sigma), jyy.Blur(sigma));
    }

    /// <summary>
    /// The form of the face and body: the direction of constant brightness (along cheeks, round the nose,
    /// down the neck), from the gradients' structure tensor smoothed at two broad scales. The broad scale
    /// fills in flat areas, so every pixel has a direction; coherence says how clear it is.
    /// </summary>
    public static FlowField Form(Raster gx, Raster gy)
    {
        int w = gx.Width, h = gx.Height, n = w * h;
        double L = Math.Max(w, h);
        var jxx = new Raster(w, h); var jxy = new Raster(w, h); var jyy = new Raster(w, h);
        for (int i = 0; i < n; i++)
        {
            float x = gx.Data[i], y = gy.Data[i];
            jxx.Data[i] = x * x; jxy.Data[i] = x * y; jyy.Data[i] = y * y;
        }
        Raster Sum(Raster m)
        {
            var a = m.Blur(L * 0.02); var b = m.Blur(L * 0.07);
            var o = new Raster(w, h);
            for (int i = 0; i < n; i++) o.Data[i] = a.Data[i] + 0.5f * b.Data[i];
            return o;
        }
        return FromTensor(Sum(jxx), Sum(jxy), Sum(jyy));
    }

    /// <summary>From an already smoothed structure tensor (gx², gx·gy, gy²), e.g. computed at a higher resolution.</summary>
    public static FlowField FromTensor(Raster jxx, Raster jxy, Raster jyy)
    {
        int w = jxx.Width, h = jxx.Height, n = w * h;
        var angle = new Raster(w, h); var coh = new Raster(w, h);
        for (int i = 0; i < n; i++)
        {
            float a = jxx.Data[i], b = jxy.Data[i], c = jyy.Data[i];
            float gradientAngle = 0.5f * MathF.Atan2(2 * b, a - c);
            angle.Data[i] = gradientAngle + MathF.PI / 2;
            float trace = a + c;
            coh.Data[i] = trace > 1e-9f ? MathF.Sqrt((a - c) * (a - c) + 4 * b * b) / trace : 0;
        }
        return new FlowField(angle, coh);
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
