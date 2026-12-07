using System.Runtime.Versioning;

namespace Tether.GpuBaseline.Core;

public sealed class RunOptions
{
    public RunMode Mode { get; set; } = RunMode.Standard;
    public string Label { get; set; } = Environment.MachineName;
    public string DataDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TetherGpuBaseline");
    public string? BlenderVersion { get; set; }
    public bool Offline { get; set; }
    public string? SpecViewperfPath { get; set; }
    /// <summary>Shows on-screen motion (colours, patterns, scrolling text) for the given scene and duration. Supplied by the GUI; null in CLI.</summary>
    public Func<string, TimeSpan, CancellationToken, Task>? DisplayLoad { get; set; }
    public string? ExpectedVideoProfile { get; set; }
    public string ToolsDir => Path.Combine(DataDir, "tools");
    public string RunsDir => Path.Combine(DataDir, "runs");
}

public sealed record RunProgress(string Step, string Detail, double Fraction);

/// <summary>Orchestrates a baseline run. Read-only apart from the tool cache and a temp DiskSpd file.</summary>
[SupportedOSPlatform("windows")]
public sealed class BaselineRunner
{
    public event Action<RunProgress>? Progress;
    public event Action<string>? Log;
    public event Action<IReadOnlyList<Sample>>? Telemetry;
    public event Action<Finding>? FindingAdded;

    readonly RunOptions _o;
    readonly BaselineResult _r = new();
    string _runDir = "";
    public BaselineRunner(RunOptions o) { _o = o; }

    public static readonly string[] DisplayScenes = { "colour-sweep", "motion", "text-scroll" };

    public static string[] Steps(RunMode m) => m switch
    {
        RunMode.Quick => new[] { "Readiness checks", "Idle telemetry", "Display load", "Storage: DiskSpd", "Report" },
        _ => new[] { "Readiness checks", "Idle telemetry", "Display load", "Storage: DiskSpd", "Render: Blender GPU", "Render: Blender CPU", "Report" },
    };

    void Step(int i, string detail = "")
    {
        var steps = Steps(_o.Mode);
        Progress?.Invoke(new RunProgress(steps[Math.Min(i, steps.Length - 1)], detail, (double)i / steps.Length));
    }

    void Add(Finding f) { _r.Findings.Add(f); FindingAdded?.Invoke(f); }

    public async Task<(BaselineResult result, string runDir)> RunAsync(CancellationToken ct)
    {
        _r.Label = _o.Label; _r.Profile = _o.Mode.ToString(); _r.StartedUtc = DateTimeOffset.UtcNow;
        var asm = typeof(BaselineRunner).Assembly;
        _r.ToolVersion = (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(asm)?.InformationalVersion ?? asm.GetName().Version?.ToString())?.Split('+')[0];
        _runDir = Path.Combine(_o.RunsDir, $"run-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(_runDir);

        Step(0, "Inventory and RDP policy");
        _r.Inventory = await WindowsProbes.InventoryAsync(ct);
        _r.RdpConfig = WindowsProbes.RdpConfig();
        var (cw, ctext) = WindowsProbes.LatestCodecEvent();
        _r.Inventory.CodecProfile = VideoConfig.ParseCodecProfile(ctext);
        _r.Inventory.CodecEventTime = cw is null ? null : new DateTimeOffset(cw.Value);
        Add(new Finding(Status.INFO, "Platform", $"{_r.Inventory.Platform}, size {_r.Inventory.AzureVmSize ?? "n/a"}, region {_r.Inventory.AzureRegion ?? "n/a"}, {_r.Inventory.LogicalCpus} vCPU / {_r.Inventory.RamGB} GB"));

        int idle = _o.Mode == RunMode.Quick ? 30 : 60;
        Step(1, $"{idle} s: leave the session idle");
        _r.Telemetry["idle"] = await SampleWhile("idle", () => Task.Delay(TimeSpan.FromSeconds(idle), ct));

        if (_o.DisplayLoad is { } show)
        {
            int secs = _o.Mode == RunMode.Full ? 30 : 15;
            foreach (var scene in DisplayScenes)
            {
                Step(2, $"{scene}: {secs} s on screen. Don't touch the session");
                await SampleWhile($"display-{scene}", () => show(scene, TimeSpan.FromSeconds(secs), ct));
            }
        }
        else Add(new Finding(Status.SKIP, "Display load", "On-screen display test only runs from the GUI (CLI has no window)."));

        Step(3, "DiskSpd");
        try { _r.Benchmarks.Storage = await StorageAsync(ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Add(new Finding(Status.ERROR, "Storage", $"DiskSpd failed: {ex.Message}")); }

        if (_o.Mode != RunMode.Quick)
        {
            try { await BlenderAsync(ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Add(new Finding(Status.ERROR, "Render", $"Blender benchmark failed: {ex.Message}")); }
        }

        Step(Steps(_o.Mode).Length - 1, "Evaluating findings");
        foreach (var f in Rules.Evaluate(new Observations { Inventory = _r.Inventory, RdpConfig = _r.RdpConfig, Telemetry = _r.Telemetry, Benchmarks = _r.Benchmarks, ExpectedVideoProfile = _o.ExpectedVideoProfile })) Add(f);
        _r.FinishedUtc = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(Path.Combine(_runDir, "baseline.json"), ResultJson.Serialize(_r), ct);
        await File.WriteAllTextAsync(Path.Combine(_runDir, "report.html"), HtmlReport.Render(_r), ct);
        Progress?.Invoke(new RunProgress("Done", _runDir, 1));
        return (_r, _runDir);
    }

    async Task<Dictionary<string, CounterStats>> SampleWhile(string phase, Func<Task> work)
    {
        using var s = new TelemetrySampler();
        s.Tick += b => Telemetry?.Invoke(b);
        s.Start();
        try { await work(); }
        finally
        {
            var stats = await s.StopAsync();
            await File.WriteAllLinesAsync(Path.Combine(_runDir, $"telemetry-{phase}.csv"),
                s.Raw.Select(x => $"{x.Tick},\"{x.Counter}\",{x.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
            _r.Telemetry[phase] = stats;
        }
        return _r.Telemetry[phase];
    }

    async Task<Dictionary<string, StorageResult>> StorageAsync(CancellationToken ct)
    {
        var exe = await Tools.EnsureAsync(Tools.DiskSpd, _o.ToolsDir, _o.Offline, new Progress<string>(m => Log?.Invoke(m)), ct);
        int dur = _o.Mode == RunMode.Full ? 60 : 20;
        string file = Path.Combine(Path.GetTempPath(), "tether-gpubaseline-diskspd.dat");
        var tests = new (string name, string args)[]
        {
            ("Random 4K 70/30 R/W", $"-c2G -d{dur} -W5 -b4K -r -w30 -t4 -o8 -Sh -L -Rxml"),
            ("Sequential 1M read", $"-c2G -d{dur} -W5 -b1M -si -w0 -t1 -o8 -Sh -L -Rxml"),
        };
        var res = new Dictionary<string, StorageResult>();
        try
        {
            foreach (var (name, args) in tests)
            {
                Log?.Invoke($"DiskSpd: {name}");
                var p = await Proc.RunAsync(exe, args.Split(' ').Append(file), ct);
                await File.WriteAllTextAsync(Path.Combine(_runDir, $"diskspd-{new string(name.Where(char.IsLetterOrDigit).ToArray())}.xml"), p.StdOut, ct);
                if (p.ExitCode != 0) throw new InvalidOperationException($"diskspd exit {p.ExitCode}: {p.StdErr.Trim()}");
                var s = DiskSpdParser.Parse(p.StdOut);
                res[name] = s;
                Add(new Finding(Status.INFO, "Storage", $"{name}: {s.Iops:N0} IOPS, {s.MBps} MB/s, avg {s.AvgLatencyMs} ms"));
            }
        }
        finally { try { File.Delete(file); } catch { } }
        return res;
    }

    async Task BlenderAsync(CancellationToken ct)
    {
        int gpuStep = 4;
        Step(gpuStep, "Preparing Blender (first run downloads ~450 MB)");
        var bl = await Tools.EnsureAsync(Tools.BlenderLauncher, _o.ToolsDir, _o.Offline, new Progress<string>(m => Log?.Invoke(m)), ct);
        string ver = _o.BlenderVersion ?? "";
        if (ver == "")
        {
            var list = await Proc.RunAsync(bl, new[] { "blender", "list" }, ct);
            var listed = list.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', ' ')[0].Trim()).Where(v => v.Length > 0).ToList();
            if (listed.Count == 0) throw new InvalidOperationException("Launcher listed no Blender versions: " + list.StdErr.Trim());
            var nv = _r.Inventory.Gpus.Where(g => g.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)).Select(g => BlenderParser.NvidiaDriverFromWindows(g.Driver)).FirstOrDefault();
            ver = BlenderParser.PickBlenderVersion(listed, nv);
            if (nv is < 580 && ver != listed.OrderByDescending(Version.Parse).First())
                Add(new Finding(Status.INFO, "Render", $"NVIDIA driver {nv:0.00} is below 580, which Blender 5.3+ needs for GPU (CUDA 13). Using Blender {ver} so the GPU can render."));
        }
        _r.Benchmarks.BlenderVersion = ver;
        string[] scenes = _o.Mode == RunMode.Full ? new[] { "monster", "junkshop", "classroom" } : new[] { "monster" };
        Log?.Invoke($"Blender {ver}: downloading engine and scenes");
        Check(await Proc.RunAsync(bl, new[] { "blender", "download", ver }, ct), "blender download");
        Check(await Proc.RunAsync(bl, new[] { "scenes", "download", "--blender-version", ver }.Concat(scenes), ct), "scenes download");
        var devs = await Proc.RunAsync(bl, new[] { "devices", "--blender-version", ver }, ct);
        string? gpuType = BlenderParser.PickGpuDeviceType(devs.StdOut);
        var runs = new List<(string dev, int step)>();
        if (gpuType is not null) runs.Add((gpuType, gpuStep));
        else Add(new Finding(Status.WARN, "Render", "Blender found no GPU compute device (OPTIX/CUDA/HIP); GPU render score skipped. Check the full GRID/compute driver is installed.", RuleId: "GPU-006"));
        runs.Add(("CPU", gpuStep + 1));

        _r.Benchmarks.Blender = new();
        foreach (var (dev, step) in runs)
        {
            Step(step, $"{dev}: {string.Join(", ", scenes)}");
            using var smiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var smi = NvidiaSmiWatch.RunAsync(Path.Combine(_runDir, $"nvidia-smi-{dev}.csv"), smiCts.Token);
            double total = 0; int ok = 0;
            var log = new System.Text.StringBuilder(devs.StdOut);
            await SampleWhile($"blender-{dev}", async () =>
            {
                // one scene per launcher call: a failing scene must not discard the others
                foreach (var scene in scenes)
                {
                    Log?.Invoke($"Blender {dev}: {scene}");
                    var p = await Proc.RunAsync(bl, new[] { "-v", "3", "benchmark", "--blender-version", ver, "--device-type", dev, "--json", scene }, ct);
                    log.AppendLine($"===== {scene} =====").AppendLine(p.StdOut).AppendLine("--- stderr ---").AppendLine(p.StdErr);
                    string all = p.StdOut + "\n" + p.StdErr;
                    if (all.Contains("CUDA driver version 580 or above is required"))
                        Add(new Finding(Status.WARN, "Render", $"Blender {ver} needs NVIDIA driver 580+ for GPU rendering and fell back to CPU. Update the GPU driver, or rerun with an older Blender (--blender-version 5.2.0).", RuleId: "GPU-007"));
                    try
                    {
                        foreach (var (sc, rr) in BlenderParser.Parse(p.StdOut))
                        {
                            _r.Benchmarks.Blender[$"{dev}/{sc}"] = rr; total += rr.SamplesPerMinute; ok++;
                            Add(new Finding(Status.INFO, "Render", $"Blender {dev} {sc}: {rr.SamplesPerMinute} samples/min"));
                        }
                    }
                    catch (FormatException)
                    {
                        var why = BlenderParser.FailureReason(all);
                        Add(new Finding(dev == "CPU" ? Status.ERROR : Status.WARN, "Render", $"Blender {dev} {scene} failed: {why.Message}", why.Fix, RuleId: "GPU-009"));
                    }
                }
            });
            smiCts.Cancel(); var smiSummary = await smi;
            if (smiSummary is not null) Add(new Finding(Status.INFO, "Render", $"nvidia-smi during {dev} render: {smiSummary}"));
            await File.WriteAllTextAsync(Path.Combine(_runDir, $"blender-{dev}.log"), log.ToString(), ct);
            foreach (var line in BlenderParser.DeviceLines(log.ToString()).Where(l => !l.Contains("ERROR")).Take(8))
                Add(new Finding(Status.INFO, "Render", $"Cycles ({dev}): {line}"));
            // totals only from scenes that ran on both devices, so GPU vs CPU stays comparable
            if (ok > 0) _r.Benchmarks.Blender[$"{dev}/total"] = new RenderResult { SamplesPerMinute = Math.Round(total, 2) };
        }
        NormaliseTotals();
    }

    /// <summary>Recompute totals over scenes completed by every device, so a failed GPU scene doesn't skew GPU-vs-CPU.</summary>
    void NormaliseTotals()
    {
        var b = _r.Benchmarks.Blender!;
        var devsDone = b.Keys.Where(k => !k.EndsWith("/total")).Select(k => k.Split('/')[0]).Distinct().ToList();
        var common = b.Keys.Where(k => !k.EndsWith("/total")).GroupBy(k => k.Split('/')[1]).Where(g => g.Count() == devsDone.Count).Select(g => g.Key).ToHashSet();
        foreach (var d in devsDone)
        {
            var sum = b.Where(k => k.Key.StartsWith(d + "/") && common.Contains(k.Key.Split('/')[1])).Sum(k => k.Value.SamplesPerMinute);
            if (common.Count > 0) b[$"{d}/total"] = new RenderResult { SamplesPerMinute = Math.Round(sum, 2), Device = $"scenes: {string.Join(", ", common.OrderBy(x => x))}" };
            else b.Remove($"{d}/total");
        }
    }

    static void Check(Proc.Result r, string what) { if (r.ExitCode != 0) throw new InvalidOperationException($"{what} failed (exit {r.ExitCode}): {r.StdErr.Trim()}"); }
}


/// <summary>Samples nvidia-smi GPU utilisation every second while a render runs (CUDA/OptiX shows here even when WDDM engine counters don't).</summary>
[SupportedOSPlatform("windows")]
public static class NvidiaSmi
{
    /// vGPU guests sometimes report memory.used as a garbage sentinel (~1.76e13, i.e. 2^44+n). Reject anything over 1 TiB.
    public static bool TryMemMiB(string raw, out double mib) =>
        double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out mib) && mib >= 0 && mib < 1_048_576;
}

static class NvidiaSmiWatch
{
    public static async Task<string?> RunAsync(string csvPath, CancellationToken ct)
    {
        var exe = new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe"), Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe") }.FirstOrDefault(File.Exists);
        if (exe is null) return null;
        var util = new List<double>(); var mem = new List<double>(); var lines = new List<string> { "time,util_gpu_pct,mem_used_mib,compute_apps" };
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var q = await Proc.RunAsync(exe, new[] { "--query-gpu=utilization.gpu,memory.used", "--format=csv,noheader,nounits" }, CancellationToken.None);
                var apps = await Proc.RunAsync(exe, new[] { "--query-compute-apps=process_name,used_memory", "--format=csv,noheader" }, CancellationToken.None);
                var parts = q.StdOut.Trim().Split(',');
                if (parts.Length >= 2 && double.TryParse(parts[0], out var u)) { util.Add(u); if (NvidiaSmi.TryMemMiB(parts[1], out var m)) mem.Add(m); }
                lines.Add($"{DateTime.Now:o},{q.StdOut.Trim()},\"{apps.StdOut.Trim().Replace("\r", "").Replace("\n", " | ")}\"");
                try { await Task.Delay(1000, ct); } catch { break; }
            }
        }
        catch { }
        await File.WriteAllLinesAsync(csvPath, lines);
        if (util.Count == 0) return "no samples";
        bool blenderSeen = lines.Skip(1).Any(l => l.Contains("blender", StringComparison.OrdinalIgnoreCase));
        return $"GPU util avg {util.Average():0.#}% max {util.Max():0}%, memory max {(mem.Count > 0 ? $"{mem.Max():0} MiB" : "n/a")}, Blender listed as GPU compute app: {(blenderSeen ? "yes" : "no")}";
    }
}
