using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using LinePortraits.Core;

namespace LinePortraits.Vision;

/// <summary>
/// Writes a <see cref="Booklet"/> as a PDF (A4 landscape, for printing) or as an HTML page with a
/// folder of images and settings files beside it (for the screen).
/// </summary>
[SupportedOSPlatform("windows")]
public static class BookletWriter
{
    const int Dpi = 200;
    const int PageW = 2339, PageH = 1654;   // A4 landscape at 200 dpi
    const int Margin = 90;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Color Accent = Color.FromArgb(0x2B, 0x6C, 0xB0);

    public static void Write(Booklet b, string path, IProgress<(int done, int total, string stage)>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".pdf") WritePages(b, path, pdf: true, progress, ct);
        else if (ext == ".png") WritePages(b, path, pdf: false, progress, ct); // one PNG per page: name_01.png, …
        else WriteHtml(b, path, progress, ct);
    }

    // ---- Shared -------------------------------------------------------------------------

    static string ModeName(Booklet b) => b.Base.Mode == ColourMode.Cmyk ? "CMYK" : "Mono";

    static string Fmt(ParamSpec spec, double v) => spec.Format(v);

    static double LineMetres(Drawing d)
    {
        var layout = PageLayout.Fit(d.Settings, d.Width, d.Height);
        return d.Layers.Sum(l => l.LengthPx) * layout.MmPerPx / 1000;
    }

    static string Caption(BookletVariant v) =>
        $"tone error {v.Tone.Score:0.0} · line {LineMetres(v.Drawing):0} m";

    /// <summary>The drawing as a bitmap at <paramref name="scale"/> output px per working px, optionally cropped.</summary>
    static Bitmap Render(Drawing d, double scale, (int X, int Y, int W, int H)? crop = null)
    {
        var r = crop is { } c ? InkRenderer.ForWindow(d, scale, c.X, c.Y, c.W, c.H) : InkRenderer.ForDrawing(d, scale);
        r.DrawAll(d);
        var buf = new byte[r.Width * r.Height * 4];
        r.CopyToBgra(buf);
        return FromBgra(buf, r.Width, r.Height);
    }

    static Bitmap Photo(SourceImage img)
    {
        var buf = new byte[img.Width * img.Height * 4];
        for (int i = 0; i < img.Width * img.Height; i++)
        {
            buf[i * 4] = (byte)(img.B.Data[i] * 255 + 0.5f);
            buf[i * 4 + 1] = (byte)(img.G.Data[i] * 255 + 0.5f);
            buf[i * 4 + 2] = (byte)(img.R.Data[i] * 255 + 0.5f);
            buf[i * 4 + 3] = 255;
        }
        return FromBgra(buf, img.Width, img.Height);
    }

    static Bitmap FromBgra(byte[] buf, int w, int h)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        for (int y = 0; y < h; y++)
            Marshal.Copy(buf, y * w * 4, data.Scan0 + y * data.Stride, w * 4);
        bmp.UnlockBits(data);
        return bmp;
    }

    // ---- PDF ----------------------------------------------------------------------------

    /// <summary>Compose the pages in parallel; write them into one PDF, or as PNG files.</summary>
    static void WritePages(Booklet b, string path, bool pdf, IProgress<(int, int, string)>? progress, CancellationToken ct)
    {
        int total = b.Pages.Count + 1, done = 0;
        var jpegs = new byte[total][];
        string stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileNameWithoutExtension(path));
        var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
        Parallel.For(0, total, opts, i =>
        {
            using var bmp = i == 0 ? Cover(b, 1, total) : SettingPage(b, b.Pages[i - 1], i + 1, total);
            if (pdf) jpegs[i] = Jpeg(bmp, 90);
            else bmp.Save($"{stem}_{i + 1:00}.png", ImageFormat.Png);
            progress?.Report((Interlocked.Increment(ref done), total, "Writing pages"));
        });
        if (pdf) Pdf.Write(path, jpegs, PageW, PageH, 842, 595);
    }

    static byte[] Jpeg(Bitmap bmp, long quality)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ps = new EncoderParameters(1);
        ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        using var ms = new MemoryStream();
        bmp.Save(ms, codec, ps);
        return ms.ToArray();
    }

    static Graphics Canvas(Bitmap bmp)
    {
        bmp.SetResolution(Dpi, Dpi); // fonts in points then come out at their printed size
        var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        return g;
    }

    static Font F(float pt, FontStyle style = FontStyle.Regular) => new("Segoe UI", pt, style, GraphicsUnit.Point);

    /// <summary>Draw wrapped text; returns its height in px.</summary>
    static float Text(Graphics g, string text, Font font, Brush brush, float x, float y, float width)
    {
        var size = g.MeasureString(text, font, (int)width);
        g.DrawString(text, font, brush, new RectangleF(x, y, width, size.Height + 4));
        return size.Height;
    }

    static void Fit(Graphics g, Image img, RectangleF box, out RectangleF drawn)
    {
        float s = Math.Min(box.Width / img.Width, box.Height / img.Height);
        float w = img.Width * s, h = img.Height * s;
        drawn = new RectangleF(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
        g.DrawImage(img, drawn);
    }

    static void Footer(Graphics g, Booklet b, int page, int pages)
    {
        using var f = F(8);
        string left = $"{b.PhotoName} · seed “{b.SeedText}” · {ModeName(b)} · {b.Created:d MMM yyyy}";
        g.DrawString(left, f, Brushes.Gray, Margin, PageH - Margin / 2 - 20);
        string right = $"{page} / {pages}";
        var sz = g.MeasureString(right, f);
        g.DrawString(right, f, Brushes.Gray, PageW - Margin - sz.Width, PageH - Margin / 2 - 20);
    }

    static Bitmap Cover(Booklet b, int page, int pages)
    {
        var bmp = new Bitmap(PageW, PageH, PixelFormat.Format32bppArgb);
        using var g = Canvas(bmp);
        using var title = F(26, FontStyle.Bold);
        using var sub = F(12);
        using var small = F(9);
        using var smallBold = F(9, FontStyle.Bold);
        float y = Margin;
        y += Text(g, "Proof booklet", title, Brushes.Black, Margin, y, PageW - 2 * Margin);
        y += Text(g, $"{b.PhotoName}  ·  seed “{b.SeedText}”  ·  {ModeName(b)}  ·  base tone error {b.BaseDrawing.Tone.Score:0.0}", sub, Brushes.DimGray, Margin, y, PageW - 2 * Margin) + 20;

        // Photo and base drawing on the left half.
        float half = (PageW - 2 * Margin) * 0.55f, boxH = PageH - y - Margin - 60;
        using (var photo = Photo(b.Image)) Fit(g, photo, new RectangleF(Margin, y, half / 2 - 15, boxH), out _);
        using (var draw = Render(b.BaseDrawing.Drawing, 1.5)) Fit(g, draw, new RectangleF(Margin + half / 2 + 15, y, half / 2 - 15, boxH), out _);

        // Settings and contents on the right.
        float x = Margin + half + 50, w = PageW - Margin - x;
        float ty = y;
        ty += Text(g, "Each page varies one setting; every other setting stays as below. The drawing marked in blue on each page is this base drawing. Tone settings (Density, Darkness gamma, Light cutoff, Face budget) aren't varied: Estimate tone settings fits those.", small, Brushes.DimGray, x, ty, w) + 18;
        string group = "";
        foreach (var spec in Parameters.All)
        {
            if (spec.Group != group)
            {
                group = spec.Group;
                ty += 8;
                g.DrawString(group, smallBold, Brushes.Black, x, ty);
                ty += 34;
            }
            double v = Convert.ToDouble(spec.Prop.GetValue(b.Base), Inv);
            bool varied = b.Pages.Any(p => p.Spec.Property == spec.Property);
            g.DrawString(spec.Label, small, varied ? new SolidBrush(Accent) : Brushes.Black, x + 20, ty);
            g.DrawString(Fmt(spec, v), small, Brushes.Black, x + w * 0.62f, ty);
            if (varied) g.DrawString($"p. {2 + b.Pages.ToList().FindIndex(p => p.Spec.Property == spec.Property)}", small, Brushes.Gray, x + w * 0.82f, ty);
            ty += 30;
        }
        Footer(g, b, page, pages);
        return bmp;
    }

    static Bitmap SettingPage(Booklet b, BookletPage p, int page, int pages)
    {
        var bmp = new Bitmap(PageW, PageH, PixelFormat.Format32bppArgb);
        using var g = Canvas(bmp);
        using var title = F(22, FontStyle.Bold);
        using var body = F(10.5f);
        using var small = F(9);
        using var valueFont = F(11, FontStyle.Bold);
        var spec = p.Spec;
        float width = PageW - 2 * Margin, y = Margin - 10;

        double cur = Convert.ToDouble(spec.Prop.GetValue(b.Base), Inv);
        var t = Text(g, spec.Label, title, Brushes.Black, Margin, y, width * 0.5f);
        g.DrawString($"{spec.Group} · range {Fmt(spec, spec.Min)}–{Fmt(spec, spec.Max)} · current {Fmt(spec, cur)}", small, Brushes.Gray, Margin + width * 0.5f, y + 22);
        y += t + 4;
        y += Text(g, spec.What, body, Brushes.Black, Margin, y, width) + 4;
        y += Text(g, "▼ Lower: " + spec.Lower, body, Brushes.DimGray, Margin, y, width);
        y += Text(g, "▲ Higher: " + spec.Higher, body, Brushes.DimGray, Margin, y, width) + 24;

        int n = p.Variants.Count;
        float gap = 30, cellW = (width - gap * (n - 1)) / n;
        float captionH = 92;
        float available = PageH - y - Margin - 50;
        var eye = b.EyeBox;
        float aspect = (float)b.Image.Height / b.Image.Width;
        float cropH = eye is { } e ? cellW * e.H / e.W : 0;
        float drawH = Math.Min(cellW * aspect, available - captionH - (eye is null ? 0 : cropH + 16));

        for (int i = 0; i < n; i++)
        {
            var v = p.Variants[i];
            float x = Margin + i * (cellW + gap);
            using (var img = Render(v.Drawing, 1.4))
            {
                Fit(g, img, new RectangleF(x, y, cellW, drawH), out var r);
                if (v.IsBase) { using var pen = new Pen(Accent, 5); g.DrawRectangle(pen, r.X - 6, r.Y - 6, r.Width + 12, r.Height + 12); }
            }
            float cy = y + drawH + 12;
            if (eye is { } box)
            {
                using var crop = Render(v.Drawing, 4, box);
                Fit(g, crop, new RectangleF(x, cy, cellW, cropH), out var r);
                using var pen = new Pen(v.IsBase ? Accent : Color.Gainsboro, v.IsBase ? 4 : 2);
                g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
                cy += cropH + 14;
            }
            string label = Fmt(spec, v.Value) + (v.IsBase ? "  (current)" : "");
            g.DrawString(label, valueFont, v.IsBase ? new SolidBrush(Accent) : Brushes.Black, x, cy);
            g.DrawString(Caption(v), small, Brushes.DimGray, x, cy + 44);
        }
        Footer(g, b, page, pages);
        return bmp;
    }

    /// <summary>A minimal PDF: one full-page JPEG image per page.</summary>
    static class Pdf
    {
        public static void Write(string path, byte[][] pages, int pxW, int pxH, int ptW, int ptH)
        {
            using var fs = File.Create(path);
            var offsets = new List<long>();
            void W(string s) { var bytes = Encoding.ASCII.GetBytes(s); fs.Write(bytes); }
            void Obj(Action body) { offsets.Add(fs.Position); W($"{offsets.Count} 0 obj\n"); body(); W("\nendobj\n"); }

            W("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
            int n = pages.Length;
            // Objects: 1 catalog, 2 pages, then per page: page, content, image.
            Obj(() => W("<< /Type /Catalog /Pages 2 0 R >>"));
            Obj(() => W($"<< /Type /Pages /Count {n} /Kids [{string.Join(" ", Enumerable.Range(0, n).Select(i => $"{3 + i * 3} 0 R"))}] >>"));
            string content = $"q {ptW} 0 0 {ptH} 0 0 cm /Im0 Do Q";
            for (int i = 0; i < n; i++)
            {
                int pageObj = 3 + i * 3;
                Obj(() => W($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {ptW} {ptH}] /Contents {pageObj + 1} 0 R /Resources << /XObject << /Im0 {pageObj + 2} 0 R >> >> >>"));
                Obj(() => W($"<< /Length {content.Length} >>\nstream\n{content}\nendstream"));
                var img = pages[i];
                Obj(() =>
                {
                    W($"<< /Type /XObject /Subtype /Image /Width {pxW} /Height {pxH} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {img.Length} >>\nstream\n");
                    fs.Write(img);
                    W("\nendstream");
                });
            }
            long xref = fs.Position;
            W($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
            foreach (var o in offsets) W($"{o:D10} 00000 n \n");
            W($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        }
    }

    // ---- HTML ---------------------------------------------------------------------------

    static void WriteHtml(Booklet b, string path, IProgress<(int, int, string)>? progress, CancellationToken ct)
    {
        string folderName = Path.GetFileNameWithoutExtension(path) + "_files";
        string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, folderName);
        Directory.CreateDirectory(folder);
        int total = b.Pages.Sum(p => p.Variants.Count(v => !v.IsBase)) + 1, done = 0;
        string Enc(string s) => WebUtility.HtmlEncode(s);
        string Url(string file) => Uri.EscapeDataString(folderName) + "/" + file;

        // Images and settings for one drawing; returns the file stem.
        string Save(BookletVariant v, string stem)
        {
            // JPEG: coloured line art compresses badly as PNG (about 3 MB a drawing).
            using (var img = Render(v.Drawing, 1.5)) File.WriteAllBytes(Path.Combine(folder, stem + ".jpg"), Jpeg(img, 90));
            if (b.EyeBox is { } box) using (var crop = Render(v.Drawing, 3, box)) File.WriteAllBytes(Path.Combine(folder, stem + "_eyes.jpg"), Jpeg(crop, 90));
            File.WriteAllText(Path.Combine(folder, stem + ".json"), v.Settings.ToJson());
            progress?.Report((++done, total, "Writing images"));
            return stem;
        }

        using (var photo = Photo(b.Image)) File.WriteAllBytes(Path.Combine(folder, "photo.jpg"), Jpeg(photo, 90));
        Save(b.BaseDrawing, "base");

        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Proof booklet – {{Enc(b.PhotoName)}}</title>
            <style>
              :root { --accent: #2b6cb0; --ink: #1d1d1f; --muted: #6b6b70; --line: #e4e2dd; --bg: #f6f5f2; }
              * { box-sizing: border-box; }
              body { margin: 0; font: 15px/1.5 "Segoe UI", system-ui, sans-serif; color: var(--ink); background: var(--bg); }
              nav { position: fixed; top: 0; left: 0; bottom: 0; width: 210px; padding: 20px 16px; overflow-y: auto; background: #fff; border-right: 1px solid var(--line); }
              nav a { display: block; padding: 3px 8px; border-radius: 5px; color: var(--ink); text-decoration: none; font-size: 14px; }
              nav a:hover { background: var(--bg); }
              nav .group { margin: 14px 0 4px; font-size: 11px; letter-spacing: .06em; text-transform: uppercase; color: var(--muted); }
              main { margin-left: 210px; padding: 28px 36px 80px; max-width: 1700px; }
              h1 { font-size: 28px; margin: 0 0 4px; }
              h2 { font-size: 22px; margin: 0; }
              .meta { color: var(--muted); }
              .intro { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1.3fr); gap: 24px; align-items: start; margin: 20px 0 8px; }
              .intro img { width: 100%; background: #fff; border: 1px solid var(--line); border-radius: 6px; }
              table { border-collapse: collapse; width: 100%; font-size: 13px; }
              td { padding: 2px 6px; border-bottom: 1px solid var(--line); }
              td.v { text-align: right; font-variant-numeric: tabular-nums; }
              tr.g td { padding-top: 10px; font-weight: 600; border-bottom: none; }
              section { background: #fff; border: 1px solid var(--line); border-radius: 10px; padding: 22px 24px; margin-top: 28px; scroll-margin-top: 16px; }
              .head { display: flex; justify-content: space-between; align-items: baseline; gap: 16px; flex-wrap: wrap; }
              .what { margin: 6px 0 2px; }
              .effect { color: var(--muted); margin: 0; }
              .row { display: grid; gap: 14px; margin-top: 16px; }
              figure { margin: 0; padding: 8px; border: 2px solid transparent; border-radius: 8px; }
              figure.base { border-color: var(--accent); }
              figure img { width: 100%; display: block; background: #fff; }
              figure img.eyes { margin-top: 6px; border: 1px solid var(--line); }
              figcaption { margin-top: 6px; font-size: 13px; color: var(--muted); }
              figcaption b { display: block; font-size: 16px; color: var(--ink); }
              figure.base figcaption b { color: var(--accent); }
              figcaption a { color: var(--accent); }
              .hint { font-size: 13px; color: var(--muted); }
            </style></head><body>
            <nav><b>Proof booklet</b><div class="meta" style="font-size:13px">{{Enc(b.PhotoName)}}</div>
            """);
        string g0 = "";
        foreach (var p in b.Pages)
        {
            if (p.Spec.Group != g0) { g0 = p.Spec.Group; sb.Append($"<div class=\"group\">{Enc(g0)}</div>"); }
            sb.Append($"<a href=\"#{p.Spec.Property}\">{Enc(p.Spec.Label)}</a>");
        }
        sb.Append("</nav><main>");
        sb.Append($"<h1>Proof booklet</h1><div class=\"meta\">{Enc(b.PhotoName)} · seed “{Enc(b.SeedText)}” · {ModeName(b)} · {b.Created:d MMM yyyy HH:mm} · base tone error {b.BaseDrawing.Tone.Score:0.0}</div>");
        sb.Append($"<div class=\"intro\"><img src=\"{Url("photo.jpg")}\" alt=\"Photo\"><a href=\"{Url("base.jpg")}\" target=\"_blank\"><img src=\"{Url("base.jpg")}\" alt=\"Base drawing\"></a><div>");
        sb.Append("<p class=\"hint\" style=\"margin-top:0\">Each section varies one setting; every other setting stays as listed here. The drawing outlined in blue is this base drawing. Click a drawing to open it full size. To use one, save its <b>settings</b> file and open it with <b>Load settings…</b> in the app. Tone settings (Density, Darkness gamma, Light cutoff, Face budget) aren't varied: <b>Estimate tone settings</b> fits those.</p><table>");
        g0 = "";
        foreach (var spec in Parameters.All)
        {
            if (spec.Group != g0) { g0 = spec.Group; sb.Append($"<tr class=\"g\"><td colspan=\"2\">{Enc(g0)}</td></tr>"); }
            var page = b.Pages.FirstOrDefault(p => p.Spec.Property == spec.Property);
            string name = page is null ? Enc(spec.Label) : $"<a href=\"#{spec.Property}\">{Enc(spec.Label)}</a>";
            sb.Append($"<tr><td>{name}</td><td class=\"v\">{Fmt(spec, Convert.ToDouble(spec.Prop.GetValue(b.Base), Inv))}</td></tr>");
        }
        sb.Append($"</table><p class=\"hint\"><a href=\"{Url("base.json")}\">Base settings file</a></p></div></div>");

        foreach (var p in b.Pages)
        {
            ct.ThrowIfCancellationRequested();
            var spec = p.Spec;
            double cur = Convert.ToDouble(spec.Prop.GetValue(b.Base), Inv);
            sb.Append($"<section id=\"{spec.Property}\"><div class=\"head\"><h2>{Enc(spec.Label)}</h2><span class=\"meta\">{Enc(spec.Group)} · range {Fmt(spec, spec.Min)}–{Fmt(spec, spec.Max)} · current {Fmt(spec, cur)}</span></div>");
            sb.Append($"<p class=\"what\">{Enc(spec.What)}</p><p class=\"effect\">▼ Lower: {Enc(spec.Lower)}</p><p class=\"effect\">▲ Higher: {Enc(spec.Higher)}</p>");
            sb.Append($"<div class=\"row\" style=\"grid-template-columns: repeat({p.Variants.Count}, minmax(0, 1fr))\">");
            int k = 0;
            foreach (var v in p.Variants)
            {
                string stem = v.IsBase ? "base" : Save(v, $"{spec.Property}_{k++}");
                string eyes = b.EyeBox is null ? "" : $"<img class=\"eyes\" src=\"{Url(stem + "_eyes.jpg")}\" alt=\"Eyes\" loading=\"lazy\">";
                sb.Append($"<figure class=\"{(v.IsBase ? "base" : "")}\"><a href=\"{Url(stem + ".jpg")}\" target=\"_blank\"><img src=\"{Url(stem + ".jpg")}\" alt=\"{Enc(spec.Label)} {Fmt(spec, v.Value)}\" loading=\"lazy\"></a>{eyes}");
                sb.Append($"<figcaption><b>{Fmt(spec, v.Value)}{(v.IsBase ? " (current)" : "")}</b>{Enc(Caption(v))} · <a href=\"{Url(stem + ".json")}\" download>settings</a></figcaption></figure>");
            }
            sb.Append("</div></section>");
        }
        sb.Append("</main></body></html>");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
