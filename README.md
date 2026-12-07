# Tether GPU Baseline

Performance baselining for GPU-enabled **Windows 365 Cloud PCs** and **Azure Virtual Desktop** session hosts.

It runs real workloads, captures RDP and GPU counters while they run, checks the configuration against Microsoft guidance, and writes a report you can compare between machines or over time.

**➡ Sample results from all three GPU Cloud PC tiers (Standard, Super, Max): [findings/](findings/README.md)**

> Status: **alpha**. The EXE is **unsigned**, so SmartScreen will warn you. Tested on Windows 365 NV12ads/NV18ads/NV36ads A10 v5 Cloud PCs. Not yet tested: Apply/Revert of codec settings on real hardware, and AVD multi-session hosts.

## Screenshots

Report from a real run on a GPU Max Cloud PC (light theme) and a GPU Super Cloud PC (dark theme follows Windows):

![Report, GPU Max](docs/screenshots/report-max.png)
![Report, GPU Super, dark](docs/screenshots/report-super-dark.png)

## What it measures

| Area | How |
|---|---|
| GPU and CPU render | Blender Benchmark (monster, junkshop, classroom). OptiX vs CPU confirms the GPU is actually doing the work. |
| Storage | DiskSpd: random 4K 70/30 read/write and sequential 1 MiB read, including p99.99 and worst-case latency |
| Display / remoting | On-screen colour sweep, motion and text-scroll tests while sampling RemoteFX Graphics: frames per second, encode time, skipped frames, GPU video encoder load |
| Network | RDP Shortpath (UDP) vs TCP, round-trip time |
| Config | GPU policies, hardware encode, HEVC/AVC 4:4:4, the codec actually in use (RdpCoreCDV event 162), NVIDIA driver vs the latest Azure GRID driver |

Every finding has a rule ID (GPU-00x, VID-00x, DSP-001, STO-001, NET-001, …) and links to its source.

## Get it

- **App (GUI + CLI)**: download `TetherGpuBaseline.exe` from [Releases](https://github.com/Mauvlans/tether-gpu-baseline/releases). It's a self-contained single file (.NET 8, WPF + WebView2) and doesn't need admin.
  - Use it from the command line: `TetherGpuBaseline.exe --mode full --label my-cpc --compare old.json`
- **Script**: `Invoke-GpuBaseline.ps1` (Quick / Standard / Full)

Registry changes (codec profiles) are only applied after you confirm them, through an elevated helper, and can be reverted. Driver updates are offered as links to Microsoft-hosted downloads only.

For meaningful display numbers, run full screen and test one Cloud PC at a time.

## Build

```
dotnet test
dotnet publish src/Tether.GpuBaseline.App -c Release -o out/publish
```

- `src/Tether.GpuBaseline.Core`: the engine (probes, telemetry sampler, DiskSpd and Blender runners with SHA-256-pinned downloads, rules, compare, HTML/CSV/JSON reports)
- `src/Tether.GpuBaseline.App`: the WPF + WebView2 GUI and CLI
- `tests/`: xUnit tests, including fixtures from real Cloud PC runs
- `docs/SPEC.md`, `docs/mockups/`: the spec and the UI mockups

## Credits and sources

- Microsoft Learn: [GPU acceleration](https://learn.microsoft.com/azure/virtual-desktop/graphics-enable-gpu-acceleration), [RemoteFX counters](https://learn.microsoft.com/azure/virtual-desktop/remotefx-graphics-performance-counters), [RDP Shortpath](https://learn.microsoft.com/azure/virtual-desktop/rdp-shortpath), [GPU Cloud PCs](https://learn.microsoft.com/windows-365/enterprise/gpu-cloud-pc)
- [DiskSpd](https://github.com/microsoft/diskspd) (Microsoft), [Blender Open Data](https://opendata.blender.org/)
- Community work that shaped the approach: [GO-EUC](https://www.go-euc.com/), [GPUProfiler](https://github.com/JeremyMain/GPUProfiler) (Jeremy Main), [RD Analyzer](https://rdanalyzer.com), [Benjamin Tritsch, *PerfCounters for AVD and CPC*](https://drtritsch.com/2025/09/16/AVDTechFest2025-BTritsch-PerfCounters-for-AVD-and-CPC.pdf), [PresentMon](https://github.com/GameTechDev/PresentMon), [SPECviewperf](https://www.spec.org/gwpg/gpc.static/vp2020info.html)

## License

MIT. See [LICENSE](LICENSE). Not affiliated with Microsoft or NVIDIA.
