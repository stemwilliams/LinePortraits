using System.Globalization;
using System.Text.Json;

namespace LinePortraits.Core;

/// <summary>One setting the advice would change.</summary>
public sealed record AdviceChange(ParamSpec Spec, double From, double To);

/// <summary>What the advice file says about one photo.</summary>
/// <param name="Reasons">The rules that changed something, in words.</param>
/// <param name="Hints">Rules that only have something to say.</param>
/// <param name="Problems">Mistakes in the advice file: those rules are skipped, the rest still count.</param>
public sealed record Advice(IReadOnlyList<AdviceChange> Changes, IReadOnlyList<string> Reasons, IReadOnlyList<string> Hints,
    IReadOnlyList<string> Problems, bool AutoApply)
{
    public bool IsEmpty => Changes.Count + Hints.Count + Problems.Count == 0;

    public void ApplyTo(WalkerSettings settings)
    {
        foreach (var c in Changes) PhotoAdvice.Set(settings, c.Spec, c.To);
    }

    /// <summary>True when the settings already are what the advice says.</summary>
    public bool Matches(WalkerSettings settings) => Changes.All(c => Math.Abs(c.Spec.Get(settings) - c.To) < 1e-6);
}

/// <summary>
/// The rules in advice/photo-advice.json: "when a photo measures like this, use these settings, because...". They
/// record what was learned from photos that went wrong, and live in a file so they can grow without a new build.
/// </summary>
public static class PhotoAdvice
{
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "advice", "photo-advice.json");

    /// <summary>The list for opening a photo, and the list for judging a finished drawing.</summary>
    public const string PhotoRules = "rules", DrawingRules = "drawingRules";

    static readonly JsonDocumentOptions Relaxed = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The settings that make up the look, which advice may change. Paper, pen and plotter describe the user's kit.</summary>
    public static IEnumerable<ParamSpec> Look => Parameters.All.Where(p => p.Group is "Walk" or "Tone" or "Face" or "Colour");

    /// <summary>True when nobody has touched the look: every setting is at its default.</summary>
    public static bool IsDefaultLook(WalkerSettings s) => SameLook(s, new WalkerSettings());

    public static bool SameLook(WalkerSettings a, WalkerSettings b) => Look.All(p => Math.Abs(p.Get(a) - p.Get(b)) < 1e-6);

    public static void CopyLook(WalkerSettings from, WalkerSettings to)
    {
        foreach (var p in Look) Set(to, p, p.Get(from));
    }

    internal static void Set(WalkerSettings s, ParamSpec spec, double value) =>
        spec.Prop.SetValue(s, spec.IsInt ? (int)Math.Round(value) : (object)value);

    /// <summary>Go through the rules for a measured photo. A missing file is no advice; a broken one says what is wrong.</summary>
    public static Advice For(IReadOnlyDictionary<string, double> facts, WalkerSettings settings, string? path = null, string section = PhotoRules)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return new Advice([], [], [], [], false);
        try { return Evaluate(File.ReadAllText(path), facts, settings, section); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new Advice([], [], [], [$"The advice file can't be read: {ex.Message}"], false);
        }
    }

    public static Advice Evaluate(string json, IReadOnlyDictionary<string, double> facts, WalkerSettings settings, string section = PhotoRules)
    {
        using var doc = JsonDocument.Parse(json, Relaxed);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(section, out var rules) || rules.ValueKind != JsonValueKind.Array)
            return new Advice([], [], [], [$"The advice file has no \"{section}\" list."], false);
        bool auto = root.TryGetProperty("autoApply", out var a) && a.ValueKind == JsonValueKind.True;

        var problems = new List<string>();
        var hints = new List<string>();
        var reasons = new List<string>();
        var wanted = new Dictionary<string, (ParamSpec Spec, double To, int Reason)>(); // later rules win
        int number = 0;
        foreach (var rule in rules.EnumerateArray())
        {
            string id = $"rule {++number}";
            try
            {
                if (rule.TryGetProperty("id", out var i)) id = $"rule \"{i.GetString()}\"";
                if (!rule.TryGetProperty("when", out var when) || !when.EnumerateObject().Any())
                    throw new FormatException("has no conditions");
                // Check the settings even when the rule doesn't apply, so a mistake shows up on the first photo.
                var set = new List<(ParamSpec Spec, double To)>();
                if (rule.TryGetProperty("set", out var values))
                    foreach (var p in values.EnumerateObject())
                    {
                        var spec = Setting(p.Name) ?? throw new FormatException($"sets \"{p.Name}\", which isn't a setting advice can change");
                        set.Add((spec, Math.Clamp(NewValue(p, spec.Get(settings)), spec.Min, spec.Max)));
                    }
                bool holds = true;
                foreach (var c in when.EnumerateObject()) holds &= Holds(c.Name, c.Value, facts, settings);
                if (!holds) continue;
                string reason = rule.TryGetProperty("why", out var y) ? y.GetString() ?? "" : "";
                // A drawing rule that can go no further (already at the end of the range) has nothing to suggest.
                if (section == DrawingRules && set.Count > 0 && set.RemoveAll(x => Math.Abs(x.To - x.Spec.Get(settings)) < 1e-6) > 0 && set.Count == 0) continue;
                if (set.Count == 0)
                {
                    if (reason.Length > 0) hints.Add(reason);
                    continue;
                }
                reasons.Add(reason);
                foreach (var (spec, to) in set) wanted[spec.Property] = (spec, to, reasons.Count - 1);
            }
            catch (FormatException ex) { problems.Add($"Advice {id} {ex.Message}."); }
            catch (InvalidOperationException) { problems.Add($"Advice {id} is not laid out like the others."); }
        }

        var changes = wanted.Values.Select(v => new AdviceChange(v.Spec, v.Spec.Get(settings), v.To)).ToList();
        var used = wanted.Values.Select(v => v.Reason).Distinct().Order().Select(r => reasons[r]).Where(r => r.Length > 0).ToList();
        return new Advice(changes, used, hints, problems, auto);
    }

    static ParamSpec? Setting(string name) => Look.FirstOrDefault(p => p.Property.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>A number is the new value; text with a sign, such as "-0.04", is a step from the current one.</summary>
    static double NewValue(JsonProperty p, double now)
    {
        if (p.Value.ValueKind == JsonValueKind.Number) return p.Value.GetDouble();
        if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 1 } text && text[0] is '+' or '-'
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double step)) return Math.Round(now + step, 4);
        throw new FormatException($"needs a number for {p.Name}, or a step such as \"-0.1\"");
    }

    static bool Holds(string name, JsonElement test, IReadOnlyDictionary<string, double> facts, WalkerSettings settings)
    {
        string text = test.ValueKind == JsonValueKind.String ? test.GetString()!.Trim() : test.GetRawText();
        if (name.Equals("mode", StringComparison.OrdinalIgnoreCase))
            return Enum.TryParse<ColourMode>(text, ignoreCase: true, out var mode) ? mode == settings.Mode
                : throw new FormatException($"has an unknown mode \"{text}\"");
        if (name.StartsWith("now.", StringComparison.OrdinalIgnoreCase))
            return Test(text, (Setting(name[4..]) ?? throw new FormatException($"tests \"{name}\", which isn't a setting")).Get(settings));
        if (!PhotoSurvey.Facts.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) && !PhotoSurvey.DrawnFacts.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new FormatException($"tests \"{name}\", which isn't measured");
        bool known = facts.TryGetValue(name, out double value);
        return Test(text, value) && known; // tested either way, so a badly written condition is always reported
    }

    static bool Test(string text, double v)
    {
        double Num(string t) => double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d
            : throw new FormatException($"has a condition that can't be read: \"{text}\"");
        int range = text.IndexOf("..", StringComparison.Ordinal);
        if (range > 0) return v >= Num(text[..range]) & v <= Num(text[(range + 2)..]);
        if (text.StartsWith(">=")) return v >= Num(text[2..]);
        if (text.StartsWith("<=")) return v <= Num(text[2..]);
        if (text.StartsWith('>')) return v > Num(text[1..]);
        if (text.StartsWith('<')) return v < Num(text[1..]);
        return Math.Abs(v - Num(text)) < 1e-6;
    }
}
