using System.Globalization;
using System.Numerics;
using System.Text;

namespace LinePortraits.Core;

/// <summary>
/// Writes a plotter-ready SVG in millimetres. Each pen is an Inkscape layer named "1-cyan", "2-magenta", …
/// so the AxiDraw extension can plot them one at a time, in order. Each layer is a single path.
/// </summary>
public static class SvgExporter
{
    public static string ToSvg(Drawing d, double simplifyToleranceMm = 0.03)
    {
        var layout = PageLayout.Fit(d.Settings, d.Width, d.Height);
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine(string.Format(ci,
            "<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:inkscape=\"http://www.inkscape.org/namespaces/inkscape\" " +
            "width=\"{0}mm\" height=\"{1}mm\" viewBox=\"0 0 {0} {1}\">", layout.PaperWidthMm, layout.PaperHeightMm));
        sb.AppendLine($"  <!-- seed text: {Escape(d.SeedText)} | seed: {d.Seed} | importance: {d.ImportanceSource} -->");

        int n = 1;
        foreach (var layer in d.Layers)
        {
            var mm = layer.Points.Select(p => new Vector2(
                (float)(layout.OffsetXMm + p.X * layout.MmPerPx),
                (float)(layout.OffsetYMm + p.Y * layout.MmPerPx))).ToList();
            var simple = Simplify(mm, (float)simplifyToleranceMm);

            sb.AppendLine($"  <g inkscape:groupmode=\"layer\" inkscape:label=\"{n++}-{layer.Ink.Name}\" id=\"layer-{layer.Ink.Name}\">");
            sb.Append(string.Format(ci,
                "    <path fill=\"none\" stroke=\"{0}\" stroke-width=\"{1}\" stroke-linecap=\"round\" stroke-linejoin=\"round\" d=\"",
                layer.Ink.Hex, d.Settings.PenWidthMm));
            for (int i = 0; i < simple.Count; i++)
            {
                if (i > 0 && i % 8 == 0) sb.Append("\n      ");
                sb.Append(i == 0 ? 'M' : (i == 1 ? 'L' : ' '));
                sb.Append(simple[i].X.ToString("0.###", ci)).Append(',').Append(simple[i].Y.ToString("0.###", ci));
            }
            sb.AppendLine("\"/>");
            sb.AppendLine("  </g>");
        }
        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    static string Escape(string s) => s.Replace("--", "- -").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>Ramer–Douglas–Peucker (iterative) to drop points that don't change the line visibly.</summary>
    public static List<Vector2> Simplify(List<Vector2> pts, float tol)
    {
        if (pts.Count < 3 || tol <= 0) return pts;
        // Work in chunks so a long scribble can't make RDP quadratic.
        const int chunk = 4000;
        if (pts.Count > chunk)
        {
            var all = new List<Vector2>();
            for (int start = 0; start < pts.Count - 1; start += chunk)
            {
                int end = Math.Min(pts.Count - 1, start + chunk);
                var part = SimplifyChunk(pts.GetRange(start, end - start + 1), tol);
                all.AddRange(start == 0 ? part : part.Skip(1));
            }
            return all;
        }
        return SimplifyChunk(pts, tol);
    }

    static List<Vector2> SimplifyChunk(List<Vector2> pts, float tol)
    {
        if (pts.Count < 3) return pts;
        var keep = new bool[pts.Count];
        keep[0] = keep[^1] = true;
        var stack = new Stack<(int, int)>();
        stack.Push((0, pts.Count - 1));
        float tol2 = tol * tol;
        while (stack.Count > 0)
        {
            var (a, b) = stack.Pop();
            if (b - a < 2) continue;
            Vector2 pa = pts[a], ab = pts[b] - pa;
            float len2 = ab.LengthSquared();
            float maxD = -1; int idx = -1;
            for (int i = a + 1; i < b; i++)
            {
                var ap = pts[i] - pa;
                float d2;
                if (len2 < 1e-12f) d2 = ap.LengthSquared();
                else
                {
                    float t = Math.Clamp(Vector2.Dot(ap, ab) / len2, 0, 1);
                    d2 = (ap - t * ab).LengthSquared();
                }
                if (d2 > maxD) { maxD = d2; idx = i; }
            }
            if (maxD > tol2) { keep[idx] = true; stack.Push((a, idx)); stack.Push((idx, b)); }
        }
        var result = new List<Vector2>();
        for (int i = 0; i < pts.Count; i++) if (keep[i]) result.Add(pts[i]);
        return result;
    }
}
