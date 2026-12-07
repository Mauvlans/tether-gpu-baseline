using System.Runtime.InteropServices;
using System.Windows;
using Tether.GpuBaseline.Core;

namespace Tether.GpuBaseline.App;

public partial class App : Application
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    public static bool Smoke, SmokeOk;
    public static string CrashLog => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TetherGpuBaseline", "crash.log");

    public static void LogCrash(Exception ex)
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(CrashLog)!); File.AppendAllText(CrashLog, $"{DateTime.Now:o}\n{ex}\n\n"); } catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, a) =>
        {
            LogCrash(a.Exception);
            if (Smoke) { Console.Error.WriteLine(a.Exception); Shutdown(3); a.Handled = true; return; }
            MessageBox.Show($"Tether GPU Baseline hit an error:\n\n{a.Exception.Message}\n\nDetails: {CrashLog}", "Tether GPU Baseline", MessageBoxButton.OK, MessageBoxImage.Error);
            a.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => { if (a.ExceptionObject is Exception x) LogCrash(x); };
        TaskScheduler.UnobservedTaskException += (_, a) => { LogCrash(a.Exception); a.SetObserved(); };

        if (e.Args.Length >= 1 && e.Args[0] is "--apply-video" or "--revert-video")
        {
            // elevated helper: only these two fixed operations, profile id must be one we define
            int rc = 0;
            try
            {
                if (e.Args[0] == "--apply-video")
                {
                    var p = e.Args.Length > 1 ? VideoConfig.Profile(e.Args[1]) : null;
                    if (p is null) throw new ArgumentException("Unknown video profile");
                    VideoConfigWriter.Apply(p);
                }
                else
                {
                    var b = VideoConfigWriter.LatestBackup() ?? throw new FileNotFoundException("No video backup to revert");
                    VideoConfigWriter.Revert(b);
                }
            }
            catch (Exception ex) { LogCrash(ex); rc = 1; }
            Shutdown(rc);
            return;
        }

        if (e.Args.Contains("--smoke"))
        {
            // CI: open the real window, run readiness + history, close. Exit 0 only if Loaded completed.
            AttachConsole(-1);
            Smoke = true;
            var w = new MainWindow();
            w.Closed += (_, _) => Shutdown(SmokeOk ? 0 : 4);
            try { w.Show(); } catch (Exception ex) { Console.Error.WriteLine(ex); LogCrash(ex); Shutdown(3); }
            _ = Task.Delay(60000).ContinueWith(_ => Dispatcher.Invoke(() => { Console.Error.WriteLine("smoke timeout"); Shutdown(5); }));
            return;
        }
        if (e.Args.Length > 0 && e.Args.Any(a => a.StartsWith("--")))
        {
            AttachConsole(-1);
            int code;
            try { code = await Cli.RunAsync(e.Args); }
            catch (Exception ex) { Console.Error.WriteLine($"ERROR: {ex.Message}"); code = 2; }
            Shutdown(code);
            return;
        }
        try { new MainWindow().Show(); }
        catch (Exception ex)
        {
            LogCrash(ex);
            MessageBox.Show($"Tether GPU Baseline failed to start:\n\n{ex.Message}\n\nDetails: {CrashLog}", "Tether GPU Baseline", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}

/// <summary>GpuBaseline.exe --mode quick|standard|full [--label x] [--out dir] [--compare old.json] [--offline] [--blender-version v]</summary>
static class Cli
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string n) { int i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        if (args.Contains("--help")) { Console.WriteLine("TetherGpuBaseline.exe --mode quick|standard|full [--label x] [--out dir] [--compare baseline.json] [--offline] [--blender-version v]"); return 0; }
        var o = new RunOptions
        {
            Mode = Enum.Parse<RunMode>(Arg("--mode") ?? "Standard", ignoreCase: true),
            Label = Arg("--label") ?? Environment.MachineName,
            Offline = args.Contains("--offline"),
            BlenderVersion = Arg("--blender-version"),
            ExpectedVideoProfile = Arg("--expect-video"),
        };
        if (Arg("--out") is { } outDir) o.DataDir = outDir;
        var runner = new BaselineRunner(o);
        runner.Progress += p => Console.WriteLine($"==> {p.Step} {p.Detail}");
        runner.Log += m => Console.WriteLine($"    {m}");
        runner.FindingAdded += f => Console.WriteLine($"[{f.Status}] {f.Area}: {f.Message}");
        var (r, dir) = await runner.RunAsync(CancellationToken.None);
        if (Arg("--compare") is { } cmp)
        {
            var b = ResultJson.Deserialize(await File.ReadAllTextAsync(cmp));
            await File.WriteAllTextAsync(Path.Combine(dir, "report.html"), HtmlReport.Render(r, b));
            foreach (var d in Comparer.Compare(b, r)) Console.WriteLine($"    {d.Metric}: {d.Baseline} -> {d.Current} ({d.Verdict})");
        }
        Console.WriteLine($"Report: {Path.Combine(dir, "report.html")}");
        return r.Findings.Any(f => f.Status is Status.FAIL or Status.ERROR) ? 1 : 0;
    }
}
