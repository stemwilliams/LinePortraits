using LinePortraits.Core;
using OpenCvSharp;
using OpenCvSharp.Face;

namespace LinePortraits.Vision;

/// <summary>Result of face analysis: the importance map plus landmarks for the overlay.</summary>
public sealed class FaceAnalysis
{
    public required ImportanceMap Map { get; init; }
    public Point2f[] Landmarks { get; init; } = [];
    public Rect? FaceRect { get; init; }
    /// <summary>Per-pixel face parts (<see cref="FacePart"/>), if a face-parsing model is installed.</summary>
    public Mat? Parts { get; init; }
    public string Message { get; init; } = "";
}

/// <summary>
/// Builds the face importance map from 68 iBUG landmarks (Haar cascade + FacemarkLBF).
/// Each region is drawn as its own layer, blurred, and combined with a per-pixel MAX so the small
/// eye regions keep their peak near 1.0. Blur sigmas scale with eye width (independent of photo size).
///
/// Model files go in a "models" folder next to the executable:
///   a face finder: face_detection_yunet_2023mar.onnx or haarcascade_frontalface_alt2.xml (see FaceModels)
///   lbfmodel.yaml                      (pre-trained LBF 68-point model, ~54 MB)
/// </summary>
public static class FaceImportance
{
    public static string ModelsFolder => System.IO.Path.Combine(AppContext.BaseDirectory, "models");
    public static string CascadePath => System.IO.Path.Combine(ModelsFolder, "haarcascade_frontalface_alt2.xml");
    public static string LbfPath => System.IO.Path.Combine(ModelsFolder, "lbfmodel.yaml");
    /// <summary>A face finder and the landmark model are installed.</summary>
    public static bool ModelsAvailable => FaceModels.Best(ModelKind.FaceFinder) is not null && File.Exists(LbfPath);

    static FacemarkLBF? _facemark;
    static readonly object Gate = new();

    /// <summary>
    /// Face map if the models are present and a face is found; otherwise the edge-density fallback.
    /// </summary>
    /// <param name="finder">Face finder id, or "auto" (best installed).</param>
    /// <param name="parsing">Face parsing model id, "auto" (best installed) or "off".</param>
    public static FaceAnalysis Analyse(LoadedImage img, string? finder = FaceModels.Auto, string? parsing = FaceModels.Auto)
    {
        var finderModel = FaceModels.Pick(ModelKind.FaceFinder, finder);
        if (finderModel is null || !File.Exists(LbfPath))
            return Fallback(img, $"Face models not found in {ModelsFolder}; using edge density.");

        using var grey = img.Bgr.CvtColor(ColorConversionCodes.BGR2GRAY);
        int W = img.Width, H = img.Height;

        var found = FindFace(img.Bgr, grey, finderModel);
        // Auto: if the best finder misses, try the others in rank order.
        if (found is null && !FaceModels.All.Any(m => m.Kind == ModelKind.FaceFinder && string.Equals(m.Id, finder, StringComparison.OrdinalIgnoreCase)))
            foreach (var other in FaceModels.Ranked(ModelKind.FaceFinder).Where(m => m.Installed && m != finderModel))
                if (FindFace(img.Bgr, grey, other) is { } r) { found = r; finderModel = other; break; }
        if (found is not { } face)
            return Fallback(img, $"No face found by {finderModel.Name}; using edge density.");

        Point2f[] p;
        lock (Gate)
        {
            if (_facemark is null)
            {
                _facemark = FacemarkLBF.Create();
                _facemark.LoadModel(LbfPath);
            }
            using var facesMat = InputArray.Create(new[] { face });
            if (!_facemark.Fit(img.Bgr, facesMat, out Point2f[][] all) || all.Length == 0 || all[0].Length < 68)
                return Fallback(img, "Landmark fit failed; using edge density.");
            p = all[0];
        }

        Mat? parts = null;
        string parsed = "";
        var parser = FaceModels.Pick(ModelKind.Parsing, parsing);
        if (parser is not null)
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                parts = FaceParser.Parse(img.Bgr, face, parser.Path);
                if (parts is not null) parsed = $" Face parts parsed by {parser.Name} in {sw.ElapsedMilliseconds} ms.";
            }
            catch (Exception ex) { parsed = $" Face parsing failed ({ex.Message}); using landmarks only."; }

        var map = Build(img, grey, p, parts);
        map.Models = string.Join(", ", new[] { finderModel.Name, "LBF 68-point", parts is null ? null : parser!.Name }.Where(n => n is not null));
        return new FaceAnalysis
        {
            Map = map, Landmarks = p, FaceRect = face, Parts = parts,
            Message = $"Face found by {finderModel.Name}: 68 landmarks." + parsed,
        };
    }

    /// <summary>
    /// The largest face, as a box shaped like the Haar cascade's (brows to chin, roughly square): the LBF
    /// landmark model was trained on those boxes and face parsing crops around them.
    /// </summary>
    static Rect? FindFace(Mat bgr, Mat grey, FaceModel finder)
    {
        int W = bgr.Cols, H = bgr.Rows;
        if (finder.Id == "yunet")
        {
            // YuNet misses faces much larger than it was trained on (a 700 px face in a 1200 px photo),
            // so above 800 px look on a 640 px copy and scale the box back. (Up to 800 px it looks at
            // the image itself, as it always did, so earlier drawings reproduce.)
            double sc = Math.Max(W, H) > 800 ? 640.0 / Math.Max(W, H) : 1;
            using var small = new Mat();
            if (sc < 1) Cv2.Resize(bgr, small, new Size((int)Math.Round(W * sc), (int)Math.Round(H * sc)), 0, 0, InterpolationFlags.Area);
            else bgr.CopyTo(small);
            using var det = FaceDetectorYN.Create(finder.Path, "", new Size(small.Cols, small.Rows), 0.8f, 0.3f, 50);
            using var faces = new Mat();
            det.Detect(small, faces);
            if (faces.Rows == 0) return null;
            int best = 0; float area = 0;
            for (int i = 0; i < faces.Rows; i++)
            {
                float a = faces.At<float>(i, 2) * faces.At<float>(i, 3);
                if (a > area) { area = a; best = i; }
            }
            float inv = (float)(1 / sc);
            var box = new Rect2f(faces.At<float>(best, 0) * inv, faces.At<float>(best, 1) * inv, faces.At<float>(best, 2) * inv, faces.At<float>(best, 3) * inv);
            return ToHaarBox(box);
        }
        using var cascade = new CascadeClassifier(finder.Path);
        using var eq = new Mat();
        Cv2.EqualizeHist(grey, eq);
        var found = cascade.DetectMultiScale(eq, 1.1, 5, HaarDetectionTypes.ScaleImage, new Size(W / 10, W / 10));
        return found.Length == 0 ? null : found.OrderByDescending(r => r.Width * r.Height).First();
    }

    /// <summary>
    /// YuNet's box (taller than wide) → the Haar box for the same face: same centre, a square of side
    /// 0.95 × YuNet's height. Measured on the three test photos: the centres agreed within 3% of the
    /// box, and Haar's side was 1.01, 0.93 and 0.93 × YuNet's height.
    /// </summary>
    static Rect ToHaarBox(Rect2f b)
    {
        double side = b.Height * 0.95;
        double cx = b.X + b.Width / 2, cy = b.Y + b.Height / 2;
        return new Rect((int)(cx - side / 2), (int)(cy - side / 2), (int)side, (int)side);
    }

    static FaceAnalysis Fallback(LoadedImage img, string message) => new()
    {
        Map = ImportanceMap.EdgeDensity(img.Source.Luminance()),
        Message = message,
    };

    static ImportanceMap Build(LoadedImage img, Mat grey, Point2f[] p, Mat? parts)
    {
        int W = img.Width, H = img.Height;
        Point[] Pts(int a, int b) => p[a..(b + 1)].Select(q => new Point((int)q.X, (int)q.Y)).ToArray();
        var jaw = Pts(0, 16);
        var browL = Pts(17, 21);
        var browR = Pts(22, 26);
        var nose = Pts(27, 35);
        var eyeL = Pts(36, 41);
        var eyeR = Pts(42, 47);
        var mouthOut = Pts(48, 59);

        double eyeWidth = Math.Max(4, Math.Abs(p[39].X - p[36].X));

        // Forehead: the 68 points stop at the brows, so lift the brow line to close the oval.
        double lift = (p[30].Y - (p[19].Y + p[24].Y) / 2) * 0.9;
        var forehead = p[17..27].Reverse().Select(q => new Point((int)q.X, (int)(q.Y - lift))).ToArray();
        var oval = jaw.Concat(forehead).ToArray();

        using var importance = new Mat(H, W, MatType.CV_32FC1, Scalar.All(0.05)); // background
        var white = Scalar.All(255);
        int thick = Math.Max(2, (int)(eyeWidth * 0.35));

        void Layer(Action<Mat> draw, double weight, double sigma)
        {
            using var m = new Mat(H, W, MatType.CV_8UC1, Scalar.All(0));
            draw(m);
            Cv2.GaussianBlur(m, m, new Size(0, 0), sigma);
            using var scaled = new Mat();
            m.ConvertTo(scaled, MatType.CV_32FC1, weight / 255.0);
            Cv2.Max(importance, scaled, importance);
        }

        // Parsed parts, if a face-parsing model is installed: the exact skin area replaces the
        // landmark oval (which guesses the forehead), and hair, ears, neck and clothes get weights of
        // their own instead of all counting as background. Weights stay below the walker's face
        // threshold (0.3) outside the face itself, so the face budget counts the face only.
        void Part(double weight, double sigma, params FacePart[] which)
        {
            using var mask = FaceParser.Mask(parts!, which);
            Layer(m => mask.CopyTo(m), weight, sigma);
        }
        if (parts is not null)
        {
            Part(0.40, eyeWidth * 0.15, FacePart.Skin, FacePart.Nose, FacePart.BrowL, FacePart.BrowR,
                 FacePart.EyeL, FacePart.EyeR, FacePart.Glasses, FacePart.Mouth, FacePart.LipUpper, FacePart.LipLower);
            Part(0.22, eyeWidth * 0.3, FacePart.Hair, FacePart.Hat);
            Part(0.20, eyeWidth * 0.2, FacePart.EarL, FacePart.EarR, FacePart.Earring);
            Part(0.12, eyeWidth * 0.3, FacePart.Neck, FacePart.Necklace);
            Part(0.08, eyeWidth * 0.3, FacePart.Cloth);
            Part(0.70, eyeWidth * 0.2, FacePart.BrowL, FacePart.BrowR);
            Part(0.60, eyeWidth * 0.2, FacePart.Nose);
            Part(0.80, eyeWidth * 0.2, FacePart.Mouth, FacePart.LipUpper, FacePart.LipLower);
            Part(1.00, eyeWidth * 0.2, FacePart.EyeL, FacePart.EyeR);
        }
        else
            Layer(m => Cv2.FillPoly(m, new[] { oval }, white), 0.40, eyeWidth * 0.8);

        Layer(m => Cv2.Polylines(m, new[] { browL, browR }, false, white, thick), 0.70, eyeWidth * 0.25);
        Layer(m => Cv2.Polylines(m, new[] { nose }, false, white, thick), 0.70, eyeWidth * 0.25);
        Layer(m => Cv2.FillPoly(m, new[] { mouthOut }, white), 0.80, eyeWidth * 0.25);
        Layer(m =>
        {
            Cv2.FillPoly(m, new[] { eyeL, eyeR }, white);
            Cv2.Polylines(m, new[] { eyeL, eyeR }, true, white, thick); // grow beyond the lid line
        }, 1.00, eyeWidth * 0.2);

        // Blurred 8-bit layers peak a little under their weight; stretch so the eyes reach ~1.
        Cv2.MinMaxLoc(importance, out _, out double maxVal);
        if (maxVal > 0.2) importance.ConvertTo(importance, MatType.CV_32FC1, 1.0 / maxVal);

        // The features to pick out (Feature detail): eyes with their lids, the base of the nose, the mouth;
        // brows at a low weight, as their hairs shouldn't be traced as single lines.
        using var features = new Mat(H, W, MatType.CV_32FC1, Scalar.All(0));
        void Feature(double weight, Action<Mat> draw)
        {
            using var m = new Mat(H, W, MatType.CV_8UC1, Scalar.All(0));
            draw(m);
            Cv2.GaussianBlur(m, m, new Size(0, 0), Math.Max(1, eyeWidth * 0.08));
            using var f = new Mat();
            m.ConvertTo(f, MatType.CV_32FC1, weight / 255.0);
            Cv2.Max(features, f, features);
        }
        int Thick(double eyes) => Math.Max(2, (int)Math.Round(eyeWidth * eyes));
        Feature(1, m => { Cv2.FillPoly(m, new[] { eyeL, eyeR }, white); Cv2.Polylines(m, new[] { eyeL, eyeR }, true, white, Thick(0.5)); });
        Feature(1, m => { Cv2.FillPoly(m, new[] { mouthOut }, white); Cv2.Polylines(m, new[] { mouthOut }, true, white, Thick(0.35)); });
        Feature(1, m => Cv2.Polylines(m, new[] { Pts(31, 35) }, false, white, Thick(0.5)));
        Feature(0.3, m => Cv2.Polylines(m, new[] { browL, browR }, false, white, Thick(0.5)));

        // Eyes, irises and lips, for Colour strength. The iris is a disc.
        Raster Soft(Action<Mat> draw)
        {
            using var m = new Mat(H, W, MatType.CV_8UC1, Scalar.All(0));
            draw(m);
            Cv2.GaussianBlur(m, m, new Size(0, 0), Math.Max(0.6, eyeWidth * 0.02));
            using var f = new Mat();
            m.ConvertTo(f, MatType.CV_32FC1, 1 / 255.0);
            return new Raster(W, H, MatBytes.GetFloats(f));
        }
        using var eyeOpen = new Mat(H, W, MatType.CV_8UC1, Scalar.All(0));
        Cv2.FillPoly(eyeOpen, new[] { eyeL, eyeR }, white);
        using var irisDiscs = new Mat(H, W, MatType.CV_8UC1, Scalar.All(0));
        foreach (var c in IrisCentres(grey, [eyeL, eyeR], eyeWidth))
            Cv2.Circle(irisDiscs, c, Math.Max(2, (int)Math.Round(eyeWidth * 0.23)), white, -1);
        // The lid landmarks are often a few pixels off, so allow the iris a little beyond them.
        using (var a = new Mat())
        using (var k = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * Math.Max(1, (int)(eyeWidth * 0.05)) + 1, 2 * Math.Max(1, (int)(eyeWidth * 0.05)) + 1)))
        {
            Cv2.Dilate(eyeOpen, a, k);
            Cv2.BitwiseAnd(irisDiscs, a, irisDiscs);
        }
        var lipMask = Soft(m =>
        {
            if (parts is not null) { using var l = FaceParser.Mask(parts, FacePart.LipUpper, FacePart.LipLower); l.CopyTo(m); }
            else { Cv2.FillPoly(m, new[] { mouthOut }, white); Cv2.FillPoly(m, new[] { Pts(60, 67) }, Scalar.All(0)); }
        });

        // Catchlights stay un-inked. The walker also steers its line around them.
        using var protect = Catchlights(grey, [eyeL, eyeR], eyeWidth);
        using var protectF = new Mat();
        protect.ConvertTo(protectF, MatType.CV_32FC1, 1 / 255.0);

        // Hair, softened at its edge, so the walker can switch to following the strands.
        Raster? hair = null;
        FlowField? flow = null;
        if (parts is not null)
        {
            try { flow = StrandFlow(img.Path, W, H); } catch { /* fall back to the working image */ }
            using var hm = FaceParser.Mask(parts, FacePart.Hair, FacePart.Hat);
            // Grow it a little before softening, so the strands are followed right out to the hair's
            // edge (stray loops there read as a fuzzy outline) and fade only beyond it.
            int grow = Math.Max(1, (int)Math.Round(eyeWidth * 0.25));
            using (var k = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * grow + 1, 2 * grow + 1)))
                Cv2.Dilate(hm, hm, k);
            // ...but only outwards, never onto the face, ears or neck.
            using (var body = FaceParser.Mask(parts, FacePart.Skin, FacePart.Nose, FacePart.BrowL, FacePart.BrowR,
                       FacePart.EyeL, FacePart.EyeR, FacePart.Glasses, FacePart.Mouth, FacePart.LipUpper, FacePart.LipLower,
                       FacePart.EarL, FacePart.EarR, FacePart.Earring, FacePart.Neck, FacePart.Necklace))
                hm.SetTo(Scalar.All(0), body);
            Cv2.GaussianBlur(hm, hm, new Size(0, 0), eyeWidth * 0.15);
            using var hf = new Mat();
            hm.ConvertTo(hf, MatType.CV_32FC1, 1 / 255.0);
            hair = new Raster(W, H, MatBytes.GetFloats(hf));
        }

        return new ImportanceMap(
            new Raster(W, H, MatBytes.GetFloats(importance)),
            new Raster(W, H, MatBytes.GetFloats(protectF)),
            parts is null ? "face-landmarks" : "face-parts")
        {
            Hair = hair, Flow = flow,
            Landmarks = p.Select(q => new System.Numerics.Vector2(q.X, q.Y)).ToArray(), Parts = parts is null ? null : MatBytes.Get(parts),
            Features = new Raster(W, H, MatBytes.GetFloats(features)), EyeWidth = eyeWidth,
            Eyes = Soft(m => eyeOpen.CopyTo(m)), Iris = Soft(m => irisDiscs.CopyTo(m)), Lips = lipMask,
            Regions = ToneRegions(W, H, p, eyeWidth, oval, parts),
        };
    }

    /// <summary>
    /// Regions for scoring a drawing's tone (the Estimate button): the features that make the likeness
    /// count most. Pupils and lids are small, so they come from the landmarks; skin, hair and the rest
    /// from face parsing when it's available.
    /// </summary>
    static List<ToneRegion> ToneRegions(int W, int H, Point2f[] p, double eyeWidth, Point[] oval, Mat? parts)
    {
        var list = new List<ToneRegion>();
        var white = Scalar.All(255);
        Point P(Point2f q) => new((int)Math.Round(q.X), (int)Math.Round(q.Y));
        Point[] Pts(int a, int b) => p[a..(b + 1)].Select(P).ToArray();
        int thick = Math.Max(2, (int)(eyeWidth * 0.3));

        void Add(string name, double weight, Action<Mat> draw, Mat? minus = null)
        {
            using var m = new Mat(H, W, MatType.CV_8UC1, Scalar.All(0));
            draw(m);
            if (minus is not null) m.SetTo(Scalar.All(0), minus);
            using var f = new Mat();
            m.ConvertTo(f, MatType.CV_32FC1, 1 / 255.0);
            list.Add(new ToneRegion(name, new Raster(W, H, MatBytes.GetFloats(f)), weight));
        }

        // Pupil and iris: a disc at each eye's centre.
        var eyeL = Pts(36, 41); var eyeR = Pts(42, 47);
        Point Centre(Point[] e) => new((int)e.Average(q => q.X), (int)e.Average(q => q.Y));
        int pr = Math.Max(2, (int)Math.Round(eyeWidth * 0.17));
        Add("Pupils", 1.5, m => { Cv2.Circle(m, Centre(eyeL), pr, white, -1); Cv2.Circle(m, Centre(eyeR), pr, white, -1); });

        // Upper lids: the band between the upper lid line and a copy lifted by a third of an eye width.
        int lift = Math.Max(2, (int)Math.Round(eyeWidth * 0.33));
        Point[] Lid(int a, int b) { var up = Pts(a, b); return up.Concat(up.Reverse().Select(q => new Point(q.X, q.Y - lift))).ToArray(); }
        Add("Eyelids", 1.5, m => Cv2.FillPoly(m, new[] { Lid(36, 39), Lid(42, 45) }, white));

        Add("Brows", 1, m => Cv2.Polylines(m, new[] { Pts(17, 21), Pts(22, 26) }, false, white, thick));
        Add("Mouth", 1, m => Cv2.FillPoly(m, new[] { Pts(48, 59) }, white));

        // Features, so "Face" is the skin between them.
        using var features = new Mat(H, W, MatType.CV_8UC1, Scalar.All(0));
        Cv2.FillPoly(features, new[] { eyeL, eyeR, Pts(48, 59) }, white);
        Cv2.Polylines(features, new[] { eyeL, eyeR }, true, white, thick);
        Cv2.Polylines(features, new[] { Pts(17, 21), Pts(22, 26) }, false, white, thick);

        if (parts is not null)
        {
            using var skin = FaceParser.Mask(parts, FacePart.Skin, FacePart.Nose);
            Add("Face", 2, m => skin.CopyTo(m), features);
            using var hairM = FaceParser.Mask(parts, FacePart.Hair, FacePart.Hat);
            Add("Hair", 1, m => hairM.CopyTo(m));
            using var body = FaceParser.Mask(parts, FacePart.Neck, FacePart.Necklace, FacePart.Cloth, FacePart.EarL, FacePart.EarR);
            Add("Neck/clothes", 0.5, m => body.CopyTo(m));
            using var bg = FaceParser.Mask(parts, FacePart.Background);
            Add("Background", 0.5, m => bg.CopyTo(m));
        }
        else
            Add("Face", 2, m => Cv2.FillPoly(m, new[] { oval }, white), features);

        list.Add(new ToneRegion("Whole", new Raster(W, H, 1f), 1));
        return list;
    }

    /// <summary>
    /// Strand directions from the full-resolution photo, where single hairs are still visible. Fine
    /// gradients are turned into a structure tensor, smoothed so neighbouring strands agree, then
    /// averaged down to the working size (averaging the tensor, not the angles, keeps it correct).
    /// </summary>
    static FlowField StrandFlow(string path, int W, int H)
    {
        using var raw = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
        // Cap the work on very large photos; strands survive at 2400 px.
        double scale = Math.Min(1, 2400.0 / Math.Max(raw.Width, raw.Height));
        using var g = new Mat();
        Cv2.Resize(raw, g, new Size(0, 0), scale, scale, InterpolationFlags.Area);
        using var gf = new Mat();
        g.ConvertTo(gf, MatType.CV_32FC1, 1 / 255.0);
        Cv2.GaussianBlur(gf, gf, new Size(0, 0), 0.8);
        using var gx = new Mat(); using var gy = new Mat();
        Cv2.Sobel(gf, gx, MatType.CV_32FC1, 1, 0, 3);
        Cv2.Sobel(gf, gy, MatType.CV_32FC1, 0, 1, 3);
        using var xx = gx.Mul(gx).ToMat(); using var xy = gx.Mul(gy).ToMat(); using var yy = gy.Mul(gy).ToMat();
        double sigma = Math.Max(g.Width, g.Height) * 0.012;
        // Two scales added together: the fine one follows locks and partings; where it has no clear
        // direction (a tousled crown), the coarse one still gives the overall fall of the hair.
        Raster Down(Mat m)
        {
            using var fine = new Mat(); using var coarse = new Mat();
            Cv2.GaussianBlur(m, fine, new Size(0, 0), sigma);
            Cv2.GaussianBlur(m, coarse, new Size(0, 0), sigma * 3);
            Cv2.Add(fine, coarse, fine);
            using var small = new Mat();
            Cv2.Resize(fine, small, new Size(W, H), 0, 0, InterpolationFlags.Area);
            return new Raster(W, H, MatBytes.GetFloats(small));
        }
        return FlowField.FromTensor(Down(xx), Down(xy), Down(yy));
    }

    /// <summary>
    /// The centre of each iris: a dark disc with something lighter on both sides (the white of the eye, or skin when
    /// looking sideways). The darkest spot alone isn't enough: heavy lashes or shadow in a corner can be darker than
    /// a blue iris. Both eyes look the same way, so the pair that agrees best is taken.
    /// </summary>
    static Point[] IrisCentres(Mat grey, Point[][] eyes, double eyeWidth)
    {
        using var smooth = new Mat();
        Cv2.GaussianBlur(grey, smooth, new Size(0, 0), Math.Max(0.8, eyeWidth * 0.03));
        double At(double x, double y) => smooth.At<byte>(Math.Clamp((int)Math.Round(y), 0, grey.Rows - 1), Math.Clamp((int)Math.Round(x), 0, grey.Cols - 1)) / 255.0;

        const int Along = 21, Across = 7; // positions tried between the corners, and up and down
        var scores = new double[eyes.Length][];
        var places = new Point[eyes.Length][];
        var seen = new Point2f[eyes.Length][]; // the same places relative to the eye, comparable between the two
        for (int e = 0; e < eyes.Length; e++)
        {
            Point a = eyes[e][0], b = eyes[e][3]; // the corners
            double w = Math.Max(4, Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)));
            double ux = (b.X - a.X) / w, uy = (b.Y - a.Y) / w, radius = 0.22 * w;
            double my = eyes[e].Average(q => (q.X - a.X) * -uy + (q.Y - a.Y) * ux); // middle of the opening, off the corner line
            scores[e] = new double[Along * Across]; places[e] = new Point[Along * Across]; seen[e] = new Point2f[Along * Across];
            for (int i = 0; i < Along; i++)
                for (int j = 0; j < Across; j++)
                {
                    double along = (0.25 + 0.5 * i / (Along - 1)) * w, across = my + (j - Across / 2) * 0.05 * w;
                    double cx = a.X + ux * along - uy * across, cy = a.Y + uy * along + ux * across;
                    // Average over the middle rows of the disc, which the lids don't cover.
                    double inside = 0, left = 0, right = 0; int n = 0, m = 0;
                    for (double v = -0.45; v <= 0.46; v += 0.15)
                    {
                        double half = Math.Sqrt(1 - v * v);
                        for (double h = -0.8; h <= 0.81; h += 0.2) { inside += Px(h * half, v); n++; }
                        for (double h = 1.2; h <= 1.61; h += 0.2) { left += Px(-h * half, v); right += Px(h * half, v); m++; }
                    }
                    double Px(double h, double v) => At(cx + (ux * h - uy * v) * radius, cy + (uy * h + ux * v) * radius);
                    inside /= n; left /= m; right /= m;
                    int k = i * Across + j;
                    scores[e][k] = 0.7 * Math.Min(left, right) + 0.3 * Math.Max(left, right) - 1.3 * inside
                        - 0.12 * Math.Pow((along / w - 0.5) / 0.25, 2); // people mostly look at the camera
                    places[e][k] = new Point((int)Math.Round(cx), (int)Math.Round(cy));
                    seen[e][k] = new Point2f((float)(along / w), (float)((across - my) / w));
                }
        }
        if (eyes.Length != 2) return scores.Select((s, e) => places[e][Array.IndexOf(s, s.Max())]).ToArray();
        int bestA = 0, bestB = 0; double best = double.NegativeInfinity;
        for (int i = 0; i < scores[0].Length; i++)
            for (int j = 0; j < scores[1].Length; j++)
            {
                double dx = seen[0][i].X - seen[1][j].X, dy = seen[0][i].Y - seen[1][j].Y;
                double s = scores[0][i] + scores[1][j] - Math.Min(0.05, 4 * (dx * dx + dy * dy)); // limited: one eye's landmarks may be off
                if (s > best) { best = s; bestA = i; bestB = j; }
            }
        return [places[0][bestA], places[1][bestB]];
    }

    /// <summary>
    /// Find the catchlight in each eye: a small spot that is bright relative to its surroundings, on the iris.
    /// A white top-hat (image minus its opening) keeps features smaller than the kernel, so most of the bright
    /// sclera drops out while the specular highlight remains. But in a narrow or large eye a wedge of white
    /// beside the iris can survive too, and be brighter than the highlight; so only spots within about an iris
    /// radius of the iris centre (see IrisCentres) count. The landmark outline often sits a
    /// little low on the upper lid, where catchlights usually are, so the search reaches a little beyond it.
    /// Per eye, the strongest compact spot is kept if it stands out clearly; eyes without one get nothing.
    /// </summary>
    public static Mat Catchlights(Mat grey, Point[][] eyes, double eyeWidth)
    {
        var irises = IrisCentres(grey, eyes, eyeWidth);
        var result = new Mat(grey.Rows, grey.Cols, MatType.CV_8UC1, Scalar.All(0));
        int k = Math.Max(3, (int)(eyeWidth * 0.3) | 1);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(k, k));
        using var tophat = new Mat();
        Cv2.MorphologyEx(grey, tophat, MorphTypes.TopHat, kernel);
        double maxArea = eyeWidth * eyeWidth * 0.06;
        int reach = Math.Max(1, (int)Math.Round(eyeWidth * 0.1));
        using var grow = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * reach + 1, 2 * reach + 1));
        int irisR = Math.Max(2, (int)Math.Round(eyeWidth * 0.22));

        foreach (var (eye, iris) in eyes.Zip(irises))
        {
            using var outline = new Mat(grey.Rows, grey.Cols, MatType.CV_8UC1, Scalar.All(0));
            Cv2.FillPoly(outline, new[] { eye }, Scalar.All(255));
            // Where to look: near the iris, a little beyond the outline. Spots are cut out within the outline
            // plus that extra near the iris, and chosen by whether their centre is near the iris; the circle
            // doesn't cut a spot's shape.
            using var disc = new Mat(grey.Rows, grey.Cols, MatType.CV_8UC1, Scalar.All(0));
            Cv2.Circle(disc, iris, irisR, Scalar.All(255), -1);
            using var near = new Mat();
            Cv2.Dilate(outline, near, grow);
            Cv2.BitwiseAnd(near, disc, near);
            using var mask = new Mat();
            Cv2.BitwiseOr(outline, near, mask);
            Cv2.MinMaxLoc(tophat, out _, out double peak, out _, out _, near);
            if (peak < 14) continue; // no highlight that stands out

            using var cand = new Mat();
            Cv2.Threshold(tophat, cand, Math.Max(10, peak * 0.55), 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(cand, mask, cand);

            using var labels = new Mat(); using var stats = new Mat(); using var cents = new Mat();
            int n = Cv2.ConnectedComponentsWithStats(cand, labels, stats, cents);
            int best = -1; double bestScore = 0;
            for (int i = 1; i < n; i++)
            {
                int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                if (area > maxArea) continue;
                double cx = cents.At<double>(i, 0) - iris.X, cy = cents.At<double>(i, 1) - iris.Y;
                if (cx * cx + cy * cy > 0.95 * irisR * 0.95 * irisR) continue; // not on the iris
                using var blob = new Mat();
                Cv2.Compare(labels, Scalar.All(i), blob, CmpTypes.EQ);
                Cv2.MinMaxLoc(tophat, out _, out double blobPeak, out _, out _, blob);
                // Compact, and a large one (a window) near the middle: long or off-centre patches are the white of the eye.
                int bw = stats.At<int>(i, 2), bh = stats.At<int>(i, 3);
                if (area < 3 || (area > 4 && Math.Max(bw, bh) > 2.5 * Math.Min(bw, bh))) continue;
                if (area > 0.008 * eyeWidth * eyeWidth && cx * cx + cy * cy > 0.7 * irisR * 0.7 * irisR) continue;
                if (!DarkAround(i, labels, stats, cents)) continue;
                if (blobPeak > bestScore) { bestScore = blobPeak; best = i; }
            }
            // A highlight sits on the dark of the iris or pupil, so it is darker on every side. A wedge of the white
            // of the eye or a strip of lid has skin or more white on one side, and a pale streak in the iris hardly
            // stands out. Two directions in eight may fail: a highlight can touch
            // the lid, or have a second one next to it.
            bool DarkAround(int i, Mat labels, Mat stats, Mat cents)
            {
                int x0 = stats.At<int>(i, 0), y0 = stats.At<int>(i, 1), w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
                double sum = 0; int count = 0;
                for (int y = y0; y < y0 + h; y++)
                    for (int x = x0; x < x0 + w; x++)
                        if (labels.At<int>(y, x) == i) { sum += grey.At<byte>(y, x); count++; }
                double inside = sum / count, gap = Math.Max(2, eyeWidth * 0.045);
                int fails = 0;
                for (int d = 0; d < 8; d++)
                {
                    double c = Math.Cos(d * Math.PI / 4), s = Math.Sin(d * Math.PI / 4);
                    int px = (int)Math.Round(cents.At<double>(i, 0) + c * (w / 2.0 + gap)), py = (int)Math.Round(cents.At<double>(i, 1) + s * (h / 2.0 + gap));
                    if (px < 0 || py < 0 || px >= grey.Cols || py >= grey.Rows || inside - grey.At<byte>(py, px) < 12) fails++;
                }
                return fails <= 2;
            }
            if (best < 0) continue;
            using var keep = new Mat();
            Cv2.Compare(labels, Scalar.All(best), keep, CmpTypes.EQ);
            Cv2.BitwiseOr(result, keep, result);
        }
        return result;
    }
    /// <summary>Load a greyscale PNG (0..255 = w 0..1) and resize it to the working image.</summary>
    public static ImportanceMap FromPng(string path, int width, int height)
    {
        using var raw = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
        if (raw.Empty()) throw new InvalidOperationException($"Could not read importance map: {path}");
        using var resized = new Mat();
        Cv2.Resize(raw, resized, new Size(width, height), 0, 0, InterpolationFlags.Area);
        using var f = new Mat();
        resized.ConvertTo(f, MatType.CV_32FC1, 1 / 255.0);
        return new ImportanceMap(new Raster(width, height, MatBytes.GetFloats(f)), null, "png:" + System.IO.Path.GetFileName(path));
    }
}

/// <summary>Debug overlays and PNG output.</summary>
public static class Overlays
{
    /// <summary>Inferno heat map of the importance over the photo, with landmark dots (BGRA32).</summary>
    public static byte[] ImportanceOverlay(LoadedImage img, ImportanceMap map, Point2f[] landmarks)
    {
        int W = img.Width, H = img.Height;
        using var f = new Mat(H, W, MatType.CV_32FC1);
        System.Runtime.InteropServices.Marshal.Copy(map.Weight.Data, 0, f.Data, map.Weight.Data.Length);
        using var g8 = new Mat();
        f.ConvertTo(g8, MatType.CV_8UC1, 255);
        using var heat = new Mat();
        Cv2.ApplyColorMap(g8, heat, ColormapTypes.Inferno);
        using var overlay = new Mat();
        Cv2.AddWeighted(img.Bgr, 0.55, heat, 0.45, 0, overlay);
        if (map.Protect is { } prot)
        {
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    if (prot[x, y] > 0.5f) overlay.Set(y, x, new Vec3b(255, 255, 0));
        }
        foreach (var q in landmarks) Cv2.Circle(overlay, new Point((int)q.X, (int)q.Y), Math.Max(1, W / 400), new Scalar(0, 255, 0), -1);
        using var bgra = overlay.CvtColor(ColorConversionCodes.BGR2BGRA);
        return MatBytes.Get(bgra);
    }

    public static void SaveImportancePng(ImportanceMap map, string path)
    {
        using var f = new Mat(map.Weight.Height, map.Weight.Width, MatType.CV_32FC1);
        System.Runtime.InteropServices.Marshal.Copy(map.Weight.Data, 0, f.Data, map.Weight.Data.Length);
        using var g8 = new Mat();
        f.ConvertTo(g8, MatType.CV_8UC1, 255);
        Cv2.ImWrite(path, g8);
    }

    public static void SaveBgra(byte[] bgra, int width, int height, string path)
    {
        using var m = new Mat(height, width, MatType.CV_8UC4);
        System.Runtime.InteropServices.Marshal.Copy(bgra, 0, m.Data, bgra.Length);
        Cv2.ImWrite(path, m);
    }
}
