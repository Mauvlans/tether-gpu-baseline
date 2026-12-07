using Tether.GpuBaseline.Core;
using Xunit;

namespace Tether.GpuBaseline.Tests;

public class CoreTests
{
    static Dictionary<string, Dictionary<string, CounterStats>> Tel(string phase, params (string k, double avg, double p95)[] c) =>
        new() { [phase] = c.ToDictionary(x => x.k, x => new CounterStats { Avg = x.avg, P95 = x.p95, Max = x.p95, Samples = 10 }) };

    static Observations Good() => new()
    {
        Inventory = new Inventory { SessionName = "RDP-Tcp#3", Gpus = { new GpuInfo { Name = "NVIDIA A10-8Q", Driver = "553.62", Status = "OK" } } },
        RdpConfig = new() { ["bEnumerateHWBeforeSW"] = 1, ["AVCHardwareEncodePreferred"] = 1 },
        Telemetry = new()
        {
            ["idle"] = new() { [@"\RemoteFX Network(session)\Current UDP RTT"] = new CounterStats { Avg = 18, P95 = 20 } },
            ["blender-OPTIX"] = new()
            {
                [@"\RemoteFX Graphics(session)\Average Encoding Time"] = new CounterStats { Avg = 8, P95 = 12 },
                [@"\RemoteFX Graphics(session)\Output Frames/Second"] = new CounterStats { Avg = 28, P95 = 30 },
                [@"\GPU Engine(engtype_VideoEncode)\Utilization Percentage"] = new CounterStats { Avg = 12, P95 = 20, Max = 25 },
            },
        },
    };

    [Fact]
    public void Healthy_host_has_no_warnings_and_verdict_good()
    {
        var f = Rules.Evaluate(Good());
        Assert.DoesNotContain(f, x => x.Status is Status.WARN or Status.FAIL or Status.ERROR);
        Assert.Equal("Good", Rules.Verdict(f));
        Assert.Contains(f, x => x.RuleId == "NET-001" && x.Status == Status.PASS);
    }

    [Fact]
    public void Missing_policies_warn_and_carry_fix_and_doc_link()
    {
        var o = Good(); o.RdpConfig.Clear();
        var f = Rules.Evaluate(o);
        var w = f.Where(x => x.Status == Status.WARN).Select(x => x.RuleId).ToList();
        Assert.Contains("GPU-002", w); Assert.Contains("GPU-003", w);
        Assert.All(f.Where(x => x.Status == Status.WARN), x => { Assert.False(string.IsNullOrEmpty(x.Fix)); Assert.StartsWith("https://learn.microsoft.com/", x.DocLink); });
        Assert.Equal("Degraded", Rules.Verdict(f));
    }

    [Fact]
    public void No_gpu_fails()
    {
        var o = Good(); o.Inventory.Gpus.Clear();
        var f = Rules.Evaluate(o);
        Assert.Contains(f, x => x.RuleId == "GPU-001" && x.Status == Status.FAIL);
        Assert.Equal("Not ready", Rules.Verdict(f));
    }

    [Fact]
    public void Slow_encode_and_idle_encoder_warn_only_under_load()
    {
        var o = Good();
        o.Telemetry["blender-OPTIX"][@"\RemoteFX Graphics(session)\Average Encoding Time"] = new CounterStats { Avg = 30, P95 = 41 };
        o.Telemetry["blender-OPTIX"][@"\GPU Engine(engtype_VideoEncode)\Utilization Percentage"] = new CounterStats { Max = 0 };
        o.Telemetry["idle"][@"\RemoteFX Graphics(session)\Average Encoding Time"] = new CounterStats { Avg = 50, P95 = 90 };
        var f = Rules.Evaluate(o);
        var pro = f.Where(x => x.RuleId == "PRO-001").ToList();
        Assert.Single(pro);
        Assert.Contains("blender-OPTIX", pro[0].Message);
        Assert.Contains(f, x => x.RuleId == "GPU-004" && x.Status == Status.WARN);
    }

    [Fact]
    public void Encode_exactly_at_limit_is_not_a_warning()
    {
        var o = Good();
        o.Telemetry["blender-OPTIX"][@"\RemoteFX Graphics(session)\Average Encoding Time"] = new CounterStats { P95 = Rules.EncodeP95LimitMs };
        Assert.DoesNotContain(Rules.Evaluate(o), x => x.RuleId == "PRO-001");
    }

    [Fact]
    public void Frames_skipped_attributed_to_right_resource()
    {
        var o = Good();
        o.Telemetry["blender-OPTIX"][@"\RemoteFX Graphics(session)\Frames Skipped/Second - Insufficient Server Resources"] = new CounterStats { Avg = 6.2 };
        o.Telemetry["blender-OPTIX"][@"\RemoteFX Graphics(session)\Frames Skipped/Second - Insufficient Client Resources"] = new CounterStats { Avg = 3 };
        var f = Rules.Evaluate(o);
        Assert.Contains(f, x => x.RuleId == "PRO-002" && x.Status == Status.WARN);
        Assert.Contains(f, x => x.RuleId == "PRO-004" && x.Status == Status.INFO);
        Assert.DoesNotContain(f, x => x.RuleId == "PRO-003");
    }

    [Fact]
    public void Tcp_only_warns_and_non_rdp_session_warns()
    {
        var o = Good();
        o.Telemetry["idle"] = new() { [@"\RemoteFX Network(session)\Current TCP RTT"] = new CounterStats { Avg = 40 } };
        o.Inventory.SessionName = "Console";
        var f = Rules.Evaluate(o);
        Assert.Contains(f, x => x.RuleId == "NET-001" && x.Status == Status.WARN);
        Assert.Contains(f, x => x.RuleId == "SES-001" && x.Status == Status.WARN);
    }

    [Fact]
    public void Stats_sum_per_tick_then_percentile()
    {
        // two GPU engine instances per tick must sum (50+40=90), not average
        var s = Stats.SummariseSamples(new[]
        {
            new Sample(0, "gpu", 50), new Sample(0, "gpu", 40),
            new Sample(1, "gpu", 10), new Sample(1, "gpu", 10),
        });
        Assert.Equal(90, s["gpu"].Max);
        Assert.Equal(55, s["gpu"].Avg);
        Assert.Equal(2, s["gpu"].Samples);
        var p = Stats.Summarise(Enumerable.Range(1, 100).Select(i => (double)i));
        Assert.Equal(96, p.P95);  // nearest-rank, matches the .ps1
    }

    [Fact]
    public void Counter_keys_normalise_instances()
    {
        Assert.Equal(@"\GPU Engine(engtype_3D)\Utilization Percentage", TelemetrySamplerKey("GPU Engine", "Utilization Percentage", "pid_1234_luid_0x0_0x1_phys_0_eng_0_engtype_3D"));
        Assert.Equal(@"\RemoteFX Graphics(session#RDP-Tcp 12)\Average Encoding Time", TelemetrySamplerKey("RemoteFX Graphics", "Average Encoding Time", "RDP-Tcp 12"));
    }
#pragma warning disable CA1416
    static string TelemetrySamplerKey(string c, string n, string i) => TelemetrySampler.Key(c, n, i);
#pragma warning restore CA1416

    [Fact]
    public void DiskSpd_xml_parses()
    {
        var xml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "diskspd.xml"));
        var r = DiskSpdParser.Parse(xml);
        Assert.Equal(8000, r.Iops);      // (60000+20000)/10
        Assert.Equal(31.2, r.MBps);      // 31.25 MiB/s, banker's rounding like [math]::Round in the .ps1
        Assert.Equal(3.9, r.AvgLatencyMs);
        Assert.Equal(11.25, r.P99LatencyMs);
    }

    [Fact]
    public void DiskSpd_without_timespan_throws()
        => Assert.Throws<FormatException>(() => DiskSpdParser.Parse("<Results/>"));

    [Fact]
    public void Blender_json_parses_after_log_noise()
    {
        var raw = "Warming up monster\n" + File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "blender.json"));
        var r = BlenderParser.Parse(raw);
        Assert.Equal(1412.37, r["monster"].SamplesPerMinute);
        Assert.Equal("NVIDIA A10-8Q", r["monster"].Device);
    }

    [Fact]
    public void Blender_no_json_throws_clear_error()
        => Assert.Contains("no JSON", Assert.Throws<FormatException>(() => BlenderParser.Parse("ERROR: Did not receive Benchmark JSON Data.")).Message);

    [Fact]
    public void Blender_device_pick_prefers_optix()
    {
        Assert.Equal("OPTIX", BlenderParser.PickGpuDeviceType("NVIDIA A10-8Q\tCUDA\nNVIDIA A10-8Q\tOPTIX\nAMD EPYC\tCPU\n"));
        Assert.Null(BlenderParser.PickGpuDeviceType("QEMU Virtual CPU version 2.5+\tCPU\n"));
    }

    [Fact]
    public void Compare_is_direction_aware_with_noise_band()
    {
        Assert.Equal("improved", Comparer.Diff("x", 100, 110, true).Verdict);
        Assert.Equal("regressed", Comparer.Diff("enc", 22, 41, false).Verdict);
        Assert.Equal("noise", Comparer.Diff("x", 100, 102, true).Verdict);
        Assert.Equal("regressed", Comparer.Diff("x", 100, 90, true).Verdict);
        Assert.Equal("n/a", Comparer.Diff("x", null, 5, true).Verdict);
    }

    [Fact]
    public void Config_changes_detect_policy_and_driver()
    {
        var a = new BaselineResult { RdpConfig = { ["AVCHardwareEncodePreferred"] = 1 }, Inventory = { Gpus = { new GpuInfo { Name = "A10", Driver = "552.12" } } } };
        var b = new BaselineResult { RdpConfig = { ["AVCHardwareEncodePreferred"] = null }, Inventory = { Gpus = { new GpuInfo { Name = "A10", Driver = "553.62" } } } };
        var c = Comparer.ConfigChanges(a, b);
        Assert.Contains(c, x => x.Contains("GPU driver") && x.Contains("553.62"));
        Assert.Contains(c, x => x.Contains("AVCHardwareEncodePreferred") && x.Contains("not set"));
    }

    [Fact]
    public void Json_roundtrips_and_rejects_wrong_schema()
    {
        var r = new BaselineResult { Label = "t", Findings = { new Finding(Status.WARN, "a", "m") }, Benchmarks = { Blender = new() { ["OPTIX/total"] = new RenderResult { SamplesPerMinute = 5 } } } };
        var back = ResultJson.Deserialize(ResultJson.Serialize(r));
        Assert.Equal(Status.WARN, back.Findings[0].Status);
        Assert.Equal(5, back.Benchmarks.Blender!["OPTIX/total"].SamplesPerMinute);
        Assert.Throws<FormatException>(() => ResultJson.Deserialize("{\"schema\":\"other/9\"}"));
    }

    [Fact]
    public void Ps1_json_is_readable_by_app()
    {
        // shape written by Invoke-GpuBaseline.ps1 (ConvertTo-Json of the ordered hashtable)
        var ps1 = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "ps1-baseline.json"));
        var r = ResultJson.Deserialize(ps1);
        Assert.Equal("Standard", r.Profile);
        Assert.Equal(7940, r.Benchmarks.Storage!["Random 4K 70/30 R/W QD32"].Iops);
        Assert.Equal(412.1, r.Benchmarks.Storage!["Sequential 1M read"].MBps);
        Assert.Equal(Status.WARN, r.Findings[0].Status);
    }

    [Fact]
    public void Report_html_encodes_redacts_and_cites_sources()
    {
        var r = new BaselineResult { Label = "PC01 <script>", Inventory = { Computer = "PC01" }, Findings = { new Finding(Status.WARN, "Hardware encode", "x", "fix it", "GPU-003", DocLink: Sources.GpuAccel) } };
        var html = HtmlReport.Render(r, opt: new ReportOptions { Redact = true });
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("PC01", html);
        Assert.Contains("host-1", html);
        foreach (var s in Sources.All) Assert.Contains(s.Url, html);
        Assert.Contains("Degraded", html);
    }
}

public class RealRunTests
{
    static BaselineResult Real() => ResultJson.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "real-nv12ads-a10-full.json")));

    [Fact]
    public void Real_A10_run_flags_gpu_render_that_ran_on_cpu()
    {
        var r = Real();
        var f = Rules.Evaluate(new Observations { Inventory = r.Inventory, RdpConfig = r.RdpConfig, Telemetry = r.Telemetry, Benchmarks = r.Benchmarks });
        var g = Assert.Single(f, x => x.RuleId == "GPU-005");
        Assert.Equal(Status.WARN, g.Status);
        Assert.Contains("1.01×", g.Message);
        // policy values deserialised from JSON must evaluate, not ERROR
        Assert.DoesNotContain(f, x => x.Status == Status.ERROR);
        Assert.Contains(f, x => x.RuleId == "GPU-002" && x.Status == Status.PASS);
        Assert.Contains(f, x => x.RuleId == "GPU-003" && x.Status == Status.PASS);
    }

    [Fact]
    public void Gpu_render_much_faster_than_cpu_passes()
    {
        var b = new Benchmarks { Blender = new() { ["OPTIX/total"] = new RenderResult { SamplesPerMinute = 1500 }, ["CPU/total"] = new RenderResult { SamplesPerMinute = 60 } } };
        var f = Rules.Evaluate(new Observations { Benchmarks = b });
        Assert.Contains(f, x => x.RuleId == "GPU-005" && x.Status == Status.PASS);
    }

    [Fact]
    public void Report_has_explicit_colours_for_dark_mode()
    {
        var html = HtmlReport.Render(Real());
        Assert.Contains("prefers-color-scheme: dark", html);
        Assert.Contains("html,body{background:var(--bg);color:var(--fg)}", html);
        Assert.Contains("td,th{color:var(--fg)", html);
    }

    [Fact]
    public void Blender_parser_skips_bracketed_log_lines()
    {
        var raw = "[INFO] launcher starting\n[2026-11-22] warming up\n" + File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "blender.json"));
        Assert.Equal(1412.37, BlenderParser.Parse(raw)["monster"].SamplesPerMinute);
    }
}

public class DeviceLineTests
{
    [Fact]
    public void Device_lines_pick_cycles_messages_not_launcher_args()
    {
        var log = "2026/11/22 benchmark.go:154: arguments: [--device-type OPTIX]\nI1122 cycles | OptiX initialization failed: OPTIX_ERROR_LIBRARY_NOT_FOUND\nRendering 5/100\nI1122 Using device: AMD EPYC (CPU)\n";
        var l = BlenderParser.DeviceLines(log).ToList();
        Assert.Equal(2, l.Count);
        Assert.Contains(l, x => x.Contains("OPTIX_ERROR"));
    }
}

public class BlenderVersionTests
{
    static readonly string[] Listed = { "5.3.0", "5.2.0", "5.1.1", "5.0.0", "4.5.0" };

    [Theory]
    [InlineData("32.0.15.7424", 574.24)]
    [InlineData("32.0.15.8097", 580.97)]
    [InlineData("31.0.15.5362", 553.62)]
    public void Windows_driver_maps_to_nvidia_version(string win, double nv) => Assert.Equal(nv, BlenderParser.NvidiaDriverFromWindows(win));

    [Fact]
    public void Driver_below_580_picks_blender_5_2() => Assert.Equal("5.2.0", BlenderParser.PickBlenderVersion(Listed, 574.24));

    [Fact]
    public void Driver_580_plus_or_unknown_picks_newest()
    {
        Assert.Equal("5.3.0", BlenderParser.PickBlenderVersion(Listed, 580.97));
        Assert.Equal("5.3.0", BlenderParser.PickBlenderVersion(Listed, null));
    }

    [Fact]
    public void Report_hides_placeholder_tcp_rtt_when_udp_active()
    {
        var r = ResultJson.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "real-nv12ads-a10-full.json")));
        Assert.DoesNotContain("Current TCP RTT", HtmlReport.Render(r));
    }
}

public class DriverCatalogTests
{
    static List<DriverRelease> Cat() => DriverCatalog.ParseGrid(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "azure-nvidia-resources.json")));

    [Fact]
    public void Parses_real_azure_catalog_newest_first_microsoft_hosts_only()
    {
        var c = Cat();
        Assert.Equal(596.86, c[0].Version);
        Assert.Equal("20.2", c[0].VgpuVersion);
        Assert.All(c, r => Assert.True(DriverCatalog.IsMicrosoftHost(r.DownloadUrl)));
        Assert.Contains(c, r => r.Version == 574.24 && r.VgpuVersion == "18.8");
    }

    [Fact]
    public void Cloud_pc_574_gets_update_warning_with_cuda13_reason()
    {
        var st = DriverCatalog.Evaluate(574.24, Cat());
        Assert.True(st.UpdateAvailable);
        var f = Rules.Evaluate(new Observations { Inventory = new Inventory { SessionName = "RDP", NvidiaDriver = st } }).Single(x => x.RuleId == "GPU-008");
        Assert.Equal(Status.WARN, f.Status);
        Assert.Contains("574.24 (vGPU 18.8)", f.Message);
        Assert.Contains("596.86 (vGPU 20.2)", f.Message);
        Assert.Contains("CUDA 13", f.Message);
        Assert.Contains("go.microsoft.com", f.Fix);
    }

    [Fact]
    public void Latest_driver_passes_and_offline_skips()
    {
        var latest = Rules.Evaluate(new Observations { Inventory = new Inventory { NvidiaDriver = DriverCatalog.Evaluate(596.86, Cat()) } }).Single(x => x.RuleId == "GPU-008");
        Assert.Equal(Status.PASS, latest.Status);
        var off = Rules.Evaluate(new Observations { Inventory = new Inventory { NvidiaDriver = new DriverStatus(574.24, null, null, false) } }).Single(x => x.RuleId == "GPU-008");
        Assert.Equal(Status.SKIP, off.Status);
    }

    [Fact]
    public void Non_microsoft_links_are_rejected()
    {
        Assert.False(DriverCatalog.IsMicrosoftHost("https://evil.example/driver.exe"));
        Assert.False(DriverCatalog.IsMicrosoftHost("http://go.microsoft.com/fwlink/?linkid=1"));
        Assert.True(DriverCatalog.IsMicrosoftHost("https://go.microsoft.com/fwlink/?linkid=874181"));
    }
}

public class RealBeforeAfterTests
{
    static BaselineResult Load(string f) => ResultJson.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", f)));

    [Fact]
    public void Driver_update_before_after_on_real_cloud_pc()
    {
        var before = Load("real-nv12ads-a10-full.json");
        var after = Load("real-nv12ads-a10-after-596.json");
        var f = Rules.Evaluate(new Observations { Inventory = after.Inventory, RdpConfig = after.RdpConfig, Telemetry = after.Telemetry, Benchmarks = after.Benchmarks });
        Assert.Contains(f, x => x.RuleId == "GPU-005" && x.Status == Status.PASS);
        Assert.Contains(f, x => x.RuleId == "GPU-008" && x.Status == Status.PASS);
        var monster = Comparer.Compare(before, after).Single(d => d.Metric.StartsWith("Render OPTIX/monster"));
        Assert.Equal("improved", monster.Verdict);
        Assert.Contains(Comparer.ConfigChanges(before, after), c => c.Contains("GPU driver") && c.Contains("32.0.15.9686"));
    }
}

public class VideoConfigTests
{
    static Dictionary<string, object?> Cfg(int? hw, int? avc, int? c444, int? hevc) => new()
    { ["bEnumerateHWBeforeSW"] = hw, ["AVCHardwareEncodePreferred"] = avc, ["AVC444ModePreferred"] = c444, ["HEVCHardwareEncodePreferred"] = hevc };

    static Finding Vid(Observations o, string id) => Rules.Evaluate(o).Single(f => f.RuleId == id);

    [Fact]
    public void Current_config_matches_avc444_profile()
    {
        var real = ResultJson.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "real-nv12ads-a10-after-596.json")));
        Assert.Equal("avc444", VideoConfig.Match(real.RdpConfig)?.Id);
        var f = Vid(new Observations { RdpConfig = real.RdpConfig }, "VID-001");
        Assert.Equal(Status.PASS, f.Status);
    }

    [Fact]
    public void Expected_hevc_lists_exact_differences()
    {
        var f = Vid(new Observations { RdpConfig = Cfg(1, 1, 1, null), ExpectedVideoProfile = "hevc" }, "VID-001");
        Assert.Equal(Status.WARN, f.Status);
        Assert.Contains("HEVCHardwareEncodePreferred is not set, expected 1", f.Message);
        Assert.Contains("AVC444ModePreferred is 1, expected 0", f.Message);
        Assert.Contains("Apply", f.Fix);
    }

    [Fact]
    public void Reference_config_comparison()
    {
        var refCfg = Cfg(1, 1, 0, 1);
        Assert.Equal(Status.PASS, Vid(new Observations { RdpConfig = Cfg(1, 1, 0, 1), ReferenceRdpConfig = refCfg }, "VID-001").Status);
        var bad = Vid(new Observations { RdpConfig = Cfg(1, null, 0, 1), ReferenceRdpConfig = refCfg }, "VID-001");
        Assert.Equal(Status.WARN, bad.Status);
        Assert.Contains("AVCHardwareEncodePreferred is not set, reference 1", bad.Message);
    }

    [Fact]
    public void Hevc_plus_444_explains_fallback_and_old_driver_warns()
    {
        var o = new Observations { RdpConfig = Cfg(1, 1, 1, 1), Inventory = new Inventory { NvidiaDriver = new DriverStatus(529.19, null, null, false) } };
        Assert.Contains("4:2:0", Vid(o, "VID-002").Message);
        Assert.Equal(Status.WARN, Vid(o, "VID-003").Status);
        Assert.DoesNotContain(Rules.Evaluate(new Observations { RdpConfig = Cfg(1, 1, 1, 0) }), f => f.RuleId is "VID-002" or "VID-003");
    }

    [Fact]
    public void Codec_in_use_detects_hevc_fallback()
    {
        Assert.Equal("Avc444FullScreenProfile", VideoConfig.ParseCodecProfile("Profile: Avc444FullScreenProfile, encoder: hardware"));
        var o = new Observations { RdpConfig = Cfg(1, 1, 0, 1), Inventory = new Inventory { CodecProfile = "Avc420FullScreenProfile" } };
        Assert.Equal(Status.WARN, Vid(o, "VID-004").Status);
        var ok = new Observations { RdpConfig = Cfg(1, 1, 0, 1), Inventory = new Inventory { CodecProfile = "HevcProfile" } };
        Assert.Equal(Status.PASS, Vid(ok, "VID-004").Status);
    }

    [Fact]
    public void Profiles_are_internally_consistent()
    {
        Assert.All(VideoConfig.Profiles, p => Assert.Equal(VideoConfig.Settings.Select(s => s.ValueName).OrderBy(x => x), p.Values.Keys.OrderBy(x => x)));
        Assert.Equal(1, VideoConfig.Profile("hevc")!.Values["HEVCHardwareEncodePreferred"]);
        Assert.Equal(0, VideoConfig.Profile("avc444")!.Values["HEVCHardwareEncodePreferred"]); // 4:4:4 only applies without HEVC
    }

    [Fact]
    public void Display_load_rule_pass_warn()
    {
        var tel = new Dictionary<string, Dictionary<string, CounterStats>>
        {
            ["display-motion"] = new() { [@"\RemoteFX Graphics(session)\Output Frames/Second"] = new CounterStats { Avg = 29.5, P95 = 30 } },
            ["display-text-scroll"] = new() { [@"\RemoteFX Graphics(session)\Output Frames/Second"] = new CounterStats { Avg = 12, P95 = 18 } },
        };
        var f = Rules.Evaluate(new Observations { Telemetry = tel }).Where(x => x.RuleId == "DSP-001").ToList();
        Assert.Contains(f, x => x.Status == Status.PASS && x.Message.StartsWith("motion"));
        Assert.Contains(f, x => x.Status == Status.WARN && x.Message.StartsWith("text-scroll"));
    }

    [Fact]
    public void Display_zero_fps_with_busy_encoder_is_counter_skip_not_warn()
    {
        CounterStats z = new() { Avg = 0, P95 = 0, Max = 0 };
        var tel = new Dictionary<string, Dictionary<string, CounterStats>>
        {
            ["display-motion"] = new() { [@"\RemoteFX Graphics(session)\Output Frames/Second"] = z, [@"\GPU Engine(engtype_VideoEncode)\Utilization Percentage"] = new CounterStats { Avg = 31.05, Max = 33 } },
            ["display-text-scroll"] = new() { [@"\RemoteFX Graphics(session)\Output Frames/Second"] = z, [@"\GPU Engine(engtype_VideoEncode)\Utilization Percentage"] = new CounterStats { Avg = 0.5, Max = 1 } },
        };
        var f = Rules.Evaluate(new Observations { Telemetry = tel }).Where(x => x.RuleId == "DSP-001").ToList();
        Assert.Contains(f, x => x.Status == Status.SKIP && x.Message.StartsWith("motion"));
        Assert.Contains(f, x => x.Status == Status.WARN && x.Message.StartsWith("text-scroll"));
    }
}

public class Dec6RunTests
{
    [Fact]
    public void Cuda_999_on_real_log_is_explained_with_memory_context()
    {
        var log = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "real-blender-optix-junkshop-cuda999.log"));
        var (msg, fix) = BlenderParser.FailureReason(log);
        Assert.Contains("code 999", msg);
        Assert.Contains("Only 555.00M of 1.36G of GPU memory was free", msg);
        Assert.Contains("vGPU", fix);
    }

    [Fact]
    public void Encode_time_ignored_when_not_streaming()
    {
        var tel = new Dictionary<string, Dictionary<string, CounterStats>>
        {
            ["blender-OPTIX"] = new()
            {
                [@"\RemoteFX Graphics(session)\Average Encoding Time"] = new CounterStats { P95 = 89 },
                [@"\RemoteFX Graphics(session)\Output Frames/Second"] = new CounterStats { Avg = 0.52 },
            },
            ["display-motion"] = new()
            {
                [@"\RemoteFX Graphics(session)\Average Encoding Time"] = new CounterStats { P95 = 40 },
                [@"\RemoteFX Graphics(session)\Output Frames/Second"] = new CounterStats { Avg = 38 },
            },
        };
        var f = Rules.Evaluate(new Observations { Telemetry = tel }).Where(x => x.RuleId == "PRO-001").ToList();
        Assert.Single(f);
        Assert.Contains("display-motion", f[0].Message);
    }

    [Fact]
    public void All_four_enabled_matches_microsoft_default_profile()
    {
        var cfg = new Dictionary<string, object?> { ["bEnumerateHWBeforeSW"] = 1, ["AVCHardwareEncodePreferred"] = 1, ["AVC444ModePreferred"] = 1, ["HEVCHardwareEncodePreferred"] = 1 };
        Assert.Equal("hevc-avc444", VideoConfig.Match(cfg)?.Id);
    }
}

public class Dec6ReevaluateTests
{
    [Fact]
    public void Dec6_run_reevaluated_with_current_rules()
    {
        var r = ResultJson.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "real-dec6-full.json")));
        var f = Rules.Evaluate(new Observations { Inventory = r.Inventory, RdpConfig = r.RdpConfig, Telemetry = r.Telemetry, Benchmarks = r.Benchmarks });
        Assert.DoesNotContain(f, x => x.RuleId == "PRO-001");                       // render phase isn't streaming
        Assert.Contains(f, x => x.RuleId == "VID-001" && x.Status == Status.PASS && x.Message.Contains("HEVC + H.264 4:4:4"));
        Assert.Equal(3, f.Count(x => x.RuleId == "DSP-001" && x.Status == Status.PASS));
        Assert.Equal("Good", Rules.Verdict(f));
    }
}
