using System.Numerics;

namespace LinePortraits.Core;

/// <summary>
/// The cheapest way from one point to everywhere else, where bare paper costs more than existing tone
/// (the Hide trips setting). A coarse grid is enough: the line smooths the way it is given.
/// </summary>
sealed class TripMap
{
    readonly int _w, _h, _grid;
    readonly float[] _dist, _bare;
    readonly int[] _prev;
    readonly bool[] _isBare;
    readonly Rng _rng;

    /// <param name="cover">0..1 tone or earlier line at a point; negative where the line may not go.</param>
    /// <param name="excess">Ink at a point beyond what the photo has there: trips that kept to one path would wear a dark groove.</param>
    public TripMap(int width, int height, int grid, Vector2 from, Func<int, int, float> cover, Func<int, int, float> excess, double hide, Rng rng)
    {
        _grid = grid;
        _w = (width + grid - 1) / grid; _h = (height + grid - 1) / grid;
        int n = _w * _h;
        _dist = new float[n]; _bare = new float[n]; _prev = new int[n];
        Array.Fill(_dist, float.MaxValue);
        var done = new bool[n];
        var cost = new float[n]; // looked up as the search reaches a cell
        var isBare = _isBare = new bool[n];
        _rng = rng;
        var queue = new PriorityQueue<int, float>();
        int start = CellAt(from);
        _dist[start] = 0; _prev[start] = -1; queue.Enqueue(start, 0);
        while (queue.TryDequeue(out int c, out _))
        {
            if (done[c]) continue;
            done[c] = true;
            int cx = c % _w, cy = c / _w;
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int x = cx + dx, y = cy + dy;
                    if ((dx == 0 && dy == 0) || x < 0 || y < 0 || x >= _w || y >= _h) continue;
                    int j = y * _w + x;
                    if (done[j]) continue;
                    if (cost[j] == 0)
                    {
                        int px = Math.Min(x * grid + grid / 2, width - 1), py = Math.Min(y * grid + grid / 2, height - 1);
                        float v = cover(px, py), open = 1 - Math.Min(1, v / 0.25f);
                        isBare[j] = v < 0 || open > 0.75f;
                        // A different way each time where there is cover: the random part spreads the trips out.
                        cost[j] = v < 0 ? 500 : 1 + (float)(25 * hide) * open + (1 - open) * (3f * (float)rng.Next() + 22 * excess(px, py));
                    }
                    float len = dx != 0 && dy != 0 ? 1.414f : 1, nd = _dist[c] + cost[j] * len;
                    if (nd >= _dist[j]) continue;
                    _dist[j] = nd; _prev[j] = c;
                    _bare[j] = _bare[c] + (isBare[j] ? len * grid : 0);
                    queue.Enqueue(j, nd);
                }
        }
    }

    int CellAt(Vector2 p) => Math.Clamp((int)p.Y / _grid, 0, _h - 1) * _w + Math.Clamp((int)p.X / _grid, 0, _w - 1);

    /// <summary>Length (px) of the trip to a point that lies on bare paper.</summary>
    public double BareTo(Vector2 to) => _bare[CellAt(to)];

    public List<Vector2> WayTo(Vector2 to)
    {
        var way = new List<Vector2> { to };
        for (int c = _prev[CellAt(to)]; c >= 0; c = _prev[c])
            way.Add(new Vector2((c % _w + 0.5f) * _grid, (c / _w + 0.5f) * _grid));
        way.Reverse();
        // The grid gives ruler-straight runs over bare paper; bow each one a little, as a hand would.
        for (int i = 1; i < way.Count - 1; i++)
        {
            if (!_isBare[CellAt(way[i])]) continue;
            int end = i;
            while (end < way.Count - 1 && _isBare[CellAt(way[end])]) end++;
            var span = way[end] - way[i - 1];
            var bow = new Vector2(-span.Y, span.X) * (float)((_rng.Next() < 0.5 ? -1 : 1) * _rng.Range(0.08, 0.15));
            for (int k = i; k < end; k++) way[k] += bow * MathF.Sin(MathF.PI * (k - i + 1) / (end - i + 1));
            i = end;
        }
        for (int round = 0; round < 3; round++)
            for (int i = 1; i < way.Count - 1; i++) way[i] = (way[i - 1] + 2 * way[i] + way[i + 1]) / 4;
        return way;
    }
}
