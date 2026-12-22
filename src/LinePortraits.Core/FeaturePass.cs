using System.Numerics;

namespace LinePortraits.Core;

/// <summary>
/// Makes the eyes, nostrils and mouth read clearly (the Feature detail setting), in two steps:
/// <see cref="Sharpen"/> raises the photo's contrast around them before drawing, so they stand out from the
/// skin; <see cref="Trace"/> then ends the drawing by going over the dark lines the photo has there (lids,
/// lash line, lip line, nostrils), more often where they are stronger. Tracing the photo's own lines, not the
/// landmarks, keeps them in the right place when the landmarks are a little off.
/// </summary>
public static class FeaturePass
{
    /// <summary>The photo with more local contrast around the features. Colours keep their hue.</summary>
    public static SourceImage Sharpen(SourceImage img, ImportanceMap map, double amount)
    {
        if (map.Features is not { } mask || amount <= 0 || mask.Width != img.Width || mask.Height != img.Height) return img;
        var lum = img.Luminance();
        var around = lum.Blur(map.EyeWidth * 0.45);
        int n = lum.Data.Length;
        var r = (float[])img.R.Data.Clone(); var g = (float[])img.G.Data.Clone(); var b = (float[])img.B.Data.Clone();
        for (int i = 0; i < n; i++)
        {
            float m = mask.Data[i];
            if (m <= 0.01f) continue;
            float old = lum.Data[i];
            float change = (float)(1.25 * amount) * m * (old - around.Data[i]);
            if (change < 0) change *= Math.Min(1, old / 0.25f); // dark already: leave it its own shades
            float now = Math.Clamp(old + change, 0.02f, 1f);
            if (now <= old)
            {
                float k = now / Math.Max(old, 1e-3f);
                r[i] *= k; g[i] *= k; b[i] *= k;
            }
            else
            {
                float k = (now - old) / Math.Max(1 - old, 1e-3f); // towards white
                r[i] += (1 - r[i]) * k; g[i] += (1 - g[i]) * k; b[i] += (1 - b[i]) * k;
            }
        }
        return new SourceImage(new Raster(img.Width, img.Height, r), new Raster(img.Width, img.Height, g), new Raster(img.Width, img.Height, b));
    }

    sealed record Stroke(List<Vector2> Points, double Strength, int Feature);

    /// <summary>
    /// Continue <paramref name="line"/> over the photo's dark lines in the features; returns the length added (px).
    /// </summary>
    /// <param name="dark">This pen's darkness, for routing between strokes under cover of existing tone.</param>
    /// <param name="blocked">Places the line may not enter (catchlights, outside the outline).</param>
    public static double Trace(List<Vector2> line, Raster luminance, ImportanceMap map, float[] dark, Func<double, double, bool> blocked, double amount, Rng rng)
    {
        if (map.Features is not { } mask || amount <= 0 || line.Count == 0) return 0;
        var strokes = FindStrokes(luminance, mask, map.EyeWidth, blocked);
        if (strokes.Count == 0) return 0;
        var router = new Router(luminance.Width, luminance.Height, dark, blocked);

        double added = 0;
        int feature = 0;
        var at = line[^1];
        void Go(Vector2 p) { added += Vector2.Distance(at, p); line.Add(p); at = p; }

        while (strokes.Count > 0)
        {
            // The nearest end of any stroke left, finishing one feature before moving to the next: every trip
            // between them crosses bare skin.
            bool stay = strokes.Any(k => k.Feature == feature);
            int best = 0; bool fromEnd = false; float bestD = float.MaxValue;
            for (int i = 0; i < strokes.Count; i++)
            {
                if (stay && strokes[i].Feature != feature) continue;
                float a = Vector2.DistanceSquared(at, strokes[i].Points[0]), b = Vector2.DistanceSquared(at, strokes[i].Points[^1]);
                if (Math.Min(a, b) < bestD) { bestD = Math.Min(a, b); best = i; fromEnd = b < a; }
            }
            var s = strokes[best];
            strokes.RemoveAt(best);
            feature = s.Feature;
            var pts = s.Points;
            if (fromEnd) pts.Reverse();

            foreach (var p in router.Route(at, pts[0], rng)) Go(p);

            // Back and forth, each pass a little to one side, so the passes build a line with some body.
            // Fewer where the drawing is already dark: more passes there only fill the feature in solid.
            double ink = pts.Average(p => dark[(int)p.Y * luminance.Width + (int)p.X]);
            int passes = 1 + (int)Math.Round(3.5 * amount * s.Strength * (1 - 0.5 * ink));
            for (int k = 0; k < passes; k++)
            {
                double side = k == 0 ? 0 : (k % 2 == 1 ? 1 : -1) * (0.35 + 0.35 * (k / 2)), wobble = rng.Range(0, 2 * Math.PI);
                for (int i = 0; i < pts.Count; i++)
                {
                    var t = pts[Math.Min(i + 1, pts.Count - 1)] - pts[Math.Max(i - 1, 0)];
                    float len = t.Length();
                    if (len < 1e-4f) continue;
                    var normal = new Vector2(-t.Y, t.X) / len;
                    var p = pts[i] + normal * (float)(side * (k % 2 == 1 ? -1 : 1) + 0.3 * Math.Sin(wobble + i * 0.22));
                    if (!blocked(p.X, p.Y)) Go(p);
                }
                pts.Reverse();
            }
        }
        return added;
    }

    /// <summary>Dark lines inside the mask: crests of darkness, thinned to one pixel and joined into strokes.</summary>
    static List<Stroke> FindStrokes(Raster luminance, Raster mask, double eyeWidth, Func<double, double, bool> blocked)
    {
        int w = luminance.Width, h = luminance.Height;
        double sigma = Math.Max(1.0, eyeWidth * 0.028);
        var l = luminance.Blur(sigma);
        var strength = new float[w * h]; var along = new float[w * h];
        for (int y = 2; y < h - 2; y++)
            for (int x = 2; x < w - 2; x++)
            {
                int i = y * w + x;
                if (mask.Data[i] < 0.35f) continue;
                // Second derivatives of brightness: large and positive across a dark line.
                double xx = l[x + 1, y] - 2 * l[x, y] + l[x - 1, y], yy = l[x, y + 1] - 2 * l[x, y] + l[x, y - 1];
                double xy = (l[x + 1, y + 1] - l[x - 1, y + 1] - l[x + 1, y - 1] + l[x - 1, y - 1]) / 4;
                double mean = (xx + yy) / 2, diff = Math.Sqrt((xx - yy) * (xx - yy) / 4 + xy * xy);
                strength[i] = (float)(Math.Max(0, mean + diff) * sigma * sigma);
                along[i] = (float)(0.5 * Math.Atan2(2 * xy, xx - yy) + Math.PI / 2);
            }

        // Keep crests only: darker-lined than the pixels on either side.
        var crest = new List<int>();
        for (int y = 3; y < h - 3; y++)
            for (int x = 3; x < w - 3; x++)
            {
                int i = y * w + x;
                if (strength[i] <= 0 || blocked(x + 0.5, y + 0.5)) continue;
                double nx = -Math.Sin(along[i]), ny = Math.Cos(along[i]);
                if (strength[i] >= Sample(x + nx, y + ny) && strength[i] > Sample(x - nx, y - ny)) crest.Add(i);
            }
        if (crest.Count == 0) return [];
        var sorted = crest.Select(i => strength[i]).Order().ToArray();
        float top = sorted[(int)(sorted.Length * 0.97)];
        float high = Math.Max(0.012f, 0.4f * top), low = Math.Max(0.006f, 0.16f * top);

        var isCrest = new bool[w * h];
        foreach (int i in crest) if (strength[i] >= low) isCrest[i] = true;
        var used = new bool[w * h];
        var strokes = new List<Stroke>();
        var features = Label(mask, 0.35f);
        foreach (int seed in crest.Where(i => strength[i] >= high).OrderByDescending(i => strength[i]))
        {
            if (used[seed]) continue;
            var forward = Follow(seed, 1); var back = Follow(seed, -1);
            back.Reverse();
            var path = back.Concat([seed]).Concat(forward).ToList();
            foreach (int i in path) // claim a band, so a thick line isn't traced twice side by side
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        used[i + dy * w + dx] = true;
            if (path.Count < Math.Max(5, eyeWidth * 0.13)) continue;
            double mean = path.Average(i => strength[i]);
            strokes.Add(new Stroke(Smooth(path.Select(i => new Vector2(i % w + 0.5f, i / w + 0.5f)).ToList()), Math.Clamp(mean / top, 0, 1), features[seed]));
        }
        return strokes;

        float Sample(double x, double y) => strength[(int)Math.Round(y) * w + (int)Math.Round(x)];

        List<int> Follow(int from, int sign)
        {
            var found = new List<int>();
            var mine = new HashSet<int> { from };
            double dir = along[from] + (sign < 0 ? Math.PI : 0);
            int cur = from;
            while (found.Count < 4000)
            {
                int cx = cur % w, cy = cur / w, next = -1; double bestScore = 0.45; // within about 60 degrees
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int j = (cy + dy) * w + cx + dx;
                        if (cx + dx < 3 || cy + dy < 3 || cx + dx >= w - 3 || cy + dy >= h - 3 || !isCrest[j] || used[j] || mine.Contains(j)) continue;
                        double d = Math.Sqrt(dx * dx + dy * dy), score = (dx * Math.Cos(dir) + dy * Math.Sin(dir)) / d - 0.12 * (d - 1);
                        if (score > bestScore) { bestScore = score; next = j; }
                    }
                if (next < 0) break;
                double step = Math.Atan2(next / w - cy, next % w - cx), t = along[next];
                if (Math.Cos(t - step) < 0) t += Math.PI;
                dir = Math.Atan2(Math.Sin(dir) + Math.Sin(t), Math.Cos(dir) + Math.Cos(t));
                found.Add(next); mine.Add(next); cur = next;
            }
            return found;
        }
    }

    /// <summary>Number the separate features from 1.</summary>
    static int[] Label(Raster mask, float level)
    {
        int w = mask.Width, next = 0;
        var label = new int[mask.Data.Length];
        var queue = new Queue<int>();
        for (int start = 0; start < label.Length; start++)
        {
            if (label[start] != 0 || mask.Data[start] < level) continue;
            label[start] = ++next; queue.Enqueue(start);
            while (queue.TryDequeue(out int i))
                foreach (int j in new[] { i % w > 0 ? i - 1 : i, i % w < w - 1 ? i + 1 : i, i - w, i + w })
                    if (j >= 0 && j < label.Length && label[j] == 0 && mask.Data[j] >= level) { label[j] = next; queue.Enqueue(j); }
        }
        return label;
    }

    static List<Vector2> Smooth(List<Vector2> p)
    {
        for (int round = 0; round < 3; round++)
        {
            var q = new List<Vector2>(p);
            for (int i = 1; i < p.Count - 1; i++) q[i] = (p[i - 1] + 2 * p[i] + p[i + 1]) / 4;
            p = q;
        }
        return p;
    }

    /// <summary>Finds the way between two points that stays under existing tone where it can, on a 3 px grid.</summary>
    sealed class Router
    {
        const int Grid = 3;
        readonly int _w, _h;
        readonly float[] _cost;
        readonly Func<double, double, bool> _blocked;

        public Router(int width, int height, float[] dark, Func<double, double, bool> blocked)
        {
            _blocked = blocked;
            _w = (width + Grid - 1) / Grid; _h = (height + Grid - 1) / Grid;
            _cost = new float[_w * _h];
            for (int y = 0; y < _h; y++)
                for (int x = 0; x < _w; x++)
                {
                    int px = Math.Min(x * Grid + 1, width - 1), py = Math.Min(y * Grid + 1, height - 1);
                    float d = dark[py * width + px];
                    _cost[y * _w + x] = blocked(px, py) ? 500 : 1 + 7 * (1 - Math.Min(1, d / 0.45f));
                }
        }

        public List<Vector2> Route(Vector2 from, Vector2 to, Rng rng)
        {
            if (Vector2.Distance(from, to) < 2.5 * Grid) return [];
            int Cell(Vector2 p) => Math.Clamp((int)p.Y / Grid, 0, _h - 1) * _w + Math.Clamp((int)p.X / Grid, 0, _w - 1);
            int a = Cell(from), b = Cell(to);
            var dist = new float[_cost.Length]; Array.Fill(dist, float.MaxValue);
            var prev = new int[_cost.Length];
            var queue = new PriorityQueue<int, float>();
            float Left(int c) { float dx = c % _w - b % _w, dy = c / _w - b / _w; return MathF.Sqrt(dx * dx + dy * dy); }
            dist[a] = 0; prev[a] = -1; queue.Enqueue(a, Left(a));
            while (queue.TryDequeue(out int c, out float priority))
            {
                if (c == b) break;
                if (priority > dist[c] + Left(c) + 1e-3f) continue;
                int cx = c % _w, cy = c / _w;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int x = cx + dx, y = cy + dy;
                        if ((dx == 0 && dy == 0) || x < 0 || y < 0 || x >= _w || y >= _h) continue;
                        int j = y * _w + x;
                        float nd = dist[c] + _cost[j] * (dx != 0 && dy != 0 ? 1.414f : 1);
                        if (nd < dist[j]) { dist[j] = nd; prev[j] = c; queue.Enqueue(j, nd + Left(j)); }
                    }
            }
            var path = new List<Vector2> { to };
            for (int c = prev[b]; c >= 0 && c != a; c = prev[c]) path.Add(new Vector2((c % _w + 0.5f) * Grid, (c / _w + 0.5f) * Grid));
            path.Add(from);
            path.Reverse();
            var smooth = Smooth(Smooth(Smooth(path)));
            // The grid gives ruler-straight runs over bare skin; bow the trip a little, as a hand would.
            var span = to - from;
            var bow = new Vector2(-span.Y, span.X) * (float)((rng.Next() < 0.5 ? -1 : 1) * rng.Range(0.06, 0.12));
            float ripple = (float)rng.Range(0.25, 0.5);
            for (int i = 1; i < smooth.Count - 1; i++)
            {
                float u = i / (smooth.Count - 1f);
                smooth[i] += bow * (MathF.Sin(MathF.PI * u) + ripple * MathF.Sin(2 * MathF.PI * u));
            }
            for (int i = 0; i < smooth.Count; i++) if (_blocked(smooth[i].X, smooth[i].Y)) smooth[i] = path[i];
            return smooth.Skip(1).SkipLast(1).ToList();
        }
    }
}
