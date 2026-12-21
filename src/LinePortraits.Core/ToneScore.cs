namespace LinePortraits.Core;

/// <summary>A part of the picture whose tone is checked (mask 0..1), and how much it counts.</summary>
public sealed record ToneRegion(string Name, Raster Mask, double Weight);

/// <summary>Mean darkness (0..1) of one region in the drawing and in the photo.</summary>
public sealed record RegionTone(string Name, double Drawing, double Photo, double Weight)
{
    /// <summary>Drawing minus photo: positive = too dark, negative = too light.</summary>
    public double Error => Drawing - Photo;
}

/// <summary>How closely a drawing's tone matches the photo, region by region.</summary>
public sealed record ToneReport(double Score, IReadOnlyList<RegionTone> Regions)
{
    /// <summary>One line per region, e.g. "Pupils      78% vs 90%  (−12)".</summary>
    public string Describe() => string.Join("\n", Regions.Select(r =>
    {
        int e = (int)Math.Round(r.Error * 100);
        string err = e > 0 ? $"+{e}" : e < 0 ? $"−{-e}" : "0";
        return $"{r.Name,-13}{r.Drawing * 100,4:F0}% vs {r.Photo * 100,3:F0}%  ({err})";
    }));
}

/// <summary>
/// Scores a drawing by tone: in each region, the mean darkness of the rendered ink against the mean
/// darkness of the photo (1 − mean of R, G, B). The score is the weighted root-mean-square error in
/// percentage points, so 0 is a perfect match and over-inking counts as much as under-inking.
/// It says nothing about style or likeness: two very different drawings can score the same.
/// </summary>
public static class ToneScore
{
    public static float[] PhotoDarkness(SourceImage img)
    {
        var d = new float[img.Width * img.Height];
        for (int i = 0; i < d.Length; i++)
            d[i] = 1 - (img.R.Data[i] + img.G.Data[i] + img.B.Data[i]) / 3;
        return d;
    }

    /// <summary>The drawing rendered with the real pen width at the working resolution, as darkness.</summary>
    public static float[] DrawingDarkness(Drawing d)
    {
        var r = InkRenderer.ForDrawing(d, 1.0);
        r.DrawAll(d);
        return r.Darkness();
    }

    public static ToneReport Measure(float[] drawing, float[] photo, IReadOnlyList<ToneRegion> regions)
    {
        var tones = new List<RegionTone>();
        double sum = 0, wsum = 0;
        foreach (var region in regions)
        {
            double m = 0, dd = 0, pp = 0;
            var mask = region.Mask.Data;
            for (int i = 0; i < mask.Length; i++)
            {
                float w = mask[i];
                if (w <= 0) continue;
                m += w; dd += w * drawing[i]; pp += w * photo[i];
            }
            if (m < 4) continue; // too small to measure
            var t = new RegionTone(region.Name, dd / m, pp / m, region.Weight);
            tones.Add(t);
            sum += region.Weight * t.Error * t.Error;
            wsum += region.Weight;
        }
        return new ToneReport(wsum > 0 ? Math.Sqrt(sum / wsum) * 100 : 0, tones);
    }

    /// <summary>Without a face: the whole picture plus a 3×3 grid, so tone is matched evenly.</summary>
    public static IReadOnlyList<ToneRegion> DefaultRegions(int w, int h)
    {
        var list = new List<ToneRegion> { new("Whole", new Raster(w, h, 1f), 2) };
        string[] rows = ["Top", "Middle", "Bottom"], cols = ["left", "centre", "right"];
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
            {
                var m = new Raster(w, h);
                for (int y = r * h / 3; y < (r + 1) * h / 3; y++)
                    for (int x = c * w / 3; x < (c + 1) * w / 3; x++)
                        m[x, y] = 1;
                list.Add(new ToneRegion($"{rows[r]} {cols[c]}", m, 1));
            }
        return list;
    }
}
