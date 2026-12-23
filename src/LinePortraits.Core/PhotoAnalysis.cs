using System.Globalization;
using System.Text;

namespace LinePortraits.Core;

/// <summary>One line of the analysis: what was looked at, what it means, and the number behind it.</summary>
public sealed record Finding(string Label, string Words, string Number);

/// <summary>
/// Everything known about a photo and its drawing, in words: what the photo is like, where the drawing is lighter or
/// darker than the photo, and what the advice file suggests for each.
/// </summary>
public sealed class PhotoAnalysis
{
    public required string PhotoName { get; init; }
    public required IReadOnlyDictionary<string, double> Facts { get; init; }
    public required ToneReport Tone { get; init; }
    public required WalkerSettings Settings { get; init; }
    public required IReadOnlyList<Finding> Photo { get; init; }
    public required IReadOnlyList<Finding> Drawing { get; init; }
    /// <summary>Settings for a photo like this one.</summary>
    public required Advice ForPhoto { get; init; }
    /// <summary>Small corrections, judged from this drawing.</summary>
    public required Advice ForDrawing { get; init; }

    public static PhotoAnalysis Run(string name, SourceImage img, ImportanceMap map, Drawing drawing, string? advicePath = null)
    {
        var s = drawing.Settings;
        var facts = PhotoSurvey.Measure(img, map);
        var tone = ToneScore.Measure(ToneScore.DrawingDarkness(drawing), ToneScore.PhotoDarkness(PortraitGenerator.Target(img, map, s)),
            map.Regions ?? ToneScore.DefaultRegions(img.Width, img.Height));
        var drawn = new Dictionary<string, double>(facts, StringComparer.OrdinalIgnoreCase);
        foreach (var r in tone.Regions) drawn[PhotoSurvey.DrawnName(r.Name)] = r.Error;
        return new PhotoAnalysis
        {
            PhotoName = name, Facts = facts, Tone = tone, Settings = s,
            Photo = DescribePhoto(facts), Drawing = [.. tone.Regions.Select(DescribeRegion)],
            ForPhoto = PhotoAdvice.For(facts, s, advicePath),
            ForDrawing = PhotoAdvice.For(drawn, s, advicePath, PhotoAdvice.DrawingRules),
        };
    }

    static List<Finding> DescribePhoto(IReadOnlyDictionary<string, double> f)
    {
        var list = new List<Finding>();
        void Add(string label, string fact, Func<double, string> words)
        {
            if (f.TryGetValue(fact, out double v)) list.Add(new Finding(label, words(v), v.ToString(v >= 10 ? "0" : "0.00", CultureInfo.InvariantCulture)));
        }
        if (f["faceFound"] < 1) list.Add(new Finding("Face", "None found", ""));
        Add("Face size", "eyeWidth", v => v < 50 ? "Small: little room for the eyes" : v < 75 ? "Medium" : "Large");
        Add("Kind of photo", "faceColour", v => v < 0.08 ? "Black and white" : "Colour");
        Add("Skin", "faceTone", v => v < 0.4 ? "Dark in this photo" : v < 0.68 ? "Mid-toned in this photo" : "Light in this photo");
        Add("Shadows on the face", "faceDarkest", v => v < 0.32 ? "Deep" : v < 0.45 ? "Moderate" : "Soft");
        Add("Highlights on the face", "faceLightest", v => v > 0.95 ? "Burnt out in places" : v > 0.8 ? "Bright" : "Gentle");
        Add("Lighting", "faceSides", v => v > 0.15 ? "Strongly from one side" : v > 0.07 ? "Slightly from one side" : "Even");
        Add("Around the eyes", "lidsDarkest", v => v < 0.125 ? "Very dark: lashes, make-up or shadow" : v < 0.25 ? "Dark" : "Light");
        Add("Hair", "hairTone", v => (v < 0.33 ? "Dark" : v < 0.5 ? "Mid-toned" : "Light")
            + (f.TryGetValue("hairColour", out double c) ? c < 0.15 ? ", grey or neutral" : f["hairLightest"] >= 0.7 && c >= 0.3 ? ", with golden highlights" : "" : ""));
        if (f["backgroundFound"] < 1) list.Add(new Finding("Background", "Can't be separated from the person", ""));
        Add("Background", "backgroundTone", v => v >= 0.9 ? "White or already removed" : v < 0.4 ? "Dark" : "Mid-toned to light");
        return list;
    }

    static Finding DescribeRegion(RegionTone r)
    {
        double e = Math.Abs(r.Error);
        string way = r.Error > 0 ? "darker" : "lighter";
        return new Finding(r.Name, e < 0.04 ? "Matches the photo" : e < 0.12 ? $"A little {way} than the photo" : $"Much {way} than the photo",
            $"{r.Error * 100:+0;−0;0}");
    }

    /// <summary>The whole analysis as text, to paste into a message. Holds the photo's file name but not its folder.</summary>
    public string ToText()
    {
        var t = new StringBuilder();
        string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        t.AppendLine($"Photo analysis: {PhotoName} ({Settings.Mode.ToString().ToUpperInvariant()})").AppendLine();
        foreach (var f in Photo) t.AppendLine($"{f.Label}: {f.Words}{(f.Number.Length > 0 ? $" ({f.Number})" : "")}");
        t.AppendLine().AppendLine($"Drawing against the photo: tone error {Tone.Score.ToString("0.0", CultureInfo.InvariantCulture)} (0 = matches)");
        foreach (var f in Drawing) t.AppendLine($"{f.Label}: {f.Words} ({f.Number})");
        void Suggest(string title, Advice a)
        {
            var lines = Lines(a, Settings);
            if (lines.Count == 0) return;
            t.AppendLine().AppendLine(title);
            foreach (string l in lines) t.AppendLine("- " + l);
        }
        Suggest("Suggested for a photo like this:", ForPhoto);
        Suggest("Suggested from this drawing:", ForDrawing);
        var fresh = new WalkerSettings();
        var changed = PhotoAdvice.Look.Where(p => Math.Abs(p.Get(Settings) - p.Get(fresh)) > 1e-6).Select(p => $"{p.Property}={N(p.Get(Settings))}").ToList();
        t.AppendLine().AppendLine("Settings changed from the defaults: " + (changed.Count > 0 ? string.Join(", ", changed) : "none"));
        t.AppendLine("Measurements: " + string.Join(", ", Facts.Select(f => $"{f.Key}={N(f.Value)}")));
        return t.ToString();
    }

    /// <summary>What advice comes down to for settings as they are now: changes still to make, then the words.</summary>
    public static List<string> Lines(Advice a, WalkerSettings now)
    {
        var todo = a.Changes.Where(c => Math.Abs(c.Spec.Get(now) - c.To) > 1e-6).Select(c => $"{c.Spec.Label} {c.Spec.Format(c.Spec.Get(now))} → {c.Spec.Format(c.To)}").ToList();
        return [.. todo, .. todo.Count > 0 ? a.Reasons : [], .. a.Hints, .. a.Problems];
    }
}
