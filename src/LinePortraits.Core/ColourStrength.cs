namespace LinePortraits.Core;

/// <summary>
/// Brings out muted colours (the Colour strength setting, CMYK only). The black pen draws whatever is grey in a
/// colour, and blue-grey eyes, rose lips and ash-blonde hair are mostly grey in a photo's numbers, so they came
/// out black. Colours that have a hue get more of it and less black; greys and near-blacks (pupils, lashes,
/// black hair) stay as they are.
/// </summary>
public static class ColourStrength
{
    public static SourceImage Apply(SourceImage img, ImportanceMap map, WalkerSettings settings)
    {
        double amount = Math.Clamp(settings.ColourStrength, 0, 1);
        if (settings.Mode != ColourMode.Cmyk || amount <= 0) return img;
        int n = img.Width * img.Height;
        var r = (float[])img.R.Data.Clone(); var g = (float[])img.G.Data.Clone(); var b = (float[])img.B.Data.Clone();
        var eye = IrisColour(img, map);
        for (int i = 0; i < n; i++)
        {
            double lips = map.Lips?.Data[i] ?? 0, hair = map.Hair?.Data[i] ?? 0, iris = eye is null ? 0 : map.Iris!.Data[i];
            double x = r[i], y = g[i], z = b[i];
            double top = Math.Max(x, Math.Max(y, z)), low = Math.Min(x, Math.Min(y, z));
            if (top < 0.02) continue;
            double sat = Math.Clamp((top - low) / top, 0, 1);

            // How much more colour, and how much lighter, each part gets.
            double colour = Mix(Mix(0.2, 0.6, hair), 1.0, lips), light = Mix(Mix(0.3, 0.95, hair), 0.8, lips);
            double hue = Mix(Smooth(sat, 0.03, 0.14), Smooth(sat, 0.1, 0.24), hair); // grey hair in warm light isn't blond
            double room = Mix(Smooth(top, 0.2, 0.45), Smooth(top, 0.16, 0.4), hair); // near-black stays black
            colour *= 1 - 0.8 * Smooth(sat, 0.3, 0.55); // strong already: red hair mustn't turn orange
            light *= 1 - 0.5 * Smooth(sat, 0.3, 0.55) * hair;
            double newSat = Math.Max(sat, Math.Min(0.64, Math.Pow(Math.Max(sat, 1e-4), 1 - Math.Min(0.9, colour * amount) * hue)));
            double newTop = Math.Pow(top, 1 - Math.Min(0.85, light * amount) * hue * room);
            double span = top - low;
            double Set(double v) => newTop * (1 - newSat * (span > 1e-6 ? (top - v) / span : 0));
            (x, y, z) = (Set(x), Set(y), Set(z));

            if (iris > 0.01 && eye is { } e)
            {
                // One colour for the whole iris, shaded as the photo shades it: single pixels there are mostly
                // noise. The pupil stays black, and any white of the eye inside the disc stays white.
                double shade = Math.Clamp(0.3 * r[i] + 0.59 * g[i] + 0.11 * b[i], 0, 1);
                double part = iris * Math.Min(1, 1.6 * amount) * Smooth(shade, 0.35 * e.Shade, 0.75 * e.Shade) * (1 - Smooth(shade, 1.5 * e.Shade, 2.2 * e.Shade));
                double lit = Math.Clamp(e.Top * shade / e.Shade, 0, 1);
                x = Mix(x, lit * e.R, part); y = Mix(y, lit * e.G, part); z = Mix(z, lit * e.B, part);
            }
            r[i] = (float)Math.Clamp(x, 0, 1); g[i] = (float)Math.Clamp(y, 0, 1); b[i] = (float)Math.Clamp(z, 0, 1);
        }
        return new SourceImage(new Raster(img.Width, img.Height, r), new Raster(img.Width, img.Height, g), new Raster(img.Width, img.Height, b));
    }

    /// <summary>
    /// Undo the darkening of irises and lips by Tone separation and Feature detail: both see a dark shape on
    /// light skin and push it towards black, which leaves no colour to bring out.
    /// </summary>
    public static SourceImage Restore(SourceImage img, SourceImage before, ImportanceMap map, WalkerSettings settings)
    {
        float amount = (float)Math.Clamp(2 * settings.ColourStrength, 0, 1);
        if (settings.Mode != ColourMode.Cmyk || amount <= 0 || map.Iris is not { } iris || map.Lips is not { } lips) return img;
        Raster Back(Raster now, Raster old)
        {
            var d = (float[])now.Data.Clone();
            for (int i = 0; i < d.Length; i++) d[i] += (old.Data[i] - d[i]) * amount * Math.Max(iris.Data[i], lips.Data[i]);
            return new Raster(now.Width, now.Height, d);
        }
        return new SourceImage(Back(img.R, before.R), Back(img.G, before.G), Back(img.B, before.B));
    }

    /// <summary>A hue (largest channel 1), how light to draw it, and the iris's own average brightness in the photo.</summary>
    sealed record EyeColour(double R, double G, double B, double Top, double Shade);

    /// <summary>
    /// The colour of the irises, both eyes together. In a photo they are nearly grey, and in warm light a blue iris
    /// is recorded as plain grey, so stretching the recorded colour gives a random hue. Instead the balance of blue
    /// and red decides between the colours eyes have (blue, green, brown), and that is drawn. Null when unclear.
    /// </summary>
    static EyeColour? IrisColour(SourceImage img, ImportanceMap map)
    {
        if (map.Iris is not { } iris || map.EyeWidth < 24) return null; // too few pixels to tell
        var lum = img.Luminance();
        var at = Enumerable.Range(0, iris.Data.Length)
            .Where(i => iris.Data[i] > 0.8f && !(map.Protect?.Data[i] > 0.5f)).OrderBy(i => lum.Data[i]).ToList();
        if (at.Count < 30) return null;
        at = at.Skip(at.Count * 35 / 100).Take(at.Count * 45 / 100).ToList(); // between the pupil and the highlights
        double r = at.Average(i => img.R.Data[i]), g = at.Average(i => img.G.Data[i]), b = at.Average(i => img.B.Data[i]);
        double shade = at.Average(i => lum.Data[i]), top = Math.Max(r, Math.Max(g, b));
        if (shade < 0.1) return null; // too dark to tell
        double cool = (Math.Max(g, b) - r) / top, warm = (r - b) / top, green = Smooth((g - b) / top, 0.05, 0.14);
        if (cool > 0.005 && warm < 0.06)
        {
            double k = Smooth(cool, 0.005, 0.04); // barely cool: only a little colour
            return new EyeColour(1 - k * Mix(0.62, 0.45, green), 1 - k * Mix(0.26, 0, green), 1 - k * Mix(0, 0.45, green), Math.Max(top, 0.74), shade);
        }
        if (warm > 0.15)
        {
            double k = Smooth(warm, 0.15, 0.35);
            return new EyeColour(1, 1 - 0.36 * k, 1 - 0.65 * k, Math.Max(top, 0.42), shade); // brown is dark in life too
        }
        return null;
    }

    static double Mix(double a, double b, double t) => a + (b - a) * t;
    static double Smooth(double v, double from, double to) { double t = Math.Clamp((v - from) / (to - from), 0, 1); return t * t * (3 - 2 * t); }
}
