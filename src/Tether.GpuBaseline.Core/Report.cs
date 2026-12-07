using System.Net;
using System.Text;

namespace Tether.GpuBaseline.Core;

public sealed class ReportOptions
{
    public bool IncludeComparison { get; set; } = true;
    public bool IncludeTelemetry { get; set; } = true;
    public bool IncludeMethodology { get; set; } = true;
    public bool Redact { get; set; }
}

/// <summary>
/// Single self-contained HTML report. The app's Results/Export views render this same output in WebView2,
/// so in-app review and the exported file can't drift.
/// </summary>
public static class HtmlReport
{
    static string E(object? s) => WebUtility.HtmlEncode(s?.ToString() ?? "");

    public static string Render(BaselineResult r, BaselineResult? baseline = null, ReportOptions? opt = null)
    {
        opt ??= new ReportOptions();
        var inv = r.Inventory;
        string host = opt.Redact ? "host-1" : inv.Computer;
        string label = opt.Redact ? r.Label.Replace(inv.Computer, "host-1", StringComparison.OrdinalIgnoreCase) : r.Label;
        var sb = new StringBuilder();
        sb.Append($$"""
<!doctype html><html><head><meta charset="utf-8"><meta name="color-scheme" content="light dark"><title>Tether GPU Baseline - {{E(label)}}</title><style>
:root{--bg:#ffffff;--fg:#1f1f1f;--mut:#5f5f5f;--line:#dddddd;--th:#f3f3f3;--card:#ffffff;--link:#0067b8;--good:#2e7d32;--bad:#c62828}
@media (prefers-color-scheme: dark){:root{--bg:#1c1c1f;--fg:#ececf1;--mut:#a0a0ab;--line:#3a3a42;--th:#2a2a30;--card:#26262b;--link:#4cc2ff;--good:#3fb950;--bad:#f85149} }
html,body{background:var(--bg);color:var(--fg)}
body{font-family:"Segoe UI",Arial,sans-serif;margin:28px;max-width:1100px}h1{margin:0}h2{margin-top:26px;font-size:16px}
.sub{color:var(--mut);margin:4px 0 16px}table{border-collapse:collapse;width:100%;margin:8px 0}td,th{color:var(--fg);border-bottom:1px solid var(--line);padding:6px 8px;text-align:left;font-size:13px;vertical-align:top}th{color:var(--mut);background:var(--th)}
.tag{display:inline-block;min-width:46px;text-align:center;font-size:11px;font-weight:700;border-radius:4px;padding:2px 6px}
.PASS{background:#2e7d32;color:#fff}.WARN{background:#f9a825;color:#000}.FAIL{background:#c62828;color:#fff}.ERROR{background:#8e24aa;color:#fff}.INFO{background:#0277bd;color:#fff}.SKIP{background:#999;color:#fff}
.cards{display:flex;gap:12px}.card{flex:1;background:var(--card);border:1px solid var(--line);border-radius:8px;padding:12px}.k{font-size:11px;color:var(--mut);text-transform:uppercase}.v{font-size:20px;font-weight:600}
.improved{color:var(--good);font-weight:600}.regressed{color:var(--bad);font-weight:600}.noise,.na{color:var(--mut)}.fix{color:var(--mut);font-size:12px}a{color:var(--link)}
@media print{:root{--bg:#fff;--fg:#1f1f1f;--mut:#5f5f5f;--line:#ddd;--th:#f3f3f3;--card:#fff;--link:#0067b8} }
</style></head><body>
<h1>Tether GPU Baseline</h1><div class="sub"><b>{{E(label)}}</b> · {{E(r.Profile)}} · {{r.StartedUtc:yyyy-MM-dd HH:mm}} UTC · verdict: <b>{{E(Rules.Verdict(r.Findings))}}</b></div>
""");
        // headline
        var gpuTotal = r.Benchmarks.Blender?.Where(k => k.Key.EndsWith("/total") && !k.Key.StartsWith("CPU")).Select(k => k.Value.SamplesPerMinute).FirstOrDefault();
        var cpuTotal = r.Benchmarks.Blender?.GetValueOrDefault("CPU/total")?.SamplesPerMinute;
        var rnd = r.Benchmarks.Storage?.FirstOrDefault(k => k.Key.StartsWith("Random")).Value;
        sb.Append("<div class='cards'>");
        Card(sb, "GPU render", gpuTotal is > 0 ? $"{gpuTotal:N0}" : "–", "samples/min (Blender)");
        Card(sb, "CPU render", cpuTotal is > 0 ? $"{cpuTotal:N0}" : "–", "samples/min (Blender)");
        Card(sb, "Storage 4K random", rnd is null ? "–" : $"{rnd.Iops:N0} IOPS", rnd is null ? "" : $"avg {rnd.AvgLatencyMs} ms");
        Card(sb, "Findings", $"{r.Findings.Count(f => f.Status == Status.WARN)} WARN · {r.Findings.Count(f => f.Status is Status.FAIL or Status.ERROR)} FAIL", "");
        sb.Append("</div>");

        sb.Append("<h2>System</h2><table>");
        Row(sb, "Computer", host); Row(sb, "Platform", inv.Platform); Row(sb, "Azure VM size", inv.AzureVmSize ?? "n/a"); Row(sb, "Azure region", inv.AzureRegion ?? "n/a");
        Row(sb, "OS", inv.Os); Row(sb, "CPU", $"{inv.Cpu} · {inv.LogicalCpus} logical"); Row(sb, "RAM", $"{inv.RamGB} GB");
        foreach (var g in inv.Gpus) Row(sb, "GPU", $"{g.Name} · driver {g.Driver}");
        if (inv.NvidiaSmi is not null) Row(sb, "nvidia-smi", inv.NvidiaSmi);
        sb.Append("</table>");

        sb.Append("<h2>Findings</h2><table><tr><th>Status</th><th>Area</th><th>Finding</th><th>Rule</th></tr>");
        foreach (var f in r.Findings.OrderBy(f => Order(f.Status)))
        {
            sb.Append($"<tr><td><span class='tag {f.Status}'>{f.Status}</span></td><td>{E(f.Area)}</td><td>{E(f.Message)}");
            if (!string.IsNullOrEmpty(f.Fix)) sb.Append($"<div class='fix'>Fix: {E(f.Fix)}{(f.DocLink is null ? "" : $" · <a href='{E(f.DocLink)}'>Learn</a>")}</div>");
            sb.Append($"</td><td>{E(f.RuleId)}</td></tr>");
        }
        sb.Append("</table>");

        if (r.Benchmarks.Blender is { Count: > 0 })
        {
            sb.Append($"<h2>Render: Blender {E(r.Benchmarks.BlenderVersion)} (samples/min, higher is better)</h2><table><tr><th>Device/scene</th><th>Score</th><th>Device</th></tr>");
            foreach (var (k, v) in r.Benchmarks.Blender) sb.Append($"<tr><td>{E(k)}</td><td>{v.SamplesPerMinute:N2}</td><td>{E(v.Device)}</td></tr>");
            sb.Append("</table>");
        }
        if (r.Benchmarks.Storage is { Count: > 0 })
        {
            sb.Append("<h2>Storage: DiskSpd</h2><table><tr><th>Test</th><th>IOPS</th><th>MB/s</th><th>Avg ms</th><th>p99 ms</th><th>p99.99 ms</th><th>Max ms</th></tr>");
            foreach (var (k, v) in r.Benchmarks.Storage) sb.Append($"<tr><td>{E(k)}</td><td>{v.Iops:N0}</td><td>{v.MBps}</td><td>{v.AvgLatencyMs}</td><td>{v.P99LatencyMs}</td><td>{v.P9999LatencyMs}</td><td>{v.MaxLatencyMs}</td></tr>");
            sb.Append("</table>");
        }
        if (baseline is not null && opt.IncludeComparison)
        {
            sb.Append($"<h2>Compared with {E(baseline.Label)} ({baseline.StartedUtc:yyyy-MM-dd})</h2><table><tr><th>Metric</th><th>Baseline</th><th>Current</th><th>Change</th></tr>");
            foreach (var d in Comparer.Compare(baseline, r))
            {
                string cls = d.Verdict == "n/a" ? "na" : d.Verdict;
                string ch = d.ChangePct is null ? d.Verdict : $"{(d.ChangePct >= 0 ? "+" : "")}{d.ChangePct}% ({d.Verdict})";
                sb.Append($"<tr><td>{E(d.Metric)}</td><td>{d.Baseline}</td><td>{d.Current}</td><td class='{cls}'>{E(ch)}</td></tr>");
            }
            sb.Append("</table>");
            var changes = Comparer.ConfigChanges(baseline, r);
            if (changes.Count > 0) { sb.Append("<h2>What changed</h2><ul>"); foreach (var c in changes) sb.Append($"<li>{E(c)}</li>"); sb.Append("</ul>"); }
        }
        if (opt.IncludeTelemetry)
            foreach (var (phase, tel) in r.Telemetry)
            {
                sb.Append($"<h2>Telemetry: {E(phase)}</h2><table><tr><th>Counter</th><th>Avg</th><th>p95</th><th>Max</th><th>Samples</th></tr>");
                bool udp = tel.Any(c => c.Key.Contains("Current UDP RTT") && c.Value.Avg > 0);
                foreach (var (k, s) in tel.Where(c => !(udp && c.Key.Contains("Current TCP RTT")))) sb.Append($"<tr><td>{E(k)}</td><td>{s.Avg}</td><td>{s.P95}</td><td>{s.Max}</td><td>{s.Samples}</td></tr>");
                sb.Append("</table>");
            }
        if (opt.IncludeMethodology)
        {
            sb.Append($"<h2>Methodology</h2><p class='fix'>Render: Blender Open Data benchmark launcher, scores comparable at opendata.blender.org. Storage: Microsoft DiskSpd (4K random 70/30 read/write, 4 threads × 8 outstanding; 1 MiB sequential read). Protocol and GPU: Windows performance counters sampled every 1 s per phase; GPU Engine instances summed per sample. Thresholds: encode p95 &gt; {Rules.EncodeP95LimitMs} ms; frames skipped avg &gt; {Rules.SkippedPerSecLimit}/s; compare noise band ±{Comparer.NoiseBandPct}%.</p>");
            sb.Append("<h2>Sources &amp; credits</h2><ol>");
            foreach (var s in Sources.All) sb.Append($"<li><a href='{E(s.Url)}'>{E(s.Title)}</a> · {E(s.UsedFor)} · {E(s.Credit)}</li>");
            sb.Append("</ol>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    static int Order(Status s) => s switch { Status.FAIL => 0, Status.ERROR => 1, Status.WARN => 2, Status.INFO => 3, Status.PASS => 4, _ => 5 };
    static void Card(StringBuilder sb, string k, string v, string d) => sb.Append($"<div class='card'><div class='k'>{E(k)}</div><div class='v'>{E(v)}</div><div class='fix'>{E(d)}</div></div>");
    static void Row(StringBuilder sb, string k, string? v) => sb.Append($"<tr><th style='width:160px'>{E(k)}</th><td>{E(v)}</td></tr>");
}

public static class CsvExport
{
    /// <summary>Flat summary CSV: phase,counter,avg,p95,max,samples.</summary>
    public static string Telemetry(BaselineResult r)
    {
        var sb = new StringBuilder("phase,counter,avg,p95,max,samples\n");
        foreach (var (p, t) in r.Telemetry) foreach (var (k, s) in t)
            sb.Append($"{Q(p)},{Q(k)},{s.Avg.ToString(System.Globalization.CultureInfo.InvariantCulture)},{s.P95.ToString(System.Globalization.CultureInfo.InvariantCulture)},{s.Max.ToString(System.Globalization.CultureInfo.InvariantCulture)},{s.Samples}\n");
        return sb.ToString();
    }
    static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}
