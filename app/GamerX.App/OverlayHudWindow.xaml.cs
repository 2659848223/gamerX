using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using GamerX.App.Services;

namespace GamerX.App;

/// <summary>
/// Hardware-accelerated click-through always-on-top transparent WPF HUD overlay.
/// Never steals foreground focus (WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW)
/// and works across both Local Mode and Remote Server Mode.
/// </summary>
public partial class OverlayHudWindow : Window
{
    private const int GwlExstyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const int WsExToolwindow = 0x00000080;
    private const int WsExNoactivate = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(nint hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(nint hwnd, int index, int newStyle);

    private static readonly SolidColorBrush KeyIdleBg = new(Color.FromRgb(0x1E, 0x29, 0x3B));
    private static readonly SolidColorBrush KeyIdleBorder = new(Color.FromRgb(0x33, 0x41, 0x55));
    private static readonly SolidColorBrush KeyIdleFg = new(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly SolidColorBrush KeyActiveBg = new(Color.FromRgb(0x25, 0x63, 0xEB));
    private static readonly SolidColorBrush KeyActiveBorder = new(Color.FromRgb(0x60, 0xA5, 0xFA));

    private readonly Queue<Point> _radarTrail = new();
    private string _anchor = "TopLeft";
    private int _offsetX = 24;
    private int _offsetY = 24;

    public OverlayHudWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => Reposition();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            int ex = GetWindowLong(hwnd, GwlExstyle);
            SetWindowLong(hwnd, GwlExstyle, ex | WsExTransparent | WsExLayered | WsExToolwindow | WsExNoactivate);
        }
        Reposition();
    }

    public void ApplyConfig(CoreConfig cfg)
    {
        Opacity = Math.Clamp(cfg.HudOpacity, 0.20, 1.0);
        double scale = Math.Clamp(cfg.HudScale, 0.6, 1.6);
        HudScaleTransform.ScaleX = scale;
        HudScaleTransform.ScaleY = scale;

        _anchor = string.IsNullOrWhiteSpace(cfg.HudAnchor) ? "TopLeft" : cfg.HudAnchor;
        _offsetX = Math.Clamp(cfg.HudOffsetX, 0, 1200);
        _offsetY = Math.Clamp(cfg.HudOffsetY, 0, 800);

        HudStatsRow.Visibility = cfg.HudShowStats ? Visibility.Visible : Visibility.Collapsed;
        HudThoughtSection.Visibility = cfg.HudShowThought ? Visibility.Visible : Visibility.Collapsed;
        HudActionsSection.Visibility = cfg.HudShowActions ? Visibility.Visible : Visibility.Collapsed;
        HudRadarSection.Visibility = cfg.HudShowMouseRadar ? Visibility.Visible : Visibility.Collapsed;
        HudActionsSection.Margin = cfg.HudShowMouseRadar ? new Thickness(0, 0, 8, 0) : new Thickness(0);
        HudActionsRow.Visibility = (cfg.HudShowActions || cfg.HudShowMouseRadar) ? Visibility.Visible : Visibility.Collapsed;

        UpdateLayout();
        Reposition();
    }

    public void Reposition()
    {
        var wa = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : 372 * HudScaleTransform.ScaleX;
        double h = ActualHeight > 0 ? ActualHeight : 260 * HudScaleTransform.ScaleY;

        Left = _anchor switch
        {
            "TopRight" or "BottomRight" => wa.Right - w - _offsetX,
            _ => wa.Left + _offsetX
        };
        Top = _anchor switch
        {
            "BottomLeft" or "BottomRight" => wa.Bottom - h - _offsetY,
            _ => wa.Top + _offsetY
        };
    }

    public void SetStatus(string label, Color dotColor)
    {
        HudHeaderText.Text = label;
        HudStatusDot.Background = new SolidColorBrush(dotColor);
    }

    public void SetExecutedCount(long count)
    {
        HudCountText.Text = $"已执行 {count} 次";
    }

    public void SetThought(string? thought)
    {
        HudThoughtText.Text = string.IsNullOrWhiteSpace(thought) ? "等待模型思考..." : thought.Trim();
    }

    public void UpdateTelemetry(int dx, int dy, int wheel, string[] keys)
    {
        var active = new HashSet<string>(keys ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        SetKeyVisual(KeyW, active.Contains("W"));
        SetKeyVisual(KeyA, active.Contains("A"));
        SetKeyVisual(KeyS, active.Contains("S"));
        SetKeyVisual(KeyD, active.Contains("D"));
        SetKeyVisual(KeyLB, active.Contains("LB"));
        SetKeyVisual(KeyRB, active.Contains("RB"));
        SetKeyVisual(KeyShift, active.Contains("LeftShift") || active.Contains("RightShift") || active.Contains("Shift"));
        SetKeyVisual(KeySpace, active.Contains("Space"));

        // Show any additional active keys (E, F, Tab, Esc, etc.) as crisp mini badges
        HudExtraKeysPanel.Children.Clear();
        foreach (string k in active)
        {
            if (IsBuiltInKey(k)) continue;
            HudExtraKeysPanel.Children.Add(new Border
            {
                Background = KeyActiveBg,
                BorderBrush = KeyActiveBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(0, 2, 4, 0),
                Child = new TextBlock
                {
                    Text = k,
                    FontSize = 10,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White
                }
            });
        }

        // Update mouse movement radar vector & fading trail
        const double center = 34.0;
        const double maxR = 26.0;
        double sx = dx * 0.45;
        double sy = dy * 0.45;
        double len = Math.Sqrt(sx * sx + sy * sy);
        if (len > maxR && len > 0.001)
        {
            sx = sx / len * maxR;
            sy = sy / len * maxR;
        }
        double tx = center + sx;
        double ty = center + sy;

        HudRadarVector.X2 = tx;
        HudRadarVector.Y2 = ty;
        Canvas.SetLeft(HudRadarDot, tx - 3.5);
        Canvas.SetTop(HudRadarDot, ty - 3.5);

        _radarTrail.Enqueue(new Point(tx, ty));
        while (_radarTrail.Count > 10) _radarTrail.Dequeue();
        HudRadarTrail.Points = new PointCollection(_radarTrail);

        HudMouseText.Text = wheel != 0 ? $"{dx}, {dy} · W{wheel}" : $"{dx}, {dy}";
    }

    public void ResetState(string? gameName = null)
    {
        SetStatus(string.IsNullOrWhiteSpace(gameName) ? "gamerX · 待机" : $"{gameName} · 待机", Color.FromRgb(0x94, 0xA3, 0xB8));
        SetExecutedCount(0);
        SetThought(null);
        _radarTrail.Clear();
        HudRadarTrail.Points = new PointCollection();
        UpdateTelemetry(0, 0, 0, Array.Empty<string>());
    }

    private static bool IsBuiltInKey(string k) =>
        k.Equals("W", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("A", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("S", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("D", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("LB", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("RB", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("LeftShift", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("RightShift", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("Shift", StringComparison.OrdinalIgnoreCase) ||
        k.Equals("Space", StringComparison.OrdinalIgnoreCase);

    private static void SetKeyVisual(Border bd, bool active)
    {
        bd.Background = active ? KeyActiveBg : KeyIdleBg;
        bd.BorderBrush = active ? KeyActiveBorder : KeyIdleBorder;
        if (bd.Child is TextBlock tb)
            tb.Foreground = active ? Brushes.White : KeyIdleFg;
    }
}
