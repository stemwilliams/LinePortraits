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
    public double LengthPx { get; init; }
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
///              towards a "where next" target when the local area is used up
///   deposit  : coverage += inkPerPass * lerp(1, 0.5, w)  (slower erasing = more revisits)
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

    /// <summary>Darkness one pass erases: the fraction of the coverage band the physical pen line covers.</summary>
    public static double InkPerPass(WalkerSettings s, int w, int h)
    {
        var layout = PageLayout.Fit(s, w, h);
        double penPx = s.PenWidthMm / layout.MmPerPx;
        return Math.Clamp(penPx / (2 * s.PenRadius) / Math.Max(0.05, s.Density), 0.01, 1.0);
    }

    public Walker(Raster inkAmount, ImportanceMap importance, Raster gx, Raster gy, WalkerSettings settings, int seed)
    {
        _s = settings;
        _w = inkAmount.Width; _h = inkAmount.Height;
        _imp = importance.Weight;
        _hasImportance = importance.Source != "none" && settings.ImportanceStrength > 0;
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
            int g = (int)Math.Ceiling(grow);
            _noGo = new bool[_w * _h];
            for (int y = 0; y < _h; y++)
                for (int x = 0; x < _w; x++)
                {
                    if (prot.Data[y * _w + x] <= 0.5f) continue;
                    ProtectedPixels++;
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
        }

        _cw = (_w + Cell - 1) / Cell; _ch = (_h + Cell - 1) / Cell;
        _cellDemand = new double[_cw * _ch];
        for (int y = 0; y < _h; y++)
            for (int x = 0; x < _w; x++)
                _cellDemand[(y / Cell) * _cw + x / Cell] += _dark[y * _w + x];
        foreach (var c in _cellDemand) _initial += c;
        _remaining = _initial;
    }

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
        double margin = 0.02 * L;
        double probeR = Math.Max(3 * s.BaseStep, 4 * s.PenRadius);

        var points = new List<Vector2>(1 << 16);
        double len = 0, faceLen = 0;

        // Start somewhere dark.
        var start = ChooseTarget(new Vector2(_w / 2f, _h / 2f), 0, 0, strength, s) ?? new Vector2(_w / 2f, _h / 2f);
        double px = start.X, py = start.Y;
        double heading = _rng.Range(0, 2 * Math.PI);
        double angVel = 0;
        points.Add(new Vector2((float)px, (float)py));

        Vector2? target = null;
        int lost = 0, fails = 0, stepsOnTarget = 0, targetBudget = 0;
        long step = 0;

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

            // ---- "Where next": when the neighbourhood is used up, head for remaining darkness.
            lost = d < 0.04f ? lost + 1 : 0;
            if (target is null && lost > 3)
            {
                target = ChooseTarget(new Vector2((float)px, (float)py), len, faceLen, strength, s);
                if (target is null) { if (++fails > 6) break; }
                else
                {
                    fails = 0; stepsOnTarget = 0;
                    double dist = Vector2.Distance(target.Value, new Vector2((float)px, (float)py));
                    targetBudget = 30 + (int)(3 * dist / Math.Max(0.1, s.BaseStep));
                }
            }
            if (target is { } t)
            {
                double dist = Math.Sqrt((t.X - px) * (t.X - px) + (t.Y - py) * (t.Y - py));
                if (dist < 3 * s.BaseStep + s.PenRadius || (d > 0.25f && stepsOnTarget > 4) || ++stepsOnTarget > targetBudget)
                    target = null;
            }

            // ---- Momentum-smoothed turning noise: darker = more agitated.
            double sd = Math.Sqrt(Math.Min(1, d * 1.5));
            bool travelling = target is not null && d < 0.04f;
            double noiseSd = s.TurnNoise * (travelling ? 0.08 : 0.15 + 0.85 * sd) * Lerp(1, 0.5, w);
            // Light areas: let the spin die away so the line sweeps instead of curling.
            double damp = travelling ? 0.5 : Lerp(1 - Math.Clamp(s.LightDamping, 0, 0.95), 1, sd);
            angVel = momentum * damp * angVel + _rng.Gaussian() * noiseSd;
            angVel = Math.Clamp(angVel, -0.6, 0.6); // higher lets the line spin in tight rings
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
                double amt = Math.Min(0.5, s.Attraction * (1 + 1.5 * w) * (dsum / 7) * 2);
                heading = TurnToward(heading, Math.Atan2(gys, gxs), amt);
            }

            // ---- Target pull (sweeping runs through light areas).
            if (target is { } tg)
                heading = TurnToward(heading, Math.Atan2(tg.Y - py, tg.X - px), d < 0.04f ? 0.35 : 0.1);

            // ---- Edge following in important areas: align with the edge tangent.
            if (s.EdgeFollow > 0 && w > 0.05)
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

            // ---- Keep off the paper edge.
            double edgeDist = Math.Min(Math.Min(px, _w - px), Math.Min(py, _h - py));
            if (edgeDist < margin)
                heading = TurnToward(heading, Math.Atan2(_h / 2.0 - py, _w / 2.0 - px), 0.35 * (1 - edgeDist / margin));

            // ---- Step: short in darkness and important areas, long in light areas.
            double stepLen = s.BaseStep * Lerp(s.LightStepMultiplier, 0.6, Math.Sqrt(Math.Min(1, d * 1.5))) * Lerp(1, 0.35, w);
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
            }

            double nx = px + stepLen * Math.Cos(heading);
            double ny = py + stepLen * Math.Sin(heading);
            // Bounce off the edge instead of sliding along it.
            if (nx < 0.5 || nx > _w - 0.5) { heading = Math.PI - heading; angVel = -angVel; nx = Math.Clamp(nx, 0.5, _w - 0.5); }
            if (ny < 0.5 || ny > _h - 0.5) { heading = -heading; angVel = -angVel; ny = Math.Clamp(ny, 0.5, _h - 0.5); }

            Deposit(px, py, nx, ny, _inkPerPass * Lerp(1, 0.5, w), s.PenRadius);

            double seg = Math.Sqrt((nx - px) * (nx - px) + (ny - py) * (ny - py));
            len += seg;
            if (_hasImportance && wRaw >= FaceThreshold) faceLen += seg;
            px = nx; py = ny;
            points.Add(new Vector2((float)px, (float)py));
        }

        progress?.Report(1);
        return new InkLayer
        {
            Ink = ink,
            Points = points,
            Completion = 1 - _remaining / Math.Max(1e-9, _initial),
            FaceShare = len > 0 ? faceLen / len : 0,
            LengthPx = len,
            Seed = seed,
        };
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
        // Average falloff along a chord through the centre is 2/3, hence the 0.67.
        float amt = (float)(inkPerPass * realSpacing / (2 * r * 0.67));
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
                    _cov[i] = Math.Min(1.5f, _cov[i] + amt * (float)(1 - q));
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
    Vector2? ChooseTarget(Vector2 from, double len, double faceLen, double strength, WalkerSettings s)
    {
        double L = Math.Max(_w, _h);
        double faceFrac = len > 0 ? faceLen / len : 0;
        double budget = Math.Clamp(s.FaceBudget, 0.01, 0.99);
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
                scores[c] = score * score; // sharpen
                total += scores[c];
            }
        }
        if (best < 0.02 || total <= 0) return null;

        double pick = _rng.Next() * total;
        for (int c = 0; c < scores.Length; c++)
        {
            pick -= scores[c];
            if (pick <= 0)
            {
                double x = (c % _cw + _rng.Next()) * Cell, y = (c / _cw + _rng.Next()) * Cell;
                return new Vector2((float)Math.Min(x, _w - 1), (float)Math.Min(y, _h - 1));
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
