using System.Text.Json.Serialization;

namespace Tether.GpuBaseline.Core;

public enum Status { PASS, WARN, FAIL, INFO, SKIP, ERROR }
public enum RunMode { Quick, Standard, Full }

/// <summary>Schema gpu-baseline/1. Shared with Invoke-GpuBaseline.ps1 so script and app runs compare.</summary>
public sealed class BaselineResult
{
    public string Schema { get; set; } = "gpu-baseline/1";
    public string Label { get; set; } = "";
    public string Profile { get; set; } = "Standard";
    public string Tool { get; set; } = "tether-gpu-baseline";
    public string? ToolVersion { get; set; }
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset? FinishedUtc { get; set; }
    public Inventory Inventory { get; set; } = new();
    public Dictionary<string, object?> RdpConfig { get; set; } = new();
    public List<Finding> Findings { get; set; } = new();
    public Benchmarks Benchmarks { get; set; } = new();
    /// <summary>phase -> counter -> stats</summary>
    public Dictionary<string, Dictionary<string, CounterStats>> Telemetry { get; set; } = new();
}

public sealed class Inventory
{
    public string Computer { get; set; } = "";
    public string Platform { get; set; } = "Unknown";
    public string? AzureVmSize { get; set; }
    /// <summary>Azure region from IMDS compute/location, e.g. westus3.</summary>
    public string? AzureRegion { get; set; }
    public string Os { get; set; } = "";
    public string Cpu { get; set; } = "";
    public int LogicalCpus { get; set; }
    public double RamGB { get; set; }
    public List<GpuInfo> Gpus { get; set; } = new();
    public string? NvidiaSmi { get; set; }
    public string? SessionName { get; set; }
    public DriverStatus? NvidiaDriver { get; set; }
    /// <summary>Codec profile from the latest RdpCoreCDV Event 162, e.g. HevcProfile.</summary>
    public string? CodecProfile { get; set; }
    public DateTimeOffset? CodecEventTime { get; set; }
}

public sealed class GpuInfo
{
    public string Name { get; set; } = "";
    public string? Driver { get; set; }
    public string? DriverDate { get; set; }
    public string? Status { get; set; }
}

public sealed record Finding(Status Status, string Area, string Message, string Fix = "", string? RuleId = null, string? Evidence = null, string? DocLink = null);

public sealed class CounterStats
{
    public double Avg { get; set; }
    public double P95 { get; set; }
    public double Max { get; set; }
    public int Samples { get; set; }
}

public sealed class Benchmarks
{
    public Dictionary<string, StorageResult>? Storage { get; set; }
    public Dictionary<string, RenderResult>? Blender { get; set; }
    public string? BlenderVersion { get; set; }
}

public sealed class StorageResult
{
    public double Iops { get; set; }
    [JsonPropertyName("MBps")] public double MBps { get; set; }
    public double AvgLatencyMs { get; set; }
    public double? P99LatencyMs { get; set; }
    public double? P9999LatencyMs { get; set; }
    public double? MaxLatencyMs { get; set; }
}

public sealed class RenderResult
{
    public double SamplesPerMinute { get; set; }
    public string? Device { get; set; }
}
