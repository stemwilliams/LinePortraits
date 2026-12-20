using System.Security.Cryptography;
using System.Text;

namespace LinePortraits.Core;

public static class Seed
{
    /// <summary>A stable 31-bit seed from any text (the "message" that makes each drawing unique).</summary>
    public static int FromText(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""));
        return BitConverter.ToInt32(hash, 0) & int.MaxValue;
    }

    /// <summary>Derive a sub-seed, e.g. one per CMYK layer.</summary>
    public static int Derive(int seed, int index)
    {
        unchecked
        {
            uint h = (uint)seed * 2654435761u ^ (uint)(index + 1) * 2246822519u;
            h ^= h >> 15; h *= 2246822519u; h ^= h >> 13;
            return (int)(h & int.MaxValue);
        }
    }
}

/// <summary>Random helpers on top of System.Random (whose seeded sequence is stable across .NET versions).</summary>
public sealed class Rng(int seed)
{
    readonly Random _r = new(seed);
    double? _spare;

    public double Next() => _r.NextDouble();
    public double Range(double a, double b) => a + (b - a) * _r.NextDouble();
    public int Int(int maxExclusive) => _r.Next(maxExclusive);

    public double Gaussian()
    {
        if (_spare is double s) { _spare = null; return s; }
        double u, v, q;
        do { u = 2 * _r.NextDouble() - 1; v = 2 * _r.NextDouble() - 1; q = u * u + v * v; } while (q >= 1 || q == 0);
        double f = Math.Sqrt(-2 * Math.Log(q) / q);
        _spare = v * f;
        return u * f;
    }
}
