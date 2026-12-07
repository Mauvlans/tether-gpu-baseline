using System.Diagnostics;
using System.Management;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Tether.GpuBaseline.Core;

/// <summary>Read-only probes of the local Windows host.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsProbes
{
    public static readonly string[] RdpPolicyValues =
        { "bEnumerateHWBeforeSW", "AVC444ModePreferred", "AVCHardwareEncodePreferred", "HEVCHardwareEncodePreferred", "fEnableRemoteFXAdvancedRemoteApp", "MaxCompressionLevel" };

    /// <summary>Latest RdpCoreCDV Event 162 (codec/profile in use for this session's encoder), or null.</summary>
    public static (DateTime? when, string? text) LatestCodecEvent()
    {
        try
        {
            var q = new System.Diagnostics.Eventing.Reader.EventLogQuery("Microsoft-Windows-RemoteDesktopServices-RdpCoreCDV/Operational",
                System.Diagnostics.Eventing.Reader.PathType.LogName, "*[System[(EventID=162)]]") { ReverseDirection = true };
            using var r = new System.Diagnostics.Eventing.Reader.EventLogReader(q);
            using var e = r.ReadEvent();
            if (e is null) return (null, null);
            string? text = null;
            try { text = e.FormatDescription(); } catch { }
            text ??= string.Join(" ", e.Properties.Select(p => p.Value?.ToString()));
            return (e.TimeCreated, text);
        }
        catch { return (null, null); }
    }

    public static Dictionary<string, object?> RdpConfig()
    {
        var d = new Dictionary<string, object?>();
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services");
        foreach (var v in RdpPolicyValues) d[v] = k?.GetValue(v);
        return d;
    }

    public static async Task<Inventory> InventoryAsync(CancellationToken ct)
    {
        var inv = new Inventory { Computer = Environment.MachineName, SessionName = Environment.GetEnvironmentVariable("SESSIONNAME") };
        foreach (ManagementObject o in new ManagementObjectSearcher("SELECT Caption,Version FROM Win32_OperatingSystem").Get())
            inv.Os = $"{o["Caption"]} {o["Version"]}";
        foreach (ManagementObject o in new ManagementObjectSearcher("SELECT NumberOfLogicalProcessors,TotalPhysicalMemory FROM Win32_ComputerSystem").Get())
        { inv.LogicalCpus = Convert.ToInt32(o["NumberOfLogicalProcessors"]); inv.RamGB = Math.Round(Convert.ToDouble(o["TotalPhysicalMemory"]) / (1L << 30), 1); }
        foreach (ManagementObject o in new ManagementObjectSearcher("SELECT Name FROM Win32_Processor").Get()) { inv.Cpu = (o["Name"]?.ToString() ?? "").Trim(); break; }
        foreach (ManagementObject o in new ManagementObjectSearcher("SELECT Name,DriverVersion,DriverDate,Status FROM Win32_VideoController").Get())
        {
            string name = o["Name"]?.ToString() ?? "";
            if (Regex.IsMatch(name, "Microsoft (Basic|Remote|Hyper-V)|Indirect Display")) continue;
            inv.Gpus.Add(new GpuInfo { Name = name, Driver = o["DriverVersion"]?.ToString(), DriverDate = o["DriverDate"]?.ToString(), Status = o["Status"]?.ToString() });
        }
        inv.NvidiaSmi = await NvidiaSmiAsync(ct);
        inv.Platform = DetectPlatform();
        var nvGpu = inv.Gpus.FirstOrDefault(g => g.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
        if (nvGpu is not null)
        {
            var installed = BlenderParser.NvidiaDriverFromWindows(nvGpu.Driver);
            var catalog = await DriverCatalog.FetchAsync(ct);
            inv.NvidiaDriver = catalog is null ? new DriverStatus(installed, null, null, false) : DriverCatalog.Evaluate(installed, catalog);
        }
        inv.AzureVmSize = await ImdsTextAsync("vmSize", ct);
        inv.AzureRegion = await ImdsTextAsync("location", ct);
        return inv;
    }

    static string DetectPlatform()
    {
        bool Svc(string n) { try { using var s = new System.ServiceProcess.ServiceController(n); _ = s.Status; return true; } catch { return false; } }
        using var w365 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows365");
        if (w365 is not null) return "Windows 365";
        if (Svc("RDAgentBootLoader")) return "AVD";
        return "Unknown";
    }

    static async Task<string?> NvidiaSmiAsync(CancellationToken ct)
    {
        var path = new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe"), Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe") }.FirstOrDefault(File.Exists);
        if (path is null) return null;
        try
        {
            var r = await Proc.RunAsync(path, new[] { "--query-gpu=name,driver_version,memory.total,pcie.link.gen.current,pcie.link.width.current,clocks.max.graphics,power.limit,virtualization_mode", "--format=csv,noheader" }, ct);
            return r.ExitCode == 0 ? string.Join("; ", r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) : null;
        }
        catch { return null; }
    }

    static async Task<string?> ImdsTextAsync(string field, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://169.254.169.254/metadata/instance/compute/{field}?api-version=2021-02-01&format=text");
            req.Headers.Add("Metadata", "true");
            var resp = await http.SendAsync(req, ct);
            return resp.IsSuccessStatusCode ? (await resp.Content.ReadAsStringAsync(ct)).Trim() : null;
        }
        catch { return null; } // blocked on Windows 365
    }
}

/// <summary>1 s sampler for RDP/GPU counters. Instances are normalised so per-process GPU engines sum per tick.</summary>
[SupportedOSPlatform("windows")]
public sealed class TelemetrySampler : IDisposable
{
    static readonly (string Category, string Counter, Func<string, bool> Instance)[] Wanted =
    {
        ("Processor", "% Processor Time", i => i == "_Total"),
        ("Memory", "Available MBytes", _ => true),
        ("GPU Engine", "Utilization Percentage", i => i.Contains("engtype_")),
        ("GPU Adapter Memory", "Dedicated Usage", _ => true),
        ("RemoteFX Graphics", "Output Frames/Second", _ => true),
        ("RemoteFX Graphics", "Input Frames/Second", _ => true),
        ("RemoteFX Graphics", "Average Encoding Time", _ => true),
        ("RemoteFX Graphics", "Frame Quality", _ => true),
        ("RemoteFX Graphics", "Frames Skipped/Second - Insufficient Server Resources", _ => true),
        ("RemoteFX Graphics", "Frames Skipped/Second - Insufficient Network Resources", _ => true),
        ("RemoteFX Graphics", "Frames Skipped/Second - Insufficient Client Resources", _ => true),
        ("RemoteFX Network", "Current TCP RTT", _ => true),
        ("RemoteFX Network", "Current UDP RTT", _ => true),
        ("RemoteFX Network", "Current UDP Bandwidth", _ => true),
    };

    readonly List<Sample> _samples = new();
    readonly object _lock = new();
    CancellationTokenSource? _cts;
    Task? _loop;
    public event Action<IReadOnlyList<Sample>>? Tick;

    public static string Key(string category, string counter, string instance)
    {
        string inst = instance;
        var m = Regex.Match(instance, "engtype_([A-Za-z0-9]+)");
        if (m.Success) inst = "engtype_" + m.Groups[1].Value;
        else if (category.StartsWith("RemoteFX")) inst = "session#" + instance; // collapsed to the active session at summary time
        else if (category == "GPU Adapter Memory") inst = "adapter";
        return $@"\{category}({inst})\{counter}";
    }

    public void Start()
    {
        lock (_lock) _samples.Clear();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(async () =>
        {
            long tick = 0;
            var counters = new List<(PerformanceCounter pc, string key)>();
            DateTime lastDiscover = DateTime.MinValue;
            while (!ct.IsCancellationRequested)
            {
                // re-discover instances every 10 s: GPU Engine instances come and go with processes
                if ((DateTime.UtcNow - lastDiscover).TotalSeconds > 10)
                {
                    foreach (var c in counters) c.pc.Dispose();
                    counters = Discover();
                    foreach (var c in counters) { try { c.pc.NextValue(); } catch { } }
                    lastDiscover = DateTime.UtcNow;
                    try { await Task.Delay(1000, ct); } catch { break; }
                }
                var batch = new List<Sample>();
                foreach (var (pc, key) in counters)
                {
                    try { batch.Add(new Sample(tick, key, Math.Round(pc.NextValue(), 3))); } catch { }
                }
                lock (_lock) _samples.AddRange(batch);
                Tick?.Invoke(batch);
                tick++;
                try { await Task.Delay(1000, ct); } catch { break; }
            }
            foreach (var c in counters) c.pc.Dispose();
        }, ct);
    }

    static List<(PerformanceCounter, string)> Discover()
    {
        var list = new List<(PerformanceCounter, string)>();
        foreach (var (cat, ctr, filter) in Wanted)
        {
            try
            {
                if (!PerformanceCounterCategory.Exists(cat)) continue;
                var pcc = new PerformanceCounterCategory(cat);
                var instances = pcc.CategoryType == PerformanceCounterCategoryType.SingleInstance ? new[] { "" } : pcc.GetInstanceNames();
                IEnumerable<string> chosen = instances.Where(filter);
                // RemoteFX categories have one instance per RDP session (incl. disconnected/other users).
                // Keep only this session's instance, otherwise a stale session's 0 fps / 66 ms pollutes the stats.
                foreach (var i in chosen)
                    list.Add((new PerformanceCounter(cat, ctr, i, readOnly: true), Key(cat, ctr, i)));
            }
            catch { /* category missing outside RDP or without GPU */ }
        }
        return list;
    }

    public async Task<Dictionary<string, CounterStats>> StopAsync()
    {
        _cts?.Cancel();
        if (_loop is not null) { try { await _loop; } catch { } }
        lock (_lock) return Stats.SummariseSamples(RdpSessionInstance.SelectActive(_samples, System.Diagnostics.Process.GetCurrentProcess().SessionId));
    }

    public IReadOnlyList<Sample> Raw { get { lock (_lock) return _samples.ToList(); } }
    public void Dispose() => _cts?.Cancel();
}
