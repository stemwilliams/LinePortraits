using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace LinePortraits.Vision;

/// <summary>Face-parsing classes (CelebAMask-HQ order, as output by the model).</summary>
public enum FacePart : byte
{
    Background = 0, Skin = 1, BrowL = 2, BrowR = 3, EyeL = 4, EyeR = 5, Glasses = 6,
    EarL = 7, EarR = 8, Earring = 9, Nose = 10, Mouth = 11, LipUpper = 12, LipLower = 13,
    Neck = 14, Necklace = 15, Cloth = 16, Hair = 17, Hat = 18,
}

/// <summary>
/// Per-pixel face parsing: labels every pixel as skin, brows, eyes, nose, lips, ears, neck, clothes,
/// hair, hat or background, using a BiSeNet model trained on CelebAMask-HQ
/// (github.com/yakhyo/face-parsing, MIT). Runs on ONNX Runtime, CPU only. (OpenCV's DNN module
/// can't load these exports.)
///
/// The model was trained on face-centred crops with the hair in frame, so the photo is cropped to a
/// square around the detected face, grown to take in hair and neck, before parsing.
/// </summary>
public static class FaceParser
{
    /// <summary>Model files tried in order; the first one present is used.</summary>
    public static readonly string[] ModelNames = ["face_parsing_resnet18_v2.onnx", "face_parsing_resnet34_v2.onnx"];

    public static string? ModelPath =>
        ModelNames.Select(n => System.IO.Path.Combine(FaceImportance.ModelsFolder, n)).FirstOrDefault(File.Exists);

    public static bool Available => ModelPath is not null;

    const int Size = 512;
    static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    static readonly float[] Std = [0.229f, 0.224f, 0.225f];

    static InferenceSession? _session;
    static string? _sessionPath;
    static readonly object Gate = new();

    /// <summary>
    /// Label map (CV_8UC1, same size as the image, values are <see cref="FacePart"/>), or null if no
    /// model is installed. Pixels outside the parsed crop are Background.
    /// </summary>
    public static Mat? Parse(Mat bgr, Rect face, string? modelPath = null)
    {
        string? path = modelPath ?? ModelPath;
        if (path is null) return null;

        // Square crop centred a little above the face centre: the Haar box runs from the brows to the
        // chin, and the model expects the whole head (hair included) to fill most of the frame.
        int side = (int)(face.Width * 2.0);
        int cx = face.X + face.Width / 2, cy = face.Y + (int)(face.Height * 0.40);
        var crop = new Rect(cx - side / 2, cy - side / 2, side, side);

        // Pad by replicating the border where the crop runs off the photo.
        int padL = Math.Max(0, -crop.X), padT = Math.Max(0, -crop.Y);
        int padR = Math.Max(0, crop.Right - bgr.Cols), padB = Math.Max(0, crop.Bottom - bgr.Rows);
        var inside = new Rect(crop.X + padL, crop.Y + padT, crop.Width - padL - padR, crop.Height - padT - padB);
        using var roi = new Mat(bgr, inside);
        using var square = new Mat();
        Cv2.CopyMakeBorder(roi, square, padT, padB, padL, padR, BorderTypes.Replicate);

        // RGB, 512x512, ImageNet mean/std normalisation, NCHW.
        using var resized = new Mat();
        Cv2.Resize(square, resized, new OpenCvSharp.Size(Size, Size), 0, 0, InterpolationFlags.Linear);
        var pixels = new byte[Size * Size * 3];
        System.Runtime.InteropServices.Marshal.Copy(resized.Data, pixels, 0, pixels.Length); // BGR, continuous
        var input = new DenseTensor<float>([1, 3, Size, Size]);
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int o = (y * Size + x) * 3;
                for (int c = 0; c < 3; c++) // c = R, G, B
                    input[0, c, y, x] = (pixels[o + 2 - c] / 255f - Mean[c]) / Std[c];
            }

        float[] logits; int classes, oh, ow;
        lock (Gate)
        {
            if (_session is null || _sessionPath != path)
            {
                _session?.Dispose();
                _session = new InferenceSession(path);
                _sessionPath = path;
            }
            string name = _session.InputMetadata.Keys.First();
            using var results = _session.Run([NamedOnnxValue.CreateFromTensor(name, input)]);
            var output = results.First().AsTensor<float>(); // 1 x 19 x h x w class scores
            classes = output.Dimensions[1]; oh = output.Dimensions[2]; ow = output.Dimensions[3];
            logits = output.ToArray();
        }

        // Scale each class's scores up to the crop size (bilinear), then take the best class per pixel:
        // smoother boundaries than upscaling the labels themselves.
        var best = new float[side * side];
        var bestC = new byte[side * side];
        Array.Fill(best, float.NegativeInfinity);
        var plane = new float[side * side];
        for (int c = 0; c < classes; c++)
        {
            using var small = new Mat(oh, ow, MatType.CV_32FC1);
            System.Runtime.InteropServices.Marshal.Copy(logits, c * oh * ow, small.Data, oh * ow);
            using var big = new Mat();
            Cv2.Resize(small, big, new OpenCvSharp.Size(side, side), 0, 0, InterpolationFlags.Linear);
            System.Runtime.InteropServices.Marshal.Copy(big.Data, plane, 0, plane.Length);
            for (int i = 0; i < plane.Length; i++)
                if (plane[i] > best[i]) { best[i] = plane[i]; bestC[i] = (byte)c; }
        }
        using var labelsCrop = new Mat(side, side, MatType.CV_8UC1);
        System.Runtime.InteropServices.Marshal.Copy(bestC, 0, labelsCrop.Data, bestC.Length);

        // Into a full-size map.
        var full = new Mat(bgr.Rows, bgr.Cols, MatType.CV_8UC1, Scalar.All(0));
        using (var src = new Mat(labelsCrop, new Rect(padL, padT, inside.Width, inside.Height)))
        using (var dst = new Mat(full, inside))
            src.CopyTo(dst);
        return full;
    }

    /// <summary>255 where the label is any of the given parts, else 0.</summary>
    public static Mat Mask(Mat labels, params FacePart[] parts)
    {
        var mask = new Mat(labels.Rows, labels.Cols, MatType.CV_8UC1, Scalar.All(0));
        foreach (var p in parts)
        {
            using var m = new Mat();
            Cv2.Compare(labels, Scalar.All((int)p), m, CmpTypes.EQ);
            Cv2.BitwiseOr(mask, m, mask);
        }
        return mask;
    }

    /// <summary>Colour per class for the debug overlay (BGR).</summary>
    public static readonly Scalar[] Colours =
    [
        new(0, 0, 0), new(0, 85, 255), new(0, 170, 255), new(85, 0, 255), new(170, 0, 255), new(0, 255, 0),
        new(0, 255, 85), new(0, 255, 170), new(85, 255, 0), new(170, 255, 0), new(255, 0, 0), new(255, 0, 85),
        new(255, 0, 170), new(255, 85, 0), new(255, 170, 0), new(0, 255, 255), new(85, 255, 255), new(170, 255, 255),
        new(255, 0, 255),
    ];

    /// <summary>The photo with each parsed class tinted (BGR), for checking the parse.</summary>
    public static Mat Overlay(Mat bgr, Mat labels)
    {
        using var colour = new Mat(bgr.Rows, bgr.Cols, MatType.CV_8UC3, Scalar.All(0));
        for (int c = 1; c < Colours.Length; c++)
        {
            using var m = new Mat();
            Cv2.Compare(labels, Scalar.All(c), m, CmpTypes.EQ);
            colour.SetTo(Colours[c], m);
        }
        var o = new Mat();
        Cv2.AddWeighted(bgr, 0.6, colour, 0.4, 0, o);
        return o;
    }
}
