using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace Tether.GpuBaseline.Core;

public static class DiskSpdParser
{
    /// <summary>Parses diskspd -Rxml output.</summary>
    public static StorageResult Parse(string xml)
    {
        var doc = XDocument.Parse(xml);
        var ts = doc.Root?.Element("TimeSpan") ?? throw new FormatException("DiskSpd XML has no Results/TimeSpan");
        double secs = D(ts.Element("TestTimeSeconds")?.Value) ?? throw new FormatException("DiskSpd XML has no TestTimeSeconds");
        if (secs <= 0) throw new FormatException("DiskSpd TestTimeSeconds is 0");
        var targets = ts.Elements("Thread").SelectMany(t => t.Elements("Target")).ToList();
        double Sum(string n) => targets.Sum(t => D(t.Element(n)?.Value) ?? 0);
        var lat = ts.Element("Latency");
        var p99 = lat?.Elements("Bucket").FirstOrDefault(b => b.Element("Percentile")?.Value == "99");
        double? B(string pct) { var b = lat?.Elements("Bucket").FirstOrDefault(x => x.Element("Percentile")?.Value == pct); return b is null ? null : Math.Round(D(b.Element("TotalMilliseconds")?.Value) ?? 0, 2); }
        return new StorageResult
        {
            P9999LatencyMs = B("99.99"),
            MaxLatencyMs = B("100"),
            Iops = Math.Round((Sum("ReadCount") + Sum("WriteCount")) / secs),
            MBps = Math.Round((Sum("ReadBytes") + Sum("WriteBytes")) / secs / 1048576d, 1),
            AvgLatencyMs = Math.Round(D(lat?.Element("AverageTotalMilliseconds")?.Value) ?? 0, 2),
            P99LatencyMs = p99 is null ? null : Math.Round(D(p99.Element("TotalMilliseconds")?.Value) ?? 0, 2),
        };
    }

    static double? D(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
}

public static class BlenderParser
{
    /// <summary>
    /// Parses benchmark-launcher-cli --json stdout. The launcher may print log lines before the JSON array,
    /// so parsing starts at the first '['. Returns scene label -> result.
    /// </summary>
    public static Dictionary<string, RenderResult> Parse(string stdout)
    {
        // verbose launcher output can contain '[' in log lines: try each line-start '[' until one parses as a JSON array
        JsonDocument? doc = null;
        for (int i = stdout.IndexOf('['); i >= 0 && doc is null; i = stdout.IndexOf('[', i + 1))
        {
            if (i > 0 && stdout[i - 1] != '\n') continue;
            try { var d = JsonDocument.Parse(stdout[i..]); if (d.RootElement.ValueKind == JsonValueKind.Array) doc = d; else d.Dispose(); } catch (JsonException) { }
        }
        if (doc is null) throw new FormatException("Blender benchmark returned no JSON (see blender-<device>.log in the run folder)");
        using var _ = doc;
        var result = new Dictionary<string, RenderResult>();
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            string scene = r.GetProperty("scene").GetProperty("label").GetString() ?? "scene";
            double spm = r.GetProperty("stats").GetProperty("samples_per_minute").GetDouble();
            string? dev = null;
            if (r.TryGetProperty("device_info", out var di) && di.TryGetProperty("compute_devices", out var cd) && cd.GetArrayLength() > 0)
            {
                var d0 = cd[0];
                dev = d0.ValueKind == JsonValueKind.Object && d0.TryGetProperty("name", out var n) ? n.GetString() : d0.ToString();
            }
            result[scene] = new RenderResult { SamplesPerMinute = Math.Round(spm, 2), Device = dev };
        }
        return result;
    }

    /// <summary>Lines from Blender/Cycles verbose output that say which device was actually used or why GPU init failed.</summary>
    public static IEnumerable<string> DeviceLines(string log) =>
        log.Split('\n').Select(l => l.Trim())
           .Where(l => l.Length is > 0 and < 400 && System.Text.RegularExpressions.Regex.IsMatch(l, @"(optix|cuda|\bdevice\b|falling back|fallback|failed|error)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                       && !l.Contains("benchmark.go:154") && !l.Contains("--device-type"))
           .Distinct();

    /// <summary>Plain-language reason + fix for a Blender run that produced no result.</summary>
    public static (string Message, string Fix) FailureReason(string log)
    {
        var m = System.Text.RegularExpressions.Regex.Match(log, @"Adjusted concurrent states to available memory: \S+ -> \S+ \((?<free>[\d.]+\w) of (?<tot>[\d.]+\w) free\)");
        string mem = m.Success ? $" Only {m.Groups["free"].Value} of {m.Groups["tot"].Value} of GPU memory was free when it started." : "";
        if (log.Contains("CUDA error code: 999") || log.Contains("Unknown error in CUDA queue"))
            return ($"the GPU hit a CUDA device error (code 999) part-way through.{mem} This scene needs more GPU memory than this vGPU profile had available.",
                    "Expected on small vGPU profiles (e.g. 8 GB A10-8Q) with heavy scenes. Close other GPU apps and rerun, or compare on a larger GPU size. Lighter scenes still give a valid score.");
        if (log.Contains("out of memory", StringComparison.OrdinalIgnoreCase) || log.Contains("CUDA_ERROR_OUT_OF_MEMORY"))
            return ($"the GPU ran out of memory.{mem}", "Use a larger GPU size or close other GPU apps and rerun.");
        if (log.Contains("CUDA driver version 580 or above is required"))
            return ("Blender needs NVIDIA driver 580+ for GPU rendering.", "Update the Azure GRID driver.");
        var err = log.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains("Error", StringComparison.Ordinal) && l.Length < 300);
        return (err is null ? "no result returned (see blender-<device>.log)." : err, "See blender-<device>.log in the run folder.");
    }

    /// <summary>Windows NVIDIA driver "32.0.15.7424" -> 574.24 (last 5 digits of the last two groups).</summary>
    public static double? NvidiaDriverFromWindows(string? v)
    {
        if (string.IsNullOrEmpty(v)) return null;
        var parts = v.Split('.');
        if (parts.Length < 4) return null;
        var digits = parts[^2] + parts[^1].PadLeft(4, '0');
        if (digits.Length < 5) return null;
        var last5 = digits[^5..];
        return double.Parse(last5[..3] + "." + last5[3..], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Blender 5.3+ Cycles requires CUDA 13 (NVIDIA driver 580+); older drivers silently fall back to CPU.
    /// Pick the newest listed Blender the driver can run on GPU.
    /// </summary>
    public static string PickBlenderVersion(IEnumerable<string> listed, double? nvidiaDriver)
    {
        var vs = listed.Where(v => Version.TryParse(v, out _)).OrderByDescending(v => Version.Parse(v)).ToList();
        if (vs.Count == 0) throw new InvalidOperationException("Launcher listed no Blender versions");
        if (nvidiaDriver is null || nvidiaDriver >= 580) return vs[0];
        return vs.FirstOrDefault(v => Version.Parse(v) < new Version(5, 3)) ?? vs[0];
    }

    /// <summary>Picks the best GPU backend the launcher reports, or null if only CPU.</summary>
    public static string? PickGpuDeviceType(string devicesOutput)
    {
        foreach (var t in new[] { "OPTIX", "CUDA", "HIP", "ONEAPI" })
            if (devicesOutput.Split('\n').Any(l => l.TrimEnd().EndsWith("\t" + t) || l.Contains("\t" + t + "\t") || l.TrimEnd().EndsWith(" " + t)))
                return t;
        return null;
    }
}
