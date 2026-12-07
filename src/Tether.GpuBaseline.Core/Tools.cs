using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Tether.GpuBaseline.Core;

public sealed record ToolSpec(string Name, string Url, string Sha256, string ExeRelativePath);

/// <summary>External tools, pinned by version + SHA-256. Hash mismatch fails closed.</summary>
public static class Tools
{
    public static readonly ToolSpec DiskSpd = new("diskspd-2.3",
        "https://github.com/microsoft/diskspd/releases/download/v2.3/DiskSpd.zip",
        "18609981e8b04b4f645f1fd182ad0541615fe71722de36a9a933c54f747218a3", @"amd64\diskspd.exe");

    public static readonly ToolSpec BlenderLauncher = new("blender-launcher-3.3.0",
        "https://download.blender.org/release/BlenderBenchmark2.0/launcher/benchmark-launcher-cli-3.3.0-windows.zip",
        "3f00bb68915800f14ddad6877083544aa25c56aac252b77b161bf7962ee67dde", "benchmark-launcher-cli.exe");

    public static async Task<string> EnsureAsync(ToolSpec t, string toolsDir, bool offline, IProgress<string>? log, CancellationToken ct)
    {
        string dir = Path.Combine(toolsDir, t.Name);
        string exe = Path.Combine(dir, t.ExeRelativePath.Replace('\\', Path.DirectorySeparatorChar));
        if (File.Exists(exe)) return exe;
        if (offline) throw new FileNotFoundException($"{t.Name} not in tools folder and --offline set", exe);
        log?.Report($"Downloading {t.Name}");
        Directory.CreateDirectory(toolsDir);
        string zip = Path.Combine(toolsDir, t.Name + ".zip");
        using (var http = new HttpClient())
        await using (var fs = File.Create(zip))
            await (await http.GetStreamAsync(t.Url, ct)).CopyToAsync(fs, ct);
        string actual;
        await using (var fs = File.OpenRead(zip)) actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        if (actual != t.Sha256)
        {
            File.Delete(zip);
            throw new InvalidDataException($"{t.Name} hash mismatch: expected {t.Sha256}, got {actual}. Refusing to run.");
        }
        ZipFile.ExtractToDirectory(zip, dir, overwriteFiles: true);
        File.Delete(zip);
        if (!File.Exists(exe)) throw new FileNotFoundException($"{t.Name} extracted but {t.ExeRelativePath} missing", exe);
        return exe;
    }
}

public static class Proc
{
    public sealed record Result(int ExitCode, string StdOut, string StdErr);

    public static async Task<Result> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct, string? cwd = null)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd ?? "" };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}");
        using var reg = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { } });
        var so = p.StandardOutput.ReadToEndAsync(ct);
        var se = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return new Result(p.ExitCode, await so, await se);
    }
}
