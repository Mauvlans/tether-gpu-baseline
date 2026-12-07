<#
.SYNOPSIS
  GPU Cloud PC / AVD session host performance baseline (Windows 365 GPU, AVD NV/NC-series).

.DESCRIPTION
  One script, three profiles. Captures an inventory, runs industry-standard benchmarks,
  samples RDP/GPU telemetry while they run, and writes an HTML report + JSON you can
  compare across SKUs, regions, drivers or before/after a change.

  Standards used:
    - Blender Benchmark (Blender Open Data) : GPU + CPU render score (samples/min), publicly comparable
    - Microsoft DiskSpd                     : storage IOPS / throughput / latency
    - Windows perf counters                 : RemoteFX Graphics (encode time, frames skipped), RemoteFX Network (RTT, bandwidth), GPU Engine utilisation
    - SPECviewperf 2020 (optional)          : workstation 3D viewsets — supply -SpecViewperfPath (licence/registration required, not auto-downloaded)

  Nothing is changed on the host other than downloading tools into the work folder and a temporary DiskSpd test file (deleted afterwards).

.PARAMETER Mode
  Quick    ~3 min  : inventory, RDP/GPU config, 60s idle telemetry, short DiskSpd
  Standard ~10 min : Quick + Blender GPU (monster) + CPU (monster) with telemetry
  Full     ~30 min : Standard + all 3 Blender scenes on GPU and CPU, longer DiskSpd, SPECviewperf if supplied

.PARAMETER CompareTo
  Path to a previous baseline JSON. Adds a delta column to the report.

.EXAMPLE
  .\Invoke-GpuBaseline.ps1
.EXAMPLE
  .\Invoke-GpuBaseline.ps1 -Mode Full -Label "NV36ads_A10_v5 westus2" -CompareTo .\baseline-old.json
#>
[CmdletBinding()]
param(
    [ValidateSet('Quick','Standard','Full')] [string]$Mode = 'Standard',
    [string]$Label = $env:COMPUTERNAME,
    [string]$OutputPath = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'GpuBaseline'),
    [string]$CompareTo,
    [string]$SpecViewperfPath,
    [string]$BlenderVersion,          # default: newest the launcher offers
    [switch]$Offline,                 # skip downloads; use tools already in OutputPath\tools
    [switch]$NoColor
)

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$BlenderLauncherUrl = 'https://download.blender.org/release/BlenderBenchmark2.0/launcher/benchmark-launcher-cli-3.3.0-windows.zip'
$DiskSpdUrl         = 'https://github.com/microsoft/diskspd/releases/latest/download/DiskSpd.zip'

$stamp   = Get-Date -Format 'yyyyMMdd-HHmmss'
$runDir  = Join-Path $OutputPath "run-$stamp"
$toolDir = Join-Path $OutputPath 'tools'
New-Item -ItemType Directory -Force -Path $runDir, $toolDir | Out-Null

$result = [ordered]@{
    schema = 'gpu-baseline/1'; label = $Label; profile = $Mode
    startedUtc = (Get-Date).ToUniversalTime().ToString('o')
    inventory = $null; rdpConfig = $null; findings = @(); benchmarks = [ordered]@{}; telemetry = [ordered]@{}
}

# ---------- output helpers ----------
function Write-Step([string]$m) { if ($NoColor) { Write-Host "==> $m" } else { Write-Host "==> $m" -ForegroundColor Cyan } }
function Add-Finding([string]$Status, [string]$Area, [string]$Message, [string]$Fix = '') {
    $script:result.findings += [pscustomobject]@{ status = $Status; area = $Area; message = $Message; fix = $Fix }
    $colors = @{ PASS = 'Green'; WARN = 'Yellow'; FAIL = 'Red'; INFO = 'Cyan'; SKIP = 'DarkGray'; ERROR = 'Magenta' }
    if ($NoColor) { Write-Host ("[{0}] {1}: {2}" -f $Status, $Area, $Message) }
    else { Write-Host (" {0} " -f $Status) -NoNewline -BackgroundColor $colors[$Status] -ForegroundColor Black; Write-Host (" {0}: {1}" -f $Area, $Message) -ForegroundColor $colors[$Status] }
}
function Get-Tool([string]$Name, [string]$Url, [string]$ExeFilter) {
    $dir = Join-Path $toolDir $Name
    $exe = Get-ChildItem $dir -Recurse -Filter $ExeFilter -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($exe) { return $exe.FullName }
    if ($Offline) { return $null }
    Write-Step "Downloading $Name"
    $zip = Join-Path $toolDir "$Name.zip"
    Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing
    Expand-Archive -Path $zip -DestinationPath $dir -Force
    Remove-Item $zip -Force
    $exe = Get-ChildItem $dir -Recurse -Filter $ExeFilter | Where-Object { $_.FullName -notmatch '\\(x86|arm64)\\' } | Select-Object -First 1
    if ($exe) { return $exe.FullName } else { return $null }
}

# ---------- telemetry sampler (background job) ----------
$CounterSet = @(
    '\Processor(_Total)\% Processor Time'
    '\Memory\Available MBytes'
    '\GPU Engine(*engtype_3D)\Utilization Percentage'
    '\GPU Engine(*engtype_VideoEncode)\Utilization Percentage'
    '\GPU Engine(*engtype_Compute*)\Utilization Percentage'
    '\GPU Adapter Memory(*)\Dedicated Usage'
    '\RemoteFX Graphics(*)\Output Frames/Second'
    '\RemoteFX Graphics(*)\Input Frames/Second'
    '\RemoteFX Graphics(*)\Average Encoding Time'
    '\RemoteFX Graphics(*)\Frames Skipped/Second - Insufficient Server Resources'
    '\RemoteFX Graphics(*)\Frames Skipped/Second - Insufficient Network Resources'
    '\RemoteFX Graphics(*)\Frames Skipped/Second - Insufficient Client Resources'
    '\RemoteFX Network(*)\Current TCP RTT'
    '\RemoteFX Network(*)\Current UDP RTT'
    '\RemoteFX Network(*)\Current UDP Bandwidth'
)
function Start-Telemetry([string]$Name) {
    $csv = Join-Path $runDir "telemetry-$Name.csv"
    $job = Start-Job -ArgumentList (,$CounterSet), $csv -ScriptBlock {
        param($set, $csv)
        $valid = foreach ($c in $set) { try { Get-Counter -Counter $c -MaxSamples 1 -ErrorAction Stop | Out-Null; $c } catch {} }
        while ($true) {
            try {
                $s = Get-Counter -Counter $valid -SampleInterval 1 -MaxSamples 1 -ErrorAction SilentlyContinue
                foreach ($x in $s.CounterSamples) {
                    $path = $x.Path -replace '^\\\\[^\\]+', ''
                    # collapse per-process GPU engine instances into the counter name
                    $key = $path -replace '\(pid_[^)]*engtype_([^)]+)\)', '(engtype_$1)' -replace '\(rdp-[^)]*\)', '(session)'
                    '{0},"{1}",{2}' -f (Get-Date).ToString('o'), $key, [math]::Round($x.CookedValue, 3) | Add-Content -Path $csv
                }
            } catch {}
        }
    }
    return [pscustomobject]@{ Job = $job; Csv = $csv; Name = $Name }
}
function Stop-Telemetry($t) {
    Stop-Job $t.Job -ErrorAction SilentlyContinue; Remove-Job $t.Job -Force -ErrorAction SilentlyContinue
    if (-not (Test-Path $t.Csv)) { return $null }
    $rows = Import-Csv $t.Csv -Header Time, Counter, Value
    # GPU engine counters are per-process: sum per timestamp, then summarise
    $summary = [ordered]@{}
    foreach ($g in ($rows | Group-Object Counter)) {
        $perTick = $g.Group | Group-Object Time | ForEach-Object { ($_.Group | Measure-Object Value -Sum).Sum }
        $v = @($perTick | Sort-Object)
        if ($v.Count -eq 0) { continue }
        $p95 = $v[[math]::Min($v.Count - 1, [math]::Floor($v.Count * 0.95))]
        $summary[$g.Name] = [ordered]@{ avg = [math]::Round(($v | Measure-Object -Average).Average, 2); p95 = [math]::Round($p95, 2); max = [math]::Round($v[-1], 2); samples = $v.Count }
    }
    return $summary
}

# ---------- 1. inventory ----------
Write-Step "Inventory"
$os  = Get-CimInstance Win32_OperatingSystem
$cs  = Get-CimInstance Win32_ComputerSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$gpus = @(Get-CimInstance Win32_VideoController | Where-Object { $_.Name -notmatch 'Microsoft (Basic|Remote|Hyper-V)|Indirect Display' })
$nvsmi = $null
$nvPath = @("$env:ProgramFiles\NVIDIA Corporation\NVSMI\nvidia-smi.exe", "$env:SystemRoot\System32\nvidia-smi.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($nvPath) {
    $q = & $nvPath --query-gpu=name,driver_version,memory.total,pcie.link.gen.current,pcie.link.width.current,clocks.max.graphics,power.limit,virtualization_mode --format=csv,noheader 2>$null
    if ($q) { $nvsmi = $q -join '; ' }
}
$platform = 'Unknown'
if (Get-Service -Name RDAgentBootLoader -ErrorAction SilentlyContinue) { $platform = 'AVD' }
if ((Get-Service -Name 'WindowsCloudPC*' -ErrorAction SilentlyContinue) -or (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows365')) { $platform = 'Windows 365' }
try { $imds = Invoke-RestMethod -Headers @{Metadata='true'} -Uri 'http://169.254.169.254/metadata/instance/compute?api-version=2021-02-01' -TimeoutSec 3; $vmSize = $imds.vmSize; $region = $imds.location } catch { $vmSize = $null; $region = $null }

$result.inventory = [ordered]@{
    computer = $env:COMPUTERNAME; platform = $platform; azureVmSize = $vmSize; azureRegion = $region
    os = "$($os.Caption) $($os.Version)"; cpu = $cpu.Name.Trim(); logicalCpus = $cs.NumberOfLogicalProcessors
    ramGB = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1)
    gpus = @($gpus | ForEach-Object { [ordered]@{ name = $_.Name; driver = $_.DriverVersion; driverDate = "$($_.DriverDate)"; status = $_.Status } })
    nvidiaSmi = $nvsmi
    sessionName = $env:SESSIONNAME
}
Add-Finding INFO 'Platform' ("{0}, size {1}, region {4}, {2} vCPU / {3} GB" -f $platform, $(if ($vmSize) { $vmSize } else { 'n/a (IMDS blocked)' }), $cs.NumberOfLogicalProcessors, $result.inventory.ramGB, $(if ($region) { $region } else { 'n/a' }))
if ($gpus.Count -eq 0) { Add-Finding FAIL 'GPU' 'No hardware GPU visible (only basic/remote display adapters).' 'Check SKU is GPU-enabled and the GPU driver extension/driver is installed.' }
else { foreach ($g in $gpus) { $st = 'PASS'; if ($g.Status -ne 'OK') { $st = 'WARN' }; Add-Finding $st 'GPU' ("{0} driver {1} status {2}" -f $g.Name, $g.DriverVersion, $g.Status) } }
if ($nvsmi) { Add-Finding INFO 'nvidia-smi' $nvsmi }

# ---------- 2. RDP GPU configuration ----------
Write-Step "RDP graphics configuration"
$ts = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
$p = Get-ItemProperty -Path $ts -ErrorAction SilentlyContinue
$cfg = [ordered]@{
    bEnumerateHWBeforeSW        = $p.bEnumerateHWBeforeSW
    AVC444ModePreferred         = $p.AVC444ModePreferred
    AVCHardwareEncodePreferred  = $p.AVCHardwareEncodePreferred
    fEnableRemoteFXAdvancedRemoteApp = $p.fEnableRemoteFXAdvancedRemoteApp
    MaxCompressionLevel         = $p.MaxCompressionLevel
}
$result.rdpConfig = $cfg
$learn = 'https://learn.microsoft.com/azure/virtual-desktop/graphics-enable-gpu-acceleration'
if ($cfg.bEnumerateHWBeforeSW -eq 1) { Add-Finding PASS 'RDP' 'GPU rendering enabled (Use hardware graphics adapters for all RDS sessions).' }
else { Add-Finding WARN 'RDP' 'Hardware graphics adapter policy not set - sessions may render on CPU (WARP).' "Set 'Use hardware graphics adapters for all Remote Desktop Services sessions' = Enabled. $learn" }
if ($cfg.AVCHardwareEncodePreferred -eq 1) { Add-Finding PASS 'RDP' 'GPU (hardware) AVC/H.264 encode preferred.' }
else { Add-Finding WARN 'RDP' 'Hardware H.264 encode not configured - frame encoding uses CPU.' "Enable 'Configure H.264/AVC hardware encoding'. $learn" }
if ($cfg.AVC444ModePreferred -eq 1) { Add-Finding PASS 'RDP' 'AVC/H.264 444 mode preferred.' } else { Add-Finding INFO 'RDP' 'AVC 444 not preferred (420 default; fine unless colour-accurate text/CAD work).' }
if ($env:SESSIONNAME -notmatch '^RDP') { Add-Finding WARN 'Session' "Not running in an RDP session ($env:SESSIONNAME) - RemoteFX counters will be empty. Run from the Windows App / RD client session." }

# ---------- 3. idle telemetry ----------
$idleSecs = 60; if ($Mode -eq 'Quick') { $idleSecs = 30 }
Write-Step "Idle telemetry ($idleSecs s) - leave the session idle"
$t = Start-Telemetry 'idle'; Start-Sleep -Seconds $idleSecs; $result.telemetry['idle'] = Stop-Telemetry $t

# ---------- 4. storage (DiskSpd) ----------
Write-Step "Storage - Microsoft DiskSpd"
try {
    $ds = Get-Tool 'diskspd' $DiskSpdUrl 'diskspd.exe'
    $ds = Get-ChildItem (Join-Path $toolDir 'diskspd') -Recurse -Filter diskspd.exe | Where-Object { $_.FullName -match 'amd64' } | Select-Object -First 1 -ExpandProperty FullName
    if (-not $ds) { throw 'DiskSpd not available' }
    $dur = 20; if ($Mode -eq 'Full') { $dur = 60 }
    $file = Join-Path $env:TEMP 'gpubaseline-diskspd.dat'
    $tests = [ordered]@{
        'Random 4K 70/30 R/W QD32' = "-c2G -d$dur -W5 -b4K -r -w30 -t4 -o8 -Sh -L"
        'Sequential 1M read'       = "-c2G -d$dur -W5 -b1M -si -w0 -t1 -o8 -Sh -L"
    }
    $storage = [ordered]@{}
    foreach ($k in $tests.Keys) {
        $xml = Join-Path $runDir ("diskspd-{0}.xml" -f ($k -replace '[^\w]', ''))
        $null = & $ds ($tests[$k] -split ' ') -Rxml $file | Out-File $xml -Encoding utf8
        [xml]$x = Get-Content $xml
        $secs = [double]$x.Results.TimeSpan.TestTimeSeconds
        $th  = @($x.Results.TimeSpan.Thread.Target)
        $rb  = ($th | Measure-Object ReadBytes -Sum).Sum;  $wb = ($th | Measure-Object WriteBytes -Sum).Sum
        $ri  = ($th | Measure-Object ReadCount -Sum).Sum;  $wi = ($th | Measure-Object WriteCount -Sum).Sum
        $lat = $x.Results.TimeSpan.Latency.Bucket | Where-Object { $_.Percentile -eq '99' } | Select-Object -First 1
        $storage[$k] = [ordered]@{
            iops = [math]::Round(($ri + $wi) / $secs); MBps = [math]::Round(($rb + $wb) / $secs / 1MB, 1)
            avgLatencyMs = [math]::Round([double]$x.Results.TimeSpan.Latency.AverageTotalMilliseconds, 2)
            p99LatencyMs = $(if ($lat) { [math]::Round([double]$lat.TotalMilliseconds, 2) } else { $null })
        }
        Add-Finding INFO 'Storage' ("{0}: {1} IOPS, {2} MB/s, avg {3} ms" -f $k, $storage[$k].iops, $storage[$k].MBps, $storage[$k].avgLatencyMs)
    }
    Remove-Item $file -Force -ErrorAction SilentlyContinue
    $result.benchmarks['storage'] = $storage
} catch { Add-Finding ERROR 'Storage' "DiskSpd failed: $($_.Exception.Message)" }

# ---------- 5. Blender Benchmark (GPU + CPU) ----------
if ($Mode -ne 'Quick') {
    Write-Step "Render - Blender Open Data benchmark"
    try {
        $bl = Get-Tool 'blender-benchmark' $BlenderLauncherUrl 'benchmark-launcher-cli.exe'
        if (-not $bl) { throw 'Blender benchmark launcher not available' }
        if (-not $BlenderVersion) { $BlenderVersion = (& $bl blender list 2>$null | Select-Object -First 1).Trim() -split '\s+' | Select-Object -First 1 }
        Write-Step "Blender $BlenderVersion (first run downloads ~300 MB + scenes)"
        & $bl blender download $BlenderVersion | Out-Null
        $scenes = @('monster'); if ($Mode -eq 'Full') { $scenes = @('monster','junkshop','classroom') }
        & $bl scenes download --blender-version $BlenderVersion @scenes | Out-Null

        $devTypes = (& $bl devices --blender-version $BlenderVersion 2>$null) -join "`n"
        $gpuType = $null
        foreach ($cand in 'OPTIX','CUDA','HIP','ONEAPI') { if ($devTypes -match "\b$cand\b") { $gpuType = $cand; break } }
        $runs = @(); if ($gpuType) { $runs += $gpuType } else { Add-Finding WARN 'Render' 'Blender found no GPU compute device (OPTIX/CUDA/HIP). GPU render score skipped - check driver is the full GRID/compute driver.' }
        $runs += 'CPU'
        $render = [ordered]@{}
        foreach ($dev in $runs) {
            $t = Start-Telemetry "blender-$dev"
            $json = & $bl benchmark --blender-version $BlenderVersion --device-type $dev --json @scenes 2>$null
            $result.telemetry["blender-$dev"] = Stop-Telemetry $t
            $raw = ($json -join "`n"); $i = $raw.IndexOf('[')
            if ($i -lt 0) { throw "Blender $dev run returned no JSON (rerun with launcher -v 3 to see why)" }
            $parsed = $raw.Substring($i) | ConvertFrom-Json
            $json | Out-File (Join-Path $runDir "blender-$dev.json") -Encoding utf8
            $total = 0
            foreach ($r in $parsed) {
                $spm = [math]::Round([double]$r.stats.samples_per_minute, 2); $total += $spm
                $render["$dev/$($r.scene.label)"] = [ordered]@{ samplesPerMinute = $spm; device = $r.device_info.compute_devices[0].name }
                Add-Finding INFO 'Render' ("Blender {0} {1}: {2} samples/min" -f $dev, $r.scene.label, $spm)
            }
            $render["$dev/total"] = [ordered]@{ samplesPerMinute = [math]::Round($total, 2) }
        }
        $result.benchmarks['blender'] = $render
        $result.benchmarks['blenderVersion'] = $BlenderVersion
    } catch { Add-Finding ERROR 'Render' "Blender benchmark failed: $($_.Exception.Message)" }
}

# ---------- 6. SPECviewperf (optional) ----------
if ($SpecViewperfPath) {
    Write-Step "SPECviewperf"
    $rv = Join-Path $SpecViewperfPath 'RunViewperf.exe'
    if (Test-Path $rv) {
        $t = Start-Telemetry 'specviewperf'
        Push-Location $SpecViewperfPath; & $rv -nogui | Out-Null; Pop-Location
        $result.telemetry['specviewperf'] = Stop-Telemetry $t
        $latest = Get-ChildItem (Join-Path $SpecViewperfPath 'results*') -Recurse -Filter '*.csv' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
        if ($latest) { Copy-Item $latest.FullName $runDir; Add-Finding INFO 'SPECviewperf' "Results: $($latest.Name) (copied to run folder)" }
        else { Add-Finding WARN 'SPECviewperf' 'Run finished but no results CSV found.' }
    } else { Add-Finding ERROR 'SPECviewperf' "RunViewperf.exe not found in $SpecViewperfPath" }
}

# ---------- 7. protocol findings from telemetry ----------
foreach ($phase in $result.telemetry.Keys) {
    $s = $result.telemetry[$phase]; if (-not $s) { continue }
    $enc = $s.Keys | Where-Object { $_ -match 'Average Encoding Time' } | Select-Object -First 1
    if ($enc -and $s[$enc].p95 -gt 33) { Add-Finding WARN 'Protocol' ("{0}: p95 encode time {1} ms (>33 ms caps you below 30 fps)." -f $phase, $s[$enc].p95) 'Confirm hardware encode policy; check GPU VideoEncode utilisation.' }
    $srv = $s.Keys | Where-Object { $_ -match 'Insufficient Server' } | Select-Object -First 1
    if ($srv -and $s[$srv].avg -gt 1) { Add-Finding WARN 'Protocol' ("{0}: avg {1} frames/s skipped - server resources." -f $phase, $s[$srv].avg) }
    $net = $s.Keys | Where-Object { $_ -match 'Insufficient Network' } | Select-Object -First 1
    if ($net -and $s[$net].avg -gt 1) { Add-Finding WARN 'Protocol' ("{0}: avg {1} frames/s skipped - network." -f $phase, $s[$net].avg) }
    $udp = $s.Keys | Where-Object { $_ -match 'Current UDP RTT' } | Select-Object -First 1
    $tcp = $s.Keys | Where-Object { $_ -match 'Current TCP RTT' } | Select-Object -First 1
    if ($phase -eq 'idle') {
        if ($udp -and $s[$udp].avg -gt 0) { Add-Finding PASS 'Transport' ("UDP (RDP Shortpath) in use, RTT avg {0} ms" -f $s[$udp].avg) }
        elseif ($tcp) { Add-Finding WARN 'Transport' ("TCP only (no Shortpath), RTT avg {0} ms" -f $s[$tcp].avg) 'Enable RDP Shortpath for lower latency graphics.' }
    }
}

# ---------- 8. compare + output ----------
$result.finishedUtc = (Get-Date).ToUniversalTime().ToString('o')
$prev = $null
if ($CompareTo -and (Test-Path $CompareTo)) { $prev = Get-Content $CompareTo -Raw | ConvertFrom-Json }
$jsonPath = Join-Path $runDir 'baseline.json'
$result | ConvertTo-Json -Depth 8 | Out-File $jsonPath -Encoding utf8

function Get-Prev($path) { $o = $prev; foreach ($p in $path) { if ($null -eq $o) { return $null }; $o = $o.$p }; return $o }
function Fmt-Delta($now, $old, [bool]$higherBetter = $true) {
    if ($null -eq $old -or $old -eq 0) { return '' }
    $d = [math]::Round((($now - $old) / $old) * 100, 1)
    $good = ($d -ge 0) -eq $higherBetter
    $c = 'bad'; if ($good) { $c = 'good' }
    return "<span class='$c'>{0}{1}%</span> <small>(was {2})</small>" -f $(if ($d -ge 0) { '+' } else { '' }), $d, $old
}
$enc = { param($s) [System.Net.WebUtility]::HtmlEncode([string]$s) }
$h = New-Object System.Text.StringBuilder
[void]$h.Append(@"
<!doctype html><html><head><meta charset='utf-8'><title>Tether GPU Baseline - $(& $enc $Label)</title><style>
body{font-family:Segoe UI,Arial;margin:24px;color:#222}h1{margin-bottom:0}table{border-collapse:collapse;margin:12px 0;min-width:600px}
td,th{border:1px solid #ddd;padding:6px 10px;text-align:left;font-size:13px}th{background:#f3f3f3}
.PASS{background:#2e7d32;color:#fff}.WARN{background:#f9a825}.FAIL{background:#c62828;color:#fff}.ERROR{background:#8e24aa;color:#fff}.INFO{background:#0277bd;color:#fff}.SKIP{background:#999;color:#fff}
.good{color:#2e7d32;font-weight:600}.bad{color:#c62828;font-weight:600}small{color:#777}
</style></head><body><h1>Tether GPU Baseline</h1><p><b>$(& $enc $Label)</b> &middot; $Mode profile &middot; $($result.startedUtc) UTC</p>
"@)
[void]$h.Append('<h2>System</h2><table>')
foreach ($k in 'platform','azureVmSize','azureRegion','os','cpu','logicalCpus','ramGB','nvidiaSmi','sessionName') { [void]$h.Append("<tr><th>$k</th><td>$(& $enc $result.inventory[$k])</td></tr>") }
foreach ($g in $result.inventory.gpus) { [void]$h.Append("<tr><th>GPU</th><td>$(& $enc $g.name) &middot; driver $(& $enc $g.driver)</td></tr>") }
[void]$h.Append('</table><h2>Findings</h2><table><tr><th>Status</th><th>Area</th><th>Detail</th><th>Fix</th></tr>')
foreach ($f in $result.findings) { [void]$h.Append("<tr><td class='$($f.status)'>$($f.status)</td><td>$(& $enc $f.area)</td><td>$(& $enc $f.message)</td><td>$(& $enc $f.fix)</td></tr>") }
[void]$h.Append('</table>')
if ($result.benchmarks['blender']) {
    [void]$h.Append("<h2>Render - Blender $($result.benchmarks['blenderVersion']) (samples/min, higher is better)</h2><p><small>Compare publicly at opendata.blender.org</small></p><table><tr><th>Device/scene</th><th>Score</th><th>vs baseline</th></tr>")
    foreach ($k in $result.benchmarks['blender'].Keys) { $v = $result.benchmarks['blender'][$k].samplesPerMinute; [void]$h.Append("<tr><td>$k</td><td>$v</td><td>$(Fmt-Delta $v (Get-Prev @('benchmarks','blender',$k,'samplesPerMinute')))</td></tr>") }
    [void]$h.Append('</table>')
}
if ($result.benchmarks['storage']) {
    [void]$h.Append('<h2>Storage - DiskSpd</h2><table><tr><th>Test</th><th>IOPS</th><th>MB/s</th><th>Avg ms</th><th>p99 ms</th><th>IOPS vs baseline</th></tr>')
    foreach ($k in $result.benchmarks['storage'].Keys) { $s = $result.benchmarks['storage'][$k]; [void]$h.Append("<tr><td>$k</td><td>$($s.iops)</td><td>$($s.MBps)</td><td>$($s.avgLatencyMs)</td><td>$($s.p99LatencyMs)</td><td>$(Fmt-Delta $s.iops (Get-Prev @('benchmarks','storage',$k,'iops')))</td></tr>") }
    [void]$h.Append('</table>')
}
foreach ($phase in $result.telemetry.Keys) {
    $s = $result.telemetry[$phase]; if (-not $s) { continue }
    [void]$h.Append("<h2>Telemetry - $phase</h2><table><tr><th>Counter</th><th>Avg</th><th>p95</th><th>Max</th></tr>")
    foreach ($k in $s.Keys) { [void]$h.Append("<tr><td>$(& $enc $k)</td><td>$($s[$k].avg)</td><td>$($s[$k].p95)</td><td>$($s[$k].max)</td></tr>") }
    [void]$h.Append('</table>')
}
[void]$h.Append('</body></html>')
$htmlPath = Join-Path $runDir 'report.html'
$h.ToString() | Out-File $htmlPath -Encoding utf8

Write-Host ''
Write-Step "Done. Report: $htmlPath"
Write-Step "JSON (use with -CompareTo next time): $jsonPath"
try { Start-Process $htmlPath } catch {}
if ($result.findings | Where-Object { $_.status -in 'FAIL','ERROR' }) { exit 1 } else { exit 0 }
