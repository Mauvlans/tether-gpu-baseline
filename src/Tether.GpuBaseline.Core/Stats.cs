namespace Tether.GpuBaseline.Core;

public static class Stats
{
    /// <summary>Nearest-rank percentile over the given values (same as the .ps1).</summary>
    public static CounterStats Summarise(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToArray();
        if (v.Length == 0) return new CounterStats();
        int idx = Math.Min(v.Length - 1, (int)Math.Floor(v.Length * 0.95));
        return new CounterStats
        {
            Avg = Math.Round(v.Average(), 2),
            P95 = Math.Round(v[idx], 2),
            Max = Math.Round(v[^1], 2),
            Samples = v.Length,
        };
    }

    /// <summary>
    /// Per-process counters (GPU Engine) arrive as many instances per tick: sum per tick, then summarise.
    /// </summary>
    public static Dictionary<string, CounterStats> SummariseSamples(IEnumerable<Sample> samples) =>
        samples.GroupBy(s => s.Counter)
               .ToDictionary(g => g.Key,
                             g => Summarise(g.GroupBy(s => s.Tick).Select(t => t.Sum(s => s.Value))));
}

public readonly record struct Sample(long Tick, string Counter, double Value);
