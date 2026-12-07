# Findings: GPU Windows 365 Cloud PCs (A10), December 2026

All three Windows 365 GPU Cloud PC tiers were measured with Tether GPU Baseline v0.2.8 (Full profile). The raw files are published, so you can check the numbers yourself.

Machine names and Windows user names have been replaced with `cpc-standard`, `cpc-super`, `cpc-max` and `user`. Nothing else has been changed.

| | GPU Standard | GPU Super | GPU Max |
|---|---|---|---|
| Azure size | Standard_NV12ads_A10_v5 | Standard_NV18ads_A10_v5 | Standard_NV36ads_A10_v5 |
| GPU profile | NVIDIA A10-8Q (8 GB) | NVIDIA A10-12Q (12 GB) | NVIDIA A10-24Q (24 GB) |
| vCPU / RAM | 12 / 110 GB | 18 / 220 GB | 36 / 440 GB |
| CPU | AMD EPYC 74F3 | same | same |
| OS | Windows 11 Enterprise 10.0.26200 | same | same |
| NVIDIA driver | 596.86 (vGPU 20.2, latest Azure GRID) | same | same |
| Codec in use | HEVC 4:2:0 (`Hevc420Profile`) | same | same |
| Transport / RTT | UDP, ~9–13 ms | UDP, ~67 ms ³ | UDP, ~10–14 ms |
| Run (UTC) | 2026-12-07 01:59 | 2026-12-07 02:34 | 2026-12-07 02:17 |
| Folder | [standard](runs/2026-12-07-cpc-standard-nv12ads-a10-8q) | [super](runs/2026-12-07-cpc-super-nv18ads-a10-12q) | [max](runs/2026-12-07-cpc-max-nv36ads-a10-24q) |

## Results

### Render: Blender Benchmark 5.3.0, samples/min (higher is better)

| Scene | Standard GPU | Super GPU | Max GPU | Standard CPU | Super CPU | Max CPU |
|---|---|---|---|---|---|---|
| monster | 389.7 | 566.9 | 1,306.2 | 58.0 | 77.9 | 170.1 |
| junkshop | 75.6 ¹ | 427.1 | 1,004.3 | 44.2 | 61.7 | 131.6 |
| classroom | 265.4 | 380.5 | 870.3 | 30.2 | 42.8 | 91.5 |
| **total** | 730.6 ¹ | 1,374.5 | **3,180.7** | 132.3 | 182.5 | **393.2** |
| GPU memory peak during render | ~7 of 8 GB | ~7.2 of 12 GB | ~8.7 of 24 GB | | | |

¹ The Standard junkshop result is held back by GPU memory, not GPU speed (see finding 2).

### Storage: DiskSpd 2.3.0 on a 2 GiB file, caching off, write-through

| Test | | Standard | Super | Max |
|---|---|---|---|---|
| Random 4K, 70% read / 30% write, 4 threads × 8 outstanding | IOPS | 8,568 | 10,193 | 11,819 |
| | avg latency | 3.29 ms | 2.87 ms | 2.47 ms |
| | p99 latency | 45.9 ms | 36.1 ms | 41.9 ms |
| | p99.99 latency | 553 ms | **1,100 ms** | **1,851 ms** |
| | worst I/O | 1,349 ms | 1,395 ms | **4,749 ms** |
| Sequential 1 MiB read | MB/s | 490 | 887 | 1,948 |
| | worst I/O | 48 ms | **9,596 ms** | 30 ms |

### Display: 20-second on-screen tests, run full screen (RemoteFX Graphics counters)

| Test | Standard | Super | Max |
|---|---|---|---|
| colour sweep | not measurable ² (video encoder 34%) | 35.4 fps, encode 12 ms, video encoder 33% | 30.1 fps, encode 15 ms, video encoder 41% |
| motion | not measurable ² (video encoder 39%) | 35.6 fps, encode 13 ms, video encoder 35% | 54.6 fps, encode 13 ms, video encoder 59% |
| text scroll | not measurable ² (video encoder 54%) | 57.7 fps, encode 14 ms, video encoder 57% | 58.4 fps, encode 12 ms, video encoder 63% |

² See finding 4. ³ See caveats.

## Findings

1. **Each tier step is a real jump, and Max is a much bigger jump than Super.**
   - **Super vs Standard:** about 1.45× on GPU render (monster, classroom), 1.38× on CPU render and 1.8× on sequential read.
   - **Max vs Super:** about 2.3× on GPU render, 2.15× on CPU render and 2.2× on sequential read.
   - **Max vs Standard:** about 3.3× on GPU render, 3× on CPU render and 4× on sequential read.
   - **Random 4K IOPS barely moves between tiers:** 8.6k, 10.2k and 11.8k.
2. **8 GB of GPU memory (Standard) is too little for heavy scenes when other apps are open. 12 GB (Super) is enough.**
   - **Standard:** junkshop rendered at only 75.6 samples/min, barely faster than the CPU. GPU memory peaked around 7 of 8 GB, and Edge, Discord and Copilot were already holding about 2.5 GB before the render started.
   - **Super:** the same scene ran at 427 samples/min with a ~7.2 GB peak. That is in line with its other scenes.
   - Tether rule GPU-010 flags a GPU render that runs slower than the CPU did.
3. **All three tiers showed rare storage stalls that the average latency hides.**
   - **Max:** worst random-4K I/O was 4.7 s. Earlier Max runs were similar (up to about 8 s), including runs with nothing else happening at the same time. The slow I/Os were writes: on the published run, the worst read took 68 ms.
   - **Super:** a single sequential *read* took 9.6 s. Random 4K reached 1.1 s at p99.99.
   - **Standard:** the mildest of the three, with a 1.35 s worst I/O.
   - Users would notice this as apps briefly freezing while saving or loading. The cause is not proven; our guess is behaviour on the Azure disk side.
   - Tether rule STO-001 warns above 1 s at p99.99, or above 5 s for the single worst I/O. Those are our thresholds; neither DiskSpd nor Microsoft publishes one.
4. **RemoteFX Graphics counters can freeze.**
   - On the Standard run, `Output Frames/Second` read exactly 0 and `Average Encoding Time` read exactly 66 ms for the whole run, while the GPU video encoder was clearly busy (34–54%).
   - Treat 0 fps alongside a busy video encoder as a counter problem, not a display problem. Signing in again or rebooting should clear it (not yet confirmed).
   - Tether rule DSP-001 reports this as SKIP rather than WARN.
5. **When the counters work, the A10 encodes 30–60 fps at 12–15 ms per frame, with headroom left on the video encoder.**
   - Skipped frames were negligible on both Super and Max.
   - Max's text-scroll skips (1.4 frames/s) were blamed on *client* resources, which points at the local viewing PC rather than the Cloud PC.
6. **With HEVC on, colour is 4:2:0.**
   - All three Cloud PCs negotiated `Hevc420Profile`.
   - The AVC 4:4:4 setting only applies to clients that can't use HEVC. HEVC 4:4:4 isn't available over RDP.

## What's in each run folder

| File | What it is |
|---|---|
| `baseline.json` | The full result: inventory, RDP config, findings, benchmarks and telemetry summaries. Runs say `toolVersion: 1.0.0.0`, a v0.2.8 bug fixed in v0.2.9. |
| `report.html` | The report as the tool generated it |
| `diskspd-*.xml` | Raw DiskSpd XML output, including the full latency percentile tables |
| `blender-*.log` | Raw Blender Benchmark logs |
| `telemetry-*.csv` | Performance counter samples for each phase |
| `nvidia-smi-*.csv` | nvidia-smi samples taken during the renders |

The Super folder has the files that were shared for that run: the report, telemetry, nvidia-smi and the sequential DiskSpd XML. Its random-4K and Blender figures come from `report.html`.

## Caveats

- Each result is a single run on a single Cloud PC. Cloud PCs share hosts and disks, so your numbers will vary. Run your own baseline before drawing conclusions.
- **Standard** had everyday apps open (Edge, Discord, Copilot), which affects finding 2. **Max** ran on a clean desktop.
- ³ **Super** is in a different tenant and connected over a much longer network path: RTT was about 67 ms, compared with about 10 ms for the other two. Its "idle" phase also wasn't idle: CPU averaged 30%, the video encoder 22% and about 22 fps were being sent. That affects the display and network numbers, but not render or storage.
- Display numbers depend on the client device, the monitor and the network as much as on the Cloud PC.

## Sources

- RemoteFX counters: https://learn.microsoft.com/azure/virtual-desktop/remotefx-graphics-performance-counters
- GPU acceleration and codecs: https://learn.microsoft.com/azure/virtual-desktop/graphics-enable-gpu-acceleration
- GPU Cloud PCs: https://learn.microsoft.com/windows-365/enterprise/gpu-cloud-pc
- DiskSpd: https://github.com/microsoft/diskspd
- Blender Open Data: https://opendata.blender.org/
