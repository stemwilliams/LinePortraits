using LinePortraits.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace LinePortraits.Vision;

/// <summary>
/// Portrait matting: separates the person (face, hair, neck, shoulders, clothes) from the background,
/// with a soft edge through wispy hair. Uses MODNet (github.com/ZHKKKe/MODNet, Apache-2.0), the ONNX
/// export from huggingface.co/Xenova/modnet, on ONNX Runtime on the CPU. Unlike face parsing it looks at
/// the whole photo and needs no face to be found.
/// </summary>
public static class Matting
{
    public const string ModelName = "modnet_portrait_matting.onnx";
    public static string ModelPath => System.IO.Path.Combine(FaceImportance.ModelsFolder, ModelName);
    public static bool Available => File.Exists(ModelPath);

    const int RefSize = 512;
    static InferenceSession? _session;
    static readonly object Gate = new();

    /// <summary>0..1 matte the size of the image (1 = person), or null without the model.</summary>
    public static Raster? Foreground(Mat bgr)
    {
        if (!Available) return null;

        // MODNet's own recipe: shortest side to 512, both sides down to a multiple of 32.
        double scale = (double)RefSize / Math.Min(bgr.Cols, bgr.Rows);
        int w = Math.Max(32, (int)(bgr.Cols * scale) / 32 * 32), h = Math.Max(32, (int)(bgr.Rows * scale) / 32 * 32);
        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(w, h), 0, 0, InterpolationFlags.Area);
        var pixels = new byte[w * h * 3];
        System.Runtime.InteropServices.Marshal.Copy(resized.Data, pixels, 0, pixels.Length);
        var input = new DenseTensor<float>([1, 3, h, w]);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 3;
                for (int c = 0; c < 3; c++) // R, G, B scaled to -1..1
                    input[0, c, y, x] = pixels[o + 2 - c] / 127.5f - 1f;
            }

        float[] matte; int mh, mw;
        lock (Gate)
        {
            _session ??= new InferenceSession(ModelPath);
            string name = _session.InputMetadata.Keys.First();
            using var results = _session.Run([NamedOnnxValue.CreateFromTensor(name, input)]);
            var output = results.First().AsTensor<float>(); // 1 x 1 x h x w, 0..1
            mh = output.Dimensions[2]; mw = output.Dimensions[3];
            matte = output.ToArray();
        }

        using var small = new Mat(mh, mw, MatType.CV_32FC1);
        System.Runtime.InteropServices.Marshal.Copy(matte, 0, small.Data, matte.Length);
        using var big = new Mat();
        Cv2.Resize(small, big, new Size(bgr.Cols, bgr.Rows), 0, 0, InterpolationFlags.Linear);
        var data = new float[bgr.Cols * bgr.Rows];
        System.Runtime.InteropServices.Marshal.Copy(big.Data, data, 0, data.Length);
        for (int i = 0; i < data.Length; i++) data[i] = Math.Clamp(data[i], 0f, 1f);
        return new Raster(bgr.Cols, bgr.Rows, data);
    }

    /// <summary>Attach the matte to an importance map (any kind); returns a note for the status line.</summary>
    public static string Attach(LoadedImage img, ImportanceMap map)
    {
        if (!Available) return "";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        map.Foreground = Foreground(img.Bgr);
        if (map.Foreground is not null) map.Models = map.Models.Length == 0 ? "MODNet" : map.Models + ", MODNet";
        double share = map.Foreground!.Data.Average();
        return $" Background found ({1 - share:P0} of the photo) in {sw.ElapsedMilliseconds} ms.";
    }
}
