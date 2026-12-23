using System.Numerics;

namespace LinePortraits.Core;

/// <summary>The result of walking one layer.</summary>
public sealed class InkLayer
{
    public required InkSpec Ink { get; init; }
    public required List<Vector2> Points { get; init; }
    /// <summary>Fraction of the layer's darkness that was inked (0..1).</summary>
    public double Completion { get; init; }
    /// <summary>Fraction of path length spent inside the face (importance ≥ 0.3).</summary>
    public double FaceShare { get; init; }
    /// <summary>The face budget this pen aimed for (setting capped by its darkness share in the face).</summary>
    public double FaceBudget { get; init; }
    public double LengthPx { get; init; }
    /// <summary>Visible length of line over places on the person that should be bare paper for this pen (retraced line counts once).</summary>
    public double BarePx { get; init; }
    public int Seed { get; init; }
}

/// <summary>
/// Momentum-driven random walk that deposits ink where the image is dark.
///
/// Per step:
///   demand d = max(0, darkness - coverage)          (coverage = ink already laid down)
///   w        = importance * strength
///   step     = baseStep * lerp(lightMult, 0.6, √d) * lerp(1, 0.35, w)
///   turn     = momentum-smoothed Gaussian noise, scaled by darkness and by lerp(1, 0.5, w)
///   steer    : towards un-inked darkness ahead, along image edges in important areas,
///              towards a "where next" target when the local area is used up (travelling
///              through this pen's darkness rather than over pale paper)
///   deposit  : coverage = 1 - (1 - coverage)(1 - a),  a = inkPerPass * lerp(1, 0.3, w * darkness)
///              (saturating like real ink; important dark features count passes for less, so get more)
///
/// The walk ends when the path budget is spent or the remaining darkness falls below the threshold.
/// </summary>
public sealed class Walker
{
    const int Cell = 8;
    const float FaceThreshold = 0.3f;

    readonly WalkerSettings _s;
    readonly int _w, _h;
    readonly float[] _dark, _cov;
    readonly Raster _imp;
    readonly Raster _gx, _gy;
    readonly bool _hasImportance;
    readonly Rng _rng;
    readonly int _cw, _ch;
    readonly double[] _cellDemand;
    double _remaining;
    readonly double _initial;
    readonly double _inkPerPass;
    /// <summary>Catchlights grown by half the pen width: the line itself may not enter.</summary>
    readonly bool[]? _noGo;
    public int ProtectedPixels { get; }
    /// <summary>
    /// With the background removed: which separate part of the subject each pixel belongs to, 0 = outside.
    /// The outline is a wall, crossed only to reach another part (a second person). Null when the background is drawn.
    /// </summary>
    readonly int[]? _part;
    /// <summary>Matte level that counts as the subject: low enough to keep wisps of hair.</summary>
    const float OutlineLevel = 0.25f;
    /// <summary>Parts smaller than this share of the picture are specks in the matte, and aren't drawn.</summary>
    const double SpeckShare = 0.002;
    readonly List<Vector2> _catchlights = [];
    /// <summary>Squared radius around a catchlight where edge following is off (its edge would make the line orbit it).</summary>
    readonly double _quietR2;

    /// <summary>Hair mask and strand directions; both null when hair isn't known or Hair flow is 0.</summary>
    readonly Raster? _hair;
    readonly FlowField? _flow;
    /// <summary>Form directions outside the hair; null when Form flow is 0.</summary>
    readonly FlowField? _form;
    double _lastNoise;

    /// <summary>Set for the pen that ends by going over the dark lines of the eyes, nostrils and mouth (see <see cref="FeaturePass"/>).</summary>
    public Raster? FinishFeaturesFrom { get; set; }
    readonly ImportanceMap _map;

    /// <summary>How many times each target cell has been chosen: repeat trips to the same scraps cost more.</summary>
    readonly int[] _cellVisits;
    /// <summary>The way to the current target when it was planned to stay under cover (Hide trips); null = head straight there.</summary>
    List<Vector2>? _way;
    int _wayAt;
    readonly double _hide;
    /// <summary>Line variety: 1 = clothes and background (open, sweeping line), 0 = face and hair; null when it is off.</summary>
    readonly Raster? _open;
    /// <summary>A pixel with less darkness than this, for this pen, is pale paper: any line there is unwanted ink.</summary>
    const float Pale = 0.04f;
    /// <summary>Pale length (px) of a trip at which its target's score is quartered.</summary>
    const double PaleTripScale = 3;
    /// <summary>How hard travel bends towards this pen's darkness and away from pale paper.</summary>
    const double TravelDarkPull = 0.5;
    /// <summary>Score divisor per repeat visit to a cell: 1 + k·visits².</summary>
    const double RevisitPenalty = 0.5;
    /// <summary>Least demand at a target for the line to work there rather than pass through (see "lost").</summary>
    const float WorkableDemand = 0.04f;
    /// <summary>Visits charged to a cell found holding only scraps: enough that it is almost never chosen again.</summary>
    const int ScrapPenalty = 20;

    /// <summary>How much of a second lap (radians) the line may draw over its last one before it is thrown clear.</summary>
    const double RelapLimit = 0.35 * Math.PI;

    /// <summary>Fraction of its ink a pass counts for on a fully dark, fully important pixel.</summary>
    const double DarkFeatureDiscount = 0.3;

    /// <summary>While working, a step onto skin with less than this fraction of the darkness here turns back.</summary>
    const float LighterRatio = 0.6f;

    bool IsPale(double x, double y) =>
        x < 0 || y < 0 || x >= _w || y >= _h || _dark[(int)y * _w + (int)x] < Pale;

    bool NearCatchlight(double x, double y)
    {
        foreach (var c in _catchlights)
            if ((c.X - x) * (c.X - x) + (c.Y - y) * (c.Y - y) < _quietR2) return true;
        return false;
    }
    /// <summary>Face budget actually used: the setting, capped by this pen's darkness share in the face.</summary>
    public double EffectiveFaceBudget { get; }

    /// <summary>Darkness one pass erases: the fraction of the coverage band the physical pen line covers.</summary>
    public static double InkPerPass(WalkerSettings s, int w, int h)
    {
        var layout = PageLayout.Fit(s, w, h);
        double penPx = s.PenWidthMm / layout.MmPerPx;
        return Math.Clamp(penPx / (2 * s.PenRadius) / Math.Max(0.05, s.Density), 0.01, 1.0);
    }

    public Walker(Raster inkAmount, ImportanceMap importance, Raster gx, Raster gy, WalkerSettings settings, int seed,
        FlowField? flow = null, FlowField? form = null)
    {
        _s = settings;
        _map = importance;
        _hide = Math.Clamp(settings.HideTrips, 0, 1);
        if (settings.Mode == ColourMode.Cmyk) _spread = Math.Clamp(2 * settings.ColourStrength, 0, 1);
        if (settings.FormFlow > 0) _form = form;
        if (flow is not null && importance.Hair is not null && settings.HairFlow > 0)
        {
            _hair = importance.Hair;
            _flow = flow;
        }
        _w = inkAmount.Width; _h = inkAmount.Height;
        _imp = importance.Weight;
        _hasImportance = importance.Source != "none" && settings.ImportanceStrength > 0;
        if (settings.LineVariety > 0 && importance.EyeWidth > 0) // only with a face to contrast with
        {
            var open = new Raster(_w, _h);
            for (int i = 0; i < open.Data.Length; i++)
                open.Data[i] = Math.Clamp(1 - _imp.Data[i] / FaceThreshold, 0, 1) * (1 - (importance.Hair?.Data[i] ?? 0));
            _open = open.Blur(importance.EyeWidth * 0.3); // change over gradually
        }
        _gx = gx; _gy = gy;
        _rng = new Rng(seed);
        _inkPerPass = InkPerPass(settings, _w, _h);

        _dark = new float[_w * _h];
        _cov = new float[_w * _h];
        float gamma = (float)settings.DarknessGamma;
        float cut = (float)Math.Clamp(settings.LightCutoff, 0, 0.95);
        for (int i = 0; i < _dark.Length; i++)
        {
            float v = Math.Clamp((inkAmount.Data[i] - cut) / (1 - cut), 0f, 1f);
            _dark[i] = MathF.Pow(v, gamma);
            // Catchlights stay white: w*d = 0 there.
            if (importance.Protect is { } p && p.Data[i] > 0.5f) _dark[i] = 0;
        }

        if (importance.Protect is { } prot)
        {
            var layout = PageLayout.Fit(settings, _w, _h);
            // Keep clear by half the pen width, and make the spot at least CatchlightMm across so it reads.
            double grow = Math.Max(settings.PenWidthMm / layout.MmPerPx / 2 + 0.75,
                                   settings.CatchlightMm / 2 / layout.MmPerPx + settings.PenWidthMm / layout.MmPerPx / 2);
            if (settings.FeatureDetail > 0 && importance.EyeWidth > 0)
            {
                // Catchlight size is the least size of the finished spot: only a smaller spot is grown to it. (Without
                // Feature detail the growth is added to the spot found, which can blot out a small or narrow eye.)
                double clear = settings.PenWidthMm / layout.MmPerPx / 2 + 0.75;
                double spot = Math.Sqrt(prot.Data.Count(v => v > 0.5f) / 2.0 / Math.PI);
                grow = Math.Min(grow, Math.Max(clear, clear + Math.Min(settings.CatchlightMm / 2 / layout.MmPerPx, 0.09 * importance.EyeWidth) - spot));
            }
            int g = (int)Math.Ceiling(grow);
            _noGo = new bool[_w * _h];
            for (int y = 0; y < _h; y++)
                for (int x = 0; x < _w; x++)
                {
                    if (prot.Data[y * _w + x] <= 0.5f) continue;
                    ProtectedPixels++;
                    _catchlights.Add(new Vector2(x + 0.5f, y + 0.5f));
                    for (int dy = -g; dy <= g; dy++)
                        for (int dx = -g; dx <= g; dx++)
                        {
                            int xx = x + dx, yy = y + dy;
                            if (xx >= 0 && yy >= 0 && xx < _w && yy < _h && dx * dx + dy * dy <= grow * grow)
                            {
                                _noGo[yy * _w + xx] = true;
                                _dark[yy * _w + xx] = 0; // unreachable, so it mustn't keep attracting the walker
                            }
                        }
                }
            if (ProtectedPixels == 0) _noGo = null;
            _quietR2 = Math.Pow(grow + 4 * settings.PenRadius, 2);
        }

        if (settings.BackgroundKeep < 0.02 && importance.Foreground is { } fg && fg.Width == _w && fg.Height == _h)
        {
            _part = Parts(fg);
            // Darkness beyond the wall is out of reach, so it mustn't attract the line.
            for (int i = 0; i < _dark.Length; i++) if (_part[i] == 0) _dark[i] = 0;
        }

        _cw = (_w + Cell - 1) / Cell; _ch = (_h + Cell - 1) / Cell;
        _cellDemand = new double[_cw * _ch];
        _cellVisits = new int[_cw * _ch];
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < _w; x++)
                _cellDemand[(y / Cell) * _cw + x / Cell] += _dark[y * _w + x];
        foreach (var c in _cellDemand) _initial += c;
        _remaining = _initial;

        // A pen can only spend as much of its line in the face as its darkness there justifies.
        // Without this cap, a pen whose face darkness is just the pupils (CMYK black) keeps
        // returning to them to meet the budget, piling ink into blobs.
        if (_hasImportance && _initial > 0)
        {
            double faceDark = 0;
            for (int i = 0; i < _dark.Length; i++)
                if (_imp.Data[i] >= FaceThreshold) faceDark += _dark[i];
            double share = faceDark / _initial;
            EffectiveFaceBudget = Math.Clamp(
                Math.Min(settings.FaceBudget, share * (1 + 2 * Math.Clamp(settings.ImportanceStrength, 0, 1))),
                0.01, 0.99);
        }
        else EffectiveFaceBudget = settings.FaceBudget;
    }

    /// <summary>
    /// Colour strength: how much wider a band a line covers in a tone fainter than one pass of the pen. Lines the
    /// usual distance apart can't be fainter than that, so faint black turned fair hair and lit skin dark; set
    /// further apart they can.
    /// </summary>
    double Spread(float dark) => _spread <= 0 ? 1 : 1 + _spread * (Math.Clamp(_inkPerPass / Math.Max(dark, 0.01), 1, 3) - 1);
    readonly double _spread;

    float DemandAt(double x, double y)
    {
        if (x < 0 || y < 0 || x >= _w || y >= _h) return 0;
        int i = (int)y * _w + (int)x;
        return Math.Max(0, _dark[i] - _cov[i]);
    }

    public InkLayer Run(InkSpec ink, int seed, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var s = _s;
        double L = Math.Max(_w, _h);
        double maxLen = s.PathLength * L;
        double strength = Math.Clamp(s.ImportanceStrength, 0, 1);
        double momentum = Math.Clamp(s.Momentum, 0, 0.99);
        // Narrow, so darkness running off the paper (clothes) can be worked: with a wide margin the line
        // was sent to it and pushed back again and again, a starburst of arcs along the edge.
        double margin = Math.Min(0.02 * L, 3 * s.PenRadius);
        double probeR = Math.Max(3 * s.BaseStep, 4 * s.PenRadius);
        double longS = _form is null ? 0 : Math.Clamp(s.LongStrokes, 0, 1);

        var points = new List<Vector2>(1 << 16);
        double len = 0, faceLen = 0;

        // Start somewhere dark.
        var start = ChooseTarget(new Vector2(_w / 2f, _h / 2f), 0, 0, strength, s) ?? new Vector2(_w / 2f, _h / 2f);
        double px = start.X, py = start.Y;
        double heading = _rng.Range(0, 2 * Math.PI);
        double angVel = 0, spin = 0;
        points.Add(new Vector2((float)px, (float)py));

        Vector2? target = null;
        int lost = 0, fails = 0, stepsOnTarget = 0, targetBudget = 0, wayBlocked = 0;
        long step = 0;
        var orbit = new OrbitWatch(1.5 * s.PenRadius, 80 * s.PenRadius);
        double escapeLeft = 0, escapeDir = 0;
        double strokeLeft = 0, strokeBend = 0, strokeDry = 0;

        while (len < maxLen && _remaining > s.CompletionThreshold * _initial)
        {
            if ((++step & 4095) == 0)
            {
                ct.ThrowIfCancellationRequested();
                double completion = 1 - _remaining / Math.Max(1e-9, _initial);
                progress?.Report(Math.Max(len / maxLen, completion / Math.Max(1e-6, 1 - s.CompletionThreshold)));
            }

            float d = DemandAt(px, py);
            double wRaw = _hasImportance ? _imp.Sample(px, py) : 0;
            double w = wRaw * strength;
            // Hair: how much this step behaves like a strand (0 outside hair).
            double hf = _hair is null ? 0 : _hair.Sample(px, py) * Math.Clamp(s.HairFlow, 0, 1);

            // Line variety: how open the line is here, and how tight (face).
            double loose = _open is null ? 0 : Math.Clamp(s.LineVariety, 0, 1) * _open.Sample(px, py);
            double tight = _open is null ? 0 : Math.Clamp(s.LineVariety, 0, 1) * (1 - _open.Sample(px, py)) * (1 - hf);

            // ---- "Where next": when the neighbourhood is used up, head for remaining darkness.
            // An open stroke runs on over paper already inked for a while, rather than breaking off.
            bool runOn = loose > 0.02 && strokeLeft > 0 && target is null && strokeDry < 14 * s.PenRadius * loose && _dark[(int)py * _w + (int)px] >= Pale;
            lost = d < 0.04f && !runOn ? lost + 1 : 0;
            if (target is null && lost > 3 && escapeLeft <= 0)
            {
                target = ChooseTarget(new Vector2((float)px, (float)py), len, faceLen, strength, s, heading, longS);
                if (target is null) { if (++fails > 6) break; }
                else
                {
                    fails = 0; stepsOnTarget = 0; wayBlocked = 0;
                    double dist = Vector2.Distance(target.Value, new Vector2((float)px, (float)py));
                    if (_way is not null)
                    {
                        dist = 0;
                        for (int i = 1; i < _way.Count; i++) dist += Vector2.Distance(_way[i - 1], _way[i]);
                    }
                    targetBudget = 30 + (int)(3 * dist / Math.Max(0.1, s.BaseStep));
                }
            }
            if (target is { } t)
            {
                double dist = Math.Sqrt((t.X - px) * (t.X - px) + (t.Y - py) * (t.Y - py));
                bool gaveUp = ++stepsOnTarget > targetBudget;
                if (dist < 3 * s.BaseStep + s.PenRadius
                    || (d > 0.25f && stepsOnTarget > 5)
                    || (dist < probeR && DemandAt(t.X, t.Y) < 0.04f) // arrived somewhere already used up
                    || gaveUp)
                {
                    if (gaveUp) LeaveAlone(t, 0); // it couldn't be reached: don't keep trying
                    target = null;
                }
            }

            // On a planned way: aim a little ahead along it.
            Vector2? next = null;
            if (target is not null && _way is not null)
            {
                double look = Math.Max(2 * s.BaseStep, 3 * s.PenRadius);
                while (_wayAt < _way.Count - 1 && Vector2.DistanceSquared(_way[_wayAt], new Vector2((float)px, (float)py)) < look * look) _wayAt++;
                next = _way[_wayAt];
            }

            double before = heading;

            // ---- Momentum-smoothed turning noise: darker = more agitated.
            double sd = Math.Sqrt(Math.Min(1, d * 1.5));
            bool travelling = target is not null && d < 0.04f;
            double noiseSd = s.TurnNoise * (travelling ? 0.08 : 0.15 + 0.85 * sd) * Lerp(1, 0.5, w) * Lerp(1, 0.1, hf);
            // Light areas: let the spin die away so the line sweeps instead of curling. Hair: calmer still.
            double damp = (travelling ? 0.5 : Lerp(1 - Math.Clamp(s.LightDamping, 0, 0.95), 1, sd)) * Lerp(1, 0.4, hf);
            _lastNoise = _rng.Gaussian() * noiseSd;
            angVel = momentum * damp * angVel + _lastNoise;
            // Hair: little curl left, so the strand steering below sets the line's course.
            angVel *= Lerp(1, 0.1, hf);

            // ---- Form: outside the hair, stretch the loops along the form. Running along it, the curl
            // dies away (long strokes); running across it, the curl grows, so the line turns back quickly
            // (a hairpin) and the next stroke lies beside the last. The result is elongated, overlapping
            // strokes that wrap round the face instead of round rings.
            double ff = 0, formDir = 0, formClarity = 0;
            if (_form is not null && !travelling)
            {
                // Not in small dark features (pupils, nostrils, mouth corners): there the line must stay
                // contained, and long strokes would carry their darkness out into a blob.
                ff = Math.Clamp(s.FormFlow, 0, 1) * (1 - hf) * (1 - Math.Clamp(w * d * Lerp(3, 1.5, longS), 0, 1));
                if (ff > 0.01)
                {
                    formDir = _form.Angle.At(px, py);
                    if (Math.Abs(AngleDiff(formDir, heading)) > Math.PI / 2) formDir += Math.PI;
                    // The broad field always has a direction; where it is vague, follow it less.
                    formClarity = 0.4 + 0.6 * Math.Min(1, _form.Coherence.Sample(px, py) * 3);
                    double along = Math.Abs(Math.Cos(AngleDiff(formDir, heading)));
                    double k = ff * formClarity;
                    // Take back most of this step's random turn: on the form the line is calm.
                    angVel -= _lastNoise * Lerp(0, 0.9, ff);
                    angVel *= Lerp(1, Lerp(1.2, 0.2, along * along), ff);
                    // Long strokes: little curl even across the form; the pull below brings the line round.
                    angVel *= Lerp(1, 0.4, longS * ff);
                }
            }

            // Step: short in darkness and important areas, long in light areas.
            double stepLen = s.BaseStep * Lerp(s.LightStepMultiplier, 0.6, Math.Sqrt(Math.Min(1, d * 1.5))) * Lerp(1, 0.35, w)
                * Lerp(1, 1.2, loose) * Lerp(1, 0.8, tight);

            // No circle tighter than the minimum radius.
            double maxTurn = Math.Min(0.6, stepLen / (1.5 * s.PenRadius * Lerp(1, 0.75, tight)));
            angVel = Math.Clamp(angVel, -maxTurn, maxTurn);
            // No repeated laps: once the line has curled about one full turn, reverse the curl (an S-bend).
            spin = spin * 0.97 + angVel;
            if (Math.Abs(spin) > 1.6 * Math.PI) { angVel = -0.5 * angVel; spin = 0; }
            heading += angVel;

            // ---- Attraction: probe ahead for un-inked darkness.
            double gxs = 0, gys = 0, dsum = 0;
            for (int k = -3; k <= 3; k++)
            {
                double a = heading + k * 0.45;
                double cx = Math.Cos(a), cy = Math.Sin(a);
                float dk = DemandAt(px + probeR * cx, py + probeR * cy);
                gxs += dk * cx; gys += dk * cy; dsum += dk;
            }
            if (dsum > 1e-4)
            {
                // In hair, darkness across the strands pulls less, so the line keeps to the strand.
                double amt = Math.Min(0.5, s.Attraction * (1 + 1.5 * w) * (dsum / 7) * 2) * Lerp(1, 0.15, hf) * Lerp(1, Lerp(0.5, 0.3, longS), ff);
                heading = TurnToward(heading, Math.Atan2(gys, gxs), amt);
            }

            // ---- Hair: run along the strands. The orientation has no front or back, so take whichever
            // way is closer to the current heading. Where the texture has no clear direction, ease off.
            // While travelling it still applies, at half strength, so trips across hair sweep along it.
            if (hf > 0.02)
            {
                double strand = _flow!.Angle.At(px, py);
                double clarity = Math.Min(1, _flow.Coherence.Sample(px, py) * 2.5);
                // Travelling: follow the strand only where it heads roughly towards the target, the way
                // that does, or the line circles the target instead of reaching it.
                if (travelling && target is { } tt)
                {
                    double toTarget = Math.Atan2(tt.Y - py, tt.X - px);
                    if (Math.Abs(AngleDiff(strand, toTarget)) > Math.PI / 2) strand += Math.PI;
                    double off = Math.Abs(AngleDiff(strand, toTarget));
                    clarity *= Math.Max(0, 1 - off / (Math.PI / 3));
                }
                else if (Math.Abs(AngleDiff(strand, heading)) > Math.PI / 2) strand += Math.PI;
                heading = TurnToward(heading, strand, Math.Min(0.9, 1.4 * hf * clarity) * (travelling ? next is null ? 0.5 : 0.15 : 1));
            }

            // ---- Form: a gentle pull onto the form direction once roughly along it.
            // With Long strokes the pull is firmer and works from any angle, so the line keeps to its stroke.
            if (ff > 0.01 && (longS > 0 || Math.Abs(AngleDiff(formDir, heading)) < Math.PI / 4))
            {
                double hold = Math.Abs(AngleDiff(formDir, heading)) < Math.PI / 4 ? Lerp(0.15, 0.45, longS) : 0.3 * longS;
                // Hold less where the paper has all the ink it needs: strokes that keep to the form there pile
                // into the same groove (a dark streak) instead of lying side by side.
                hold *= Lerp(1, Math.Clamp(d / 0.15, 0.15, 1), longS);
                heading = TurnToward(heading, formDir, hold * ff * formClarity);
            }

            // ---- Travel through darkness: on the way to a target, bend towards this pen's darkness
            // (inked already or not) and away from pale paper, where a crossing adds ink the photo
            // doesn't have. A thin pale strip between two dark areas (an eyelid between brow and eye)
            // otherwise gets crossed on every trip between them.
            if (travelling && next is null)
            {
                double tx = 0, ty = 0; int dark = 0;
                for (int k = -3; k <= 3; k++)
                {
                    double a = heading + k * 0.3;
                    double cx = Math.Cos(a), cy = Math.Sin(a);
                    if (IsPale(px + probeR * cx, py + probeR * cy)) continue;
                    tx += cx; ty += cy; dark++;
                }
                if (dark is > 0 and < 7)
                    heading = TurnToward(heading, Math.Atan2(ty, tx), TravelDarkPull);
            }

            // ---- Containment: inside a dark area that still needs ink, don't step out over its edge.
            // A loop that swings out of a small dark feature (a pupil) and back inks the lighter skin
            // around it, so the feature spreads into a blob. Turn back inside instead (a hairpin).
            if (s.Containment > 0 && d > 0.12f)
            {
                double reach = stepLen + s.PenRadius;
                float ahead = DemandAt(px + reach * Math.Cos(heading), py + reach * Math.Sin(heading));
                if (ahead < 0.35f * d)
                {
                    double bestA = heading; float bestD = ahead;
                    for (int k = 1; k < 12; k++)
                    {
                        double a = heading + k * (Math.PI / 6);
                        float dk = DemandAt(px + reach * Math.Cos(a), py + reach * Math.Sin(a));
                        if (dk > bestD) { bestD = dk; bestA = a; }
                    }
                    if (bestD > 0.5f * d)
                    {
                        heading = TurnToward(heading, bestA, Math.Clamp(s.Containment, 0, 1));
                        angVel *= 1 - s.Containment;
                    }
                }
            }

            // ---- Tone containment: while working (not travelling), don't step onto skin much lighter
            // than here, even once this area is inked. A thin lighter strip between two darker areas
            // (an eyelid between brow and eye) otherwise collects the loops of both and comes out
            // far darker than the photo.
            double toneHold = Math.Clamp(s.Containment / 0.7, 0, 1); // full strength at the default
            if (toneHold > 0 && !travelling && !IsPale(px, py))
            {
                double reach = stepLen + s.PenRadius;
                float floor = Math.Max(Pale, LighterRatio * _dark[(int)py * _w + (int)px]);
                bool Lighter(double x, double y) => x < 0 || y < 0 || x >= _w || y >= _h || _dark[(int)y * _w + (int)x] < floor;
                if (Lighter(px + reach * Math.Cos(heading), py + reach * Math.Sin(heading)))
                {
                    for (int k = 1; k <= 6; k++)
                    {
                        double a1 = heading + k * (Math.PI / 6), a2 = heading - k * (Math.PI / 6);
                        bool ok1 = !Lighter(px + reach * Math.Cos(a1), py + reach * Math.Sin(a1));
                        bool ok2 = !Lighter(px + reach * Math.Cos(a2), py + reach * Math.Sin(a2));
                        if (ok1 || ok2)
                        {
                            double a = ok1 && ok2 ? (angVel >= 0 ? a1 : a2) : ok1 ? a1 : a2;
                            heading = TurnToward(heading, a, toneHold);
                            angVel *= 1 - toneHold;
                            break;
                        }
                    }
                }
            }

            // ---- Target pull (sweeping runs through light areas).
            if ((next ?? target) is { } tg)
                heading = TurnToward(heading, Math.Atan2(tg.Y - py, tg.X - px), d < 0.04f ? next is null ? 0.35 : 0.5 : 0.1);

            // ---- Edge following in important areas: align with the edge tangent.
            if (s.EdgeFollow > 0 && w > 0.05 && !(travelling && next is not null) && !NearCatchlight(px, py))
            {
                double ex = _gx.Sample(px, py), ey = _gy.Sample(px, py);
                double mag = Math.Sqrt(ex * ex + ey * ey);
                if (mag > 1e-3)
                {
                    double tang = Math.Atan2(ex, -ey); // gradient rotated 90°
                    if (Math.Abs(AngleDiff(tang, heading)) > Math.PI / 2) tang += Math.PI;
                    heading = TurnToward(heading, tang, Math.Min(0.6, s.EdgeFollow * w * Math.Min(1, mag * 10)));
                }
            }

            // ---- Line variety: in clothes and background, work in long strokes. Each keeps its own slight bend and
            // ignores the steering above, until the next bit of it would leave the area; then the
            // steering turns it back as usual. (Limiting how fast the line may turn instead makes it circle its target.)
            if (loose > 0.02 && (d >= 0.04f || runOn) && escapeLeft <= 0)
            {
                strokeDry = d >= 0.04f ? 0 : strokeDry + stepLen;
                if (strokeLeft <= 0)
                {
                    strokeDry = 0;
                    strokeLeft = _rng.Range(30, 90) * s.PenRadius;
                    strokeBend = (_rng.Next() < 0.5 ? -1 : 1) / (_rng.Range(25, 110) * s.PenRadius);
                }
                strokeLeft -= stepLen;
                double sweep = before + strokeBend * stepLen;
                if (formClarity > 0) sweep = TurnToward(sweep, formDir, 0.2 * formClarity); // lies along the form, beside its neighbours
                double reach = stepLen + 2 * s.PenRadius;
                double ax = px + reach * Math.Cos(sweep), ay = py + reach * Math.Sin(sweep);
                float floor = Math.Max(Pale, LighterRatio * _dark[(int)py * _w + (int)px]);
                if (ax >= margin && ay >= margin && ax < _w - margin && ay < _h - margin
                    && _dark[(int)ay * _w + (int)ax] >= floor)
                {
                    heading = TurnToward(heading, sweep, 1 - (1 - loose) * (1 - loose));
                    angVel *= 1 - loose;
                }
                else strokeLeft = 0;
            }

            // ---- Thrown clear of an orbit: nothing else steers until the line is well away from it.
            if (escapeLeft > 0) heading = TurnToward(heading, escapeDir, 0.6);

            // ---- Keep off the paper edge.
            double edgeDist = Math.Min(Math.Min(px, _w - px), Math.Min(py, _h - py));
            if (edgeDist < margin)
                heading = TurnToward(heading, Math.Atan2(_h / 2.0 - py, _w / 2.0 - px), 0.35 * (1 - edgeDist / margin));

            // Catchlights: if this step would cross one, swing the heading until the path is clear.
            if (_noGo is not null && !_noGo[(int)py * _w + (int)px] && Blocked(px, py, heading, stepLen))
            {
                double sign = angVel >= 0 ? 1 : -1;
                bool found = false;
                for (int k = 1; k <= 12 && !found; k++)
                {
                    double a = heading + sign * (k % 2 == 1 ? 1 : -1) * ((k + 1) / 2) * 0.3;
                    if (!Blocked(px, py, a, stepLen)) { heading = a; found = true; }
                }
                if (!found) heading += Math.PI;
                angVel = 0;
                // Whatever we were heading for is behind a catchlight: choose again. A planned way leads round it, so
                // keep to that unless it stays blocked (planning afresh at every step is slow and gets nowhere new).
                if (next is null || ++wayBlocked > 12) { if (next is { } && target is { } stuck) LeaveAlone(stuck, 0); target = null; }
            }

            // Outline, with the background removed: turn back inside, or slide along it on the way to a target.
            if (_part is not null && PartAt(px, py) is var here and > 0
                && (target is not { } goal || PartAt(goal.X, goal.Y) == here) && Leaves(px, py, heading, stepLen, here))
            {
                double sign = angVel >= 0 ? 1 : -1;
                bool found = false;
                for (int k = 1; k <= 20 && !found; k++)
                {
                    double a = heading + sign * (k % 2 == 1 ? 1 : -1) * ((k + 1) / 2) * 0.3;
                    if (!Leaves(px, py, a, stepLen, here) && (_noGo is null || !Blocked(px, py, a, stepLen))) { heading = a; found = true; }
                }
                if (!found) heading += Math.PI;
                angVel = 0;
            }

            double nx = px + stepLen * Math.Cos(heading);
            double ny = py + stepLen * Math.Sin(heading);
            // Bounce off the edge instead of sliding along it.
            if (nx < 0.5 || nx > _w - 0.5) { heading = Math.PI - heading; angVel = -angVel; nx = Math.Clamp(nx, 0.5, _w - 0.5); }
            if (ny < 0.5 || ny > _h - 0.5) { heading = -heading; angVel = -angVel; ny = Math.Clamp(ny, 0.5, _h - 0.5); }

            // Important dark features (pupils, nostrils, lip line) get extra passes: a pass there counts
            // for less, so the line returns to build detail and depth. Weighted by the photo's darkness
            // here, so pale skin in the face (an eyelid) isn't over-inked; a flat face discount drew
            // the area around the eyes ~1.4x darker than the photo.
            float darkHere = _dark[(int)py * _w + (int)px];
            Deposit(px, py, nx, ny, _inkPerPass * Lerp(1, DarkFeatureDiscount, w * darkHere)
                * Lerp(1, 1.8, loose), s.PenRadius * Spread(darkHere)); // open areas: each stroke counts for more, so they lie further apart

            double seg = Math.Sqrt((nx - px) * (nx - px) + (ny - py) * (ny - py));
            len += seg;
            if (_hasImportance && wRaw >= FaceThreshold) faceLen += seg;
            px = nx; py = ny;
            points.Add(new Vector2((float)px, (float)py));

            // ---- Orbit check. The curl limit above only sees the line's own curl; steering (towards a
            // target, back inside a dark area) can also bend it round and round at a steady radius. So
            // watch the path itself, and once it starts to retrace its last lap, throw it clear.
            if (escapeLeft > 0) escapeLeft -= seg;
            else if (orbit.Add(px, py, seg) > RelapLimit)
            {
                var (centre, radius) = orbit.Lap();
                escapeDir = EscapeDirection(px, py, heading, centre, radius);
                escapeLeft = 3 * radius + 4 * s.PenRadius;
                angVel = 0; spin = 0; target = null; lost = 0;
                LeaveAlone(centre, radius);
                orbit.Reset();
            }
        }

        if (FinishFeaturesFrom is { } photo)
            len += FeaturePass.Trace(points, photo, _map, _hide > 0 ? Cover() : _dark,
                (x, y) => x < 1 || y < 1 || x >= _w - 1 || y >= _h - 1
                    || (_noGo is not null && _noGo[(int)y * _w + (int)x]) || (_part is not null && PartAt(x, y) == 0),
                s.FeatureDetail, _rng, followLines: _hide > 0);

        double bare = 0;
        var crossed = new int[_dark.Length]; // the point at which the line first came by
        for (int i = 1; i < points.Count; i++)
        {
            var m = (points[i] + points[i - 1]) / 2;
            if (!IsPale(m.X, m.Y) || (_map.Foreground is { } fg && fg.Sample(m.X, m.Y) <= 0.5f)) continue;
            int at = (int)m.Y * _w + (int)m.X;
            if (crossed[at] == 0 || i - crossed[at] < 10) bare += Vector2.Distance(points[i], points[i - 1]);
            for (int y = Math.Max(0, (int)m.Y - 1); y <= Math.Min(_h - 1, (int)m.Y + 1); y++)
                for (int x = Math.Max(0, (int)m.X - 1); x <= Math.Min(_w - 1, (int)m.X + 1); x++)
                    if (crossed[y * _w + x] == 0) crossed[y * _w + x] = i;
        }

        progress?.Report(1);
        return new InkLayer
        {
            Ink = ink,
            Points = points,
            Completion = 1 - _remaining / Math.Max(1e-9, _initial),
            FaceShare = len > 0 ? faceLen / len : 0,
            FaceBudget = EffectiveFaceBudget,
            LengthPx = len,
            BarePx = bare,
            Seed = seed,
        };
    }

    /// <summary>
    /// The way out of an orbit: ahead or outwards, never back across the ring, preferring darkness that
    /// still needs ink and avoiding pale paper.
    /// </summary>
    double EscapeDirection(double x, double y, double heading, Vector2 centre, double radius)
    {
        double outward = Math.Atan2(y - centre.Y, x - centre.X);
        double best = outward, bestScore = double.MinValue;
        for (int k = -5; k <= 5; k++)
        {
            double a = outward + k * (Math.PI / 12);
            double score = 0.3 * Math.Cos(AngleDiff(a, heading)); // leaving on the tangent looks most natural
            for (int q = 1; q <= 4; q++)
            {
                double ex = x + q * radius * Math.Cos(a), ey = y + q * radius * Math.Sin(a);
                score += DemandAt(ex, ey) - (IsPale(ex, ey) ? 0.5 : 0);
            }
            if (score > bestScore) { bestScore = score; best = a; }
        }
        return best;
    }

    /// <summary>Make the cells under an orbit unlikely targets, so the line isn't drawn straight back to it.</summary>
    void LeaveAlone(Vector2 centre, double radius)
    {
        int x0 = Math.Max(0, (int)((centre.X - radius) / Cell)), x1 = Math.Min(_cw - 1, (int)((centre.X + radius) / Cell));
        int y0 = Math.Max(0, (int)((centre.Y - radius) / Cell)), y1 = Math.Min(_ch - 1, (int)((centre.Y + radius) / Cell));
        for (int cy = y0; cy <= y1; cy++)
            for (int cx = x0; cx <= x1; cx++)
                _cellVisits[cy * _cw + cx] += 3;
    }

    /// <summary>Watches the drawn path for laps that retrace the one before.</summary>
    sealed class OrbitWatch(double tolerance, double maxLap)
    {
        const int Size = 512;
        readonly double[] _x = new double[Size], _y = new double[Size], _turn = new double[Size], _len = new double[Size];
        int _n, _lapStart;
        double _relap;

        public void Reset() { _n = 0; _relap = 0; }

        /// <summary>Add a point; returns how far (radians) the path has now retraced its previous lap.</summary>
        public double Add(double x, double y, double seg)
        {
            int i = _n % Size, p = (_n + Size - 1) % Size;
            _x[i] = x; _y[i] = y;
            double turned = 0;
            if (_n == 0) { _turn[i] = 0; _len[i] = 0; }
            else
            {
                _len[i] = _len[p] + seg;
                if (_n >= 2)
                {
                    int pp = (_n + Size - 2) % Size;
                    turned = AngleDiff(Math.Atan2(y - _y[p], x - _x[p]), Math.Atan2(_y[p] - _y[pp], _x[p] - _x[pp]));
                }
                _turn[i] = _turn[p] + turned;
            }
            _n++;

            // One full turn ago, was the line in the same place?
            for (int k = 1; k < Math.Min(_n, Size); k++)
            {
                int j = (_n - 1 - k) % Size;
                if (_len[i] - _len[j] > maxLap) break;
                if (Math.Abs(_turn[i] - _turn[j]) < 2 * Math.PI) continue;
                // Distance to the line there, not to its points: long steps put those several px apart.
                if (Math.Min(ToSegment(x, y, j, (j + 1) % Size), k + 1 < Math.Min(_n, Size) ? ToSegment(x, y, (j + Size - 1) % Size, j) : double.MaxValue) > tolerance) break;
                _lapStart = k;
                return _relap += Math.Abs(turned);
            }
            return _relap = 0;
        }

        double ToSegment(double x, double y, int a, int b)
        {
            double dx = _x[b] - _x[a], dy = _y[b] - _y[a], l2 = dx * dx + dy * dy;
            double u = l2 < 1e-9 ? 0 : Math.Clamp(((x - _x[a]) * dx + (y - _y[a]) * dy) / l2, 0, 1);
            double ex = x - _x[a] - u * dx, ey = y - _y[a] - u * dy;
            return Math.Sqrt(ex * ex + ey * ey);
        }

        /// <summary>Centre and mean radius of the last lap.</summary>
        public (Vector2 Centre, double Radius) Lap()
        {
            double sx = 0, sy = 0, sr = 0;
            for (int k = 0; k < _lapStart; k++) { int j = (_n - 1 - k) % Size; sx += _x[j]; sy += _y[j]; }
            sx /= _lapStart; sy /= _lapStart;
            for (int k = 0; k < _lapStart; k++)
            {
                int j = (_n - 1 - k) % Size;
                sr += Math.Sqrt((_x[j] - sx) * (_x[j] - sx) + (_y[j] - sy) * (_y[j] - sy));
            }
            return (new Vector2((float)sx, (float)sy), sr / _lapStart);
        }
    }

    /// <summary>What hides a line drawn over a point: this pen's tone there, or a line already drawn there.</summary>
    float CoverAt(int i) => Math.Max(_dark[i], 0.6f * _cov[i]);

    float[] Cover()
    {
        var cover = new float[_dark.Length];
        for (int i = 0; i < cover.Length; i++) cover[i] = CoverAt(i);
        return cover;
    }

    /// <summary>
    /// Plan the trips from here to every place that still needs ink, and mark each place's score down by the bare
    /// paper on the way. Places that need less ink than the trip would leave on bare paper are dropped.
    /// </summary>
    TripMap PlanTrips(Vector2 from, double[] scores)
    {
        int here = _part is null ? 0 : PartAt(from.X, from.Y);
        var map = new TripMap(_w, _h, Math.Max(4, Math.Max(_w, _h) / 200), from, (x, y) =>
        {
            int i = y * _w + x;
            if (_noGo is not null && _noGo[i]) return -1;
            if (_part is not null && here > 0 && _part[i] != here) return -1;
            return CoverAt(i);
        }, (x, y) => { int i = y * _w + x; return Math.Max(0, _cov[i] - _dark[i] - 0.05f); }, _hide, _rng);

        // How much ink each connected patch of cells still needs.
        var patch = new double[scores.Length]; var seen = new bool[scores.Length]; var cells = new List<int>();
        for (int start = 0; start < scores.Length; start++)
        {
            if (seen[start] || scores[start] <= 0) continue;
            cells.Clear(); cells.Add(start); seen[start] = true;
            double need = 0;
            for (int q = 0; q < cells.Count; q++)
            {
                int c = cells[q], cx = c % _cw, cy = c / _cw;
                need += _cellDemand[c];
                for (int y = Math.Max(0, cy - 1); y <= Math.Min(_ch - 1, cy + 1); y++)
                    for (int x = Math.Max(0, cx - 1); x <= Math.Min(_cw - 1, cx + 1); x++)
                        if (!seen[y * _cw + x] && scores[y * _cw + x] > 0) { seen[y * _cw + x] = true; cells.Add(y * _cw + x); }
            }
            foreach (int c in cells) patch[c] = need;
        }

        double inkPerPx = _inkPerPass * 2 * _s.PenRadius;
        for (int c = 0; c < scores.Length; c++)
        {
            if (scores[c] <= 0) continue;
            double bare = map.BareTo(new Vector2((c % _cw + 0.5f) * Cell, (c / _cw + 0.5f) * Cell));
            if (patch[c] < _hide * 2 * bare * inkPerPx) { scores[c] = 0; continue; } // there and back again
            double f = 1 + Math.Pow(bare / PaleTripScale, 2);
            scores[c] /= f * f;
        }
        return map;
    }

    int PartAt(double x, double y) => _part![Math.Clamp((int)y, 0, _h - 1) * _w + Math.Clamp((int)x, 0, _w - 1)];

    /// <summary>Would this step cross the outline of the part it is in? (The paper edge has its own rule.)</summary>
    bool Leaves(double x, double y, double heading, double len, int part)
    {
        double cx = Math.Cos(heading), cy = Math.Sin(heading);
        int n = Math.Max(1, (int)Math.Ceiling(len / 0.5));
        for (int k = 1; k <= n; k++)
            if (PartAt(x + cx * len * k / n, y + cy * len * k / n) != part) return true;
        return false;
    }

    /// <summary>Number the connected parts of the subject from 1, leaving out specks.</summary>
    static int[] Parts(Raster fg)
    {
        int w = fg.Width, h = fg.Height, next = 0;
        var part = new int[w * h];
        var queue = new List<int>();
        for (int start = 0; start < part.Length; start++)
        {
            if (part[start] != 0 || fg.Data[start] < OutlineLevel) continue;
            queue.Clear(); queue.Add(start); part[start] = ++next;
            for (int q = 0; q < queue.Count; q++)
            {
                int i = queue[q], x = i % w;
                if (x > 0) Visit(i - 1);
                if (x < w - 1) Visit(i + 1);
                if (i >= w) Visit(i - w);
                if (i < part.Length - w) Visit(i + w);
            }
            if (queue.Count < SpeckShare * part.Length) foreach (int i in queue) part[i] = -1; // seen, but a speck
        }
        for (int i = 0; i < part.Length; i++) if (part[i] < 0) part[i] = 0;
        return part;

        void Visit(int i)
        {
            if (part[i] != 0 || fg.Data[i] < OutlineLevel) return;
            part[i] = next; queue.Add(i);
        }
    }

    bool Blocked(double x, double y, double heading, double len)
    {
        double cx = Math.Cos(heading), cy = Math.Sin(heading);
        int n = Math.Max(1, (int)Math.Ceiling(len / 0.5));
        for (int k = 1; k <= n; k++)
        {
            int ix = (int)(x + cx * len * k / n), iy = (int)(y + cy * len * k / n);
            if (ix >= 0 && iy >= 0 && ix < _w && iy < _h && _noGo![iy * _w + ix]) return true;
        }
        return false;
    }

    /// <summary>Stamp coverage along a segment; track how much darkness was erased.</summary>
    void Deposit(double x0, double y0, double x1, double y1, double inkPerPass, double r)
    {
        double len = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
        double spacing = Math.Max(0.5, r * 0.7);
        int n = Math.Max(1, (int)Math.Ceiling(len / spacing));
        double realSpacing = len / n;
        if (len < 1e-6) realSpacing = spacing;
        // Normalise so one pass erases, integrated across the band, exactly the pen line's area:
        // stamps of (1 - d²/r²) every `spacing` integrate across the band to (amt/spacing)·πr²/2,
        // and that must equal inkPerPass·2r. (An earlier centre-line-only normalisation erased
        // ~59% of that, so every pen drew ~1.7× too many passes and dense spots went solid.)
        float amt = (float)(inkPerPass * realSpacing * 4 / (Math.PI * r));
        int ri = (int)Math.Ceiling(r);
        double r2 = r * r;

        for (int k = 1; k <= n; k++)
        {
            double cx = x0 + (x1 - x0) * k / n, cy = y0 + (y1 - y0) * k / n;
            int ix = (int)cx, iy = (int)cy;
            for (int yy = Math.Max(0, iy - ri); yy <= Math.Min(_h - 1, iy + ri); yy++)
            {
                double dy = yy + 0.5 - cy;
                for (int xx = Math.Max(0, ix - ri); xx <= Math.Min(_w - 1, ix + ri); xx++)
                {
                    double dx = xx + 0.5 - cx;
                    double q = (dx * dx + dy * dy) / r2;
                    if (q >= 1) continue;
                    int i = yy * _w + xx;
                    float before = Math.Max(0, _dark[i] - _cov[i]);
                    // Overlapping passes saturate like real ink: a new pass only darkens what's still
                    // white, so reaching deep darks takes proportionally more passes.
                    float a = Math.Min(1f, amt * (float)(1 - q));
                    _cov[i] = 1 - (1 - _cov[i]) * (1 - a);
                    float after = Math.Max(0, _dark[i] - _cov[i]);
                    float erased = before - after;
                    if (erased > 0)
                    {
                        _remaining -= erased;
                        _cellDemand[(yy / Cell) * _cw + xx / Cell] -= erased;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Pick the next area to visit from the coarse demand grid: un-inked darkness, weighted by importance
    /// and the face/background path budget, discounted by distance. Sampled (not argmax) for variety.
    /// </summary>
    Vector2? ChooseTarget(Vector2 from, double len, double faceLen, double strength, WalkerSettings s,
        double heading = 0, double carryOn = 0)
    {
        double L = Math.Max(_w, _h);
        double faceFrac = len > 0 ? faceLen / len : 0;
        double budget = EffectiveFaceBudget;
        bool useBudget = _hasImportance && len > 0.5 * L;
        double underFace = useBudget ? Math.Clamp((budget - faceFrac) / budget, 0, 1) : 0;
        double overFace = useBudget ? Math.Clamp((faceFrac - budget) / (1 - budget), 0, 1) : 0;

        double total = 0;
        var scores = new double[_cellDemand.Length];
        double best = 0;
        for (int cy = 0; cy < _ch; cy++)
        {
            for (int cx = 0; cx < _cw; cx++)
            {
                int c = cy * _cw + cx;
                double mean = _cellDemand[c] / (Cell * Cell);
                if (mean < 0.02) continue;
                best = Math.Max(best, mean);
                double x = (cx + 0.5) * Cell, y = (cy + 0.5) * Cell;
                double score = mean * mean;
                if (_hasImportance)
                {
                    // Only the path budget steers between face and background; a direct importance
                    // bonus here makes the line shuttle to the eyes from afar (radial spokes).
                    double wRaw = _imp.At(x, y);
                    if (wRaw >= FaceThreshold) score *= 1 + 3 * strength * underFace;
                    else score *= 1 + 3 * strength * overFace;
                }
                double dist = Math.Sqrt((x - from.X) * (x - from.X) + (y - from.Y) * (y - from.Y));
                score /= 1 + Math.Pow(dist / (0.07 * L), 2);
                // Long strokes: carry on the way the line is going rather than double back.
                if (carryOn > 0 && dist > 1)
                {
                    double ahead = Math.Max(0, ((x - from.X) * Math.Cos(heading) + (y - from.Y) * Math.Sin(heading)) / dist);
                    score *= Lerp(1, 0.2 + 1.8 * ahead * ahead, carryOn);
                }
                // Leftover scraps that keep drawing the line back are worth less each time: every
                // return trip crosses whatever lies in between.
                score /= 1 + RevisitPenalty * _cellVisits[c] * _cellVisits[c];
                scores[c] = score * score; // sharpen
                total += scores[c];
            }
        }
        _way = null;
        if (best < 0.02 || total <= 0) return null;
        var all = _hide > 0 && len > 0 ? (double[])scores.Clone() : null;

        // Trips over pale paper (no darkness for this pen) only add ink where the photo has none.
        // Score the strongest candidates by how much of the straight trip there is pale; the rest
        // are too unlikely to matter once sharpened.
        var top = Enumerable.Range(0, scores.Length).Where(c => scores[c] > 0)
            .OrderByDescending(c => scores[c]).Take(48).ToArray();
        var kept = new double[scores.Length];
        total = 0;
        double bestKept = 0, bareToBest = 0;
        var straightBare = new double[scores.Length];
        foreach (int c in top)
        {
            double x = (c % _cw + 0.5) * Cell, y = (c / _cw + 0.5) * Cell;
            double dx = x - from.X, dy = y - from.Y, dist = Math.Sqrt(dx * dx + dy * dy);
            int n = Math.Max(1, (int)dist);
            double pale = 0;
            for (int k = 0; k < n; k++)
                if (IsPale(from.X + dx * k / n, from.Y + dy * k / n)) pale += dist / n;
            double f = 1 + Math.Pow(pale / PaleTripScale, 2);
            kept[c] = scores[c] / (f * f);
            straightBare[c] = pale;
            total += kept[c];
            if (kept[c] > bestKept) { bestKept = kept[c]; bareToBest = pale; }
        }
        scores = kept;
        // Nowhere good to go without crossing bare paper: look for a way round, to anywhere.
        TripMap? trips = null;
        void Plan()
        {
            trips = PlanTrips(from, all!);
            scores = all!; total = scores.Sum();
            top = Enumerable.Range(0, scores.Length).Where(c => scores[c] > 0).ToArray();
        }
        if (all is not null && bareToBest > 2 * _s.PenRadius) Plan();
        if (total <= 0) return null;

        // A cell can still hold some demand spread too thinly for the line to work there (below the
        // level at which it counts as travelling). Arriving at such a scrap, the line finds nothing,
        // picks another scrap nearby, and so on, lapping the same spot until the laps form a dark ring.
        // So a cell whose best spot is that thin is set aside for good and another is picked.
        for (int attempt = 0; attempt < top.Length && total > 0; attempt++)
        {
            double pick = _rng.Next() * total;
            for (int c = 0; c < scores.Length; c++)
            {
                if (scores[c] <= 0) continue;
                pick -= scores[c];
                if (pick > 0) continue;
                // A less likely pick can still lie across bare paper: plan, and pick again.
                if (all is not null && trips is null && straightBare[c] > 2 * _s.PenRadius) { Plan(); break; }

                // Aim at the darkest reachable pixel of a few samples in the cell; never inside a
                // catchlight, which the line can't enter (it would circle it, inking the pupil).
                Vector2? bestPt = null; float bestD = -1;
                for (int tries = 0; tries < 8; tries++)
                {
                    double x = Math.Min((c % _cw + _rng.Next()) * Cell, _w - 1);
                    double y = Math.Min((c / _cw + _rng.Next()) * Cell, _h - 1);
                    if (_noGo is not null && _noGo[(int)y * _w + (int)x]) continue;
                    float dd = DemandAt(x, y);
                    if (dd > bestD) { bestD = dd; bestPt = new Vector2((float)x, (float)y); }
                }
                if (bestD >= WorkableDemand)
                {
                    _cellVisits[c]++;
                    if (trips is not null) { _way = trips.WayTo(bestPt!.Value); _wayAt = 0; }
                    return bestPt;
                }
                _cellVisits[c] += ScrapPenalty;
                total -= scores[c];
                scores[c] = 0;
                break;
            }
        }
        return null;
    }

    static double Lerp(double a, double b, double t) => a + (b - a) * Math.Clamp(t, 0, 1);

    static double AngleDiff(double a, double b)
    {
        double d = (a - b) % (2 * Math.PI);
        if (d > Math.PI) d -= 2 * Math.PI;
        if (d < -Math.PI) d += 2 * Math.PI;
        return d;
    }

    static double TurnToward(double heading, double target, double amount) => heading + AngleDiff(target, heading) * amount;
}
