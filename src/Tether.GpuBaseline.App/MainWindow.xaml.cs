using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using Tether.GpuBaseline.Core;

namespace Tether.GpuBaseline.App;

public partial class MainWindow : Window
{
    readonly RunOptions _opt = new();
    RunMode _mode = RunMode.Standard;
    CancellationTokenSource? _cts;
    BaselineResult? _current, _baseline;
    string? _currentDir;
    Inventory? _inv;
    readonly Dictionary<string, LiveChart> _charts = new();
    List<HistoryRow> _history = new();

    static readonly Dictionary<Status, Brush> StatusBrush = new()
    {
        [Status.PASS] = B("#3FB950"), [Status.WARN] = B("#D29922"), [Status.FAIL] = B("#F85149"),
        [Status.INFO] = B("#58A6FF"), [Status.SKIP] = B("#666666"), [Status.ERROR] = B("#A371F7"),
    };
    static SolidColorBrush B(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    public MainWindow()
    {
        InitializeComponent();
        LabelBox.Text = Environment.MachineName;
        BuildModeCards();
        BuildLiveCharts();
        Loaded += async (_, _) =>
        {
            try { await RefreshReadinessAsync(); LoadHistory(); }
            catch (Exception ex) { App.LogCrash(ex); ReadinessList.Children.Clear(); ReadinessList.Children.Add(new TextBlock { Text = "Readiness check failed: " + ex.Message, Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap }); }
            if (App.Smoke)
            {
                try { await SmokeShotsAsync(); } catch (Exception ex) { App.LogCrash(ex); Console.Error.WriteLine("screenshot: " + ex.Message); }
                // exercise each display-load scene briefly so a rendering bug fails CI
                foreach (var scene in BaselineRunner.DisplayScenes) await DisplayLoadWindow.ShowAsync(Dispatcher, scene, TimeSpan.FromSeconds(1.5), CancellationToken.None);
                App.SmokeOk = true; Close();
            }
        };
    }

    // ---------- navigation ----------
    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        // fires during InitializeComponent (NavHome IsChecked=True) before the pages exist
        if (PageHome is null || PageRun is null || PageWeb is null || PageHistory is null) return;
        string tag = (string)((RadioButton)sender).Tag;
        foreach (var p in new FrameworkElement[] { PageHome, PageRun, PageWeb, PageHistory }) p.Visibility = Visibility.Collapsed;
        switch (tag)
        {
            case "home": PageHome.Visibility = Visibility.Visible; break;
            case "run": PageRun.Visibility = Visibility.Visible; RenderSteps(-1); break;
            case "history": LoadHistory(); PageHistory.Visibility = Visibility.Visible; break;
            case "results": _ = ShowResultsAsync(); break;
            case "export": _ = ShowExportAsync(); break;
            case "sources": _ = ShowSourcesAsync(); break;
        }
    }

    void GoRun_Click(object s, RoutedEventArgs e) => NavRun.IsChecked = true;
    async void Recheck_Click(object s, RoutedEventArgs e) => await RefreshReadinessAsync();

    // ---------- overview ----------
    async Task RefreshReadinessAsync()
    {
        ReadinessList.Children.Clear();
        ReadinessList.Children.Add(new TextBlock { Text = "Checking…", Margin = new Thickness(12), Foreground = (Brush)FindResource("Mut") });
        _inv = await WindowsProbes.InventoryAsync(CancellationToken.None);
        var cfg = WindowsProbes.RdpConfig();
        var (cw, ctext) = WindowsProbes.LatestCodecEvent();
        _inv.CodecProfile = VideoConfig.ParseCodecProfile(ctext);
        _lastCfg = cfg;
        var findings = Rules.Evaluate(new Observations { Inventory = _inv, RdpConfig = cfg, ExpectedVideoProfile = _expectedProfile, ReferenceRdpConfig = _reference })
                            .Where(f => f.RuleId is "GPU-001" or "GPU-002" or "GPU-003" or "GPU-008" or "SES-001" or "VID-001" or "VID-002" or "VID-003" or "VID-004").ToList();
        InvCards.Children.Clear();
        InvCards.Children.Add(Card("PLATFORM", _inv.Platform, _inv.SessionName ?? ""));
        InvCards.Children.Add(Card("SIZE", $"{_inv.LogicalCpus} vCPU / {_inv.RamGB} GB", (_inv.AzureVmSize ?? "Azure size not exposed") + (_inv.AzureRegion is null ? "" : $" · {_inv.AzureRegion}")));
        var g = _inv.Gpus.FirstOrDefault();
        var ds = _inv.NvidiaDriver;
        string drv = ds?.Installed is { } iv ? $"Driver {iv:0.00}" + (ds.InstalledVgpu is null ? "" : $" · vGPU {ds.InstalledVgpu}") : $"Driver {g?.Driver}";
        if (ds?.UpdateAvailable == true) drv += $" · {ds.Latest!.Version:0.00} available";
        InvCards.Children.Add(Card("GPU", g?.Name ?? "None detected", g is null ? "" : drv));
        InvCards.Children.Add(Card("OS", _inv.Os.Replace("Microsoft ", ""), _inv.Cpu));
        ReadinessList.Children.Clear();
        foreach (var f in findings) ReadinessList.Children.Add(FindingRow(f));
        if (ds?.UpdateAvailable == true && ds.Latest is { } latest && DriverCatalog.IsMicrosoftHost(latest.DownloadUrl))
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 4, 12, 10) };
            var dl = new Button { Content = $"⤓ Get Azure GRID driver {latest.Version:0.00}", Style = (Style)FindResource("Primary") };
            dl.Click += (_, _) => OpenUrl(latest.DownloadUrl);
            var how = new Button { Content = "How to update" };
            how.Click += (_, _) => OpenUrl(DriverCatalog.AzureDriverDocUrl);
            bar.Children.Add(dl); bar.Children.Add(how);
            bar.Children.Add(new TextBlock { Text = "Opens Microsoft's download in your browser. Install needs admin rights and a restart. Run a baseline before and after to compare.", Foreground = (Brush)FindResource("Mut"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 520 });
            ReadinessList.Children.Add(bar);
        }
        ReadinessList.Children.Add(VideoPanel());
        ReadinessList.Children.Add(new TextBlock { Text = "Transport and protocol checks run during a baseline (they need live counters).", Margin = new Thickness(12, 8, 12, 10), Foreground = (Brush)FindResource("Mut"), FontSize = 12 });
    }

    /// <summary>CI: render the window and the open dropdown popup to PNGs for visual review.</summary>
    async Task SmokeShotsAsync()
    {
        var dir = Environment.GetEnvironmentVariable("SMOKE_SHOTS");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        static void Save(FrameworkElement e, string file)
        {
            e.UpdateLayout();
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(Math.Max(1, (int)e.ActualWidth), Math.Max(1, (int)e.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) { dc.DrawRectangle(new VisualBrush(e), null, new Rect(0, 0, e.ActualWidth, e.ActualHeight)); }
            rtb.Render(dv);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var fs = File.Create(file); enc.Save(fs);
        }
        await Task.Delay(500);
        Save((FrameworkElement)Content, Path.Combine(dir, "overview.png"));
        var combo = FindChild<ComboBox>(this);
        if (combo is null) return;
        combo.IsDropDownOpen = true;
        await Task.Delay(800);
        if (combo.Template.FindName("PART_Popup", combo) is not System.Windows.Controls.Primitives.Popup pop)
            pop = FindChild<System.Windows.Controls.Primitives.Popup>(combo)!;
        if (pop?.Child is FrameworkElement child) Save(child, Path.Combine(dir, "dropdown-open.png"));
        Save(combo, Path.Combine(dir, "dropdown-closed.png"));
        combo.IsDropDownOpen = false;
    }

    static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } r) return r;
        }
        return null;
    }

    string? _expectedProfile;
    IReadOnlyDictionary<string, object?>? _reference;
    Dictionary<string, object?> _lastCfg = new();

    FrameworkElement VideoPanel()
    {
        var root = new StackPanel { Margin = new Thickness(12, 10, 12, 6) };
        root.Children.Add(new TextBlock { Text = "Video configuration (RDP graphics policy)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        int row = 0;
        foreach (var st in VideoConfig.Settings)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cur = VideoConfig.AsInt(_lastCfg.GetValueOrDefault(st.ValueName));
            void Cell(string t, int col, Brush? fg = null) { var tb = new TextBlock { Text = t, Margin = new Thickness(0, 2, 8, 2), FontSize = 12, Foreground = fg ?? (Brush)FindResource("Fg"), TextWrapping = TextWrapping.Wrap }; Grid.SetRow(tb, row); Grid.SetColumn(tb, col); grid.Children.Add(tb); }
            Cell(st.Title, 0);
            Cell(cur is null ? "not set" : cur == 1 ? "Enabled (1)" : $"Disabled ({cur})", 1, cur == 1 ? StatusBrush[Status.PASS] : (Brush)FindResource("Mut"));
            Cell($"{st.ValueName} · {st.Meaning}", 2, (Brush)FindResource("Mut"));
            row++;
        }
        root.Children.Add(grid);
        var match = VideoConfig.Match(_lastCfg);
        root.Children.Add(new TextBlock { Text = $"Current: {match?.Title ?? "custom mix"}" + (_inv?.CodecProfile is { } cp ? $" · codec in use: {cp}" : " · codec in use: unknown (no event 162 yet)"), Margin = new Thickness(0, 6, 0, 6), Foreground = (Brush)FindResource("Mut"), FontSize = 12 });

        var bar = new WrapPanel();
        var combo = new ComboBox { Width = 260, Margin = new Thickness(0, 0, 8, 6) };
        combo.Items.Add(new ComboBoxItem { Content = "Validate: any standard profile", Tag = "" });
        foreach (var p in VideoConfig.Profiles) combo.Items.Add(new ComboBoxItem { Content = $"Expect: {p.Title}", Tag = p.Id, ToolTip = p.Description });
        combo.SelectedIndex = Math.Max(0, VideoConfig.Profiles.ToList().FindIndex(p => p.Id == _expectedProfile) + 1);
        combo.SelectionChanged += async (_, _) => { _expectedProfile = (combo.SelectedItem as ComboBoxItem)?.Tag as string; if (_expectedProfile == "") _expectedProfile = null; _reference = null; await RefreshReadinessAsync(); };
        bar.Children.Add(combo);

        var save = new Button { Content = "Save as reference" , ToolTip = "Save these values; other Cloud PCs can be validated against them" };
        save.Click += (_, _) =>
        {
            var dlg = new SaveFileDialog { FileName = "video-reference.json", Filter = "JSON|*.json" };
            if (dlg.ShowDialog(this) == true) File.WriteAllText(dlg.FileName, System.Text.Json.JsonSerializer.Serialize(VideoConfig.Settings.ToDictionary(x => x.ValueName, x => VideoConfig.AsInt(_lastCfg.GetValueOrDefault(x.ValueName)))));
        };
        var load = new Button { Content = "Validate against reference…" };
        load.Click += async (_, _) =>
        {
            var dlg = new OpenFileDialog { Filter = "Video reference or baseline JSON|*.json" };
            if (dlg.ShowDialog(this) != true) return;
            try { _reference = LoadReference(File.ReadAllText(dlg.FileName)); _expectedProfile = null; await RefreshReadinessAsync(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Couldn't read reference"); }
        };
        bar.Children.Add(save); bar.Children.Add(load);

        foreach (var p in VideoConfig.Profiles)
        {
            var b = new Button { Content = p.Id switch { "hevc" => "Apply HEVC", "hevc-avc444" => "Apply HEVC + 4:4:4 fallback", "avc444" => "Apply H.264 4:4:4", _ => "Apply H.264 4:2:0" }, ToolTip = p.Description + " Needs admin; backs up current values first. Takes effect on the next connection." };
            b.Click += (_, _) => ApplyProfile(p);
            bar.Children.Add(b);
        }
        var revert = new Button { Content = "↶ Revert last change", IsEnabled = VideoConfigWriter.LatestBackup() is not null };
        revert.Click += (_, _) => RevertProfile();
        bar.Children.Add(revert);
        root.Children.Add(bar);
        root.Children.Add(new TextBlock { Text = "HEVC 4:4:4 isn't available over RDP: with HEVC the session uses 4:2:0. Pick HEVC for bandwidth or H.264 4:4:4 for colour/text accuracy. Changes apply on reconnect. Managed by Intune/GPO? Policy will overwrite local changes.", TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = (Brush)FindResource("Mut"), Margin = new Thickness(0, 4, 0, 0) });
        return root;
    }

    static IReadOnlyDictionary<string, object?> LoadReference(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("rdpConfig", out var rc)) root = rc; // a baseline.json from another Cloud PC
        var d = new Dictionary<string, object?>();
        foreach (var st in VideoConfig.Settings)
            d[st.ValueName] = root.TryGetProperty(st.ValueName, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : null;
        return d;
    }

    bool IsAdmin() => new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    async void ApplyProfile(VideoProfile p)
    {
        var diffs = VideoConfig.DiffFrom(_lastCfg, p);
        if (diffs.Count == 0) { MessageBox.Show(this, $"Already set to {p.Title}.", "Video configuration"); return; }
        var msg = $"Set video profile to {p.Title}?\n\n" + string.Join("\n", diffs.Select(d => $"{d.ValueName}: {d.Current?.ToString() ?? "not set"} → {d.Expected}")) +
                  $"\n\nWrites HKLM\\{VideoConfig.PolicyKey}. Current values are backed up and can be reverted. Disconnect and reconnect for it to take effect.";
        if (MessageBox.Show(this, msg, "Apply video profile", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        if (!IsAdmin()) { RunElevated($"--apply-video {p.Id}"); }
        else { try { VideoConfigWriter.Apply(p); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Apply failed"); } }
        await RefreshReadinessAsync();
    }

    async void RevertProfile()
    {
        if (MessageBox.Show(this, "Restore the video policy values from before the last change?", "Revert", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        if (!IsAdmin()) RunElevated("--revert-video");
        else { var b = VideoConfigWriter.LatestBackup(); if (b is not null) VideoConfigWriter.Revert(b); }
        await RefreshReadinessAsync();
    }

    void RunElevated(string args)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" });
            p?.WaitForExit();
            if (p is { ExitCode: not 0 }) MessageBox.Show(this, $"Change failed (exit {p.ExitCode}). See {App.CrashLog}.", "Video configuration");
        }
        catch (System.ComponentModel.Win32Exception) { MessageBox.Show(this, "Admin approval was declined. Nothing was changed.", "Video configuration"); }
    }

    Border Card(string k, string v, string d) => new()
    {
        Style = (Style)FindResource("Card"),
        Child = new StackPanel { Children = {
            new TextBlock { Text = k, FontSize = 11, Foreground = (Brush)FindResource("Mut") },
            new TextBlock { Text = v, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = v },
            new TextBlock { Text = d, FontSize = 12, Foreground = (Brush)FindResource("Mut"), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = d } } }
    };

    FrameworkElement FindingRow(Finding f)
    {
        var tag = new Border { Background = StatusBrush[f.Status], CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2), Width = 54, VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = f.Status.ToString(), FontSize = 11, FontWeight = FontWeights.Bold, Foreground = f.Status is Status.WARN or Status.PASS or Status.INFO ? Brushes.Black : Brushes.White, HorizontalAlignment = HorizontalAlignment.Center } };
        var body = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        body.Children.Add(new TextBlock { Text = $"{f.Area}: {f.Message}", TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(f.Fix))
        {
            var fix = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = (Brush)FindResource("Mut"), Margin = new Thickness(0, 3, 0, 0) };
            fix.Inlines.Add($"Fix: {f.Fix} ");
            if (f.DocLink is not null)
            {
                var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Learn ↗")) { NavigateUri = new Uri(f.DocLink), Foreground = (Brush)FindResource("Acc") };
                link.RequestNavigate += (_, e) => OpenUrl(e.Uri.ToString());
                fix.Inlines.Add(link);
            }
            body.Children.Add(fix);
        }
        var dp = new DockPanel { Margin = new Thickness(12, 9, 12, 9) };
        dp.Children.Add(tag); dp.Children.Add(body);
        return new Border { BorderBrush = (Brush)FindResource("Line"), BorderThickness = new Thickness(0, 0, 0, 1), Child = dp };
    }

    // ---------- run ----------
    void BuildModeCards()
    {
        foreach (var (m, t, d) in new[] { (RunMode.Quick, "Quick · ~3 min", "Checks, idle protocol telemetry, storage"), (RunMode.Standard, "Standard · ~10 min", "Quick + Blender GPU & CPU render"), (RunMode.Full, "Full · ~30 min", "All scenes, longer storage test") })
        {
            var b = new Border { Style = (Style)FindResource("Card"), Cursor = System.Windows.Input.Cursors.Hand, Tag = m, BorderThickness = new Thickness(2),
                Child = new StackPanel { Children = { new TextBlock { Text = t, FontWeight = FontWeights.SemiBold }, new TextBlock { Text = d, FontSize = 12, Foreground = (Brush)FindResource("Mut"), Margin = new Thickness(0, 3, 0, 0) } } } };
            b.MouseLeftButtonUp += (_, _) => { if (_cts is null) { _mode = m; PaintModes(); RenderSteps(-1); } };
            ModeCards.Children.Add(b);
        }
        PaintModes();
    }

    void PaintModes()
    {
        foreach (Border b in ModeCards.Children)
        {
            bool on = (RunMode)b.Tag == _mode;
            b.BorderBrush = on ? (Brush)FindResource("Acc") : (Brush)FindResource("Line");
            b.Background = on ? B("#1F2F3A") : (Brush)FindResource("Panel");
        }
    }

    void BuildLiveCharts()
    {
        foreach (var (key, title, limit, unit) in new (string, string, double?, string)[]
        {
            ("engtype_3D", "GPU 3D utilisation", null, "%"),
            ("engtype_VideoEncode", "GPU video encode utilisation", null, "%"),
            ("Average Encoding Time", "RDP encode time", Rules.EncodeP95LimitMs, "ms"),
            ("Insufficient Server", "Frames skipped/s (server)", Rules.SkippedPerSecLimit, "/s"),
        })
        {
            var c = new LiveChart(title, unit, limit);
            _charts[key] = c;
            LiveCharts.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = c.Root });
        }
    }

    void RenderSteps(int current)
    {
        StepList.Children.Clear();
        var steps = BaselineRunner.Steps(_mode);
        for (int i = 0; i < steps.Length; i++)
        {
            bool done = i < current, run = i == current;
            var dot = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = done ? StatusBrush[Status.PASS] : run ? (Brush)FindResource("Acc") : (Brush)FindResource("Panel2"),
                Child = new TextBlock { Text = done ? "✓" : (i + 1).ToString(), FontSize = 11, Foreground = done || run ? Brushes.Black : (Brush)FindResource("Fg"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
            sp.Children.Add(dot); sp.Children.Add(new TextBlock { Text = steps[i], Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            StepList.Children.Add(sp);
        }
    }

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        _opt.Mode = _mode; _opt.Label = string.IsNullOrWhiteSpace(LabelBox.Text) ? Environment.MachineName : LabelBox.Text.Trim();
        _opt.DisplayLoad = (scene, dur, ct) => DisplayLoadWindow.ShowAsync(Dispatcher, scene, dur, ct);
        _opt.ExpectedVideoProfile = _expectedProfile;
        _cts = new CancellationTokenSource();
        StartBtn.IsEnabled = false; CancelBtn.IsEnabled = true; LabelBox.IsEnabled = false;
        foreach (var c in _charts.Values) c.Clear();
        var runner = new BaselineRunner(_opt);
        var steps = BaselineRunner.Steps(_mode);
        runner.Progress += p => Dispatcher.Invoke(() => { RenderSteps(Array.IndexOf(steps, p.Step) is var i && i >= 0 ? i : steps.Length); RunBar.Value = p.Fraction; RunDetail.Text = p.Detail; });
        runner.Log += m => Dispatcher.Invoke(() => RunDetail.Text = m);
        runner.Telemetry += batch => Dispatcher.Invoke(() =>
        {
            foreach (var (key, chart) in _charts)
            {
                var vals = batch.Where(s => s.Counter.Contains(key, StringComparison.OrdinalIgnoreCase)).ToList();
                if (vals.Count > 0) chart.Push(vals.Sum(v => v.Value));
            }
        });
        try
        {
            var (r, dir) = await Task.Run(() => runner.RunAsync(_cts.Token));
            _current = r; _currentDir = dir; _baseline = null;
            RenderSteps(steps.Length); RunBar.Value = 1;
            NavResults.IsChecked = true;
        }
        catch (OperationCanceledException) { RunDetail.Text = "Cancelled."; RenderSteps(-1); RunBar.Value = 0; }
        catch (Exception ex) { RunDetail.Text = "Run failed: " + ex.Message; }
        finally { _cts = null; StartBtn.IsEnabled = true; CancelBtn.IsEnabled = false; LabelBox.IsEnabled = true; }
    }

    void Cancel_Click(object s, RoutedEventArgs e) => _cts?.Cancel();

    // ---------- web-backed pages (same HTML as the export) ----------
    async Task ShowWebAsync(string title, string sub, string html, params (string text, bool primary, Action act)[] actions)
    {
        PageWeb.Visibility = Visibility.Visible;
        WebTitle.Text = title; WebSub.Text = sub;
        WebActions.Children.Clear();
        foreach (var (t, p, a) in actions) { var b = new Button { Content = t }; if (p) b.Style = (Style)FindResource("Primary"); b.Click += (_, _) => a(); WebActions.Children.Add(b); }
        await Web.EnsureCoreWebView2Async(await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, System.IO.Path.Combine(_opt.DataDir, "webview")));
        Web.CoreWebView2.NewWindowRequested -= OnNewWindow; Web.CoreWebView2.NewWindowRequested += OnNewWindow;
        Web.CoreWebView2.NavigationStarting -= OnNavStarting; Web.CoreWebView2.NavigationStarting += OnNavStarting;
        Web.NavigateToString(html);
    }

    // links in the report open in the user's browser, never inside the app
    void OnNewWindow(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NewWindowRequestedEventArgs e) { e.Handled = true; OpenUrl(e.Uri); }
    void OnNavStarting(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationStartingEventArgs e)
    { if (e.Uri.StartsWith("http", StringComparison.OrdinalIgnoreCase)) { e.Cancel = true; OpenUrl(e.Uri); } }

    async Task ShowResultsAsync()
    {
        if (_current is null)
        {
            await ShowWebAsync("Results", "No run loaded. Run a baseline or open one from History.", "<html><head><meta name='color-scheme' content='light dark'></head><body style='font-family:Segoe UI;padding:30px'>No results yet.</body></html>");
            return;
        }
        string sub = $"{_current.Profile} · {_current.StartedUtc.ToLocalTime():dd MMM yyyy HH:mm}" + (_baseline is null ? "" : $" · compared with {_baseline.Label}");
        await ShowWebAsync($"Results · {_current.Label}", sub, HtmlReport.Render(_current, _baseline),
            ("⇄ Compare…", false, () => NavHistory.IsChecked = true),
            ("⤓ Export", true, () => NavExport.IsChecked = true));
    }

    readonly ReportOptions _exportOpt = new();
    async Task ShowExportAsync()
    {
        if (_current is null) { await ShowResultsAsync(); WebTitle.Text = "Export report"; return; }
        await ShowWebAsync("Export report", "The preview below is exactly what gets saved.", HtmlReport.Render(_current, _baseline, _exportOpt),
            (_exportOpt.Redact ? "☑ Hide names" : "☐ Hide names", false, () => { _exportOpt.Redact = !_exportOpt.Redact; _ = ShowExportAsync(); }),
            (_exportOpt.IncludeTelemetry ? "☑ Telemetry" : "☐ Telemetry", false, () => { _exportOpt.IncludeTelemetry = !_exportOpt.IncludeTelemetry; _ = ShowExportAsync(); }),
            ("JSON", false, () => Save("json")), ("CSV", false, () => Save("csv")), ("PDF", false, () => Save("pdf")),
            ("⤓ Save HTML", true, () => Save("html")));
    }

    async void Save(string kind)
    {
        if (_current is null) return;
        var dlg = new SaveFileDialog { FileName = $"tether-gpu-baseline-{San(_exportOpt.Redact ? "host-1" : _current.Label)}-{_current.StartedUtc:yyyyMMdd-HHmm}.{kind}", Filter = $"{kind.ToUpper()}|*.{kind}" };
        if (dlg.ShowDialog(this) != true) return;
        switch (kind)
        {
            case "html": await File.WriteAllTextAsync(dlg.FileName, HtmlReport.Render(_current, _baseline, _exportOpt)); break;
            case "json": await File.WriteAllTextAsync(dlg.FileName, ResultJson.Serialize(_current)); break;
            case "csv": await File.WriteAllTextAsync(dlg.FileName, CsvExport.Telemetry(_current)); break;
            case "pdf": await Web.CoreWebView2.PrintToPdfAsync(dlg.FileName); break;
        }
        WebSub.Text = $"Saved {dlg.FileName}";
    }
    static string San(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-').ToArray());

    async Task ShowSourcesAsync()
    {
        var sb = new System.Text.StringBuilder("<html><head><meta name='color-scheme' content='light dark'><style>html,body{background:#fff;color:#1f1f1f}td,th{color:inherit}a{color:#0067b8}@media (prefers-color-scheme: dark){html,body{background:#1c1c1f;color:#ececf1}a{color:#4cc2ff}}</style></head><body style='font-family:Segoe UI;padding:24px'><p>Tether GPU Baseline is built on public guidance and free community tools. Links open in your browser.</p><table style='border-collapse:collapse;width:100%'><tr><th align=left>Source</th><th align=left>Used for</th><th align=left>Credit</th></tr>");
        foreach (var s in Sources.All) sb.Append($"<tr style='border-bottom:1px solid #ddd'><td style='padding:7px'><a href='{s.Url}' target='_blank'>{System.Net.WebUtility.HtmlEncode(s.Title)}</a></td><td>{s.UsedFor}</td><td>{s.Credit}</td></tr>");
        sb.Append("</table></body></html>");
        await ShowWebAsync("Sources & credits", "Every source, what it's used for, and who made it.", sb.ToString());
    }

    // ---------- history ----------
    sealed record HistoryRow(string When, string Label, string Platform, string Gpu, string Mode, string GpuRender, string Verdict, string Path, DateTimeOffset Started);

    void LoadHistory()
    {
        _history.Clear();
        if (Directory.Exists(_opt.RunsDir))
            foreach (var f in Directory.EnumerateFiles(_opt.RunsDir, "baseline.json", SearchOption.AllDirectories))
            {
                try
                {
                    var r = ResultJson.Deserialize(File.ReadAllText(f));
                    var gpu = r.Benchmarks.Blender?.Where(k => k.Key.EndsWith("/total") && !k.Key.StartsWith("CPU")).Select(k => k.Value.SamplesPerMinute).FirstOrDefault();
                    _history.Add(new HistoryRow(r.StartedUtc.ToLocalTime().ToString("dd MMM HH:mm"), r.Label, r.Inventory.Platform, r.Inventory.Gpus.FirstOrDefault()?.Name ?? "-", r.Profile, gpu is > 0 ? $"{gpu:N0}" : "-", Rules.Verdict(r.Findings), f, r.StartedUtc));
                }
                catch { /* skip unreadable */ }
            }
        _history = _history.OrderByDescending(h => h.Started).ToList();
        HistorySub.Text = $"{_history.Count} run(s) in {_opt.RunsDir}. Import JSON from other machines to compare SKUs.";
        ApplyHistoryFilter();
    }

    void ApplyHistoryFilter()
    {
        string q = HistoryFilter.Text.Trim();
        HistoryList.ItemsSource = string.IsNullOrEmpty(q) ? _history : _history.Where(h => $"{h.Label} {h.Gpu} {h.Platform} {h.Verdict}".Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }
    void HistoryFilter_TextChanged(object s, TextChangedEventArgs e) => ApplyHistoryFilter();

    string _sortBy = "When"; bool _sortDesc = true;
    void HistoryHeader_Click(object s, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: not null } h) return;
        string col = h.Column.Header.ToString()!;
        _sortDesc = col == _sortBy ? !_sortDesc : false; _sortBy = col;
        Func<HistoryRow, object> key = col switch { "Label" => r => r.Label, "Platform" => r => r.Platform, "GPU" => r => r.Gpu, "Mode" => r => r.Mode, "GPU render" => r => double.TryParse(r.GpuRender, out var d) ? d : -1, "Verdict" => r => r.Verdict, _ => r => r.Started };
        _history = (_sortDesc ? _history.OrderByDescending(key) : _history.OrderBy(key)).ToList();
        ApplyHistoryFilter();
    }

    void Import_Click(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Baseline JSON|*.json", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        foreach (var f in dlg.FileNames)
        {
            try
            {
                var r = ResultJson.Deserialize(File.ReadAllText(f));
                var dir = System.IO.Path.Combine(_opt.RunsDir, $"import-{r.StartedUtc:yyyyMMdd-HHmmss}-{San(r.Label)}");
                Directory.CreateDirectory(dir);
                File.Copy(f, System.IO.Path.Combine(dir, "baseline.json"), overwrite: true);
            }
            catch (Exception ex) { MessageBox.Show(this, $"{System.IO.Path.GetFileName(f)}: {ex.Message}", "Import failed"); }
        }
        LoadHistory();
    }

    void OpenRun_Click(object s, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryRow h) return;
        _current = ResultJson.Deserialize(File.ReadAllText(h.Path)); _currentDir = System.IO.Path.GetDirectoryName(h.Path); _baseline = null;
        NavResults.IsChecked = true; _ = ShowResultsAsync();
    }

    void Compare_Click(object s, RoutedEventArgs e)
    {
        var sel = HistoryList.SelectedItems.Cast<HistoryRow>().OrderBy(h => h.Started).ToList();
        if (sel.Count != 2) { MessageBox.Show(this, "Select exactly two runs (Ctrl+click). The older one is the baseline.", "Compare"); return; }
        _baseline = ResultJson.Deserialize(File.ReadAllText(sel[0].Path));
        _current = ResultJson.Deserialize(File.ReadAllText(sel[1].Path));
        NavResults.IsChecked = true; _ = ShowResultsAsync();
    }

    static void OpenUrl(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } }
}

/// <summary>Minimal 120-point rolling line chart with an optional limit line.</summary>
sealed class LiveChart
{
    const int N = 120;
    readonly Queue<double> _v = new();
    readonly Polyline _line = new() { StrokeThickness = 2, Stroke = new SolidColorBrush(Color.FromRgb(0x4C, 0xC2, 0xFF)) };
    readonly Line _limit = new() { Stroke = new SolidColorBrush(Color.FromRgb(0xF8, 0x51, 0x49)), StrokeDashArray = new DoubleCollection { 4, 3 }, StrokeThickness = 1 };
    readonly Canvas _canvas = new() { Height = 110, ClipToBounds = true, Margin = new Thickness(0, 8, 0, 0) };
    readonly TextBlock _value = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, Text = "–" };
    readonly string _unit; readonly double? _lim;
    public FrameworkElement Root { get; }

    public LiveChart(string title, string unit, double? limit)
    {
        _unit = unit; _lim = limit;
        _canvas.Children.Add(_line);
        if (limit is not null) _canvas.Children.Add(_limit);
        _canvas.SizeChanged += (_, _) => Redraw();
        Root = new StackPanel { Children = { new TextBlock { Text = title.ToUpperInvariant(), FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xA6)) }, _value, _canvas } };
    }

    public void Clear() { _v.Clear(); _value.Text = "–"; Redraw(); }
    public void Push(double v)
    {
        _v.Enqueue(v); while (_v.Count > N) _v.Dequeue();
        _value.Text = $"{v:0.#} {_unit}";
        _value.Foreground = _lim is not null && v > _lim ? new SolidColorBrush(Color.FromRgb(0xF8, 0x51, 0x49)) : new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xF1));
        Redraw();
    }

    void Redraw()
    {
        double w = _canvas.ActualWidth, h = _canvas.ActualHeight; if (w <= 0) return;
        double max = Math.Max(_unit == "%" ? 100 : 1, Math.Max(_v.DefaultIfEmpty(0).Max(), (_lim ?? 0) * 1.5));
        var pts = new PointCollection(); int i = 0;
        foreach (var v in _v) pts.Add(new Point(w * i++ / (N - 1), h - h * v / max));
        _line.Points = pts;
        if (_lim is not null) { _limit.X1 = 0; _limit.X2 = w; _limit.Y1 = _limit.Y2 = h - h * _lim.Value / max; }
    }
}
