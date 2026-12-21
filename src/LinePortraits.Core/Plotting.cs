using System.Numerics;

namespace LinePortraits.Core;

/// <summary>A standard paper size, portrait (width ≤ height), in mm.</summary>
public sealed record PaperSize(string Name, double WidthMm, double HeightMm)
{
    public static readonly PaperSize[] All =
    [
        new("A5", 148, 210),
        new("A4", 210, 297),
        new("A3", 297, 420),
        new("A2", 420, 594),
        new("A1", 594, 841),
        new("US Letter", 215.9, 279.4),
        new("US Legal", 215.9, 355.6),
        new("Tabloid / Ledger", 279.4, 431.8),
        new("5 × 7 in", 127, 177.8),
        new("8 × 10 in", 203.2, 254),
        new("9 × 12 in (sketch pad)", 228.6, 304.8),
        new("11 × 14 in", 279.4, 355.6),
        new("Square 20 cm", 200, 200),
        new("Square 30 cm", 300, 300),
    ];

    /// <summary>The preset matching these dimensions (either orientation), if any.</summary>
    public static (PaperSize? Size, bool Landscape) Match(double w, double h)
    {
        foreach (var p in All)
        {
            if (Math.Abs(p.WidthMm - w) < 0.6 && Math.Abs(p.HeightMm - h) < 0.6) return (p, false);
            if (Math.Abs(p.WidthMm - h) < 0.6 && Math.Abs(p.HeightMm - w) < 0.6) return (p, true);
        }
        return (null, false);
    }
}

/// <summary>
/// A pen you can buy that works in an AxiDraw holder. <paramref name="LineMm"/> is the typical line on smooth
/// paper at a moderate speed, not just the nominal tip size: makers' sizes are approximate, fibre tips spread on
/// soft paper, and gel and rollerball lines get thinner when the plotter is fast. Measure a test plot to be sure.
/// </summary>
public sealed record PenSpec(string Brand, string Model, double LineMm, string Colours, bool Cmyk = false)
{
    public string Name => $"{Brand} {Model}";

    public static readonly PenSpec[] All =
    [
        // Pigment fineliners: archival, consistent; the usual choice for plotting.
        new("Sakura", "Pigma Micron 005", 0.20, "black, many colours"),
        new("Sakura", "Pigma Micron 01", 0.25, "black, many colours"),
        new("Sakura", "Pigma Micron 02", 0.30, "black, many colours"),
        new("Sakura", "Pigma Micron 03", 0.35, "black, many colours"),
        new("Sakura", "Pigma Micron 05", 0.45, "black, many colours"),
        new("Sakura", "Pigma Micron 08", 0.50, "black, many colours"),
        new("Staedtler", "Pigment Liner 0.1", 0.15, "black"),
        new("Staedtler", "Pigment Liner 0.3", 0.30, "black"),
        new("Staedtler", "Pigment Liner 0.5", 0.45, "black"),
        new("Staedtler", "Pigment Liner 0.8", 0.70, "black"),
        new("Uni", "Pin Fine Line 0.1", 0.15, "black, some colours"),
        new("Uni", "Pin Fine Line 0.3", 0.30, "black, some colours"),
        new("Uni", "Pin Fine Line 0.5", 0.45, "black, some colours"),
        new("Copic", "Multiliner 0.1", 0.15, "black, some colours"),
        new("Copic", "Multiliner 0.3", 0.30, "black, some colours"),
        new("Faber-Castell", "Pitt Artist Pen XS", 0.15, "black, many colours"),
        new("Faber-Castell", "Pitt Artist Pen S", 0.30, "black, many colours"),
        new("Faber-Castell", "Pitt Artist Pen F", 0.50, "black, many colours"),
        // Colour fineliners: the easy way to get cyan, magenta, yellow and black in the same pen.
        new("Stabilo", "point 88 fine", 0.40, "about 50 colours incl. turquoise, pink, yellow, black", Cmyk: true),
        new("Staedtler", "triplus fineliner", 0.30, "about 50 colours incl. light blue, magenta, yellow, black", Cmyk: true),
        new("Faber-Castell", "Grip Finepen 1416", 0.40, "about 20 colours incl. light blue, pink, yellow, black", Cmyk: true),
        // Gel and rollerball: rich, glossy lines; slow the plotter down.
        new("Pilot", "Precise V5", 0.30, "black, blue, red, some colours"),
        new("Pilot", "Precise V7", 0.50, "black, blue, red, some colours"),
        new("Pilot", "G-2 05", 0.30, "black, many colours"),
        new("Pilot", "G-2 07", 0.40, "black, many colours"),
        new("Sakura", "Gelly Roll 08 (fine)", 0.40, "many colours incl. white and metallics on dark paper"),
        new("Uni-ball", "Signo UM-151 0.38", 0.25, "black, many colours"),
        // Markers: bold, fast to plot.
        new("Sharpie", "Ultra Fine Point", 0.50, "black, many colours"),
        new("Sharpie", "Fine Point", 0.90, "black, many colours"),
    ];

    public static PenSpec? Find(string name) => All.FirstOrDefault(p => p.Name == name);
}

/// <summary>An AxiDraw model and its travel (the area the pen can reach), in mm, X along the long side.</summary>
public sealed record PlotterSpec(string Name, double TravelXMm, double TravelYMm)
{
    public static readonly PlotterSpec[] All =
    [
        new("AxiDraw V3 or SE/A4", 300, 218),
        new("AxiDraw V3/A3 or SE/A3", 430, 297),
        new("AxiDraw V3 XLX", 595, 218),
        new("AxiDraw SE/A2", 594, 432),
        new("AxiDraw SE/A1", 864, 594),
        new("AxiDraw MiniKit", 152, 101),
    ];

    public static PlotterSpec Find(string name) => All.FirstOrDefault(p => p.Name == name) ?? All[0];

    /// <summary>
    /// Null if the plotter can reach the whole drawing, else a warning. The pen starts at the paper's top-left
    /// corner, so the drawing's far corner must lie within the travel; portrait documents can be turned sideways
    /// (the AxiDraw software's auto-rotate does this).
    /// </summary>
    public string? Check(WalkerSettings s, int widthPx, int heightPx)
    {
        var l = PageLayout.Fit(s, widthPx, heightPx);
        double ex = l.OffsetXMm + widthPx * l.MmPerPx, ey = l.OffsetYMm + heightPx * l.MmPerPx;
        bool fits = (ex <= TravelXMm + 0.5 && ey <= TravelYMm + 0.5) || (ey <= TravelXMm + 0.5 && ex <= TravelYMm + 0.5);
        if (fits) return null;
        return $"The drawing reaches {ex:0} × {ey:0} mm from the paper's corner, more than the {Name}'s {TravelXMm:0} × {TravelYMm:0} mm travel even turned sideways. Use smaller paper or a wider border.";
    }
}

/// <summary>When each point of a plot is reached, and the totals.</summary>
public sealed class PlotTiming
{
    /// <summary>Per layer: seconds from the start of that pen's run to each point (the pen-up trip from home comes first).</summary>
    public required double[][] PointTimes { get; init; }
    /// <summary>Per layer: seconds for that pen, from home and back.</summary>
    public required double[] LayerSeconds { get; init; }
    public required double DrawMm { get; init; }
    public required double TravelMm { get; init; }
    public double TotalSeconds => LayerSeconds.Sum();
    public int PenChanges => Math.Max(0, LayerSeconds.Length - 1);

    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes:00} min" : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds:00} s" : $"{t.Seconds} s";
    }
}

/// <summary>
/// Estimates how long an AxiDraw takes to plot a drawing, with a motion model like a plotter's planner:
/// the pen slows for curves (junction deviation), accelerates and brakes at a fixed rate, and never exceeds
/// the set speed. Constants follow the AxiDraw software's defaults (top speed 8.7 in/s in its default
/// fine-resolution mode, 40 in/s² acceleration at 100%). It is an estimate, likely within 20–30%.
/// </summary>
public static class PlotSimulator
{
    public const double TopSpeedMmS = 220.9;      // 8.6979 in/s
    public const double TopAccelMmS2 = 1016;      // 40 in/s²
    public const double PenUpSpeedPct = 75;       // AxiDraw default
    public const double PenLiftSeconds = 0.3;     // raise or lower, with its settling delay
    const double JunctionDeviationMm = 0.05;

    public static PlotTiming Time(Drawing d)
    {
        var s = d.Settings;
        var l = PageLayout.Fit(s, d.Width, d.Height);
        double vDown = TopSpeedMmS * Math.Clamp(s.PenDownSpeed, 1, 100) / 100;
        double vUp = TopSpeedMmS * PenUpSpeedPct / 100;
        double a = TopAccelMmS2 * Math.Clamp(s.PlotAcceleration, 1, 100) / 100;

        var times = new double[d.Layers.Count][];
        var secs = new double[d.Layers.Count];
        double draw = 0, travel = 0;
        for (int li = 0; li < d.Layers.Count; li++)
        {
            var pts = d.Layers[li].Points;
            int n = pts.Count;
            var t = new double[n];
            if (n == 0) { times[li] = t; continue; }
            Vector2 Mm(int i) => new((float)(pts[i].X * l.MmPerPx + l.OffsetXMm), (float)(pts[i].Y * l.MmPerPx + l.OffsetYMm));

            // Pen-up from home to the start, lower the pen.
            double toStart = Mm(0).Length();
            double clock = Move(toStart, 0, 0, vUp, a) + PenLiftSeconds;
            travel += toStart;

            // Segment lengths and the speed allowed at each junction.
            var len = new double[Math.Max(0, n - 1)];
            var vj = new double[n];
            for (int i = 0; i < n - 1; i++) len[i] = Vector2.Distance(Mm(i), Mm(i + 1));
            for (int i = 1; i < n - 1; i++)
            {
                if (len[i - 1] < 1e-9 || len[i] < 1e-9) { vj[i] = vDown; continue; }
                var u1 = (Mm(i) - Mm(i - 1)) / (float)len[i - 1];
                var u2 = (Mm(i + 1) - Mm(i)) / (float)len[i];
                double cos = -Vector2.Dot(u1, u2);
                if (cos > 0.999999) { vj[i] = 0; continue; }          // full reversal
                if (cos < -0.999999) { vj[i] = vDown; continue; }     // straight on
                double sinHalf = Math.Sqrt(0.5 * (1 - cos));
                vj[i] = Math.Min(vDown, Math.Sqrt(a * JunctionDeviationMm * sinHalf / (1 - sinHalf)));
            }
            vj[0] = 0; vj[n - 1] = 0;
            // Forward and backward passes: what can be reached accelerating, and stopped in time.
            for (int i = 1; i < n; i++) vj[i] = Math.Min(vj[i], Math.Sqrt(vj[i - 1] * vj[i - 1] + 2 * a * len[i - 1]));
            for (int i = n - 2; i >= 0; i--) vj[i] = Math.Min(vj[i], Math.Sqrt(vj[i + 1] * vj[i + 1] + 2 * a * len[i]));

            t[0] = clock;
            for (int i = 0; i < n - 1; i++)
            {
                clock += Move(len[i], vj[i], vj[i + 1], vDown, a);
                draw += len[i];
                t[i + 1] = clock;
            }
            // Raise the pen, go home.
            double home = Mm(n - 1).Length();
            clock += PenLiftSeconds + Move(home, 0, 0, vUp, a);
            travel += home;
            times[li] = t;
            secs[li] = clock;
        }
        return new PlotTiming { PointTimes = times, LayerSeconds = secs, DrawMm = draw, TravelMm = travel };
    }

    /// <summary>Time to cover <paramref name="d"/> mm starting at v0 and ending at v1, accelerating at a up to vMax.</summary>
    static double Move(double d, double v0, double v1, double vMax, double a)
    {
        if (d <= 0) return 0;
        double vp = Math.Sqrt((2 * a * d + v0 * v0 + v1 * v1) / 2);
        if (vp <= vMax) return Math.Max(0, (vp - v0) / a) + Math.Max(0, (vp - v1) / a);
        double d1 = (vMax * vMax - v0 * v0) / (2 * a), d2 = (vMax * vMax - v1 * v1) / (2 * a);
        return (vMax - v0) / a + (vMax - v1) / a + Math.Max(0, d - d1 - d2) / vMax;
    }

    /// <summary>The pen's position (working px) and whether it is down, <paramref name="seconds"/> into a layer.</summary>
    public static (Vector2 Pos, bool Down, int Index) At(Drawing d, PlotTiming timing, int layer, double seconds)
    {
        var pts = d.Layers[layer].Points;
        var t = timing.PointTimes[layer];
        if (pts.Count == 0) return (Vector2.Zero, false, 0);
        var l = PageLayout.Fit(d.Settings, d.Width, d.Height);
        var home = new Vector2((float)(-l.OffsetXMm / l.MmPerPx), (float)(-l.OffsetYMm / l.MmPerPx));
        if (seconds < t[0])
        {
            double f = Math.Clamp(seconds / Math.Max(1e-6, t[0] - PenLiftSeconds), 0, 1);
            return (Vector2.Lerp(home, pts[0], (float)f), false, 0);
        }
        int n = pts.Count;
        if (seconds >= t[n - 1])
        {
            double f = Math.Clamp((seconds - t[n - 1] - PenLiftSeconds) / Math.Max(1e-6, timing.LayerSeconds[layer] - t[n - 1] - PenLiftSeconds), 0, 1);
            return (Vector2.Lerp(pts[n - 1], home, (float)f), false, n - 1);
        }
        int i = Array.BinarySearch(t, seconds);
        if (i < 0) i = ~i - 1;
        i = Math.Clamp(i, 0, n - 2);
        double g = (seconds - t[i]) / Math.Max(1e-9, t[i + 1] - t[i]);
        return (Vector2.Lerp(pts[i], pts[i + 1], (float)g), true, i);
    }
}
