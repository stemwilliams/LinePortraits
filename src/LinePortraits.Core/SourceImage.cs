namespace LinePortraits.Core;

/// <summary>An RGB image held as three float planes (0..1), at the working resolution.</summary>
public sealed class SourceImage
{
    public int Width { get; }
    public int Height { get; }
    public Raster R { get; }
    public Raster G { get; }
    public Raster B { get; }

    public SourceImage(Raster r, Raster g, Raster b)
    {
        Width = r.Width; Height = r.Height;
        R = r; G = g; B = b;
    }

    /// <summary>Build from interleaved 8-bit BGR bytes (OpenCV order).</summary>
    public static SourceImage FromBgr(byte[] bgr, int width, int height)
    {
        var r = new Raster(width, height); var g = new Raster(width, height); var b = new Raster(width, height);
        for (int i = 0, n = width * height; i < n; i++)
        {
            b.Data[i] = bgr[i * 3] / 255f;
            g.Data[i] = bgr[i * 3 + 1] / 255f;
            r.Data[i] = bgr[i * 3 + 2] / 255f;
        }
        return new SourceImage(r, g, b);
    }

    /// <summary>Rec. 709 luminance, 0 = black, 1 = white.</summary>
    public Raster Luminance()
    {
        var l = new Raster(Width, Height);
        for (int i = 0; i < l.Data.Length; i++)
            l.Data[i] = 0.2126f * R.Data[i] + 0.7152f * G.Data[i] + 0.0722f * B.Data[i];
        return l;
    }
}
