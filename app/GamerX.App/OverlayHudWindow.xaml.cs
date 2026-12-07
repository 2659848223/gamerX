using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GamerX.App.Services;

namespace GamerX.App;

/// <summary>
/// Hardware-accelerated click-through always-on-top transparent WPF HUD overlay.
/// Never steals foreground focus (WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_TOPMOST),
/// excludes itself from DXGI capture (WDA_EXCLUDEFROMCAPTURE), actively re-asserts topmost Z-order
/// above windowed / borderless-fullscreen game windows, and anchors to the active game window rect.
/// </summary>
public partial class OverlayHudWindow : Window
{
    private const int GwlExstyle = -20;
    private const int WsExTopmost = 0x00000008;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolwindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoactivate = 0x08000000;

    private const int WmMouseactivate = 0x0021;
    private const int MaNoactivate = 3;
    private const int WmNchittest = 0x0084;
    private const int Httransparent = -1;

    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNoredraw = 0x0008;
    private const uint SwpNoactivate = 0x0010;
    private const uint SwpFramechanged = 0x0020;
    private const uint SwpShowwindow = 0x0040;
    private const uint SwpNoownerzorder = 0x0200;

    private const uint GwHwndprev = 3;
    private const uint WdaExcludefromcapture = 0x00000011;
    private const uint SpiGetworkarea = 0x0030;
    private const int DwmwaExtendedFrameBounds = 9;

    private static readonly nint HwndTopmost = new(-1);
    private static readonly nint HwndNotopmost = new(-2);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(nint hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(nint hwnd, int index, int newStyle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out Win32Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint action, uint param, out Win32Rect rect, uint winIni);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out Win32Rect rect, int cbAttribute);

    private static readonly SolidColorBrush DarkKeyIdleBg = new(Color.FromRgb(0x1E, 0x29, 0x3B));
    private static readonly SolidColorBrush DarkKeyIdleBorder = new(Color.FromRgb(0x33, 0x41, 0x55));
    private static readonly SolidColorBrush DarkKeyIdleFg = new(Color.FromRgb(0x94, 0xA3, 0xB8));

    private static readonly SolidColorBrush LightKeyIdleBg = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
    private static readonly SolidColorBrush LightKeyIdleBorder = new(Color.FromRgb(0xCB, 0xD5, 0xE1));
    private static readonly SolidColorBrush LightKeyIdleFg = new(Color.FromRgb(0x47, 0x55, 0x69));

    private static readonly SolidColorBrush KeyActiveBg = new(Color.FromRgb(0x25, 0x63, 0xEB));
    private static readonly SolidColorBrush KeyActiveBorder = new(Color.FromRgb(0x60, 0xA5, 0xFA));

    private SolidColorBrush _keyIdleBg = DarkKeyIdleBg;
    private SolidColorBrush _keyIdleBorder = DarkKeyIdleBorder;
    private SolidColorBrush _keyIdleFg = DarkKeyIdleFg;

    private readonly Queue<Point> _radarTrail = new();
    private readonly DispatcherTimer _topmostTimer;
    private Func<nint>? _targetWindowProvider;
    private nint _cachedTargetHwnd;
    private DateTime _lastTargetLookupUtc = DateTime.MinValue;
    private string _anchor = "TopLeft";
    private int _offsetX = 24;
    private int _offsetY = 24;
    private string? _cachedBgImagePath;
    private BitmapImage? _cachedBgImage;
    private int _lastDx;
    private int _lastDy;
    private int _lastWheel;
    private string[] _lastKeys = Array.Empty<string>();

    public OverlayHudWindow()
    {
        InitializeComponent();
        _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _topmostTimer.Tick += (_, _) => EnsureTopmostAndPosition(forceReposition: false);
        SourceInitialized += OnSourceInitialized;
        ContentRendered += (_, _) =>
        {
            EnsureTopmostAndPosition(forceReposition: true);
            _topmostTimer.Start();
        };
        SizeChanged += (_, _) => EnsureTopmostAndPosition(forceReposition: true);
        Closed += (_, _) => _topmostTimer.Stop();
    }

    public void SetTargetWindowProvider(Func<nint>? provider)
    {
        _targetWindowProvider = provider;
        _cachedTargetHwnd = nint.Zero;
        _lastTargetLookupUtc = DateTime.MinValue;
        EnsureTopmostAndPosition(forceReposition: true);
    }

    public void InvalidateTargetWindow()
    {
        _cachedTargetHwnd = nint.Zero;
        _lastTargetLookupUtc = DateTime.MinValue;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != nint.Zero)
        {
            if (HwndSource.FromHwnd(hwnd) is HwndSource src)
                src.AddHook(WndProc);

            int ex = GetWindowLong(hwnd, GwlExstyle);
            SetWindowLong(hwnd, GwlExstyle,
                ex | WsExTopmost | WsExTransparent | WsExLayered | WsExToolwindow | WsExNoactivate);

            // Exclude HUD from DXGI screen capture so the AI model never sees its own overlay.
            try { SetWindowDisplayAffinity(hwnd, WdaExcludefromcapture); } catch { }

            SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0,
                SwpNomove | SwpNosize | SwpNoactivate | SwpFramechanged | SwpNoownerzorder);
        }
        EnsureTopmostAndPosition(forceReposition: true);
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmMouseactivate)
        {
            handled = true;
            return new nint(MaNoactivate);
        }
        if (msg == WmNchittest)
        {
            handled = true;
            return new nint(Httransparent);
        }
        return nint.Zero;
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

        ApplyBackground(cfg);
        UpdateTelemetry(_lastDx, _lastDy, _lastWheel, _lastKeys);

        UpdateLayout();
        Reposition();
    }

    private void ApplyBackground(CoreConfig cfg)
    {
        string mode = string.IsNullOrWhiteSpace(cfg.HudBackgroundMode) ? "Dark" : cfg.HudBackgroundMode.Trim();
        double bgOpacity = Math.Clamp(cfg.HudBackgroundOpacity, 0.0, 1.0);
        byte alpha = (byte)Math.Round(bgOpacity * 255.0);

        bool isLight = false;
        bool isTransparent = mode.Equals("Transparent", StringComparison.OrdinalIgnoreCase);

        if (isTransparent)
        {
            HudCard.Background = Brushes.Transparent;
            HudCard.BorderBrush = Brushes.Transparent;
            HudCardShadow.Opacity = 0.0;
        }
        else if (mode.Equals("Image", StringComparison.OrdinalIgnoreCase))
        {
            var img = LoadCachedBgImage(cfg.HudBackgroundImagePath);
            if (img != null)
            {
                var brush = new ImageBrush(img)
                {
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center,
                    Opacity = Math.Clamp(bgOpacity, 0.05, 1.0)
                };
                HudCard.Background = brush;
                HudCard.BorderBrush = new SolidColorBrush(Color.FromArgb(Math.Max((byte)90, alpha), 0x47, 0x55, 0x69));
                HudCardShadow.Opacity = 0.35 * bgOpacity;
            }
            else
            {
                HudCard.Background = new SolidColorBrush(Color.FromArgb(alpha, 0x0B, 0x11, 0x20));
                HudCard.BorderBrush = new SolidColorBrush(Color.FromArgb(alpha, 0x47, 0x55, 0x69));
                HudCardShadow.Opacity = 0.35 * bgOpacity;
            }
        }
        else if (mode.Equals("Light", StringComparison.OrdinalIgnoreCase))
        {
            isLight = true;
            HudCard.Background = new SolidColorBrush(Color.FromArgb(alpha, 0xF8, 0xFA, 0xFC));
            HudCard.BorderBrush = new SolidColorBrush(Color.FromArgb(Math.Max((byte)110, alpha), 0xCB, 0xD5, 0xE1));
            HudCardShadow.Opacity = 0.22 * bgOpacity;
        }
        else if (mode.Equals("Custom", StringComparison.OrdinalIgnoreCase))
        {
            Color baseColor = ParseHexColor(cfg.HudBackgroundColor, Color.FromRgb(0x0B, 0x11, 0x20));
            double luminance = 0.299 * baseColor.R + 0.587 * baseColor.G + 0.114 * baseColor.B;
            isLight = luminance >= 165.0 && bgOpacity >= 0.35;
            HudCard.Background = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
            HudCard.BorderBrush = isLight
                ? new SolidColorBrush(Color.FromArgb(Math.Max((byte)100, alpha), 0xCB, 0xD5, 0xE1))
                : new SolidColorBrush(Color.FromArgb(Math.Max((byte)90, alpha), 0x47, 0x55, 0x69));
            HudCardShadow.Opacity = (isLight ? 0.22 : 0.35) * bgOpacity;
        }
        else // Dark
        {
            HudCard.Background = new SolidColorBrush(Color.FromArgb(alpha, 0x0B, 0x11, 0x20));
            HudCard.BorderBrush = new SolidColorBrush(Color.FromArgb(Math.Max((byte)80, alpha), 0x47, 0x55, 0x69));
            HudCardShadow.Opacity = 0.35 * bgOpacity;
        }

        // Adapt inner sections, typography & idle keycaps to match background theme
        if (isLight)
        {
            byte subAlpha = (byte)Math.Round(Math.Clamp(bgOpacity * 0.92, 0.25, 0.95) * 255.0);
            var subBg = new SolidColorBrush(Color.FromArgb(subAlpha, 0xFF, 0xFF, 0xFF));
            var subBorder = new SolidColorBrush(Color.FromArgb(Math.Max((byte)120, subAlpha), 0xCB, 0xD5, 0xE1));
            HudThoughtSection.Background = subBg;
            HudThoughtSection.BorderBrush = subBorder;
            HudActionsSection.Background = subBg;
            HudActionsSection.BorderBrush = subBorder;
            HudRadarSection.Background = subBg;
            HudRadarSection.BorderBrush = subBorder;

            HudHeaderText.Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
            HudThoughtText.Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B));
            var titleBrush = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
            HudThoughtTitle.Foreground = titleBrush;
            HudActionsTitle.Foreground = titleBrush;
            HudRadarTitle.Foreground = titleBrush;
            HudMouseText.Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));

            HudCountBadge.Background = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
            HudCountBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
            HudCountText.Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));

            HudRadarRing.Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
            HudRadarRing.BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));

            _keyIdleBg = LightKeyIdleBg;
            _keyIdleBorder = LightKeyIdleBorder;
            _keyIdleFg = LightKeyIdleFg;
        }
        else if (isTransparent)
        {
            byte subAlpha = (byte)Math.Round(Math.Clamp(bgOpacity * 0.45, 0.0, 0.55) * 255.0);
            var subBg = subAlpha == 0
                ? Brushes.Transparent
                : (Brush)new SolidColorBrush(Color.FromArgb(subAlpha, 0x0B, 0x11, 0x20));
            var subBorder = subAlpha == 0
                ? Brushes.Transparent
                : (Brush)new SolidColorBrush(Color.FromArgb((byte)Math.Min(255, subAlpha + 30), 0x47, 0x55, 0x69));

            HudThoughtSection.Background = subBg;
            HudThoughtSection.BorderBrush = subBorder;
            HudActionsSection.Background = subBg;
            HudActionsSection.BorderBrush = subBorder;
            HudRadarSection.Background = subBg;
            HudRadarSection.BorderBrush = subBorder;

            HudHeaderText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
            HudThoughtText.Foreground = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
            var titleBrush = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
            HudThoughtTitle.Foreground = titleBrush;
            HudActionsTitle.Foreground = titleBrush;
            HudRadarTitle.Foreground = titleBrush;
            HudMouseText.Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));

            HudCountBadge.Background = new SolidColorBrush(Color.FromArgb(0x70, 0x0F, 0x17, 0x2A));
            HudCountBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x47, 0x55, 0x69));
            HudCountText.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));

            HudRadarRing.Background = new SolidColorBrush(Color.FromArgb(0x66, 0x0B, 0x11, 0x20));
            HudRadarRing.BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, 0x47, 0x55, 0x69));

            _keyIdleBg = new SolidColorBrush(Color.FromArgb(0x88, 0x1E, 0x29, 0x3B));
            _keyIdleBorder = new SolidColorBrush(Color.FromArgb(0xAA, 0x47, 0x55, 0x69));
            _keyIdleFg = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        }
        else
        {
            bool isImage = mode.Equals("Image", StringComparison.OrdinalIgnoreCase);
            byte subAlpha = isImage
                ? (byte)0xB0
                : (byte)Math.Round(Math.Clamp(bgOpacity * 0.88, 0.15, 0.92) * 255.0);
            var subBg = new SolidColorBrush(Color.FromArgb(subAlpha, 0x16, 0x20, 0x33));
            var subBorder = new SolidColorBrush(Color.FromArgb(Math.Max((byte)70, subAlpha), 0x26, 0x34, 0x4C));

            HudThoughtSection.Background = subBg;
            HudThoughtSection.BorderBrush = subBorder;
            HudActionsSection.Background = subBg;
            HudActionsSection.BorderBrush = subBorder;
            HudRadarSection.Background = subBg;
            HudRadarSection.BorderBrush = subBorder;

            HudHeaderText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
            HudThoughtText.Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0));
            var titleBrush = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
            HudThoughtTitle.Foreground = titleBrush;
            HudActionsTitle.Foreground = titleBrush;
            HudRadarTitle.Foreground = titleBrush;
            HudMouseText.Foreground = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));

            HudCountBadge.Background = new SolidColorBrush(Color.FromArgb(Math.Max((byte)120, subAlpha), 0x1E, 0x29, 0x3B));
            HudCountBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));
            HudCountText.Foreground = new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));

            HudRadarRing.Background = new SolidColorBrush(Color.FromArgb(Math.Max((byte)150, subAlpha), 0x0B, 0x11, 0x20));
            HudRadarRing.BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55));

            _keyIdleBg = DarkKeyIdleBg;
            _keyIdleBorder = DarkKeyIdleBorder;
            _keyIdleFg = DarkKeyIdleFg;
        }
    }

    private BitmapImage? LoadCachedBgImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _cachedBgImagePath = null;
            _cachedBgImage = null;
            return null;
        }
        if (string.Equals(_cachedBgImagePath, path, StringComparison.OrdinalIgnoreCase) && _cachedBgImage != null)
            return _cachedBgImage;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            _cachedBgImagePath = path;
            _cachedBgImage = bmp;
            return bmp;
        }
        catch
        {
            _cachedBgImagePath = null;
            _cachedBgImage = null;
            return null;
        }
    }

    public static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        try
        {
            var obj = ColorConverter.ConvertFromString(s);
            if (obj is Color c) return c;
        }
        catch { }
        return fallback;
    }

    public void Reposition() => EnsureTopmostAndPosition(forceReposition: true);

    private nint ResolveTargetWindow()
    {
        if (_targetWindowProvider == null) return nint.Zero;
        if (_cachedTargetHwnd != nint.Zero && IsWindow(_cachedTargetHwnd) && IsWindowVisible(_cachedTargetHwnd))
            return _cachedTargetHwnd;

        var now = DateTime.UtcNow;
        if ((now - _lastTargetLookupUtc).TotalMilliseconds < 1200)
            return nint.Zero;

        _lastTargetLookupUtc = now;
        try { _cachedTargetHwnd = _targetWindowProvider(); }
        catch { _cachedTargetHwnd = nint.Zero; }
        return _cachedTargetHwnd;
    }

    private static bool TryGetWindowBounds(nint hwnd, out Win32Rect rect)
    {
        rect = default;
        if (hwnd == nint.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;

        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out rect, Marshal.SizeOf<Win32Rect>()) == 0 &&
            rect.Width >= 200 && rect.Height >= 150)
            return true;

        return GetWindowRect(hwnd, out rect) && rect.Width >= 200 && rect.Height >= 150;
    }

    private static bool IsWindowAboveMe(nint myHwnd, nint otherHwnd)
    {
        if (myHwnd == nint.Zero || otherHwnd == nint.Zero || myHwnd == otherHwnd)
            return false;
        nint cur = GetWindow(myHwnd, GwHwndprev);
        int guard = 0;
        while (cur != nint.Zero && guard++ < 512)
        {
            if (cur == otherHwnd) return true;
            cur = GetWindow(cur, GwHwndprev);
        }
        return false;
    }

    private void EnsureTopmostAndPosition(bool forceReposition)
    {
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero)
        {
            // Pre-handle fallback using WPF DIPs
            var wa = SystemParameters.WorkArea;
            double w = ActualWidth > 0 ? ActualWidth : 372 * HudScaleTransform.ScaleX;
            double h = ActualHeight > 0 ? ActualHeight : 260 * HudScaleTransform.ScaleY;
            Left = _anchor is "TopRight" or "BottomRight" ? wa.Right - w - _offsetX : wa.Left + _offsetX;
            Top = _anchor is "BottomLeft" or "BottomRight" ? wa.Bottom - h - _offsetY : wa.Top + _offsetY;
            return;
        }

        // Re-ensure extended styles in case Windows/WPF dropped any flag
        int ex = GetWindowLong(hwnd, GwlExstyle);
        const int requiredEx = WsExTopmost | WsExTransparent | WsExLayered | WsExToolwindow | WsExNoactivate;
        bool missingTopmost = (ex & WsExTopmost) == 0;
        if ((ex & requiredEx) != requiredEx)
            SetWindowLong(hwnd, GwlExstyle, ex | requiredEx);

        nint targetHwnd = ResolveTargetWindow();
        if (!TryGetWindowBounds(targetHwnd, out Win32Rect anchorRect))
        {
            if (!SystemParametersInfo(SpiGetworkarea, 0, out anchorRect, 0))
                anchorRect = new Win32Rect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        }

        if (!GetWindowRect(hwnd, out Win32Rect myRect))
            return;

        double dpiScale = 1.0;
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi >= 96) dpiScale = dpi / 96.0;
        }
        catch { }

        int myW = myRect.Width > 0 ? myRect.Width : (int)Math.Round(372 * HudScaleTransform.ScaleX * dpiScale);
        int myH = myRect.Height > 0 ? myRect.Height : (int)Math.Round(260 * HudScaleTransform.ScaleY * dpiScale);
        int padX = (int)Math.Round(_offsetX * dpiScale);
        int padY = (int)Math.Round(_offsetY * dpiScale);

        int desiredX = _anchor is "TopRight" or "BottomRight"
            ? anchorRect.Right - myW - padX
            : anchorRect.Left + padX;
        int desiredY = _anchor is "BottomLeft" or "BottomRight"
            ? anchorRect.Bottom - myH - padY
            : anchorRect.Top + padY;

        // Clamp inside anchor bounds so the HUD stays visible even on small game windows
        int maxX = Math.Max(anchorRect.Left, anchorRect.Right - myW);
        int maxY = Math.Max(anchorRect.Top, anchorRect.Bottom - myH);
        desiredX = Math.Clamp(desiredX, anchorRect.Left, maxX);
        desiredY = Math.Clamp(desiredY, anchorRect.Top, maxY);

        bool posChanged = forceReposition ||
                          Math.Abs(desiredX - myRect.Left) > 1 ||
                          Math.Abs(desiredY - myRect.Top) > 1;

        nint fgHwnd = GetForegroundWindow();
        bool coveredByGame = IsWindowAboveMe(hwnd, targetHwnd);
        bool coveredByFg = IsWindowAboveMe(hwnd, fgHwnd);
        bool needsTopmost = missingTopmost || coveredByGame || coveredByFg || forceReposition;

        if (!posChanged && !needsTopmost)
            return;

        uint flags = SwpNosize | SwpNoactivate | SwpNoownerzorder;
        if (!posChanged) flags |= SwpNomove;
        if (!IsWindowVisible(hwnd)) flags |= SwpShowwindow;

        SetWindowPos(hwnd, HwndTopmost, desiredX, desiredY, 0, 0, flags);

        // If a borderless-fullscreen window still sits above us because Win32 treated HWND_TOPMOST
        // on an already-topmost window as a no-op, cycle NOTOPMOST -> TOPMOST to punch through cleanly.
        if ((coveredByGame && IsWindowAboveMe(hwnd, targetHwnd)) ||
            (coveredByFg && IsWindowAboveMe(hwnd, fgHwnd)))
        {
            SetWindowPos(hwnd, HwndNotopmost, 0, 0, 0, 0,
                SwpNomove | SwpNosize | SwpNoactivate | SwpNoownerzorder | SwpNoredraw);
            SetWindowPos(hwnd, HwndTopmost, desiredX, desiredY, 0, 0, flags);
        }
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
        _lastDx = dx;
        _lastDy = dy;
        _lastWheel = wheel;
        _lastKeys = keys ?? Array.Empty<string>();
        var active = new HashSet<string>(_lastKeys, StringComparer.OrdinalIgnoreCase);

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

    private void SetKeyVisual(Border bd, bool active)
    {
        bd.Background = active ? KeyActiveBg : _keyIdleBg;
        bd.BorderBrush = active ? KeyActiveBorder : _keyIdleBorder;
        if (bd.Child is TextBlock tb)
            tb.Foreground = active ? Brushes.White : _keyIdleFg;
    }
}
