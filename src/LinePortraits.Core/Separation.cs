namespace LinePortraits.Core;

/// <summary>A drawing layer: one pen, one continuous line.</summary>
public sealed record InkSpec(string Name, byte R, byte G, byte B)
{
    public static readonly InkSpec Cyan = new("cyan", 0, 166, 228);
    public static readonly InkSpec Magenta = new("magenta", 228, 0, 132);
    public static readonly InkSpec Yellow = new("yellow", 255, 226, 0);
    public static readonly InkSpec Black = new("black", 30, 30, 34);
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";
}

public static class Separation
{
    /// <summary>
    /// Ink amount (0..1, 1 = full ink) for each layer, in plotting order.
    /// Mono: one black layer from luminance. CMYK: naive CMY with grey component replacement.
    /// </summary>
    public static List<(InkSpec ink, Raster amount)> Separate(SourceImage img, WalkerSettings s)
    {
        if (s.Mode == ColourMode.Mono)
        {
            var lum = img.Luminance();
            for (int i = 0; i < lum.Data.Length; i++) lum.Data[i] = 1f - lum.Data[i];
            return [(InkSpec.Black, lum)];
        }

        int w = img.Width, h = img.Height;
        var c = new Raster(w, h); var m = new Raster(w, h); var y = new Raster(w, h); var k = new Raster(w, h);
        float bg = (float)Math.Clamp(s.BlackGeneration, 0, 1);
        for (int i = 0; i < c.Data.Length; i++)
        {
            float cc = 1 - img.R.Data[i], mm = 1 - img.G.Data[i], yy = 1 - img.B.Data[i];
            float kk = Math.Min(cc, Math.Min(mm, yy)) * bg;
            // Remove the black component from the colour inks (UCR), renormalised.
            float inv = kk < 0.999f ? 1f / (1 - kk) : 0f;
            c.Data[i] = (cc - kk) * inv;
            m.Data[i] = (mm - kk) * inv;
            y.Data[i] = (yy - kk) * inv;
            k.Data[i] = kk;
        }
        return [(InkSpec.Cyan, c), (InkSpec.Magenta, m), (InkSpec.Yellow, y), (InkSpec.Black, k)];
    }
}
