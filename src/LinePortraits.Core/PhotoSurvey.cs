namespace LinePortraits.Core;

/// <summary>
/// Measures a photo when it is opened: tone and colour of the face, hair, lids and background, and the size of the
/// face. Tones run from 0 (black) to 1 (white), colour from 0 (grey) to 1 (pure). The advice rules test these numbers.
/// </summary>
public static class PhotoSurvey
{
    /// <summary>Every measurement a rule may use. Ones that can't be made for a photo are left out, and rules needing them don't apply.</summary>
    public static readonly (string Name, string What)[] Facts =
    [
        ("faceFound", "1 if a face was found, else 0"),
        ("eyeWidth", "width of an eye, in thousandths of the photo's long side: how large the face is"),
        ("faceTone", "average tone of the skin on the face"),
        ("faceDarkest", "tone of the darkest tenth of the face: low = deep shadows"),
        ("faceLightest", "tone of the lightest tenth of the face: high = glare"),
        ("faceColour", "strength of colour in the face: near 0 = a black and white photo"),
        ("faceSides", "difference in tone between the two halves of the face: high = lit from one side"),
        ("hairTone", "average tone of the hair"),
        ("hairLightest", "tone of the lightest tenth of the hair"),
        ("hairColour", "strength of colour in the hair: low = grey, white or black"),
        ("lidsTone", "average tone just above the eyes"),
        ("lidsDarkest", "tone of the darkest tenth there: very low = heavy lashes or make-up"),
        ("mouthColour", "strength of colour in the mouth"),
        ("backgroundFound", "1 if the person can be separated from the background, else 0"),
        ("backgroundTone", "average tone of the background: near 1 = white or already removed"),
    ];

    /// <summary>
    /// Known only once there is a drawing, and usable only in the advice file's "drawingRules": how much darker (+) or
    /// lighter (-) than the photo each part came out, from -1 to 1.
    /// </summary>
    public static readonly string[] DrawnFacts =
        ["drawnPupils", "drawnEyelids", "drawnBrows", "drawnMouth", "drawnFace", "drawnHair", "drawnNeck", "drawnBackground", "drawnWhole"];

    internal static string DrawnName(string region) => "drawn" + region.Split('/')[0].Replace(" ", "");

    public static Dictionary<string, double> Measure(SourceImage img, ImportanceMap map)
    {
        var lum = img.Luminance().Data;
        int n = lum.Length, w = img.Width;
        var facts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["faceFound"] = map.EyeWidth > 0 ? 1 : 0,
            ["backgroundFound"] = map.Foreground is null ? 0 : 1,
        };
        if (map.EyeWidth > 0) facts["eyeWidth"] = map.EyeWidth * 1000 / Math.Max(img.Width, img.Height);

        double Colour(int i)
        {
            double top = Math.Max(img.R.Data[i], Math.Max(img.G.Data[i], img.B.Data[i])), low = Math.Min(img.R.Data[i], Math.Min(img.G.Data[i], img.B.Data[i]));
            return top < 0.02 ? 0 : (top - low) / top;
        }
        void Add(IEnumerable<int> pixels, string? tone = null, string? darkest = null, string? lightest = null, string? colour = null)
        {
            var at = pixels.ToArray();
            if (at.Length < 10) return;
            var sorted = at.Select(i => lum[i]).Order().ToArray();
            if (tone is not null) facts[tone] = sorted.Average();
            if (darkest is not null) facts[darkest] = sorted[sorted.Length / 10];
            if (lightest is not null) facts[lightest] = sorted[sorted.Length * 9 / 10];
            if (colour is not null) facts[colour] = at.Average(Colour);
        }
        // Within the person only, so background at the edge of the hair doesn't count as hair.
        int[] Region(string name) => map.Regions?.FirstOrDefault(r => r.Name == name) is not { } region ? []
            : Enumerable.Range(0, n).Where(i => region.Mask.Data[i] > 0.5f && (map.Foreground is null || map.Foreground.Data[i] > 0.5f)).ToArray();

        var face = Region("Face");
        Add(face, "faceTone", "faceDarkest", "faceLightest", "faceColour");
        if (face.Length >= 100)
        {
            double middle = face.Average(i => i % w);
            facts["faceSides"] = Math.Abs(face.Where(i => i % w < middle).Average(i => lum[i]) - face.Where(i => i % w >= middle).Average(i => lum[i]));
        }
        Add(Region("Hair"), "hairTone", lightest: "hairLightest", colour: "hairColour");
        Add(Region("Eyelids"), "lidsTone", "lidsDarkest");
        Add(Region("Mouth"), colour: "mouthColour");
        if (map.Foreground is { } fg) Add(Enumerable.Range(0, n).Where(i => fg.Data[i] < 0.2f), "backgroundTone");
        return facts;
    }
}
