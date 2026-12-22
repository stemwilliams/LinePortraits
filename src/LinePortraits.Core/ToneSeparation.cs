namespace LinePortraits.Core;

/// <summary>
/// Pulls apart neighbouring areas of similar tone (jaw and neck, nose and cheek, forehead and hair), which a
/// line drawing otherwise merges into one even grey. Each point's brightness is compared with the average
/// around it, at the scale of the face's forms, and the difference is stretched; the average itself stays.
/// </summary>
public static class ToneSeparation
{
    public static SourceImage Apply(SourceImage img, ImportanceMap map, double amount)
    {
        if (amount <= 0) return img;
        int w = img.Width, h = img.Height, n = w * h;
        var lum = img.Luminance();
        // Averages are taken within the person only: a bright or dark background would leave a halo along the outline.
        var mask = map.Foreground is { } fg && fg.Width == w && fg.Height == h ? fg : new Raster(w, h, 1f);
        double unit = map.EyeWidth > 0 ? map.EyeWidth : Math.Max(w, h) * 0.06;
        var small = Average(unit * 0.6);
        var large = Average(unit * 1.8);

        var change = new float[n];
        for (int i = 0; i < n; i++)
        {
            float d = 0.5f * (lum.Data[i] - small.Data[i]) + (lum.Data[i] - large.Data[i]);
            // Soft limit: gentle shading is what needs help; edges that are already strong mustn't blow out.
            float c = 0.28f * MathF.Tanh((float)(1.5 * amount) * d / 0.28f);
            // It is the middle tones that merge. Light skin has no room to go lighter without losing its tone
            // and colour altogether, and dark hair would only fill in solid.
            float room = c > 0 ? (0.85f - lum.Data[i]) / 0.4f : (lum.Data[i] - 0.1f) / 0.4f;
            change[i] = mask.Data[i] * c * Math.Clamp(room, 0f, 1f);
        }
        return Relight(img, lum, change, keepColour: true);

        Raster Average(double sigma)
        {
            var sum = new Raster(w, h);
            for (int i = 0; i < n; i++) sum.Data[i] = lum.Data[i] * mask.Data[i];
            sum = sum.Blur(sigma);
            var weight = mask.Blur(sigma);
            for (int i = 0; i < n; i++) sum.Data[i] = weight.Data[i] > 0.01f ? sum.Data[i] / weight.Data[i] : lum.Data[i];
            return sum;
        }
    }

    /// <summary>
    /// Change the brightness by the given amounts. Colours keep their hue; lightening blends towards white,
    /// or with keepColour brightens the colour itself as far as it goes first, so skin isn't bleached.
    /// </summary>
    internal static SourceImage Relight(SourceImage img, Raster lum, float[] change, bool keepColour = false)
    {
        var r = (float[])img.R.Data.Clone(); var g = (float[])img.G.Data.Clone(); var b = (float[])img.B.Data.Clone();
        for (int i = 0; i < change.Length; i++)
        {
            if (change[i] == 0) continue;
            float old = lum.Data[i], now = Math.Clamp(old + change[i], 0.02f, 1f);
            if (now <= old)
            {
                float k = now / Math.Max(old, 1e-3f);
                r[i] *= k; g[i] *= k; b[i] *= k;
            }
            else
            {
                if (keepColour)
                {
                    float top = Math.Max(r[i], Math.Max(g[i], b[i]));
                    float gain = Math.Max(1, Math.Min(now / Math.Max(old, 1e-3f), 1 / Math.Max(top, 1e-3f)));
                    r[i] *= gain; g[i] *= gain; b[i] *= gain;
                    old = Math.Min(now, old * gain);
                }
                float k = (now - old) / Math.Max(1 - old, 1e-3f); // towards white
                r[i] += (1 - r[i]) * k; g[i] += (1 - g[i]) * k; b[i] += (1 - b[i]) * k;
            }
        }
        return new SourceImage(new Raster(img.Width, img.Height, r), new Raster(img.Width, img.Height, g), new Raster(img.Width, img.Height, b));
    }
}
