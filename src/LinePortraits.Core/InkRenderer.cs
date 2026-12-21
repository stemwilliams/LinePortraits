using System.Numerics;

namespace LinePortraits.Core;

/// <summary>How the working image maps onto paper.</summary>
public readonly record struct PageLayout(double MmPerPx, double OffsetXMm, double OffsetYMm, double PaperWidthMm, double PaperHeightMm)
{
    public static PageLayout Fit(WalkerSettings s, int widthPx, int heightPx)
    {
        double availW = s.PaperWidthMm - 2 * s.MarginMm, availH = s.PaperHeightMm - 2 * s.MarginMm;
        double mmPerPx = Math.Min(availW / widthPx, availH / heightPx);
        double ox = (s.PaperWidthMm - widthPx * mmPerPx) / 2, oy = (s.PaperHeightMm - heightPx * mmPerPx) / 2;
        return new PageLayout(mmPerPx, ox, oy, s.PaperWidthMm, s.PaperHeightMm);
    }
}

/// <summary>
/// Software preview renderer. Inks multiply like real transparent pen ink (cyan over yellow = green),
/// which WPF's normal alpha blending can't do. Supports incremental drawing for the replay animation.
/// </summary>
public sealed class InkRenderer
{
    public int Width { get; }
    public int Height { get; }
    readonly float[] _rgb;
    readonly double _scale;      // output px per working px
    readonly double _halfWidth;  // line half-width in output px
    double _ox, _oy;             // top-left of the rendered window, in working px
    public float Opacity { get; set; } = 0.88f;

    /// <summary>Render only a window of the drawing (working px), e.g. a close-up of the eyes.</summary>
    public static InkRenderer ForWindow(Drawing d, double scale, double x, double y, double w, double h)
    {
        var layout = PageLayout.Fit(d.Settings, d.Width, d.Height);
        double outPxPerMm = scale / layout.MmPerPx;
        return new InkRenderer((int)Math.Ceiling(w), (int)Math.Ceiling(h), scale, d.Settings.PenWidthMm * outPxPerMm) { _ox = x, _oy = y };
    }

    /// <param name="scale">Output pixels per working pixel.</param>
    /// <param name="lineWidthPx">Pen width in output pixels.</param>
    public InkRenderer(int workingWidth, int workingHeight, double scale, double lineWidthPx)
    {
        _scale = scale;
        Width = Math.Max(1, (int)Math.Round(workingWidth * scale));
        Height = Math.Max(1, (int)Math.Round(workingHeight * scale));
        _halfWidth = Math.Max(0.35, lineWidthPx / 2);
        _rgb = new float[Width * Height * 3];
        Clear();
    }

    /// <summary>Scale and pen width that match the physical pen on the chosen paper.</summary>
    public static InkRenderer ForDrawing(Drawing d, double scale)
    {
        var layout = PageLayout.Fit(d.Settings, d.Width, d.Height);
        double outPxPerMm = scale / layout.MmPerPx;
        return new InkRenderer(d.Width, d.Height, scale, d.Settings.PenWidthMm * outPxPerMm);
    }

    public void Clear() => Array.Fill(_rgb, 1f);

    public void DrawAll(Drawing d)
    {
        foreach (var l in d.Layers) DrawRange(l.Ink, l.Points, 0, l.Points.Count - 1);
    }

    /// <summary>Draw segments starting at point index <paramref name="from"/> up to (not past) <paramref name="to"/>.</summary>
    public void DrawRange(InkSpec ink, IReadOnlyList<Vector2> pts, int from, int to)
    {
        float ir = ink.R / 255f, ig = ink.G / 255f, ib = ink.B / 255f;
        to = Math.Min(to, pts.Count - 1);
        for (int i = Math.Max(0, from); i < to; i++)
            Segment((pts[i].X - _ox) * _scale, (pts[i].Y - _oy) * _scale, (pts[i + 1].X - _ox) * _scale, (pts[i + 1].Y - _oy) * _scale, ir, ig, ib);
    }

    void Segment(double x0, double y0, double x1, double y1, float ir, float ig, float ib)
    {
        double hw = _halfWidth;
        int minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, x1) - hw - 1));
        int maxX = Math.Min(Width - 1, (int)Math.Ceiling(Math.Max(x0, x1) + hw + 1));
        int minY = Math.Max(0, (int)Math.Floor(Math.Min(y0, y1) - hw - 1));
        int maxY = Math.Min(Height - 1, (int)Math.Ceiling(Math.Max(y0, y1) + hw + 1));
        double dx = x1 - x0, dy = y1 - y0, len2 = dx * dx + dy * dy;

        for (int y = minY; y <= maxY; y++)
        {
            double py = y + 0.5;
            for (int x = minX; x <= maxX; x++)
            {
                double px = x + 0.5;
                // Distance to the segment, excluding the start cap so joints aren't double-inked.
                double t = len2 > 1e-9 ? ((px - x0) * dx + (py - y0) * dy) / len2 : 0;
                if (t <= 0 && len2 > 1e-9) continue;
                t = Math.Min(1, t);
                double ex = px - (x0 + t * dx), ey = py - (y0 + t * dy);
                double dist = Math.Sqrt(ex * ex + ey * ey);
                float a = (float)Math.Clamp(hw + 0.5 - dist, 0, 1) * Opacity;
                if (a <= 0) continue;
                int i = (y * Width + x) * 3;
                _rgb[i] *= 1 - a * (1 - ir);
                _rgb[i + 1] *= 1 - a * (1 - ig);
                _rgb[i + 2] *= 1 - a * (1 - ib);
            }
        }
    }

    /// <summary>Per-pixel darkness, 1 − mean of R, G, B (0 = paper, 1 = black).</summary>
    public float[] Darkness()
    {
        var d = new float[Width * Height];
        for (int i = 0; i < d.Length; i++)
            d[i] = 1 - (_rgb[i * 3] + _rgb[i * 3 + 1] + _rgb[i * 3 + 2]) / 3;
        return d;
    }

    /// <summary>Copy to a BGRA32 buffer (WPF / OpenCV friendly).</summary>
    public void CopyToBgra(byte[] dst)
    {
        Parallel.For(0, Height, y =>
        {
            for (int x = 0, i = y * Width * 3, o = y * Width * 4; x < Width; x++, i += 3, o += 4)
            {
                dst[o] = (byte)(_rgb[i + 2] * 255 + 0.5f);
                dst[o + 1] = (byte)(_rgb[i + 1] * 255 + 0.5f);
                dst[o + 2] = (byte)(_rgb[i] * 255 + 0.5f);
                dst[o + 3] = 255;
            }
        });
    }
}
