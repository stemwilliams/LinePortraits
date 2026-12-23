using System.Numerics;
using System.Runtime.InteropServices;
using LinePortraits.Core;
using OpenCvSharp;

namespace LinePortraits.Vision;

/// <summary>This photo can't be drawn in Minimal mode; the message says why, for the user.</summary>
public sealed class MinimalNotPossibleException(string message) : Exception(message);

/// <summary>
/// Minimal mode: the photo reduced to its lines and deep shadows, drawn with one continuous line, with lit skin
/// left as bare paper. Unlike the walker it doesn't try to match the photo's tone.
///
/// 1. Ink map: which pixels carry the likeness (lines, dark shapes, hair by its own lights and darks).
/// 2. Fill: evenly spaced strokes along the form, closer together where there is more ink.
/// 3. Bridge: separate marks are connected along the natural lines of a face.
/// 4. Join: the strokes are put in an order with little travel between them, and made into one smooth line.
///
/// All distances scale with <see cref="U"/>, the width of an eye. The same photo and settings always give the same
/// drawing: there is nothing random in it, so the seed message has no effect.
/// </summary>
public sealed class MinimalPortrait
{
    enum Area : byte { Background, Face, Hair, Ear, Neck, Clothes }

    /// <summary>Marks fainter than this get no strokes.</summary>
    const float Faintest = 0.07f;
    /// <summary>Size of a cell of the grid that routes are planned on, in px.</summary>
    const int Cell = 4;

    readonly ImportanceMap _map;
    readonly int W, H;
    readonly double U;
    readonly float _detail, _spacing;
    readonly float[] _lum;
    readonly Area[] _area;
    readonly Mat _parts;
    readonly CancellationToken _ct;

    float[] _ink = [], _dirX = [], _dirY = [], _crisp = [], _cost = [];
    int _gw, _gh;
    readonly List<List<Vector2>> _outlines = [];
    readonly List<List<Vector2>> _strokes = [];

    /// <summary>Draw a photo in Minimal mode. The map must come from a face with its parts outlined.</summary>
    public static Drawing Generate(SourceImage image, ImportanceMap map, WalkerSettings settings, string seedText,
        string? sourcePath = null, IProgress<(int layer, int layers, double fraction)>? progress = null, CancellationToken ct = default)
    {
        if (map.Landmarks is null)
            throw new MinimalNotPossibleException(FaceImportance.ModelsAvailable
                ? "Minimal needs a face, and none was found in this photo. Try the other face finder (Face models), or use Mono or CMYK."
                : "Minimal needs the face models: see models\\README.md. Mono and CMYK work without them.");
        if (map.Parts is null)
            throw new MinimalNotPossibleException("Minimal needs the face-parsing model, which outlines the hair, eyes and mouth. Install it (see models\\README.md) or switch it on under Face models.");

        using var parts = new Mat(image.Height, image.Width, MatType.CV_8UC1);
        Marshal.Copy(map.Parts, 0, parts.Data, map.Parts.Length);
        // Stroke spacing follows the pen, but not below what the working image can hold.
        double penPx = settings.PenWidthMm / PageLayout.Fit(settings, image.Width, image.Height).MmPerPx;
        var portrait = new MinimalPortrait(image, map, parts, settings.MinimalDetail, Math.Clamp(1.17 * penPx, 1.5, 6), ct);
        var line = portrait.Draw(f => progress?.Report((0, 1, f)));

        double length = 0, inFace = 0;
        for (int i = 1; i < line.Count; i++)
        {
            double d = Vector2.Distance(line[i - 1], line[i]);
            length += d;
            if (map.Weight.At(line[i].X, line[i].Y) >= 0.3f) inFace += d;
        }
        int seed = Seed.FromText(seedText);
        return new Drawing
        {
            Width = image.Width, Height = image.Height,
            Layers = [new InkLayer { Ink = InkSpec.Black, Points = line, Completion = 1, FaceShare = inFace / Math.Max(1, length), LengthPx = length, Seed = seed }],
            Settings = settings.Clone(), SeedText = seedText, Seed = seed,
            ImportanceSource = map.Source, Models = map.Models, SourcePath = sourcePath,
        };
    }

    MinimalPortrait(SourceImage image, ImportanceMap map, Mat parts, double detail, double spacing, CancellationToken ct)
    {
        _map = map; _parts = parts; _ct = ct;
        _detail = (float)Math.Clamp(detail, 0, 1);
        _spacing = (float)spacing;
        W = image.Width; H = image.Height; U = map.EyeWidth;
        _lum = image.Luminance().Data;
        _area = new Area[W * H];
        float chin = map.Landmarks![8].Y;
        var person = map.Foreground?.Data;
        for (int i = 0; i < _area.Length; i++)
        {
            var a = (FacePart)map.Parts![i] switch
            {
                FacePart.Background => Area.Background,
                FacePart.Hair or FacePart.Hat => Area.Hair,
                FacePart.EarL or FacePart.EarR or FacePart.Earring => Area.Ear,
                FacePart.Neck or FacePart.Necklace => Area.Neck,
                FacePart.Cloth => Area.Clothes,
                _ => Area.Face,
            };
            if (person is not null)
            {
                if (person[i] < 0.5f && a is Area.Hair or Area.Clothes && person[i] < 0.5f) a = Area.Background;
                else if (a == Area.Background && person[i] > 0.5f && i / W > chin) a = Area.Clothes;
            }
            _area[i] = a;
        }
    }

    List<Vector2> Draw(Action<double> report)
    {
        ClearGlare();
        FindOutlines();
        MakeCrisp();
        MakeInk(); report(0.2);
        Fill(); report(0.5);
        if (_strokes.Count == 0) throw new MinimalNotPossibleException("Minimal found nothing to draw in this photo: the face may be too small or too pale. Try Mono or CMYK.");
        Bridge(); report(0.7);
        return Join(report);
    }

    // ---- Small helpers ------------------------------------------------------------------

    static Mat ToMat(float[] a, int w, int h) { var m = new Mat(h, w, MatType.CV_32FC1); Marshal.Copy(a, 0, m.Data, a.Length); return m; }

    float[] Blur(float[] a, double sigma)
    {
        using var m = ToMat(a, W, H);
        using var o = new Mat();
        Cv2.GaussianBlur(m, o, new Size(0, 0), Math.Max(0.5, sigma));
        return MatBytes.GetFloats(o);
    }

    /// <summary>0 at <paramref name="a"/>, 1 at <paramref name="b"/> (either may be the larger), eased in between.</summary>
    static float Ramp(float a, float b, float x) { x = Math.Clamp((x - a) / (b - a), 0, 1); return x * x * (3 - 2 * x); }

    Mat Part(params FacePart[] parts) => FaceParser.Mask(_parts, parts);

    Mat MaskOf(Func<Area, bool> wanted)
    {
        var b = new byte[W * H];
        for (int i = 0; i < b.Length; i++) b[i] = wanted(_area[i]) ? (byte)255 : (byte)0;
        var m = new Mat(H, W, MatType.CV_8UC1);
        Marshal.Copy(b, 0, m.Data, b.Length);
        return m;
    }

    static void Grow(Mat mask, double by)
    {
        int d = (int)by | 1;
        using var disc = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(d, d));
        Cv2.Dilate(mask, mask, disc);
    }

    int Index(Vector2 p) => Math.Clamp((int)p.Y, 0, H - 1) * W + Math.Clamp((int)p.X, 0, W - 1);
    bool Inside(Vector2 p) => p.X > 3 && p.Y > 3 && p.X < W - 4 && p.Y < H - 4;
    float CrispAt(Vector2 p) => _crisp[Index(p)];
    int CellOf(Vector2 p) => Math.Clamp((int)(p.Y / Cell), 0, _gh - 1) * _gw + Math.Clamp((int)(p.X / Cell), 0, _gw - 1);
    Vector2 Mark(int i) => _map.Landmarks![i];

    static double Length(List<Vector2> p) { double l = 0; for (int i = 1; i < p.Count; i++) l += Vector2.Distance(p[i - 1], p[i]); return l; }

    static List<Vector2> Smooth(List<Vector2> p, double sigma, bool closed)
    {
        int n = p.Count, r = (int)(sigma * 3);
        if (n < 5) return p;
        var kernel = new float[r + 1];
        for (int j = 0; j <= r; j++) kernel[j] = MathF.Exp((float)(-j * j / (2 * sigma * sigma)));
        var o = new List<Vector2>(n);
        for (int i = 0; i < n; i++)
        {
            int reach = closed ? Math.Min(r, n / 2) : Math.Min(r, Math.Min(i, n - 1 - i));
            Vector2 s = default; float w = 0;
            for (int j = -reach; j <= reach; j++)
            {
                float g = kernel[Math.Abs(j)];
                s += g * p[closed ? ((i + j) % n + n) % n : i + j];
                w += g;
            }
            o.Add(s / w);
        }
        return o;
    }

    /// <summary>Smooth by an amount that varies along the line; the ends stay put.</summary>
    static List<Vector2> SmoothBy(List<Vector2> p, float[] sigma)
    {
        var o = new List<Vector2>(p.Count);
        for (int i = 0; i < p.Count; i++)
        {
            int reach = Math.Min((int)(sigma[i] * 3), Math.Min(i, p.Count - 1 - i));
            Vector2 s = default; float w = 0, q = 2 * sigma[i] * sigma[i];
            for (int j = -reach; j <= reach; j++) { float g = MathF.Exp(-j * j / q); s += g * p[i + j]; w += g; }
            o.Add(s / w);
        }
        return o;
    }

    /// <summary>Points 1 px apart along the line.</summary>
    static List<Vector2> Resample(List<Vector2> p)
    {
        var o = new List<Vector2> { p[0] };
        double need = 1;
        for (int i = 1; i < p.Count; i++)
        {
            var a = p[i - 1];
            double d = Vector2.Distance(a, p[i]);
            while (d >= need) { a = Vector2.Lerp(a, p[i], (float)(need / d)); o.Add(a); d = Vector2.Distance(a, p[i]); need = 1; }
            need -= d;
        }
        if (Vector2.Distance(o[^1], p[^1]) > 0.3) o.Add(p[^1]);
        return o;
    }

    /// <summary>A smooth curve through the points (Catmull-Rom).</summary>
    static List<Vector2> Curve(params Vector2[] c)
    {
        var o = new List<Vector2>();
        for (int i = 0; i < c.Length - 1; i++)
            for (int s = 0; s < 16; s++)
            {
                Vector2 before = c[Math.Max(0, i - 1)], a = c[i], b = c[i + 1], after = c[Math.Min(c.Length - 1, i + 2)];
                float t = s / 16f;
                o.Add(0.5f * (2 * a + (b - before) * t + (2 * before - 5 * a + 4 * b - after) * t * t + (3 * a - before - 3 * b + after) * t * t * t));
            }
        o.Add(c[^1]);
        return Resample(o);
    }

    /// <summary>A curve that leaves one stroke and enters the next the way each was going: a round turn, not a corner.</summary>
    List<Vector2> Turn(Vector2 a, Vector2 leaving, Vector2 b, Vector2 entering)
    {
        float d = Vector2.Distance(a, b), reach = Math.Max(d * 0.75f, Math.Min(d * 1.3f, (float)(U * 0.05)));
        var p1 = a + leaving * reach; var p2 = b - entering * reach;
        int n = Math.Max(6, (int)(d * 2));
        var o = new List<Vector2>();
        for (int i = 0; i <= n; i++)
        {
            float x = i / (float)n, y = 1 - x;
            o.Add(y * y * y * a + 3 * y * y * x * p1 + 3 * y * x * x * p2 + x * x * x * b);
        }
        return o;
    }

    /// <summary>The way a stroke is going at its start or end.</summary>
    static Vector2 Heading(List<Vector2> p, bool atEnd)
    {
        int k = Math.Min(5, p.Count - 1);
        var v = atEnd ? p[^1] - p[^(k + 1)] : p[k] - p[0];
        float l = v.Length();
        return l < 1e-3f ? default : v / l;
    }

    // ---- 1. What to draw ----------------------------------------------------------------

    /// <summary>Very bright "hair" at the edge of the person is a white background shining through: not hair.</summary>
    void ClearGlare()
    {
        if (_map.Foreground is not { } person) return;
        var soft = Blur(_lum, U * 0.05);
        var edge = Blur(person.Data, U * 0.45);
        for (int i = 0; i < _area.Length; i++)
            if (_area[i] == Area.Hair && soft[i] > 0.80f && edge[i] < 0.93f) _area[i] = Area.Background;
    }

    /// <summary>The outlines of the face, hair, ears, neck and shoulders, where the photo may give no line of its own.</summary>
    void FindOutlines()
    {
        void Take(Area area, double sigma, double minArea, int most, params Area[] beside)
        {
            using var mask = MaskOf(a => a == area);
            foreach (var o in Contours(mask, sigma, minArea).Take(most)) Borders(area, o, beside);
        }
        Take(Area.Face, U * 0.07, 1, 1, Area.Background, Area.Neck, Area.Clothes, Area.Ear);
        Take(Area.Face, U * 0.07, 1, 1, Area.Hair);
        Take(Area.Hair, U * 0.11, 0.5, 2, Area.Background);
        Take(Area.Ear, U * 0.07, 0.08, 2, Area.Background);
        Take(Area.Neck, U * 0.07, 0.3, 1, Area.Background);
        Take(Area.Clothes, U * 0.10, 0.5, 1, Area.Background, Area.Neck);
    }

    /// <summary>Closed, smoothed outlines of a mask, largest first; the smallest worth having is in eye-widths squared.</summary>
    List<List<Vector2>> Contours(Mat mask, double sigma, double minArea)
    {
        using var m = new Mat();
        Cv2.GaussianBlur(mask, m, new Size(0, 0), Math.Max(1, sigma));
        Cv2.Threshold(m, m, 127, 255, ThresholdTypes.Binary);
        Cv2.FindContours(m, out Point[][] found, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        return found.Select(c => (c, area: Cv2.ContourArea(c))).Where(c => c.area > minArea * U * U).OrderByDescending(c => c.area)
            .Select(c => Smooth(c.c.Select(p => new Vector2(p.X, p.Y)).ToList(), Math.Max(2, sigma), true)).ToList();
    }

    /// <summary>Cut an outline where the area beyond it changes; keep the pieces that border a wanted area.</summary>
    void Borders(Area self, List<Vector2> outline, Area[] wanted)
    {
        const int PhotoEdge = -1, Nothing = -2;
        int n = outline.Count;
        double r = U * 0.22;
        var beyond = new int[n];
        var votes = new int[6];
        for (int i = 0; i < n; i++)
        {
            var p = outline[i];
            var along = outline[(i + 3) % n] - outline[(i - 3 + n) % n];
            if (p.X < 16 || p.Y < 16 || p.X > W - 17 || p.Y > H - 17 || along.Length() < 0.01f) { beyond[i] = PhotoEdge; continue; }
            along /= along.Length();
            var across = new Vector2(-along.Y, along.X);
            Array.Clear(votes);
            for (int side = -1; side <= 1; side += 2)
                for (double q = r * 0.4; q <= r; q += r * 0.2)
                {
                    int x = (int)(p.X + side * across.X * q), y = (int)(p.Y + side * across.Y * q);
                    if (x < 0 || y < 0 || x >= W || y >= H) continue;
                    var a = _area[y * W + x];
                    if (a != self) votes[(int)a]++;
                }
            beyond[i] = votes.Max() == 0 ? Nothing : Array.IndexOf(votes, votes.Max());
        }
        var keep = beyond.Select(b => b >= 0 && wanted.Contains((Area)b)).ToArray();

        void Add(List<Vector2> p) { if (p.Count > 3 && Length(p) > U * 0.5) _outlines.Add(Resample(p)); }
        int start = Array.FindIndex(keep, k => !k);
        if (start < 0) { Add([.. outline, outline[0]]); return; }

        // Runs of kept and dropped outline; short gaps are closed, unless the photo ends there.
        var runs = new List<(int at, int len, bool keep)>();
        for (int at = 0; at < n;)
        {
            int to = at;
            while (to < n && keep[(start + to) % n] == keep[(start + at) % n]) to++;
            runs.Add((at, to - at, keep[(start + at) % n]));
            at = to;
        }
        for (int i = 1; i < runs.Count - 1; i++)
            if (!runs[i].keep && runs[i].len < U * 0.35 && !Enumerable.Range(runs[i].at, runs[i].len).Any(j => beyond[(start + j) % n] == PhotoEdge))
                runs[i] = runs[i] with { keep = true };

        var piece = new List<Vector2>();
        foreach (var (at, len, wantedHere) in runs)
        {
            if (!wantedHere) { Add(piece); piece = []; continue; }
            for (int j = 0; j < len; j++) piece.Add(outline[(start + at + j) % n]);
        }
        Add(piece);
    }

    /// <summary>How far lines must stay exact (1, the eyes) or may be drawn smooth and long (0, hair, cheeks, clothes).</summary>
    void MakeCrisp()
    {
        _crisp = new float[W * H];
        void Zone(float weight, double grow, params FacePart[] parts)
        {
            using var m = Part(parts);
            Grow(m, U * grow);
            using var f = new Mat();
            m.ConvertTo(f, MatType.CV_32FC1, weight / 255.0);
            var z = Blur(MatBytes.GetFloats(f), U * 0.05);
            for (int i = 0; i < z.Length; i++) _crisp[i] = Math.Max(_crisp[i], z[i]);
        }
        Zone(1f, 0.20, FacePart.EyeL, FacePart.EyeR);
        Zone(0.55f, 0.10, FacePart.Nose);
        Zone(0.45f, 0.06, FacePart.Mouth);
    }

    /// <summary>The ink map (0 = paper, 1 = solid) and the direction strokes run in.</summary>
    void MakeInk()
    {
        int n = W * H;
        var person = _map.Foreground?.Data;

        // Exposure: judged by the face's own dark and light ends. The background counts as white.
        var skin = Enumerable.Range(0, n).Where(i => _area[i] == Area.Face).Select(i => _lum[i]).Order().ToArray();
        if (skin.Length < 100) throw new MinimalNotPossibleException("Minimal needs a larger face. Crop the photo closer to it, or use Mono or CMYK.");
        float lo = skin[skin.Length / 100], hi = Math.Max(lo + 0.05f, skin[skin.Length * 85 / 100]);
        var l = new float[n];
        for (int i = 0; i < n; i++)
        {
            l[i] = Math.Clamp((_lum[i] - lo) / (hi - lo), 0, 2.5f);
            if (person is not null) l[i] = l[i] * person[i] + 1.15f * (1 - person[i]);
        }
        var fine = Blur(l, U * 0.016); var beside = Blur(l, U * 0.0256);
        var mid = Blur(l, U * 0.045); var form = Blur(l, U * 0.11); var wide = Blur(l, U * 0.30);
        // Clothes: only broad lines, and only round the collar, so patterns and pockets don't compete with the face.
        var broad = Blur(l, U * 0.075);
        float[] collar;
        using (var body = MaskOf(a => a is Area.Neck or Area.Face))
        using (var f = new Mat()) { body.ConvertTo(f, MatType.CV_32FC1, 1 / 255.0); collar = Blur(MatBytes.GetFloats(f), U * 0.55); }

        // Hair is judged by its own lights and darks: fair hair needs strands too.
        var hair = Enumerable.Range(0, n).Where(i => _area[i] == Area.Hair).Select(i => mid[i]).Order().ToArray();
        float hairLo = 0, hairHi = 1, hairDark = 0.5f;
        if (hair.Length > 100)
        {
            hairLo = hair[hair.Length / 20];
            hairHi = Math.Max(hairLo + 0.15f, hair[hair.Length * 85 / 100]);
            hairDark = Math.Clamp(1 - hair[hair.Length / 2], 0.1f, 1);
        }

        using var lipMask = Part(FacePart.LipUpper, FacePart.LipLower);
        using var browMask = Part(FacePart.BrowL, FacePart.BrowR);
        using var mouthMask = Part(FacePart.Mouth);
        var lips = MatBytes.Get(lipMask); var brows = MatBytes.Get(browMask); var mouth = MatBytes.Get(mouthMask);

        _ink = new float[n];
        for (int i = 0; i < n; i++)
        {
            var area = _area[i];
            if (area == Area.Background) continue;
            // Lines are darker than what is right beside them, shapes than their wider surroundings; shadows are dark in themselves.
            float line = Ramp(0.012f, 0.05f, (beside[i] - fine[i]) / (beside[i] + 0.12f));
            float local = (wide[i] - mid[i]) / (wide[i] + 0.15f);
            float shape = Ramp(0.24f, 0.55f, local);
            float shadow = Ramp(0.44f + 0.08f * _detail, 0.05f, mid[i]);
            float ink;
            switch (area)
            {
                case Area.Hair:
                    float dark = Ramp(0.50f + 0.2f * _detail, 0, (mid[i] - hairLo) / (hairHi - hairLo)) * (0.24f + 0.40f * hairDark);
                    float strands = (0.105f + 0.03f * _detail) * Ramp(1.25f, 0.95f, (form[i] - hairLo) / (hairHi - hairLo));
                    ink = Math.Max(line * 0.6f * (0.55f + 0.6f * hairDark), Math.Max(dark, strands));
                    break;
                case Area.Clothes:
                    ink = 0.30f * Ramp(0.05f, 0.14f, (wide[i] - broad[i]) / (wide[i] + 0.15f)) * Ramp(0.05f, 0.20f, collar[i]);
                    break;
                case Area.Neck:
                    ink = Math.Max(line * 0.6f, Math.Max(shape * 0.6f, shadow * 0.45f));
                    break;
                default:
                    ink = Math.Max(line * 0.95f, Math.Max(shape, shadow * 0.6f));
                    break;
            }
            if (area == Area.Face)
            {
                ink = Math.Max(ink, 0.17f * _detail * Ramp(0.74f, 0.45f, form[i]));
                if (lips[i] != 0) ink = Math.Max(ink, (0.16f + 0.14f * _detail) * Ramp(0.95f, 0.6f, mid[i]));
                if (brows[i] != 0) ink = Math.Max(ink, 0.75f * Ramp(0.02f, 0.28f, local));
                if (mouth[i] != 0 && _lum[i] > lo + (hi - lo) * 0.35f) ink *= 0.25f; // teeth
            }
            _ink[i] = ink;
        }
        DropSpecks();
        if (_map.Protect is { } catchlights)
            for (int i = 0; i < n; i++) if (catchlights.Data[i] > 0.5f) _ink[i] = 0;

        // Direction: along the edges close up, along the form (from the wider shading) on plain skin. Kept as a
        // doubled angle, so opposite directions agree.
        _dirX = new float[n]; _dirY = new float[n];
        void Directions(double pre, double post, Func<int, float, float> weight)
        {
            using var g = ToMat(Blur(l, pre), W, H);
            using var gx = new Mat(); using var gy = new Mat();
            Cv2.Sobel(g, gx, MatType.CV_32FC1, 1, 0);
            Cv2.Sobel(g, gy, MatType.CV_32FC1, 0, 1);
            var x = MatBytes.GetFloats(gx); var y = MatBytes.GetFloats(gy);
            for (int i = 0; i < n; i++) (x[i], y[i]) = (y[i] * y[i] - x[i] * x[i], -2 * x[i] * y[i]);
            x = Blur(x, post); y = Blur(y, post);
            for (int i = 0; i < n; i++)
            {
                float m = MathF.Sqrt(x[i] * x[i] + y[i] * y[i]) + 1e-5f, w = weight(i, m) / m;
                _dirX[i] += x[i] * w; _dirY[i] += y[i] * w;
            }
        }
        Directions(U * 0.015, U * 0.03, (i, m) => _area[i] == Area.Hair
            ? Ramp(0.004f, 0.05f, m)
            : _crisp[i] * (0.1f + 2.5f * Ramp(0.0002f, 0.006f, m)) + (1 - _crisp[i]) * 1.5f * Ramp(0.003f, 0.04f, m));
        Directions(U * 0.08, U * 0.25, (_, _) => 0.25f);
    }

    /// <summary>A mark must have some size.</summary>
    void DropSpecks()
    {
        int n = W * H;
        var on = new byte[n];
        for (int i = 0; i < n; i++) on[i] = _ink[i] > 0.06f ? (byte)255 : (byte)0;
        using var mask = new Mat(H, W, MatType.CV_8UC1);
        Marshal.Copy(on, 0, mask.Data, n);
        using var labels = new Mat(); using var stats = new Mat(); using var centres = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centres);
        var label = new int[n];
        Marshal.Copy(labels.Data, label, 0, n);
        var size = Enumerable.Range(0, count).Select(k => stats.At<int>(k, (int)ConnectedComponentsTypes.Area)).ToArray();
        double min = U * U * 0.012;
        for (int i = 0; i < n; i++)
            if (label[i] == 0 || size[label[i]] < min * (_area[i] == Area.Face ? 1 : _area[i] == Area.Clothes ? 6 : 1.5)) _ink[i] = 0;
    }

    // ---- 2. Strokes ---------------------------------------------------------------------

    /// <summary>Points already drawn, for finding out quickly how near the closest one is.</summary>
    sealed class Neighbours
    {
        const int Size = 6;
        readonly Dictionary<int, List<Vector2>> _grid = [];
        static int Key(int x, int y) => (y + 64) * 65536 + x + 64;

        public void Add(List<Vector2> line)
        {
            for (int i = 0; i < line.Count; i += 2)
            {
                int k = Key((int)line[i].X / Size, (int)line[i].Y / Size);
                if (!_grid.TryGetValue(k, out var l)) _grid[k] = l = [];
                l.Add(line[i]);
            }
        }

        public bool Clear(Vector2 p, float d)
        {
            int m = (int)(d / Size) + 1, cx = (int)p.X / Size, cy = (int)p.Y / Size;
            for (int y = -m; y <= m; y++)
                for (int x = -m; x <= m; x++)
                    if (_grid.TryGetValue(Key(cx + x, cy + y), out var l))
                        foreach (var q in l) if (Vector2.DistanceSquared(p, q) < d * d) return false;
            return true;
        }
    }

    void Fill()
    {
        var drawn = new Neighbours();
        var tone = Blur(_ink, 1.2);
        float Tone(Vector2 p) => tone[(int)p.Y * W + (int)p.X];
        float Gap(Vector2 p) => _spacing / Math.Clamp(Tone(p), Faintest, 0.95f);

        // The most ink within a distance: near its own strong line an outline isn't needed, and hair with no ink
        // beside it (glare from a white background) shouldn't get one.
        float Most(Vector2 p, double reach)
        {
            int r = (int)reach, step = Math.Max(1, r / 4);
            float most = 0;
            for (int y = -r; y <= r; y += step)
                for (int x = -r; x <= r; x += step)
                {
                    var q = p + new Vector2(x, y);
                    if (Inside(q)) most = Math.Max(most, Tone(q));
                }
            return most;
        }
        var nearHair = new float[W * H];
        for (int i = 0; i < nearHair.Length; i++) nearHair[i] = _area[i] == Area.Hair ? 1 : 0;
        nearHair = Blur(nearHair, U * 0.05);
        var nearFace = new float[W * H];
        for (int i = 0; i < nearFace.Length; i++) nearFace[i] = _area[i] == Area.Face ? 1 : 0;
        nearFace = Blur(nearFace, U * 0.05);
        foreach (var outline in _outlines)
        {
            var piece = new List<Vector2>();
            void Flush() { if (piece.Count > 1 && Length(piece) > U * 0.4) { _strokes.Add(piece); drawn.Add(piece); } piece = []; }
            foreach (var p in outline)
            {
                bool given = Most(p, U * 0.05) > 0.45f;
                bool glare = nearHair[Index(p)] > 0.15f && nearFace[Index(p)] < 0.15f && Most(p, U * 0.18) < 0.085f;
                if (given || glare) Flush(); else piece.Add(p);
            }
            Flush();
        }

        Vector2 Along(Vector2 p, Vector2 was)
        {
            int i = (int)p.Y * W + (int)p.X;
            float a = MathF.Atan2(_dirY[i], _dirX[i]) / 2;
            var d = new Vector2(MathF.Cos(a), MathF.Sin(a));
            return Vector2.Dot(d, was) < 0 ? -d : d;
        }
        List<Vector2> Trace(Vector2 seed, int sign)
        {
            var o = new List<Vector2>();
            var p = seed; var d = Along(p, Vector2.UnitX) * sign;
            double turned = 0; int faint = 0;
            while (o.Count < U * 6)
            {
                var next = Along(p, d);
                turned += Math.Abs(Math.Asin(Math.Clamp(d.X * next.Y - d.Y * next.X, -1, 1)));
                float follow = 0.10f + 0.25f * CrispAt(p);
                d = Vector2.Normalize(d * (1 - follow) + next * follow);
                p += d;
                if (!Inside(p) || turned > 9) break;
                faint = Tone(p) < 0.09f ? faint + 1 : 0;
                if (faint > U * 0.04 || !drawn.Clear(p, Gap(p) * 0.62f)) break;
                o.Add(p);
            }
            return o;
        }

        // Darkest places first, so the strongest marks get the longest strokes.
        var seeds = new List<Vector2>();
        for (int y = 4; y < H - 4; y += 2) for (int x = 4; x < W - 4; x += 2) if (tone[y * W + x] > 0.10f) seeds.Add(new Vector2(x, y));
        int looked = 0;
        foreach (var seed in seeds.OrderByDescending(Tone))
        {
            if ((++looked & 1023) == 0) _ct.ThrowIfCancellationRequested();
            if (!drawn.Clear(seed, Gap(seed))) continue;
            var line = Trace(seed, -1);
            line.Reverse();
            line.Add(seed);
            line.AddRange(Trace(seed, 1));
            double shortest = _area[Index(seed)] != Area.Face ? 0.70 : CrispAt(seed) <= 0.4f ? 0.38 : Tone(seed) > 0.5f ? 0.10 : 0.25;
            if (line.Count < 2 || Length(line) < U * shortest) continue;
            line = Smooth(line, 1.5 + U * 0.05 * (1 - CrispAt(seed)), false);
            _strokes.Add(line);
            drawn.Add(line);
        }
    }

    // ---- 3. Connections -----------------------------------------------------------------

    /// <summary>The cheapest way over the cost grid from cells whose distance is 0 to the first cell that is wanted, or -1.</summary>
    int Route(float[] dist, int[] prev, IEnumerable<int> from, Func<int, bool> wanted)
    {
        Array.Fill(dist, float.MaxValue);
        var queue = new PriorityQueue<int, float>();
        foreach (int k in from) { dist[k] = 0; prev[k] = -1; queue.Enqueue(k, 0); }
        while (queue.TryDequeue(out int u, out float du))
        {
            if (du > dist[u]) continue;
            if (wanted(u)) return u;
            int ux = u % _gw, uy = u / _gw;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int x = ux + dx, y = uy + dy;
                    if ((dx | dy) == 0 || x < 0 || y < 0 || x >= _gw || y >= _gh) continue;
                    int v = y * _gw + x;
                    float d = du + (_cost[u] + _cost[v]) * 0.5f * (dx != 0 && dy != 0 ? 1.414f : 1);
                    if (d < dist[v]) { dist[v] = d; prev[v] = u; queue.Enqueue(v, d); }
                }
        }
        return -1;
    }

    /// <summary>
    /// Connect the separate marks before ordering them: each by the cheapest path to the rest, preferring the natural
    /// lines of a face (side of the nose, smile line, edge of the lips, jaw). Marks not worth their path are dropped.
    /// The line then goes and comes back along the same bridge, so an eye costs one thin line, not several.
    /// </summary>
    void Bridge()
    {
        _gw = (W + Cell - 1) / Cell; _gh = (H + Cell - 1) / Cell;
        int cells = _gw * _gh;
        _cost = new float[cells];
        using (var whites = Part(FacePart.EyeL, FacePart.EyeR, FacePart.Mouth))
        {
            var white = MatBytes.Get(whites);
            for (int k = 0; k < cells; k++)
            {
                int i = Math.Min(H - 1, k / _gw * Cell + 2) * W + Math.Min(W - 1, k % _gw * Cell + 2);
                float bare = _area[i] switch { Area.Face => 16, Area.Background => 7, Area.Neck => 5, _ => 3 };
                if (white[i] != 0) bare = 24;
                if (_map.Protect is { } catchlights && catchlights.Data[i] > 0.3f) bare = 60;
                _cost[k] = bare + (1.2f - bare) * Math.Min(1, _ink[i] * 1.6f);
            }
        }
        void Guide(List<Vector2> line, float cost) { foreach (var p in line) { int k = CellOf(p); _cost[k] = Math.Min(_cost[k], cost); } }
        using (var nose = Part(FacePart.Nose)) foreach (var o in Contours(nose, U * 0.06, 0.1).Take(1)) Guide(o, 2.6f);
        using (var lips = Part(FacePart.LipUpper, FacePart.LipLower, FacePart.Mouth)) foreach (var o in Contours(lips, U * 0.05, 0.05).Take(1)) Guide(o, 2.2f);
        using (var face = MaskOf(a => a == Area.Face)) foreach (var o in Contours(face, U * 0.07, 1).Take(1)) Guide(o, 1.8f);
        foreach (bool left in new[] { true, false })
        {
            Vector2 wing = Mark(left ? 31 : 35), corner = Mark(left ? 48 : 54), inner = Mark(left ? 39 : 42);
            var outwards = new Vector2((float)((left ? -1 : 1) * U * 0.22), 0);
            Guide(Curve(wing + outwards * 0.6f, (wing + corner) / 2 + outwards * 1.2f, corner + outwards * 0.6f), 3.2f);                 // smile line
            Guide(Curve(inner, Vector2.Lerp(Mark(27), Mark(28), 0.5f) + outwards * 0.7f, Mark(29) + outwards * 0.8f, wing), 3.2f);       // side of the nose
            Guide(Curve(Mark(left ? 21 : 22), inner), 3.6f);                                                                              // brow to eye
            Guide(Curve(Mark(left ? 36 : 45), Mark(left ? 17 : 26), Mark(left ? 0 : 16)), 3.6f);                                          // eye to temple
        }

        // Marks: strokes that touch, or nearly.
        var parent = Enumerable.Range(0, _strokes.Count).ToArray();
        int Find(int a) { while (parent[a] != a) a = parent[a] = parent[parent[a]]; return a; }
        var owner = new int[cells];
        Array.Fill(owner, -1);
        for (int s = 0; s < _strokes.Count; s++)
            foreach (var p in _strokes[s])
            {
                int k = CellOf(p);
                _cost[k] = Math.Min(_cost[k], 0.7f);
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int x = k % _gw + dx, y = k / _gw + dy;
                        if (x < 0 || y < 0 || x >= _gw || y >= _gh) continue;
                        if (owner[y * _gw + x] is >= 0 and int o) parent[Find(o)] = Find(s);
                    }
                owner[k] = s;
            }
        var size = new Dictionary<int, double>();
        for (int s = 0; s < _strokes.Count; s++) { int m = Find(s); size[m] = size.GetValueOrDefault(m) + Length(_strokes[s]); }

        // The features always count, however long the way to them.
        using var features = Part(FacePart.Nose, FacePart.EyeL, FacePart.EyeR, FacePart.LipUpper, FacePart.LipLower, FacePart.Mouth, FacePart.BrowL, FacePart.BrowR);
        Grow(features, U * 0.2);
        var feature = MatBytes.Get(features);

        int main = size.MaxBy(v => v.Value).Key;
        var reached = new bool[cells];
        void Reach(int mark) { for (int k = 0; k < cells; k++) if (owner[k] >= 0 && Find(owner[k]) == mark) reached[k] = true; }
        Reach(main);
        var gone = new HashSet<int>();
        var dist = new float[cells]; var prev = new int[cells];
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            int hit = Route(dist, prev, Enumerable.Range(0, cells).Where(k => reached[k]), k => !reached[k] && owner[k] >= 0 && !gone.Contains(Find(owner[k])));
            if (hit < 0) break;
            int mark = Find(owner[hit]), at = Index(_strokes[owner[hit]][0]);
            bool key = feature[at] != 0 && size[mark] > U * 0.12;
            if (!key && size[mark] < dist[hit] * Cell * (_area[at] == Area.Face ? 0.45 : 0.8)) { gone.Add(mark); continue; }
            for (int v = hit; v >= 0; v = prev[v]) { _cost[v] = Math.Min(_cost[v], 0.8f); reached[v] = true; }
            Reach(mark);
        }
        int index = 0;
        _strokes.RemoveAll(_ => gone.Contains(Find(index++)));
    }

    // ---- 4. One line --------------------------------------------------------------------

    /// <summary>
    /// The order and direction to draw the strokes in, as stroke × 2 + (1 if drawn backwards): nearest first, then
    /// improved by reversing stretches and moving single strokes while that shortens the travel.
    /// </summary>
    int[] Order(Action<double> report)
    {
        int n = _strokes.Count;
        var end = new Vector2[2 * n];
        for (int i = 0; i < n; i++) { end[2 * i] = _strokes[i][0]; end[2 * i + 1] = _strokes[i][^1]; }
        // Price of going from one end to another: the distance, weighted by what it crosses.
        var price = new float[2 * n, 2 * n];
        Parallel.For(0, 2 * n, new ParallelOptions { CancellationToken = _ct }, i =>
        {
            for (int j = i + 1; j < 2 * n; j++)
            {
                float d = Vector2.Distance(end[i], end[j]), v = d * 3;
                if (d < U * 1.5)
                {
                    int k = Math.Max(1, (int)(d / 6));
                    float sum = 0;
                    for (int q = 0; q <= k; q++) sum += _cost[CellOf(Vector2.Lerp(end[i], end[j], q / (float)k))];
                    v = d * Math.Min(4, sum / (k + 1)) + 1;
                }
                price[i, j] = price[j, i] = v;
            }
        });

        int first = 0;
        for (int i = 1; i < n; i++) if (_strokes[i][0].Y > _strokes[first][0].Y) first = i;
        var tour = new List<int>(n) { 2 * first };
        var used = new bool[n];
        used[first] = true;
        while (tour.Count < n)
        {
            int from = tour[^1] ^ 1, best = -1;
            for (int o = 0; o < 2 * n; o++) if (!used[o / 2] && (best < 0 || price[from, o] < price[from, best])) best = o;
            used[best / 2] = true;
            tour.Add(best);
        }

        var t = tour.ToArray();
        float Hop(int i, int j) => i < 0 || j >= n ? 0 : price[t[i] ^ 1, t[j]];
        for (int pass = 0; pass < 25; pass++)
        {
            report(0.7 + 0.2 * pass / 25);
            bool better = false;
            for (int i = 0; i < n - 1; i++)
            {
                _ct.ThrowIfCancellationRequested();
                for (int j = i + 1; j < n; j++)
                {
                    float was = Hop(i - 1, i) + Hop(j, j + 1);
                    float now = (i > 0 ? price[t[i - 1] ^ 1, t[j] ^ 1] : 0) + (j < n - 1 ? price[t[i], t[j + 1]] : 0);
                    if (now >= was - 0.01f) continue;
                    Array.Reverse(t, i, j - i + 1);
                    for (int k = i; k <= j; k++) t[k] ^= 1;
                    better = true;
                }
            }
            for (int i = 0; i < n; i++)
            {
                float gain = Hop(i - 1, i) + Hop(i, i + 1) - (i > 0 && i < n - 1 ? price[t[i - 1] ^ 1, t[i + 1]] : 0);
                if (gain < 1) continue;
                int stroke = t[i], place = -1; float most = 0.01f;
                for (int j = 0; j < n - 1; j++)
                {
                    if (j == i || j == i - 1) continue;
                    foreach (int s in new[] { t[i], t[i] ^ 1 })
                    {
                        float net = gain - (price[t[j] ^ 1, s] + price[s ^ 1, t[j + 1]] - Hop(j, j + 1));
                        if (net > most) { most = net; place = j; stroke = s; }
                    }
                }
                if (place < 0) continue;
                var l = t.ToList();
                l.RemoveAt(i);
                l.Insert(place < i ? place + 1 : place, stroke);
                t = [.. l];
                better = true;
            }
            if (!better) break;
        }
        return t;
    }

    List<Vector2> Join(Action<double> report)
    {
        var order = Order(report);
        var line = new List<Vector2>();
        var joints = new List<int>(); // where joins start and end
        var dist = new float[_gw * _gh]; var prev = new int[_gw * _gh];
        for (int i = 0; i < order.Length; i++)
        {
            _ct.ThrowIfCancellationRequested();
            var stroke = _strokes[order[i] / 2];
            if ((order[i] & 1) == 1) { stroke = [.. stroke]; stroke.Reverse(); }
            if (i > 0)
            {
                var a = line[^1]; var b = stroke[0];
                List<Vector2> path;
                if (Nearby(a, b)) path = Turn(a, Heading(line, true), b, Heading(stroke, false));
                else
                {   // A longer join finds its way along what is already dark.
                    int from = CellOf(a), to = CellOf(b);
                    Route(dist, prev, [from], k => k == to);
                    path = [b];
                    for (int v = prev[to]; v > -1 && v != from; v = prev[v]) path.Add(new Vector2(v % _gw * Cell + 2, v / _gw * Cell + 2));
                    path.Add(a);
                    path.Reverse();
                    path = Smooth(Smooth(Resample(path), U * 0.16, false), U * 0.08, false);
                }
                joints.Add(line.Count);
                line.AddRange(path.Skip(1));
                joints.Add(line.Count);
            }
            line.AddRange(stroke);
        }
        report(0.95);
        return Finish(line, joints);
    }

    /// <summary>Close enough for a plain turn: a small step anywhere, or a wider one between strands of hair.</summary>
    bool Nearby(Vector2 a, Vector2 b)
    {
        float d = Vector2.Distance(a, b);
        if (d <= U * 0.12) return true;
        if (d > U * 0.40) return false;
        int k = Math.Max(1, (int)(d / Cell));
        for (int q = 0; q <= k; q++) if (_area[Index(Vector2.Lerp(a, b, q / (float)k))] != Area.Hair) return false;
        return true;
    }

    /// <summary>Space the points evenly, then smooth: a little everywhere, most at the joins, least at the eyes.</summary>
    List<Vector2> Finish(List<Vector2> line, List<int> joints)
    {
        var pts = new List<Vector2>(line.Count);
        var corners = new List<int>();
        int next = 0;
        for (int i = 0; i < line.Count; i++)
        {
            while (next < joints.Count && joints[next] == i) { corners.Add(pts.Count); next++; }
            if (pts.Count == 0) { pts.Add(line[i]); continue; }
            var from = pts[^1];
            float gap = Vector2.Distance(from, line[i]);
            if (gap < 0.8f) continue;
            int k = Math.Max(1, (int)MathF.Round(gap));
            for (int j = 1; j <= k; j++) pts.Add(Vector2.Lerp(from, line[i], j / (float)k));
        }
        var sigma = new float[pts.Count];
        for (int i = 0; i < sigma.Length; i++) sigma[i] = (float)(1.6 + U * 0.030 * (1 - CrispAt(pts[i])));
        int reach = Math.Max(1, (int)(U * 0.14));
        foreach (int c in corners)
            for (int j = Math.Max(0, c - reach); j < Math.Min(sigma.Length, c + reach); j++)
            {
                float z = (j - c) / (float)reach;
                sigma[j] = Math.Max(sigma[j], (float)((2.0 + U * 0.055 * (1 - CrispAt(pts[j]))) * (1 - z * z)));
            }
        return SmoothBy(pts, sigma);
    }
}
