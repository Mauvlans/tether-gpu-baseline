namespace Tether.GpuBaseline.Core;

/// <summary>Snapshot of everything the rules read. Probes fill it on Windows; tests fill it from fixtures.</summary>
public sealed class Observations
{
    public Inventory Inventory { get; init; } = new();
    public Dictionary<string, object?> RdpConfig { get; init; } = new();
    public Dictionary<string, Dictionary<string, CounterStats>> Telemetry { get; init; } = new();
    public Benchmarks Benchmarks { get; init; } = new();
    /// <summary>Optional desired video profile id (hevc/avc444/avc420) or reference values to validate against.</summary>
    public string? ExpectedVideoProfile { get; init; }
    public IReadOnlyDictionary<string, object?>? ReferenceRdpConfig { get; init; }
    public bool InRdpSession => Inventory.SessionName?.StartsWith("RDP", StringComparison.OrdinalIgnoreCase) == true;
}

public sealed record Rule(string Id, string Area, Status Severity, string DocLink, string Fix, Func<Observations, IEnumerable<Finding>> Evaluate);

public static class Sources
{
    public const string GpuAccel = "https://learn.microsoft.com/azure/virtual-desktop/graphics-enable-gpu-acceleration";
    public const string RemoteFxCounters = "https://learn.microsoft.com/azure/virtual-desktop/remotefx-graphics-performance-counters";
    public const string Shortpath = "https://learn.microsoft.com/azure/virtual-desktop/rdp-shortpath";
    public const string BlenderOpenData = "https://opendata.blender.org/";
    public const string DiskSpd = "https://github.com/microsoft/diskspd";

    public static readonly IReadOnlyList<(string Title, string Url, string UsedFor, string Credit)> All = new[]
    {
        ("Configure GPU acceleration for Azure Virtual Desktop", GpuAccel, "Readiness checks", "Microsoft Learn"),
        ("Diagnose graphics performance issues (RemoteFX counters)", RemoteFxCounters, "Protocol findings", "Microsoft Learn"),
        ("RDP Shortpath", Shortpath, "Transport check", "Microsoft Learn"),
        ("Graphics encoding over RDP", VideoConfig.EncodingDoc, "HEVC / AVC 4:4:4 behaviour", "Microsoft Learn"),
        ("AVD Group Policy template (terminalserver-avd.admx)", "https://aka.ms/avdgpo", "HEVC policy value name", "Microsoft"),
        ("Windows 365 GPU Cloud PCs", "https://learn.microsoft.com/windows-365/enterprise/gpu-cloud-pc", "Platform context, driver support policy", "Microsoft Learn"),
        ("Azure NVIDIA driver resource file", "https://raw.githubusercontent.com/Azure/azhpc-extensions/master/NvidiaGPU/resources.json", "Latest Azure GRID driver check", "Microsoft (Azure HPC extensions)"),
        ("Blender Open Data benchmark", "https://opendata.blender.org/", "Render score", "Blender Foundation (GPL)"),
        ("DiskSpd", "https://github.com/microsoft/diskspd", "Storage benchmark", "Microsoft (MIT)"),
        ("PresentMon", "https://github.com/GameTechDev/PresentMon", "App frame times", "Intel GameTechDev (MIT)"),
        ("SPECviewperf 2020", "https://www.spec.org/gwpg/gpc.static/vp2020info.html", "Optional workstation score", "SPEC/GWPG (not bundled)"),
        ("Mastering Windows Performance Counters for AVD and Cloud PCs", "https://drtritsch.com/2025/09/16/AVDTechFest2025-BTritsch-PerfCounters-for-AVD-and-CPC.pdf", "Counter selection", "Benny Tritsch (community)"),
        ("Remote Display Analyzer", "https://rdanalyzer.com", "Inspiration: live protocol view", "Community tool"),
        ("GPUProfiler", "https://github.com/JeremyMain/GPUProfiler", "Inspiration: vGPU telemetry", "Jeremy Main (community)"),
        ("GO-EUC", "https://www.go-euc.com/", "Test methodology", "GO-EUC community research"),
    };
}

/// <summary>Findings catalog (SPEC §5). Thresholds live here and are printed in the report methodology.</summary>
public static class Rules
{
    public const double EncodeP95LimitMs = 33;   // 1000/30 fps
    public const double SkippedPerSecLimit = 1;
    /// <summary>A real GPU render is many times faster than CPU; below this ratio the "GPU" run almost certainly rendered on CPU.</summary>
    public const double MinGpuToCpuRenderRatio = 2;
    /// <summary>Below this many frames/s the encoder is mostly idle and its average encode time isn't representative.</summary>
    public const double MinStreamingFps = 5;
    static double OutputFps(Observations o, string phase) =>
        o.Telemetry.TryGetValue(phase, out var t) ? t.FirstOrDefault(c => c.Key.Contains("Output Frames/Second", StringComparison.OrdinalIgnoreCase)).Value?.Avg ?? 0 : 0;

    static object? Cfg(Observations o, string k) => o.RdpConfig.TryGetValue(k, out var v) ? v : null;
    static bool IsOne(object? v) => v switch
    {
        null => false,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } j => j.TryGetInt64(out var n) && n == 1,
        System.Text.Json.JsonElement j => j.ValueKind == System.Text.Json.JsonValueKind.String && j.GetString() == "1",
        string str => str.Trim() == "1",
        _ => Convert.ToInt64(v) == 1,
    };

    static IEnumerable<(string phase, CounterStats s)> Find(Observations o, string counterContains, bool loadOnly = false) =>
        o.Telemetry.Where(p => !loadOnly || p.Key != "idle")
                   .SelectMany(p => p.Value.Where(c => c.Key.Contains(counterContains, StringComparison.OrdinalIgnoreCase))
                                           .Select(c => (p.Key, c.Value)));

    public static readonly IReadOnlyList<Rule> Catalog = new Rule[]
    {
        new("GPU-001", "GPU", Status.FAIL, Sources.GpuAccel,
            "Check the SKU is GPU-enabled and the GPU driver is installed.",
            o => o.Inventory.Gpus.Count == 0
                ? new[] { new Finding(Status.FAIL, "GPU", "No hardware GPU visible (only basic/remote display adapters).") }
                : o.Inventory.Gpus.Select(g => new Finding(g.Status == "OK" ? Status.PASS : Status.WARN, "GPU", $"{g.Name} driver {g.Driver} status {g.Status}"))),

        new("GPU-002", "GPU rendering", Status.WARN, Sources.GpuAccel,
            "Enable 'Use hardware graphics adapters for all Remote Desktop Services sessions'.",
            o => new[] { IsOne(Cfg(o, "bEnumerateHWBeforeSW"))
                ? new Finding(Status.PASS, "GPU rendering", "Hardware graphics adapter policy enabled.")
                : new Finding(Status.WARN, "GPU rendering", "Hardware graphics adapter policy not set; sessions may render on CPU (WARP).") }),

        new("GPU-003", "Hardware encode", Status.WARN, Sources.GpuAccel,
            "Enable 'Configure H.264/AVC hardware encoding for Remote Desktop connections'.",
            o => new[] { IsOne(Cfg(o, "AVCHardwareEncodePreferred"))
                ? new Finding(Status.PASS, "Hardware encode", "GPU (hardware) H.264/AVC encode preferred.")
                : new Finding(Status.WARN, "Hardware encode", "H.264/AVC hardware encoding not configured; frames are encoded on CPU.") }),

        new("GPU-004", "Hardware encode", Status.WARN, Sources.GpuAccel,
            "Confirm the hardware encode policy and GPU driver; the video encoder should be busy while frames change.",
            o =>
            {
                var res = new List<Finding>();
                foreach (var (phase, tel) in o.Telemetry.Where(p => p.Key != "idle"))
                {
                    var fps = tel.FirstOrDefault(c => c.Key.Contains("Output Frames/Second", StringComparison.OrdinalIgnoreCase)).Value;
                    var enc = tel.FirstOrDefault(c => c.Key.Contains("VideoEncode", StringComparison.OrdinalIgnoreCase)).Value;
                    if (fps is { Avg: > 5 } && (enc is null || enc.Max == 0))
                        res.Add(new Finding(Status.WARN, "Hardware encode", $"{phase}: video encoder idle while {fps.Avg} frames/s were sent."));
                }
                return res;
            }),

        new("GPU-010", "Render", Status.WARN, Sources.BlenderOpenData,
            "A GPU scene rendered slower than the CPU did, which usually means the vGPU ran out of video memory and spilled to system RAM. Close GPU-heavy apps (browsers, Teams, extra monitors) before testing, or use a profile with more VRAM.",
            o =>
            {
                var b = o.Benchmarks.Blender;
                if (b is null) return Array.Empty<Finding>();
                var res = new List<Finding>();
                foreach (var (k, v) in b.Where(x => !x.Key.StartsWith("CPU/") && !x.Key.EndsWith("/total")))
                {
                    var parts = k.Split('/');
                    var cpu = b.GetValueOrDefault("CPU/" + parts[1])?.SamplesPerMinute;
                    if (cpu is > 0 && v.SamplesPerMinute < cpu)
                        res.Add(new Finding(Status.WARN, "Render", $"{parts[0]} {parts[1]}: {v.SamplesPerMinute} samples/min is slower than CPU ({cpu}); the GPU stalled on this scene, most likely video memory exhaustion. The GPU total is not comparable."));
                }
                return res;
            }),

        new("GPU-005", "Render", Status.WARN, Sources.BlenderOpenData,
            "Blender selected the GPU but rendered on CPU. Check CUDA/OptiX works on this vGPU profile and driver (run nvidia-smi during the render), and open the blender-<device>.log in the run folder.",
            o =>
            {
                var b = o.Benchmarks.Blender;
                if (b is null) return Array.Empty<Finding>();
                var cpu = b.GetValueOrDefault("CPU/total")?.SamplesPerMinute;
                var res = new List<Finding>();
                foreach (var (k, v) in b.Where(x => x.Key.EndsWith("/total") && !x.Key.StartsWith("CPU/")))
                {
                    if (cpu is not > 0) continue;
                    double ratio = Math.Round(v.SamplesPerMinute / cpu.Value, 2);
                    string dev = k.Split('/')[0];
                    res.Add(ratio < MinGpuToCpuRenderRatio
                        ? new Finding(Status.WARN, "Render", $"{dev} render score {v.SamplesPerMinute} is only {ratio}× CPU ({cpu}). The GPU was not used for rendering; treat the GPU score as invalid.")
                        : new Finding(Status.PASS, "Render", $"{dev} render is {ratio}× CPU, so the GPU did the rendering."));
                }
                return res;
            }),

        new("GPU-008", "GPU driver", Status.WARN, DriverCatalog.DocUrl,
            "Install the newer Azure GRID driver (admin rights and a restart needed). Windows 365 doesn't update GPU drivers automatically and supports only Azure drivers.",
            o =>
            {
                var d = o.Inventory.NvidiaDriver;
                if (d is null) return Array.Empty<Finding>();
                string mine = $"{d.Installed:0.00}" + (d.InstalledVgpu is null ? "" : $" (vGPU {d.InstalledVgpu})");
                if (d.Latest is null) return new[] { new Finding(Status.SKIP, "GPU driver", $"Installed {mine}. Couldn't reach Microsoft's driver list to check for updates.") };
                string latest = $"{d.Latest.Version:0.00}" + (d.Latest.VgpuVersion is null ? "" : $" (vGPU {d.Latest.VgpuVersion})");
                if (!d.UpdateAvailable) return new[] { new Finding(Status.PASS, "GPU driver", $"Installed {mine} is the latest Azure GRID driver.") };
                string why = d.Installed < 580 && d.Latest.Version >= 580 ? " Drivers below 580 can't run CUDA 13 apps (e.g. Blender 5.3+ GPU rendering)." : "";
                return new[] { new Finding(Status.WARN, "GPU driver", $"Installed {mine}; Azure GRID {latest} is available.{why}", Evidence: d.Latest.DownloadUrl) };
            }),

        new("VID-001", "Video config", Status.WARN, VideoConfig.Doc,
            "Apply the expected profile from the Overview screen (needs admin), or set the listed policy values by GPO/Intune.",
            o =>
            {
                var cfg = o.RdpConfig;
                if (o.ReferenceRdpConfig is { } refCfg)
                {
                    var diffs = VideoConfig.Settings.Select(st => (st.ValueName, cur: VideoConfig.AsInt(cfg.GetValueOrDefault(st.ValueName)), want: VideoConfig.AsInt(refCfg.GetValueOrDefault(st.ValueName))))
                                                    .Where(d => (d.cur ?? 0) != (d.want ?? 0)).ToList();
                    return new[] { diffs.Count == 0
                        ? new Finding(Status.PASS, "Video config", "Video policy values match the reference configuration.")
                        : new Finding(Status.WARN, "Video config", "Differs from reference: " + string.Join("; ", diffs.Select(d => $"{d.ValueName} is {d.cur?.ToString() ?? "not set"}, reference {d.want?.ToString() ?? "not set"}"))) };
                }
                var match = VideoConfig.Match(cfg);
                if (o.ExpectedVideoProfile is { } want && VideoConfig.Profile(want) is { } p)
                {
                    var diffs = VideoConfig.DiffFrom(cfg, p);
                    return new[] { diffs.Count == 0
                        ? new Finding(Status.PASS, "Video config", $"Matches expected profile: {p.Title}.")
                        : new Finding(Status.WARN, "Video config", $"Doesn't match expected profile {p.Title}: " + string.Join("; ", diffs.Select(d => $"{d.ValueName} is {d.Current?.ToString() ?? "not set"}, expected {d.Expected}"))) };
                }
                return new[] { match is not null
                    ? new Finding(Status.PASS, "Video config", $"Matches profile: {match.Title}.")
                    : new Finding(Status.INFO, "Video config", "Custom video policy mix (doesn't match a standard profile): " + string.Join(", ", VideoConfig.Settings.Select(st => $"{st.ValueName}={VideoConfig.AsInt(cfg.GetValueOrDefault(st.ValueName))?.ToString() ?? "not set"}"))) };
            }),

        new("VID-002", "Video config", Status.INFO, VideoConfig.Doc,
            "Choose one: HEVC for bandwidth, or H.264 4:4:4 for colour accuracy (turn HEVC off).",
            o =>
            {
                bool hevc = VideoConfig.AsInt(o.RdpConfig.GetValueOrDefault("HEVCHardwareEncodePreferred")) == 1;
                bool c444 = VideoConfig.AsInt(o.RdpConfig.GetValueOrDefault("AVC444ModePreferred")) == 1;
                return hevc && c444
                    ? new[] { new Finding(Status.INFO, "Video config", "HEVC and AVC 4:4:4 are both enabled. When HEVC is used, colour falls back to 4:2:0, so the 4:4:4 setting only applies to clients without HEVC. HEVC 4:4:4 isn't available over RDP.") }
                    : Array.Empty<Finding>();
            }),

        new("VID-003", "Video config", Status.WARN, VideoConfig.Doc,
            "HEVC needs NVIDIA GRID 16.2 (537.13) or later.",
            o =>
            {
                bool hevc = VideoConfig.AsInt(o.RdpConfig.GetValueOrDefault("HEVCHardwareEncodePreferred")) == 1;
                var drv = o.Inventory.NvidiaDriver?.Installed;
                return hevc && drv is < VideoConfig.HevcMinDriver
                    ? new[] { new Finding(Status.WARN, "Video config", $"HEVC encoding is enabled but NVIDIA driver {drv:0.00} is older than 537.13, so HEVC can't be used.") }
                    : Array.Empty<Finding>();
            }),

        new("VID-004", "Codec in use", Status.WARN, VideoConfig.Doc,
            "The client fell back to H.264: install the Microsoft HEVC codec on the client device (Windows App 2.0.503+ can install it automatically), or use a client with HEVC decode.",
            o =>
            {
                var codec = o.Inventory.CodecProfile;
                if (codec is null) return Array.Empty<Finding>();
                bool hevcCfg = VideoConfig.AsInt(o.RdpConfig.GetValueOrDefault("HEVCHardwareEncodePreferred")) == 1;
                bool usingHevc = codec.StartsWith("Hevc", StringComparison.OrdinalIgnoreCase);
                if (hevcCfg && !usingHevc) return new[] { new Finding(Status.WARN, "Codec in use", $"HEVC is enabled but the session is using {codec} (RdpCoreCDV event 162).") };
                return new[] { new Finding(Status.PASS, "Codec in use", $"Session encoder profile: {codec} (RdpCoreCDV event 162).") };
            }),

        new("STO-001", "Storage", Status.WARN, Sources.DiskSpd,
            "Rare multi-second I/O stalls freeze apps while saving or loading. Rerun to confirm; if they repeat, raise it with Microsoft support (Windows 365 / Azure disk).",
            o => (o.Benchmarks.Storage ?? new()).Select(p =>
            {
                var s = p.Value;
                if (s.MaxLatencyMs is null && s.P9999LatencyMs is null) return new Finding(Status.SKIP, "Storage", $"{p.Key}: no latency percentiles in DiskSpd output.");
                bool stall = (s.P9999LatencyMs ?? 0) > 1000 || (s.MaxLatencyMs ?? 0) > 5000;
                string detail = $"p99.99 {s.P9999LatencyMs:N0} ms, worst {s.MaxLatencyMs:N0} ms (avg {s.AvgLatencyMs} ms)";
                return stall
                    ? new Finding(Status.WARN, "Storage", $"{p.Key}: I/O stalls detected: {detail}. The average looks fine but a few I/Os took seconds.")
                    : new Finding(Status.PASS, "Storage", $"{p.Key}: no I/O stalls: {detail}.");
            })),

        new("DSP-001", "Display load", Status.WARN, Sources.RemoteFxCounters,
            "Frames aren't reaching the client at a smooth rate: check encode time, frames skipped, and that hardware encode is in use.",
            o => o.Telemetry.Where(p => p.Key.StartsWith("display-")).Select(p =>
            {
                var fps = p.Value.FirstOrDefault(c => c.Key.Contains("Output Frames/Second", StringComparison.OrdinalIgnoreCase)).Value;
                var enc = p.Value.FirstOrDefault(c => c.Key.Contains("VideoEncode", StringComparison.OrdinalIgnoreCase)).Value;
                string scene = p.Key["display-".Length..];
                if (fps is null) return new Finding(Status.SKIP, "Display load", $"{scene}: no RemoteFX counters (not an RDP session?).");
                string gpuEnc = enc is null ? "" : $", GPU video encoder avg {enc.Avg}%";
                if (fps.Max < 1 && fps.Avg < 1 && enc is not null && enc.Avg >= 5)
                    return new Finding(Status.SKIP, "Display load", $"{scene}: frame rate not measurable. The GPU video encoder was busy (avg {enc.Avg}%), so frames were being encoded, but the RemoteFX Graphics counters for this session stayed frozen at 0 fps. This is a counter problem, not a display problem.");
                if (fps.Max < 1 && fps.Avg < 1)
                    return new Finding(Status.WARN, "Display load", $"{scene}: no frames were sent to the client (0 fps{gpuEnc}). The Remote Desktop window was probably minimised, covered, or disconnected during the test; keep it visible and rerun.");
                return fps.Avg >= 24
                    ? new Finding(Status.PASS, "Display load", $"{scene}: {fps.Avg} fps delivered (p95 {fps.P95}){gpuEnc}.")
                    : new Finding(Status.WARN, "Display load", $"{scene}: only {fps.Avg} fps delivered under on-screen motion (target ≥24){gpuEnc}.");
            })),

        new("PRO-001", "Protocol", Status.WARN, Sources.RemoteFxCounters,
            "Confirm hardware encode; check GPU VideoEncode utilisation.",
            o => Find(o, "Average Encoding Time", loadOnly: true)
                  // encode time only means something while frames are actually streaming
                  .Where(x => OutputFps(o, x.phase) >= MinStreamingFps)
                  .Where(x => x.s.P95 > EncodeP95LimitMs)
                  .Select(x => new Finding(Status.WARN, "Protocol", $"{x.phase}: p95 encode time {x.s.P95} ms (>{EncodeP95LimitMs} ms limits you below 30 fps)."))),

        new("PRO-002", "Protocol", Status.WARN, Sources.RemoteFxCounters,
            "Server is short of CPU/GPU for encoding; check utilisation during the phase.",
            o => Find(o, "Insufficient Server").Where(x => x.s.Avg > SkippedPerSecLimit)
                  .Select(x => new Finding(Status.WARN, "Protocol", $"{x.phase}: avg {x.s.Avg} frames/s skipped (server resources)."))),

        new("PRO-003", "Protocol", Status.WARN, Sources.RemoteFxCounters,
            "Network can't carry the frame rate; check bandwidth/RTT and Shortpath.",
            o => Find(o, "Insufficient Network").Where(x => x.s.Avg > SkippedPerSecLimit)
                  .Select(x => new Finding(Status.WARN, "Protocol", $"{x.phase}: avg {x.s.Avg} frames/s skipped (network)."))),

        new("PRO-004", "Protocol", Status.INFO, Sources.RemoteFxCounters,
            "The client device can't decode fast enough; this is the endpoint, not the Cloud PC.",
            o => Find(o, "Insufficient Client").Where(x => x.s.Avg > SkippedPerSecLimit)
                  .Select(x => new Finding(Status.INFO, "Protocol", $"{x.phase}: avg {x.s.Avg} frames/s skipped (client device)."))),

        new("NET-001", "Transport", Status.WARN, Sources.Shortpath,
            "Enable RDP Shortpath for lower latency.",
            o =>
            {
                if (!o.Telemetry.TryGetValue("idle", out var idle)) return Array.Empty<Finding>();
                var udp = idle.FirstOrDefault(c => c.Key.Contains("Current UDP RTT", StringComparison.OrdinalIgnoreCase)).Value;
                var tcp = idle.FirstOrDefault(c => c.Key.Contains("Current TCP RTT", StringComparison.OrdinalIgnoreCase)).Value;
                if (udp is { Avg: > 0 }) return new[] { new Finding(Status.PASS, "Transport", $"UDP (RDP Shortpath) in use, RTT avg {udp.Avg} ms") };
                if (tcp is not null) return new[] { new Finding(Status.WARN, "Transport", $"TCP only (no Shortpath), RTT avg {tcp.Avg} ms") };
                return Array.Empty<Finding>();
            }),

        new("SES-001", "Session", Status.WARN, "",
            "Run from the Windows App / Remote Desktop client session.",
            o => o.InRdpSession ? Array.Empty<Finding>()
                : new[] { new Finding(Status.WARN, "Session", $"Not running in an RDP session ({o.Inventory.SessionName ?? "unknown"}); RemoteFX counters will be empty.") }),
    };

    public static List<Finding> Evaluate(Observations o)
    {
        var all = new List<Finding>();
        foreach (var r in Catalog)
        {
            try
            {
                foreach (var f in r.Evaluate(o))
                {
                    bool bad = f.Status is Status.WARN or Status.FAIL;
                    string fix = bad ? r.Fix : "";
                    if (bad && r.Id == "GPU-008" && f.Evidence is not null) fix += $" Download: {f.Evidence}";
                    all.Add(f with { RuleId = r.Id, Fix = fix, DocLink = string.IsNullOrEmpty(r.DocLink) ? null : r.DocLink });
                }
            }
            catch (Exception ex) { all.Add(new Finding(Status.ERROR, r.Area, $"Rule {r.Id} failed: {ex.Message}", RuleId: r.Id)); }
        }
        return all;
    }

    /// <summary>Good = no WARN/FAIL, Degraded = any WARN, Not ready = any FAIL/ERROR.</summary>
    public static string Verdict(IEnumerable<Finding> f)
    {
        var l = f.ToList();
        if (l.Any(x => x.Status is Status.FAIL or Status.ERROR)) return "Not ready";
        if (l.Any(x => x.Status == Status.WARN)) return "Degraded";
        return "Good";
    }
}
