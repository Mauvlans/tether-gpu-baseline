using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace Tether.GpuBaseline.Core;

/// <summary>One RDP graphics policy value. Names/values from Microsoft's AVD ADMX (aka.ms/avdgpo) and Windows RDS ADMX.</summary>
public sealed record VideoSetting(string ValueName, string Title, string Meaning);

public sealed record VideoProfile(string Id, string Title, string Description, IReadOnlyDictionary<string, int> Values);

/// <summary>
/// Desired-state profiles for GPU Cloud PC / AVD video. HEVC 4:4:4 isn't available over RDP: Microsoft documents
/// "If you increased the chroma value to 4:4:4, the chroma value falls back to 4:2:0 when using HEVC hardware acceleration."
/// So the choice is HEVC (4:2:0) or AVC/H.264 4:4:4.
/// </summary>
public static class VideoConfig
{
    public const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    public const string Doc = "https://learn.microsoft.com/azure/virtual-desktop/graphics-enable-gpu-acceleration";
    public const string EncodingDoc = "https://learn.microsoft.com/azure/virtual-desktop/graphics-encoding";
    public const double HevcMinDriver = 537.13; // "you must use NVIDIA GPU driver GRID 16.2 (537.13) or later"

    public static readonly IReadOnlyList<VideoSetting> Settings = new VideoSetting[]
    {
        new("bEnumerateHWBeforeSW", "Use hardware graphics adapters for all RDS sessions", "Apps render on the GPU"),
        new("AVCHardwareEncodePreferred", "Configure H.264/AVC hardware encoding", "GPU encodes H.264 frames"),
        new("AVC444ModePreferred", "Prioritize H.264/AVC 444 graphics mode", "Full colour (4:4:4) for text/CAD; ignored while HEVC is used"),
        new("HEVCHardwareEncodePreferred", "Configure H.265/HEVC hardware encoding", "GPU encodes HEVC frames (25-50% less bandwidth, 4:2:0 only)"),
    };

    public static readonly IReadOnlyList<VideoProfile> Profiles = new VideoProfile[]
    {
        new("hevc", "HEVC (bandwidth-efficient)", "GPU rendering + HEVC hardware encode, H.264 as fallback. 4:2:0 colour.",
            new Dictionary<string, int> { ["bEnumerateHWBeforeSW"] = 1, ["AVCHardwareEncodePreferred"] = 1, ["HEVCHardwareEncodePreferred"] = 1, ["AVC444ModePreferred"] = 0 }),
        new("hevc-avc444", "HEVC + H.264 4:4:4 fallback (Microsoft default guidance)", "All GPU options on: HEVC when the client supports it (4:2:0), otherwise H.264 4:4:4.",
            new Dictionary<string, int> { ["bEnumerateHWBeforeSW"] = 1, ["AVCHardwareEncodePreferred"] = 1, ["HEVCHardwareEncodePreferred"] = 1, ["AVC444ModePreferred"] = 1 }),
        new("avc444", "H.264 4:4:4 (colour-accurate)", "GPU rendering + H.264 hardware encode in 4:4:4. HEVC off so 4:4:4 actually applies.",
            new Dictionary<string, int> { ["bEnumerateHWBeforeSW"] = 1, ["AVCHardwareEncodePreferred"] = 1, ["AVC444ModePreferred"] = 1, ["HEVCHardwareEncodePreferred"] = 0 }),
        new("avc420", "H.264 4:2:0 (most compatible)", "GPU rendering + H.264 hardware encode, no 4:4:4, no HEVC.",
            new Dictionary<string, int> { ["bEnumerateHWBeforeSW"] = 1, ["AVCHardwareEncodePreferred"] = 1, ["AVC444ModePreferred"] = 0, ["HEVCHardwareEncodePreferred"] = 0 }),
    };

    public static VideoProfile? Profile(string id) => Profiles.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static int? AsInt(object? v) => v switch
    {
        null => null,
        int i => i,
        long l => (int)l,
        JsonElement { ValueKind: JsonValueKind.Number } j => j.TryGetInt32(out var n) ? n : null,
        JsonElement { ValueKind: JsonValueKind.String } j => int.TryParse(j.GetString(), out var n) ? n : null,
        string s => int.TryParse(s, out var n) ? n : null,
        _ => null,
    };

    /// <summary>Which profile the current values match exactly, if any. Unset (null) counts as 0.</summary>
    public static VideoProfile? Match(IReadOnlyDictionary<string, object?> cfg) =>
        Profiles.FirstOrDefault(p => p.Values.All(kv => (AsInt(cfg.GetValueOrDefault(kv.Key)) ?? 0) == kv.Value));

    public sealed record Diff(string ValueName, int? Current, int Expected);

    public static List<Diff> DiffFrom(IReadOnlyDictionary<string, object?> cfg, VideoProfile p) =>
        p.Values.Select(kv => new Diff(kv.Key, AsInt(cfg.GetValueOrDefault(kv.Key)), kv.Value))
                .Where(d => (d.Current ?? 0) != d.Expected).ToList();

    /// <summary>Codec named in the latest RdpCoreCDV Event 162 text, e.g. HevcProfile / Avc444FullScreenProfile.</summary>
    public static string? ParseCodecProfile(string? eventText)
    {
        if (string.IsNullOrEmpty(eventText)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(eventText, @"\b(Hevc\w*Profile|Avc\w*Profile|\w+Profile)\b");
        return m.Success ? m.Value : null;
    }
}

/// <summary>Writes HKLM policy values. Needs admin. Always backs up first; revert restores exactly (including "not set").</summary>
[SupportedOSPlatform("windows")]
public static class VideoConfigWriter
{
    public static string BackupDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TetherGpuBaseline", "video-backups");

    public static string Apply(VideoProfile p)
    {
        Directory.CreateDirectory(BackupDir);
        var before = WindowsProbes.RdpConfig();
        string backup = Path.Combine(BackupDir, $"video-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(backup, JsonSerializer.Serialize(p.Values.Keys.ToDictionary(k => k, k => VideoConfig.AsInt(before.GetValueOrDefault(k)))));
        using var key = Registry.LocalMachine.CreateSubKey(VideoConfig.PolicyKey, writable: true);
        foreach (var (name, val) in p.Values) key.SetValue(name, val, RegistryValueKind.DWord);
        return backup;
    }

    public static void Revert(string backupFile)
    {
        var vals = JsonSerializer.Deserialize<Dictionary<string, int?>>(File.ReadAllText(backupFile)) ?? throw new InvalidDataException("Empty backup");
        using var key = Registry.LocalMachine.CreateSubKey(VideoConfig.PolicyKey, writable: true);
        foreach (var (name, val) in vals)
        {
            if (!VideoConfig.Settings.Any(s => s.ValueName == name)) continue; // only values we manage
            if (val is null) key.DeleteValue(name, throwOnMissingValue: false);
            else key.SetValue(name, val.Value, RegistryValueKind.DWord);
        }
    }

    public static string? LatestBackup() =>
        Directory.Exists(BackupDir) ? Directory.GetFiles(BackupDir, "video-*.json").OrderByDescending(f => f).FirstOrDefault() : null;
}
