using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace GamerX.App;

public partial class MonitorPopupWindow : Window
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    public MonitorPopupWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != nint.Zero)
            {
                int round = DwmwcpRound;
                try { DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int)); } catch { }
            }
        };
    }

    public void SetFullThoughtText(string fullText)
    {
        ThoughtLogBox.Text = fullText;
        ThoughtLogBox.ScrollToEnd();
    }

    public void AppendThoughtLine(string formattedLine)
    {
        ThoughtLogBox.AppendText(formattedLine);
        ThoughtLogBox.ScrollToEnd();
    }

    public void ClearThoughts()
    {
        ThoughtLogBox.Clear();
    }

    public void SetExecutedCount(long count)
    {
        ExecutedCountText.Text = $"已执行 {count} 次";
        if (count > 0)
        {
            ExecutedCountBadge.Background = (Brush)FindResource("AccentSoftBg");
            ExecutedCountBadge.BorderBrush = (Brush)FindResource("AccentSoftBorder");
            ExecutedCountText.Foreground = (Brush)FindResource("AccentSoftText");
        }
        else
        {
            ExecutedCountBadge.Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
            ExecutedCountBadge.BorderBrush = (Brush)FindResource("BorderSubtle");
            ExecutedCountText.Foreground = (Brush)FindResource("TextSecondary");
        }
    }

    public void UpdateTelemetry(int dx, int dy, int wheel, string[] keys)
    {
        MouseDeltaText.Text = $"鼠标 Δ({dx}, {dy}) · 滚轮 {wheel}";
        ActiveKeysPanel.Children.Clear();
        if (keys == null || keys.Length == 0)
        {
            ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
        }
        else
        {
            foreach (var k in keys)
                ActiveKeysPanel.Children.Add(MakeKeyCap(k, active: true));
        }

        // Update mini mouse movement radar vector (clamped into circle radius 28px)
        const double center = 35.5;
        const double maxR = 27.0;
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
        RadarVectorLine.X2 = tx;
        RadarVectorLine.Y2 = ty;
        Canvas.SetLeft(RadarDot, tx - 3.5);
        Canvas.SetTop(RadarDot, ty - 3.5);
    }

    private Border MakeKeyCap(string text, bool active) => new()
    {
        Background = active ? (Brush)FindResource("AccentGradient") : new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
        BorderBrush = active ? Brushes.Transparent : (Brush)FindResource("BorderSubtle"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(7),
        Padding = new Thickness(10, 3.5, 10, 3.5),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = active ? Brushes.White : (Brush)FindResource("TextMuted")
        }
    };

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
