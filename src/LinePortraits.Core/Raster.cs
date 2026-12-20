namespace LinePortraits.Core;

/// <summary>A single-channel float image, row-major, values usually 0..1.</summary>
public sealed class Raster
{
    public int Width { get; }
    public int Height { get; }
    public float[] Data { get; }

    public Raster(int width, int height, float fill = 0f)
    {
        Width = width;
        Height = height;
        Data = new float[width * height];
        if (fill != 0f) Array.Fill(Data, fill);
    }

    public Raster(int width, int height, float[] data)
    {
        if (data.Length != width * height) throw new ArgumentException("Data length does not match size.");
        Width = width;
        Height = height;
        Data = data;
    }

    public float this[int x, int y]
    {
        get => Data[y * Width + x];
        set => Data[y * Width + x] = value;
    }

    public Raster Clone() => new(Width, Height, (float[])Data.Clone());

    /// <summary>Nearest-pixel read, clamped to the edges.</summary>
    public float At(double x, double y)
    {
        int ix = Math.Clamp((int)x, 0, Width - 1);
        int iy = Math.Clamp((int)y, 0, Height - 1);
        return Data[iy * Width + ix];
    }

    /// <summary>Bilinear sample, clamped to the edges.</summary>
    public float Sample(double x, double y)
    {
        x = Math.Clamp(x - 0.5, 0, Width - 1.001);
        y = Math.Clamp(y - 0.5, 0, Height - 1.001);
        int x0 = (int)x, y0 = (int)y;
        float fx = (float)(x - x0), fy = (float)(y - y0);
        int i = y0 * Width + x0;
        float a = Data[i], b = Data[i + 1], c = Data[i + Width], d = Data[i + Width + 1];
        return (a + (b - a) * fx) * (1 - fy) + (c + (d - c) * fx) * fy;
    }

    public double Mean()
    {
        double s = 0;
        foreach (var v in Data) s += v;
        return s / Data.Length;
    }

    /// <summary>Approximate Gaussian blur: three box-blur passes in each direction.</summary>
    public Raster Blur(double sigma)
    {
        if (sigma < 0.5) return Clone();
        // Box radius for 3 passes approximating sigma: w = sqrt(12*s^2/3 + 1)
        int r = Math.Max(1, (int)Math.Round((Math.Sqrt(4 * sigma * sigma + 1) - 1) / 2));
        var a = (float[])Data.Clone();
        var b = new float[a.Length];
        for (int pass = 0; pass < 3; pass++)
        {
            BoxH(a, b, Width, Height, r);
            BoxV(b, a, Width, Height, r);
        }
        return new Raster(Width, Height, a);
    }

    static void BoxH(float[] src, float[] dst, int w, int h, int r)
    {
        Parallel.For(0, h, y =>
        {
            int row = y * w;
            double sum = 0;
            for (int k = -r; k <= r; k++) sum += src[row + Math.Clamp(k, 0, w - 1)];
            float inv = 1f / (2 * r + 1);
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = (float)sum * inv;
                sum += src[row + Math.Min(x + r + 1, w - 1)] - src[row + Math.Max(x - r, 0)];
            }
        });
    }

    static void BoxV(float[] src, float[] dst, int w, int h, int r)
    {
        Parallel.For(0, w, x =>
        {
            double sum = 0;
            for (int k = -r; k <= r; k++) sum += src[Math.Clamp(k, 0, h - 1) * w + x];
            float inv = 1f / (2 * r + 1);
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = (float)sum * inv;
                sum += src[Math.Min(y + r + 1, h - 1) * w + x] - src[Math.Max(y - r, 0) * w + x];
            }
        });
    }
}
