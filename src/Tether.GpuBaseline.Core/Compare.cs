using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tether.GpuBaseline.Core;

public static class ResultJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(BaselineResult r) => JsonSerializer.Serialize(r, Options);

    public static BaselineResult Deserialize(string json)
    {
        var r = JsonSerializer.Deserialize<BaselineResult>(json, Options) ?? throw new FormatException("Empty baseline JSON");
        if (r.Schema != "gpu-baseline/1") throw new FormatException($"Unsupported schema '{r.Schema}' (expected gpu-baseline/1)");
        return r;
    }
}

public sealed record Delta(string Metric, double? Baseline, double? Current, double? ChangePct, bool HigherIsBetter, string Verdict);

public static class Comparer
{
    public const double NoiseBandPct = 3;

    public static Delta Diff(string metric, double? old, double? now, bool higherIsBetter)
    {
        if (old is null || now is null) return new(metric, old, now, null, higherIsBetter, "n/a");
        if (old == 0) return new(metric, old, now, null, higherIsBetter, now == 0 ? "same" : (now > 0 == higherIsBetter ? "improved" : "regressed"));
        double pct = Math.Round((now.Value - old.Value) / old.Value * 100, 1);
        string v = Math.Abs(pct) <= NoiseBandPct ? "noise" : ((pct > 0) == higherIsBetter ? "improved" : "regressed");
        return new(metric, old, now, pct, higherIsBetter, v);
    }

    public static List<Delta> Compare(BaselineResult baseline, BaselineResult current)
    {
        var d = new List<Delta>();
        var keys = (current.Benchmarks.Blender?.Keys ?? Enumerable.Empty<string>()).Union(baseline.Benchmarks.Blender?.Keys ?? Enumerable.Empty<string>());
        foreach (var k in keys)
            d.Add(Diff($"Render {k} (samples/min)", baseline.Benchmarks.Blender?.GetValueOrDefault(k)?.SamplesPerMinute, current.Benchmarks.Blender?.GetValueOrDefault(k)?.SamplesPerMinute, true));
        var sk = (current.Benchmarks.Storage?.Keys ?? Enumerable.Empty<string>()).Union(baseline.Benchmarks.Storage?.Keys ?? Enumerable.Empty<string>());
        foreach (var k in sk)
        {
            var o = baseline.Benchmarks.Storage?.GetValueOrDefault(k); var n = current.Benchmarks.Storage?.GetValueOrDefault(k);
            d.Add(Diff($"Storage {k} IOPS", o?.Iops, n?.Iops, true));
            d.Add(Diff($"Storage {k} avg latency (ms)", o?.AvgLatencyMs, n?.AvgLatencyMs, false));
        }
        foreach (var phase in current.Telemetry.Keys.Intersect(baseline.Telemetry.Keys))
            foreach (var (needle, label, hib) in new[] { ("Average Encoding Time", "encode p95 (ms)", false), ("Insufficient Server", "frames skipped/s server (avg)", false), ("Output Frames/Second", "output fps (avg)", true) })
            {
                double? Get(BaselineResult r, bool p95) { var c = r.Telemetry[phase].FirstOrDefault(x => x.Key.Contains(needle, StringComparison.OrdinalIgnoreCase)).Value; return c is null ? null : (p95 ? c.P95 : c.Avg); }
                bool p = label.Contains("p95");
                var o = Get(baseline, p); var n = Get(current, p);
                if (o is not null || n is not null) d.Add(Diff($"{phase}: {label}", o, n, hib));
            }
        return d;
    }

    /// <summary>"What changed": driver, size, policy values that differ between runs.</summary>
    public static List<string> ConfigChanges(BaselineResult baseline, BaselineResult current)
    {
        var c = new List<string>();
        void Cmp(string name, string? a, string? b) { if (!string.Equals(a ?? "", b ?? "", StringComparison.Ordinal)) c.Add($"{name}: '{a ?? "not set"}' → '{b ?? "not set"}'"); }
        Cmp("NVIDIA driver", baseline.Inventory.NvidiaDriver?.Installed?.ToString("0.00"), current.Inventory.NvidiaDriver?.Installed?.ToString("0.00"));
        Cmp("GPU driver", baseline.Inventory.Gpus.FirstOrDefault()?.Driver, current.Inventory.Gpus.FirstOrDefault()?.Driver);
        Cmp("GPU", baseline.Inventory.Gpus.FirstOrDefault()?.Name, current.Inventory.Gpus.FirstOrDefault()?.Name);
        Cmp("VM size", baseline.Inventory.AzureVmSize, current.Inventory.AzureVmSize);
        Cmp("Azure region", baseline.Inventory.AzureRegion, current.Inventory.AzureRegion);
        Cmp("vCPU", baseline.Inventory.LogicalCpus.ToString(), current.Inventory.LogicalCpus.ToString());
        foreach (var k in baseline.RdpConfig.Keys.Union(current.RdpConfig.Keys).OrderBy(x => x))
            Cmp($"Policy {k}", baseline.RdpConfig.GetValueOrDefault(k)?.ToString(), current.RdpConfig.GetValueOrDefault(k)?.ToString());
        return c;
    }
}
