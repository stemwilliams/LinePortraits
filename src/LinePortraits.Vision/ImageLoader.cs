using System.Runtime.InteropServices;
using LinePortraits.Core;
using OpenCvSharp;

namespace LinePortraits.Vision;

/// <summary>A photo loaded and resized to the working resolution, kept both as an OpenCV Mat and as float planes.</summary>
public sealed class LoadedImage : IDisposable
{
    public required Mat Bgr { get; init; }
    public required SourceImage Source { get; init; }
    public required string Path { get; init; }
    public int Width => Source.Width;
    public int Height => Source.Height;

    /// <summary>BGRA32 bytes of the working image (for display).</summary>
    public byte[] ToBgra()
    {
        using var bgra = Bgr.CvtColor(ColorConversionCodes.BGR2BGRA);
        return MatBytes.Get(bgra);
    }

    public void Dispose() => Bgr.Dispose();
}

public static class ImageLoader
{
    /// <summary>Load a photo (EXIF orientation is applied by OpenCV) and resize so the long side is <paramref name="workingSize"/>.</summary>
    public static LoadedImage Load(string path, int workingSize)
    {
        // ImRead can't handle non-ASCII paths on Windows; decode from bytes instead.
        var bytes = File.ReadAllBytes(path);
        using var raw = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (raw.Empty()) throw new InvalidOperationException($"Could not read image: {path}");

        double scale = (double)workingSize / Math.Max(raw.Width, raw.Height);
        int w = Math.Max(1, (int)Math.Round(raw.Width * scale)), h = Math.Max(1, (int)Math.Round(raw.Height * scale));
        var bgr = new Mat();
        Cv2.Resize(raw, bgr, new Size(w, h), 0, 0, scale < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);

        return new LoadedImage
        {
            Bgr = bgr,
            Source = SourceImage.FromBgr(MatBytes.Get(bgr), w, h),
            Path = path,
        };
    }
}

internal static class MatBytes
{
    public static byte[] Get(Mat m)
    {
        using var c = m.Clone(); // a clone is always continuous
        var data = new byte[c.Rows * c.Cols * c.ElemSize()];
        Marshal.Copy(c.Data, data, 0, data.Length);
        return data;
    }

    public static float[] GetFloats(Mat m)
    {
        using var c = m.Clone();
        var data = new float[c.Rows * c.Cols];
        Marshal.Copy(c.Data, data, 0, data.Length);
        return data;
    }
}
