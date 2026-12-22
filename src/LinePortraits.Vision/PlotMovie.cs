using System.Runtime.Versioning;
using LinePortraits.Core;

namespace LinePortraits.Vision;

/// <summary>
/// Turns the plot simulation into a movie: the sheet of paper filling the frame, the line growing on it
/// in plotting order. It starts slowly enough to follow the pen, speeds up, and ends on the finished drawing.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PlotMovie
{
    public const int Fps = 30;
    const int ShortSide = 1080, LongSide = 1920;
    const double EndHold = 2.5, PenChangePause = 0.5; // seconds
    const double Ramp = 0.25, StartSpeed = 0.004;     // the first quarter speeds up, from this fraction of full speed

    /// <summary>Render <paramref name="d"/> being plotted, <paramref name="seconds"/> long in all, to an .mp4.</summary>
    public static void Write(Drawing d, string path, double seconds = 30, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var timing = PlotSimulator.Time(d);
        var layout = PageLayout.Fit(d.Settings, d.Width, d.Height);
        double pxPerMm = Math.Min(ShortSide / Math.Min(layout.PaperWidthMm, layout.PaperHeightMm), LongSide / Math.Max(layout.PaperWidthMm, layout.PaperHeightMm));
        int width = Even(layout.PaperWidthMm * pxPerMm), height = Even(layout.PaperHeightMm * pxPerMm);

        var ink = InkRenderer.ForDrawing(d, layout.MmPerPx * pxPerMm);
        var inkBuf = new byte[ink.Width * ink.Height * 4];
        int left = Math.Clamp((int)Math.Round(layout.OffsetXMm * pxPerMm), 0, Math.Max(0, width - ink.Width));
        int top = Math.Clamp((int)Math.Round(layout.OffsetYMm * pxPerMm), 0, Math.Max(0, height - ink.Height));
        int copyW = Math.Min(ink.Width, width - left), copyH = Math.Min(ink.Height, height - top);
        var frame = new byte[width * height * 4];

        int changes = d.Layers.Count - 1;
        int hold = (int)(EndHold * Fps), pause = (int)(PenChangePause * Fps);
        int drawing = Math.Max(Fps, (int)(seconds * Fps) - hold - changes * pause);
        int total = drawing + changes * pause + hold, done = 0;

        // Written beside the target and moved into place, so a cancelled run never leaves a broken movie.
        string temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $"~{Guid.NewGuid():N}.mp4");
        try
        {
            using (var mp4 = new Mp4Writer(temp, width, height, Fps, (int)(width * (long)height * 6)))
            {
                int layer = 0, index = 0;
                double layerStart = 0, ring = 1;
                (double X, double Y) last = default;
                bool haveLast = false;

                for (int f = 1; f <= drawing; f++)
                {
                    double t = f == drawing ? timing.TotalSeconds : timing.TotalSeconds * Progress((double)f / drawing);
                    // Finish any pens whose run ends within this frame.
                    while (layer < d.Layers.Count - 1 && t >= layerStart + timing.LayerSeconds[layer])
                    {
                        var l = d.Layers[layer];
                        ink.DrawRange(l.Ink, l.Points, index, l.Points.Count - 1);
                        layerStart += timing.LayerSeconds[layer];
                        layer++; index = 0; haveLast = false;
                        Compose();
                        for (int i = 0; i < pause; i++) Emit();
                    }
                    var now = d.Layers[layer];
                    var (pos, down, to) = PlotSimulator.At(d, timing, layer, t - layerStart);
                    if (f == drawing) to = now.Points.Count - 1;
                    if (to > index) { ink.DrawRange(now.Ink, now.Points, index, to); index = to; }
                    Compose();

                    // The ring marks the pen while the eye can follow it, and fades as it gets too fast.
                    double x = pos.X * layout.MmPerPx + layout.OffsetXMm, y = pos.Y * layout.MmPerPx + layout.OffsetYMm;
                    double jump = haveLast ? Math.Sqrt((x - last.X) * (x - last.X) + (y - last.Y) * (y - last.Y)) : 0;
                    ring = haveLast ? ring + (Math.Clamp((18 - jump) / 12, 0, 1) - ring) * 0.2 : 1;
                    (last, haveLast) = ((x, y), true);
                    if (f < drawing && ring > 0.03) Ring(x * pxPerMm, y * pxPerMm, 2.2 * pxPerMm, down, now.Ink, ring);
                    Emit();
                }
                Compose();
                for (int i = 0; i < hold; i++) Emit();
                mp4.Finish();

                void Emit()
                {
                    ct.ThrowIfCancellationRequested();
                    mp4.Write(frame);
                    if (++done % 10 == 0) progress?.Report((double)done / total);
                }
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }

        void Compose()
        {
            ink.CopyToBgra(inkBuf);
            Array.Fill(frame, (byte)255);
            for (int y = 0; y < copyH; y++)
                Buffer.BlockCopy(inkBuf, y * ink.Width * 4, frame, ((y + top) * width + left) * 4, copyW * 4);
        }

        void Ring(double cx, double cy, double r, bool down, InkSpec pen, double alpha)
        {
            double half = Math.Max(1.2, r * 0.14);
            for (int y = Math.Max(0, (int)(cy - r - 3)); y <= Math.Min(height - 1, (int)(cy + r + 3)); y++)
                for (int x = Math.Max(0, (int)(cx - r - 3)); x <= Math.Min(width - 1, (int)(cx + r + 3)); x++)
                {
                    double dist = Math.Sqrt((x + 0.5 - cx) * (x + 0.5 - cx) + (y + 0.5 - cy) * (y + 0.5 - cy));
                    int o = (y * width + x) * 4;
                    if (down) Blend(o, pen.R, pen.G, pen.B, Math.Clamp(r - dist + 0.5, 0, 1) * 0.55 * alpha);
                    Blend(o, 0xE1, 0x1D, 0x48, Math.Clamp(half + 0.5 - Math.Abs(dist - r), 0, 1) * alpha);
                }
        }

        void Blend(int o, byte r, byte g, byte b, double a)
        {
            if (a <= 0) return;
            frame[o] = (byte)(frame[o] + (b - frame[o]) * a);
            frame[o + 1] = (byte)(frame[o + 1] + (g - frame[o + 1]) * a);
            frame[o + 2] = (byte)(frame[o + 2] + (r - frame[o + 2]) * a);
        }
    }

    /// <summary>
    /// Share of the plot drawn after a share <paramref name="u"/> of the movie. Speed rises from
    /// <see cref="StartSpeed"/> to full as the cube of time over <see cref="Ramp"/>, then stays level.
    /// </summary>
    internal static double Progress(double u)
    {
        static double Area(double u)
        {
            double r = Math.Min(u, Ramp) / Ramp;
            return Ramp * (StartSpeed * r + (1 - StartSpeed) * r * r * r * r / 4) + Math.Max(0, u - Ramp);
        }
        return Area(u) / Area(1);
    }

    static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2) * 2);
}
