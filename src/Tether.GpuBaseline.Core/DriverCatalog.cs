using System.Globalization;
using System.Text.Json;

namespace Tether.GpuBaseline.Core;

public sealed record DriverRelease(double Version, string? VgpuVersion, string DownloadUrl, string? SupportedOs);

public sealed record DriverStatus(double? Installed, string? InstalledVgpu, DriverRelease? Latest, bool UpdateAvailable);

/// <summary>
/// Azure GRID driver catalog. Source of truth is Microsoft's resource file linked from the Windows 365 GPU Cloud PC doc;
/// W365 supports only these Azure drivers ("use of any external drivers ... isn't supported").
/// </summary>
public static class DriverCatalog
{
    public const string ResourcesUrl = "https://raw.githubusercontent.com/Azure/azhpc-extensions/master/NvidiaGPU/resources.json";
    public const string DocUrl = "https://learn.microsoft.com/windows-365/enterprise/gpu-cloud-pc";
    public const string AzureDriverDocUrl = "https://learn.microsoft.com/azure/virtual-machines/windows/n-series-driver-setup";

    /// <summary>Windows GRID releases, newest first. Only Microsoft download hosts are accepted.</summary>
    public static List<DriverRelease> ParseGrid(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<DriverRelease>();
        foreach (var os in doc.RootElement.GetProperty("OS").EnumerateArray())
        {
            if (os.GetProperty("Name").GetString() != "Windows") continue;
            foreach (var v in os.GetProperty("Version").EnumerateArray())
                foreach (var d in v.GetProperty("Driver").EnumerateArray())
                {
                    if (d.GetProperty("Type").GetString() != "GRID") continue;
                    foreach (var r in d.GetProperty("Version").EnumerateArray())
                    {
                        if (!double.TryParse(r.GetProperty("Num").GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num)) continue;
                        string? url = Str(r, "FwLink") ?? Str(r, "DirLink");
                        if (url is null || !IsMicrosoftHost(url)) continue;
                        list.Add(new DriverRelease(num, Str(r, "vGPUVersion"), url, Str(r, "SupportedOSVersions")));
                    }
                }
        }
        return list.OrderByDescending(x => x.Version).ToList();
    }

    static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    public static bool IsMicrosoftHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" &&
        (u.Host.Equals("go.microsoft.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("download.microsoft.com", StringComparison.OrdinalIgnoreCase));

    public static DriverStatus Evaluate(double? installed, IReadOnlyList<DriverRelease> catalog)
    {
        var latest = catalog.FirstOrDefault();
        var mine = installed is null ? null : catalog.FirstOrDefault(c => Math.Abs(c.Version - installed.Value) < 0.001);
        return new DriverStatus(installed, mine?.VgpuVersion, latest, installed is not null && latest is not null && latest.Version > installed.Value + 0.001);
    }

    public static async Task<List<DriverRelease>?> FetchAsync(CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            return ParseGrid(await http.GetStringAsync(ResourcesUrl, ct));
        }
        catch { return null; } // offline: rule reports SKIP
    }
}
