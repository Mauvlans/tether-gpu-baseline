# Tether GPU Baseline: product spec (v0.1 draft)

A Windows app that baselines the performance of GPU-enabled Windows 365 Cloud PCs and Azure Virtual Desktop (AVD) session hosts. It uses public benchmarks and Microsoft's own protocol counters, shows results in the app, and exports a shareable report.

Mockups: `docs/mockups/app.html` (clickable, sample data) and the PNGs beside it.

## 1. Problem and users

GPU Cloud PCs are bought for CAD, GIS, media and ML work. Nobody can say whether a given PC is "good". There is no single tool that:
- confirms the GPU path is actually in use (GPU rendering, hardware encode, UDP),
- gives a comparable score for each SKU, region and driver,
- shows what the user actually experiences over RDP (encode time, frames dropped),
- and produces a report that an admin, a customer or Microsoft support can read.

| User | Need |
|---|---|
| EUC admin / architect | Choose a SKU, prove a driver or policy change helped, give evidence when escalating |
| MSP consultant | A before/after report for a customer engagement |
| Support engineer | "Is this Cloud PC configured right?" in 3 minutes |

## 2. Goals and non-goals

**Goals**
1. One EXE, no install, no sign-in. Results within 3 minutes (Quick mode).
2. Industry-standard, publicly comparable scores where they exist (Blender Open Data, SPECviewperf).
3. Protocol-aware: every benchmark is measured *together with* RDP and GPU counters.
4. Results can be reviewed in the app (filter, compare, history) and exported (HTML, PDF, JSON, CSV).
5. Every check and threshold is traced to a cited source, and the app has a Sources & credits screen.
6. Read-only: changes nothing except its own tool cache and temporary test files.

**Non-goals for v1**
- Load or scale testing of many users (that's Login Enterprise's job).
- Measuring on the client endpoint (frames on the user's screen) or glass-to-glass latency.
- Changing policies. The app suggests the fix and links to it, but never applies it.
- Uploading results to a cloud service or tenant.

## 3. Screens (see mockups)

| # | Screen | Purpose | Key elements |
|---|---|---|---|
| 1 | Overview | Session identity + readiness | Platform (W365/AVD), size, GPU + driver, transport and RTT; readiness checks with PASS/WARN/FAIL/INFO plus a fix link and a Learn link |
| 2 | Run baseline | Choose a mode, watch the run live | Quick/Standard/Full cards, label field (default: GPU + region + driver), step list, live charts: GPU 3D %, video encode %, encode time p95 against the 33 ms line, frames skipped split into server/network/client. Pause and Cancel |
| 3 | Results | Review in the app | Headline cards (GPU render, CPU render, storage, session experience verdict), findings table with filter chips, an evidence column (the counter or source behind each finding), telemetry tables for each phase |
| 4 | Compare | Two runs side by side | Each metric shows baseline vs current with % change; direction-aware colouring (for encode time, lower is better); a noise band (±3%) shown as neutral; a "what changed" config diff (driver, policy values, size) |
| 5 | History | Local runs and imports | Sortable and filterable table (platform, GPU, mode, status), import JSON from other machines to compare SKUs |
| 6 | Export | Shareable report | Format (HTML, PDF, JSON, CSV), section toggles, "Hide computer and user names" option, the preview is exactly what gets saved |
| 7 | Sources & credits | Attribution | Every source, what it's used for, who made it and its licence. Links open in the browser |

Mockup PNG: `docs/mockups/<screen>.png`. All data shown is sample data.

## 4. Benchmarks and telemetry

| Area | Tool / signal | Mode | Output | Bundled? |
|---|---|---|---|---|
| Readiness | Policy registry, WMI, nvidia-smi, services | All | PASS/WARN/FAIL/INFO | built-in |
| Protocol | RemoteFX Graphics: Input/Output FPS, Avg Encoding Time, Frames Skipped (client/network/server), Frame Quality | All, sampled every 1 s | avg / p95 / max for each phase | built-in counters |
| Transport | RemoteFX Network: TCP/UDP RTT, UDP bandwidth | All | Shortpath yes/no, RTT | built-in |
| GPU usage | GPU Engine (3D, VideoEncode, Compute), GPU Adapter Memory | All | per-phase stats | built-in |
| Storage | Microsoft DiskSpd: 4K random 70/30, 1M sequential read | Quick 20 s, Full 60 s | IOPS, MB/s, avg/p99 latency | yes (MIT) |
| Render | Blender Benchmark CLI: monster (Standard); + junkshop, classroom (Full); GPU (OptiX/CUDA/HIP) + CPU | Standard, Full | samples/min, comparable on opendata.blender.org | launcher bundled; Blender + scenes downloaded on first run (~450 MB) |
| App frame time | PresentMon: per-process FPS and frame-time percentiles | "Run an app" mode | FPS, 1% low | yes (MIT) |
| Workstation | SPECviewperf 2020 viewsets | Full, if detected | composite score per viewset | **no**: requires registration, detected only |
| Optional synthetic | Unigine Superposition, 3DMark | detect only | link out | **no** |

**"Run an app" mode (v1.1):** the user starts their own app (CAD, GIS, a video) and the tool records protocol, GPU and PresentMon telemetry for N minutes. It gives a real-workload baseline alongside the synthetic scores.

## 5. Findings rules (v1)

Every rule has an Id, a source link, a severity and the evidence counter behind it. The rules are stored as data, not code, so the catalog can be validated at load (same pattern as the AVD repo validators).

| Id | Condition | Severity | Source |
|---|---|---|---|
| GPU-001 | No hardware GPU adapter visible | FAIL | GPU acceleration doc |
| GPU-002 | `bEnumerateHWBeforeSW` ≠ 1 | WARN | GPU acceleration doc |
| GPU-003 | `AVCHardwareEncodePreferred` ≠ 1 | WARN | GPU acceleration doc |
| GPU-004 | VideoEncode utilisation 0% while output FPS > 5 | WARN | GPU acceleration doc (hardware encode) |
| PRO-001 | Avg Encoding Time p95 > 33 ms during load | WARN | RemoteFX counters doc |
| PRO-002 | Output FPS < Input FPS and Frames Skipped (server) avg > 1 | WARN | RemoteFX counters doc |
| PRO-003 | Frames Skipped (network) avg > 1 | WARN | RemoteFX counters doc |
| PRO-004 | Frames Skipped (client) avg > 1 | INFO (endpoint) | RemoteFX counters doc |
| NET-001 | UDP RTT absent, TCP only | WARN | RDP Shortpath doc |
| SES-001 | Not running in an RDP session | WARN (counters empty) | n/a |

Thresholds are versioned in the catalog and printed in the report's methodology section.

**Session experience verdict:** Good if there are 0 WARN/FAIL, Degraded if there is any WARN, Not ready if there is any FAIL.

## 6. Reports

- **In the app:** the Results, Compare and History screens all read the same `baseline.json` (schema `gpu-baseline/1`, shared with `Invoke-GpuBaseline.ps1`, so the script and the app compare against each other).
- **HTML:** a single self-contained file with summary, findings, comparison, telemetry, methodology and numbered sources.
- **PDF:** the same layout, printed by WebView2 (`PrintToPdfAsync`).
- **JSON:** the full result, for re-import and compare.
- **CSV:** raw telemetry at 1 s intervals for Power BI or Excel.
- **Redaction toggle:** replaces computer name, user name and session name with `host-1` and similar. Off by default.

## 7. Architecture

- **.NET 8, WPF + WebView2.** The native shell handles runs and counters. The Results, Compare and Export views are HTML rendered in WebView2, so the in-app view and the exported HTML are *the same template* (no drift).
- **Engine (class library):** probes (registry, WMI, counters, processes), runners (DiskSpd, Blender, PresentMon, SPECviewperf), a stats module (avg/p95/max per phase) and a findings engine (data catalog).
- **CLI built into the same EXE:** `GpuBaseline.exe --mode quick --label x --out dir --compare old.json`. Exit code 0 means no FAIL/ERROR. Usable from Intune or a scheduled task.
- **Distribution:** self-contained single-file EXE (win-x64), signed with Azure Trusted Signing, published as a GitHub Release by GitHub Actions. Tool cache in `%LOCALAPPDATA%\GpuBaseline\tools`, results in `%LOCALAPPDATA%\GpuBaseline\runs`.
- **Downloads** are pinned by version and SHA-256 hash, and the app stops (fail closed) on a hash mismatch. An `--offline` option takes a pre-staged tools folder for locked-down Cloud PCs.

## 8. Credits and sources (shown in the app and the report)

Each source is listed with what it's used for and its licence. Community contributors are credited by name.

1. Microsoft Learn: Configure GPU acceleration for AVD: https://learn.microsoft.com/azure/virtual-desktop/graphics-enable-gpu-acceleration
2. Microsoft Learn: Diagnose graphics performance (RemoteFX counters): https://learn.microsoft.com/azure/virtual-desktop/remotefx-graphics-performance-counters
3. Microsoft Learn: RDP Shortpath: https://learn.microsoft.com/azure/virtual-desktop/rdp-shortpath
4. Microsoft Learn: Windows 365 GPU Cloud PCs: https://learn.microsoft.com/windows-365/enterprise/gpu-cloud-pc
5. Microsoft Learn: NVads A10 v5 sizes: https://learn.microsoft.com/azure/virtual-machines/sizes/gpu-accelerated/nvadsa10v5-series
6. Microsoft DiskSpd (MIT): https://github.com/microsoft/diskspd · overview: https://learn.microsoft.com/azure/azure-local/manage/diskspd-overview
7. Blender Open Data benchmark (GPL): https://opendata.blender.org/
8. SPECviewperf 2020 (SPEC/GWPG): https://www.spec.org/gwpg/gpc.static/vp2020info.html
9. PresentMon (MIT, Intel GameTechDev): https://github.com/GameTechDev/PresentMon
10. Benny Tritsch: *Mastering Windows Performance Counters for AVD and Cloud PCs* (AVD TechFest 2025): https://drtritsch.com/2025/09/16/AVDTechFest2025-BTritsch-PerfCounters-for-AVD-and-CPC.pdf
11. Remote Display Analyzer (community, inspiration for the live protocol view): https://rdanalyzer.com
12. GPUProfiler, Jeremy Main (community, inspiration for vGPU telemetry): https://github.com/JeremyMain/GPUProfiler
13. GO-EUC (community EUC test methodology): https://www.go-euc.com/
14. Unigine Superposition (detect/link only): https://benchmark.unigine.com/superposition
15. 3DMark, UL (detect/link only): https://www.3dmark.com
16. Azure Trusted Signing: https://learn.microsoft.com/azure/trusted-signing/overview

All links returned HTTP 200 on 20 Nov 2026.

## 9. Milestones

| M | Deliverable | Exit criteria |
|---|---|---|
| M0 | `Invoke-GpuBaseline.ps1` validated on a real GPU Cloud PC | One Standard run produces Blender and counter data; one negative run (hardware encode off) raises GPU-003/PRO-001 |
| M1 | Engine library + CLI built into the EXE, JSON schema shared with the .ps1 | Same host: CLI and .ps1 within ±5% on all metrics |
| M2 | WPF shell: Overview, Run (live charts), Results | Mockup screens 1–3 implemented with real data |
| M3 | Compare, History, Export (HTML/PDF/JSON/CSV), Sources | Exported HTML is byte-identical to the in-app view template |
| M4 | Signing, GitHub Actions release, hash-pinned downloads, offline mode | Runs on a clean Cloud PC with no SmartScreen or Defender block |
| M5 | "Run an app" mode (PresentMon), SPECviewperf integration | Telemetry recorded while the user's own app runs |

## 10. Open decisions

1. App name: Tether GPU Baseline (decided).
2. Repo: https://github.com/Mauvlans/tether-gpu-baseline (public).
3. Signing: Azure Trusted Signing (recommended) or an existing certificate.
4. Theme: dark Fluent-style (mockup) only, or light as well.
5. Whether to offer opt-in submission of Blender scores to opendata.blender.org (`--submit`). Proposed default: off.
