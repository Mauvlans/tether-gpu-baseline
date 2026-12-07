using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Tether.GpuBaseline.App;

/// <summary>
/// Full-screen synthetic display load so the RDP encoder has real work: every frame changes.
/// colour-sweep: full-screen hue cycling + gradients (stresses colour/chroma)
/// motion: many fast-moving coloured bars and circles (stresses motion/encode)
/// text-scroll: dense small coloured text scrolling (stresses text clarity; where 4:4:4 matters)
/// </summary>
sealed class DisplayLoadWindow : Window
{
    readonly string _scene;
    readonly Canvas _c = new() { Background = Brushes.Black };
    readonly DateTime _start = DateTime.UtcNow;
    readonly List<(Shape s, double vx, double vy)> _movers = new();
    readonly TextBlock _hud = new() { Foreground = Brushes.White, FontSize = 18, FontFamily = new FontFamily("Consolas"), Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), Padding = new Thickness(8) };
    readonly StackPanel _text = new();
    int _frames;
    readonly Random _rnd = new(42);

    public DisplayLoadWindow(string scene, TimeSpan duration)
    {
        _scene = scene;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized; Topmost = true;
        ShowActivated = true; Cursor = System.Windows.Input.Cursors.None;
        Content = _c;
        Loaded += (_, _) => Build();
        CompositionTarget.Rendering += OnFrame;
        Closed += (_, _) => CompositionTarget.Rendering -= OnFrame;
        Duration = duration;
    }

    public TimeSpan Duration { get; }

    void Build()
    {
        double w = ActualWidth, h = ActualHeight;
        if (_scene == "motion")
            for (int i = 0; i < 80; i++)
            {
                Shape s = i % 2 == 0 ? new Rectangle { Width = 40 + _rnd.Next(160), Height = 20 + _rnd.Next(80) } : new Ellipse { Width = 30 + _rnd.Next(120), Height = 30 + _rnd.Next(120) };
                s.Fill = new SolidColorBrush(Color.FromRgb((byte)_rnd.Next(256), (byte)_rnd.Next(256), (byte)_rnd.Next(256)));
                Canvas.SetLeft(s, _rnd.NextDouble() * w); Canvas.SetTop(s, _rnd.NextDouble() * h);
                _c.Children.Add(s);
                _movers.Add((s, (_rnd.NextDouble() - 0.5) * 30, (_rnd.NextDouble() - 0.5) * 30));
            }
        if (_scene == "text-scroll")
        {
            var colours = new[] { Brushes.Red, Brushes.Lime, Brushes.DeepSkyBlue, Brushes.Yellow, Brushes.Magenta, Brushes.White, Brushes.Orange, Brushes.Cyan };
            for (int i = 0; i < 400; i++)
                _text.Children.Add(new TextBlock { Text = $"{i:0000}  The quick brown fox jumps over the lazy dog 0123456789 ~!@#$%^&*() Tether GPU Baseline text clarity test {new string('▒', i % 20)}", Foreground = colours[i % colours.Length], FontSize = 11 + i % 4, FontFamily = new FontFamily(i % 2 == 0 ? "Segoe UI" : "Consolas") });
            _c.Children.Add(_text);
        }
        _c.Children.Add(_hud);
    }

    void OnFrame(object? sender, EventArgs e)
    {
        _frames++;
        double t = (DateTime.UtcNow - _start).TotalSeconds;
        double w = ActualWidth, h = ActualHeight;
        switch (_scene)
        {
            case "colour-sweep":
                var c1 = Hsv(t * 90 % 360); var c2 = Hsv((t * 90 + 180) % 360);
                _c.Background = new LinearGradientBrush(c1, c2, new Point(0.5 + 0.5 * Math.Sin(t), 0), new Point(0.5 - 0.5 * Math.Sin(t), 1));
                break;
            case "motion":
                _c.Background = new SolidColorBrush(Hsv(t * 20 % 360, 0.4, 0.25));
                for (int i = 0; i < _movers.Count; i++)
                {
                    var (s, vx, vy) = _movers[i];
                    double x = Canvas.GetLeft(s) + vx, y = Canvas.GetTop(s) + vy;
                    if (x < 0 || x > w - s.Width) vx = -vx;
                    if (y < 0 || y > h - s.Height) vy = -vy;
                    Canvas.SetLeft(s, Math.Clamp(x, 0, w)); Canvas.SetTop(s, Math.Clamp(y, 0, h));
                    _movers[i] = (s, vx, vy);
                }
                break;
            case "text-scroll":
                _c.Background = Brushes.Black;
                Canvas.SetTop(_text, -(t * 240 % Math.Max(1, _text.ActualHeight - h)));
                break;
        }
        _hud.Text = $"Tether GPU Baseline · display test: {_scene} · {Math.Max(0, Duration.TotalSeconds - t):0}s left · local render {(_frames / Math.Max(t, 0.01)):0} fps";
        Canvas.SetLeft(_hud, 20); Canvas.SetTop(_hud, 20);
    }

    static Color Hsv(double hue, double s = 1, double v = 1)
    {
        double c = v * s, x = c * (1 - Math.Abs(hue / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = hue switch { < 60 => (c, x, 0d), < 120 => (x, c, 0d), < 180 => (0d, c, x), < 240 => (0d, x, c), < 300 => (x, 0d, c), _ => (c, 0d, x) };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }

    /// <summary>Run a scene on the UI thread for the duration; cancellable.</summary>
    public static Task ShowAsync(System.Windows.Threading.Dispatcher ui, string scene, TimeSpan duration, CancellationToken ct) =>
        ui.InvokeAsync(async () =>
        {
            var w = new DisplayLoadWindow(scene, duration);
            w.Show();
            try { await Task.Delay(duration, ct); }
            finally { w.Close(); }
        }).Task.Unwrap();
}
