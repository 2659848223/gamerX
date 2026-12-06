using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GamerX.App.Abstractions;
using GamerX.App.Interop;
using GamerX.App.Services;
using Microsoft.Win32;

namespace GamerX.App;

public partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string pszPath, uint dwFileAttributes, out ShFileInfo psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private readonly Dictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const uint PreviewWidth = 960;
    private const uint PreviewHeight = 540;

    private IGameControlEngine? _engine;
    private IWorkspaceStore _store = null!;
    private IPromptAssembler _promptAssembler = new Lumine2PromptAssembler();
    private ModelLibraryService _modelLib = null!;
    private readonly DispatcherTimer _uiTimer;

    private List<GameProfile> _games = new();
    private List<ActivityTask> _tasks = new();
    private List<KeymapGroup> _keymaps = new();
    private List<ServerProfile> _servers = new();
    private List<LocalModelEntry> _localModels = new();
    private List<RemoteModelEntry> _remoteModels = new();
    private List<UnifiedModelOption> _unifiedModels = new();
    private List<LocalModelEntry> _localProjectors = new();
    private List<RemoteModelEntry> _remoteProjectors = new();
    private List<UnifiedModelOption> _unifiedProjectors = new();
    private List<string> _supportedKeys = new();
    private RemoteModelEntry? _remoteProjector;

    // Two-step delete mode (click Delete -> show checkboxes -> confirm)
    private bool _gameDeleteMode;
    private bool _taskDeleteMode;
    private bool _keymapDeleteMode;
    private bool _serverDeleteMode;

    private readonly HashSet<string> _selectedGameIds = new();
    private readonly HashSet<string> _selectedTaskIds = new();
    private readonly HashSet<string> _selectedKeymapIds = new();
    private readonly HashSet<string> _selectedServerIds = new();

    private GameProfile? _viewingGame;
    private GameProfile? _editingGame;
    private ActivityTask? _editingTask;
    private KeymapGroup? _editingKeymap;
    private ServerProfile? _editingServer;

    // Working buffers for editors
    private List<KeyBindingEntry> _draftKeyBindings = new();
    private List<ServerModelOption> _serverModelOptions = new();
    private List<ServerModelOption> _serverProjectorOptions = new();
    private List<RemoteModelEntry> _serverCatalogModels = new();
    private List<RemoteModelEntry> _serverCatalogProjectors = new();
    private ServerModelsListDto? _serverDownloadedModels;
    private string? _serverEditorNativeUrl;
    private CancellationTokenSource? _serverEditorPollCts;
    private bool _suppressServerModelComboEvent;

    private CancellationTokenSource? _downloadCts;
    private readonly ServerBootstrapService _bootstrap = new();
    private readonly Dictionary<string, (string Text, Color DotColor, string? Detail)> _serverStatuses = new();
    private readonly HashSet<string> _watchingServerBootstraps = new();
    private readonly HashSet<string> _expandedServerLogs = new();
    private RemoteHostedSession? _remoteSession;
    private SplitModeRunner? _splitRunner;
    private int _remoteAiState;
    private DateTime _lastMouseMoveSentUtc = DateTime.MinValue;
    private WriteableBitmap? _previewBitmap;
    private readonly byte[] _previewBuffer = new byte[PreviewWidth * PreviewHeight * 4];
    private ulong _lastPreviewSeq;
    private string _lastLoggedThought = string.Empty;
    private string _lastLoggedError = string.Empty;
    private string? _loadedModelFile;
    private bool _hudVisible;
    private bool _suppressModelComboEvent;
    private bool _suppressDetailTaskEvent;
    private bool _isDownloading;

    public MainWindow()
    {
        InitializeComponent();
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _uiTimer.Tick += OnUiTick;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _uiTimer.Stop();
            _downloadCts?.Cancel();
            _splitRunner?.Dispose();
            _remoteSession?.Dispose();
            _bootstrap.Dispose();
            _engine?.Dispose();
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return;
        int dark = 0;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        int round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        InitAllLibraries();

        // Lazy-load native CUDA engine ONLY when actually starting a Local game!
        // Loading gamerx_core.dll + cublasLt at startup would allocate ~500MB RAM unnecessarily.
        _supportedKeys = SplitModeRunner.OfficialCanonicalKeys.ToList();
        try
        {
            RefreshEnvironmentCheck();
        }
        catch { }
        _uiTimer.Start();

        await RefreshRemoteModelsAsync(silent: true);
    }

    private IGameControlEngine EnsureLocalEngine()
    {
        if (_engine != null) return _engine;
        _engine = new NativeEngine();
        return _engine;
    }

    // --- Window Controls ---
    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (PageGames == null) return;
        PageGames.Visibility = TabGames.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageTasks.Visibility = TabTasks.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = TabSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        ShowGamesList();
        ShowTasksList();
        ShowSettingsMain();
    }

    private void OnGameModeChanged(object sender, RoutedEventArgs e)
    {
        if (LocalGameFields == null) return;
        bool isLocal = ModeLocal.IsChecked == true;
        bool isHosted = ModeHosted.IsChecked == true;
        bool isSplit = ModeSplit.IsChecked == true;

        LocalGameFields.Visibility = (isLocal || isSplit) ? Visibility.Visible : Visibility.Collapsed;
        RemoteGameFields.Visibility = (isHosted || isSplit) ? Visibility.Visible : Visibility.Collapsed;
        if (RemoteInstallerFields != null)
            RemoteInstallerFields.Visibility = isHosted ? Visibility.Visible : Visibility.Collapsed;
    }

    private void InitAllLibraries()
    {
        // Structured folder + per-item JSON under <install_dir>/data/ and <install_dir>/models/
        string installDataDir = Path.Combine(AppContext.BaseDirectory, "data");
        string installModelDir = Path.Combine(AppContext.BaseDirectory, "models");

        _store = new JsonFolderStore(installDataDir);
        _modelLib = new ModelLibraryService(installModelDir, _store);
        RepoUrlBox.Text = _modelLib.Core.RepoUrl;
        LoadInferenceSettingsToUi();

        _games = _store.LoadGames();
        _tasks = _store.LoadTasks();
        _keymaps = _store.LoadKeymaps();
        _servers = _store.LoadServers();

        RenderGamesCards();
        RenderTasksCards();
        RenderKeymapsCards();
        RenderServersCards();
        RebuildUnifiedModels();
    }

    private LightweightPreflight? _lastPreflight;

    private void LoadInferenceSettingsToUi()
    {
        var core = _modelLib.Core;
        TemperatureSlider.Value = Math.Clamp(core.Temperature, 0f, 1.5f);
        TopPSlider.Value = Math.Clamp(core.TopP > 0f ? core.TopP : 0.95f, 0.1f, 1.0f);
        TemperatureValueText.Text = TemperatureSlider.Value.ToString("0.00");
        TopPValueText.Text = TopPSlider.Value.ToString("0.00");

        string kv = string.IsNullOrWhiteSpace(core.KvCacheType) ? "f16" : core.KvCacheType.Trim().ToLowerInvariant();
        SelectComboByTag(KvCacheTypeCombo, kv, 0);
        string ub = (core.NUbatch > 0 ? core.NUbatch : 1024).ToString();
        SelectComboByTag(NUbatchCombo, ub, 1);
        string gpuTag = core.GpuLayers == 0 ? "0" : "99";
        SelectComboByTag(LocalGpuModeCombo, gpuTag, 0);
    }

    private static void SelectComboByTag(ComboBox combo, string tag, int fallbackIndex)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > fallbackIndex) combo.SelectedIndex = fallbackIndex;
    }

    private void OnInferenceSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TemperatureValueText != null && TemperatureSlider != null)
            TemperatureValueText.Text = TemperatureSlider.Value.ToString("0.00");
        if (TopPValueText != null && TopPSlider != null)
            TopPValueText.Text = TopPSlider.Value.ToString("0.00");
    }

    private void OnServerInferenceSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ServerTemperatureValueText != null && ServerTemperatureSlider != null)
            ServerTemperatureValueText.Text = ServerTemperatureSlider.Value.ToString("0.00");
        if (ServerTopPValueText != null && ServerTopPSlider != null)
            ServerTopPValueText.Text = ServerTopPSlider.Value.ToString("0.00");
    }

    private void OnApplyInferenceSettingsClick(object sender, RoutedEventArgs e)
    {
        float temp = (float)Math.Round(TemperatureSlider.Value, 2);
        float topP = (float)Math.Round(TopPSlider.Value, 2);
        string kv = (KvCacheTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "f16";
        int ubatch = int.TryParse((NUbatchCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int u) ? u : 1024;
        int gpuLayers = int.TryParse((LocalGpuModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int gl) ? gl : 99;

        bool engineReloadNeeded =
            !string.Equals(_modelLib.Core.KvCacheType, kv, StringComparison.OrdinalIgnoreCase) ||
            _modelLib.Core.NUbatch != ubatch ||
            _modelLib.Core.GpuLayers != gpuLayers;

        _modelLib.Core.Temperature = temp;
        _modelLib.Core.TopP = topP;
        _modelLib.Core.KvCacheType = kv;
        _modelLib.Core.NUbatch = ubatch;
        _modelLib.Core.GpuLayers = gpuLayers;
        _modelLib.SaveCore();

        if (_engine != null)
        {
            _engine.SetSampling(temp, topP);
            if (engineReloadNeeded)
            {
                _loadedModelFile = null;
                if (_engine.IsModelLoaded && _engine.State == ControlState.Idle)
                    _engine.UnloadModel();
            }
        }

        string devLabel = gpuLayers == 0 ? "CPU" : "GPU";
        InferenceConfigStatusText.Text = $"已保存本机核心：设备={devLabel} · KV={kv.ToUpperInvariant()} · uBatch={ubatch} · Temp={temp:0.00} · Top-P={topP:0.00}"
            + (engineReloadNeeded ? "（下次启动时按新参数重新加载）" : "（已热更新）");
        UpdateLocalComponentsUi();
        RenderServersCards();
    }

    private LocalModelEntry? ActiveModel =>
        _localModels.FirstOrDefault(m =>
            string.Equals(m.FileName, _modelLib.Core.ActiveModelFile, StringComparison.OrdinalIgnoreCase))
        ?? _localModels.FirstOrDefault();

    private ActivityTask? FindTask(string? id) => string.IsNullOrEmpty(id) ? null : _tasks.FirstOrDefault(t => t.Id == id);
    private KeymapGroup? FindKeymap(string? id) => string.IsNullOrEmpty(id) ? null : _keymaps.FirstOrDefault(k => k.Id == id);
    private ServerProfile? FindServer(string? id) => string.IsNullOrEmpty(id) ? null : _servers.FirstOrDefault(s => s.Id == id);

    private void RefreshModelBadge()
    {
        HomeModelBadge.Text = ActiveModel != null ? $"本地：{ActiveModel.DisplayName}" : "本地：未下载核心";
    }

    private void RefreshEnvironmentCheck()
    {
        _lastPreflight = SplitModeRunner.RunLightweightPreflight();
        UpdateLocalComponentsUi();
        RenderServersCards();
    }

    private void UpdateLocalComponentsUi()
    {
        var green = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
        var amber = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
        var red = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
        var gray = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

        if (_lastPreflight is { } r)
        {
            string gpu = string.IsNullOrWhiteSpace(r.GpuName) ? "未检测到独立显卡" : r.GpuName;
            string vram = r.VramTotalMb > 0 ? $" · {r.VramTotalMb / 1024.0:F0} GB" : "";
            LocalCompGpuDot.Background = r.CudaOk ? green : amber;
            LocalCompGpuText.Text = $"{gpu}{vram} · {(r.CudaOk ? "CUDA ✓" : "无 CUDA")}";

            // Also label the GPU option with detected GPU name
            if (LocalGpuModeCombo.Items.Count > 0 && LocalGpuModeCombo.Items[0] is ComboBoxItem gpuItem)
                gpuItem.Content = string.IsNullOrWhiteSpace(r.GpuName)
                    ? "GPU 全部卸载 (99 层)"
                    : $"GPU 全部卸载 ({r.GpuName})";

            bool coreDllOk = File.Exists(Path.Combine(AppContext.BaseDirectory, "gamerx_core.dll"));
            LocalCompDxgiDot.Background = coreDllOk ? green : red;
            LocalCompDxgiText.Text = coreDllOk ? "gamerx_core.dll · DXGI 抓屏就绪 ✓" : "缺少 gamerx_core.dll";

            bool dispOk = r.ResolutionOk && r.DpiOk && r.PointerAccelDisabled;
            LocalCompDisplayDot.Background = dispOk ? green : amber;
            LocalCompDisplayText.Text = $"{r.ScreenWidth}×{r.ScreenHeight} · DPI {r.DpiX} · {(r.PointerAccelDisabled ? "指针加速已关" : "指针加速开启")}";
        }
        else
        {
            LocalCompGpuDot.Background = gray;
            LocalCompGpuText.Text = "等待检测...";
            LocalCompDxgiDot.Background = gray;
            LocalCompDxgiText.Text = "等待检测...";
            LocalCompDisplayDot.Background = gray;
            LocalCompDisplayText.Text = "等待检测...";
        }

        var active = ActiveModel;
        bool loaded = _engine != null && _engine.IsModelLoaded;
        if (loaded && active != null)
        {
            LocalCompModelDot.Background = green;
            LocalCompModelText.Text = $"{active.DisplayName} (已加载 · KV {_modelLib.Core.KvCacheType.ToUpperInvariant()})";
        }
        else if (active != null)
        {
            LocalCompModelDot.Background = green;
            LocalCompModelText.Text = $"{active.DisplayName} (已下载 · 待启动)";
        }
        else
        {
            LocalCompModelDot.Background = amber;
            LocalCompModelText.Text = "未下载本地模型";
        }
    }

    // ==================== TAB 1: 游戏管理 ====================
    private void ShowGamesList()
    {
        DisconnectRemoteSession();
        GamesListView.Visibility = Visibility.Visible;
        GameDetailView.Visibility = Visibility.Collapsed;
        GameEditorView.Visibility = Visibility.Collapsed;
    }

    private void DisconnectRemoteSession()
    {
        if (_splitRunner != null)
        {
            _splitRunner.Dispose();
            _splitRunner = null;
        }
        if (_remoteSession != null)
        {
            _remoteSession.Dispose();
            _remoteSession = null;
            _remoteAiState = 0;
        }
    }

    private async void OpenGameDetail(GameProfile game)
    {
        DisconnectRemoteSession();
        _viewingGame = game;
        DetailGameNameText.Text = game.Name;
        DetailGameModeText.Text = GetRunLocationLabel(game);
        DetailLaunchGameButton.Visibility = (game.RunMode == GameRunMode.Local || game.RunMode == GameRunMode.Split)
            ? Visibility.Visible
            : Visibility.Collapsed;
        HudToggleButton.Visibility = game.RunMode == GameRunMode.Local ? Visibility.Visible : Visibility.Collapsed;
        DirectorInputBox.Text = game.PlayerInstruction;

        _suppressDetailTaskEvent = true;
        DetailTaskCombo.ItemsSource = null;
        DetailTaskCombo.ItemsSource = _tasks;
        DetailTaskCombo.SelectedItem = FindTask(game.TaskId) ?? _tasks.FirstOrDefault();
        _suppressDetailTaskEvent = false;

        PreviewImage.Source = null;
        PreviewPlaceholder.Visibility = Visibility.Visible;

        GamesListView.Visibility = Visibility.Collapsed;
        GameEditorView.Visibility = Visibility.Collapsed;
        GameDetailView.Visibility = Visibility.Visible;

        if (game.RunMode == GameRunMode.Hosted)
        {
            var srv = FindServer(game.ServerId);
            if (srv == null)
            {
                PreviewHintText.Text = "未绑定远程服务器，请在游戏设置中选择服务器。";
                return;
            }
            PreviewHintText.Text = $"正在连接 {srv.Name} 实时画面（连接后可直接点击画面操作远端 GUI 安装/启动游戏）...";
            try
            {
                var (nativeUrl, statusLog) = await _bootstrap.EnsureConnectedAsync(srv, msg =>
                    Dispatcher.Invoke(() => PreviewHintText.Text = msg));
                _store.SaveServer(srv);
                HomeModelBadge.Text = $"托管：{srv.Name}";
                AppendThought($"[已连接] {statusLog}");

                var client = new GamerXServerClient(nativeUrl, srv.Token);
                var session = new RemoteHostedSession();
                session.FrameReceived += OnRemoteFrameReceived;
                session.TelemetryReceived += OnRemoteTelemetryReceived;
                session.Disconnected += reason => Dispatcher.Invoke(() =>
                {
                    AppendThought($"[连接断开] {reason}");
                    PreviewHintText.Text = $"与 {srv.Name} 的画面连接已断开";
                    PreviewPlaceholder.Visibility = Visibility.Visible;
                });
                _remoteSession = session;
                await session.ConnectAsync(client.BuildGameWebSocketUrl(game.Id));
                PreviewHintText.Text = "已连接远端桌面，点击画面即可直接操作鼠标/键盘";
            }
            catch (Exception ex)
            {
                AppendThought($"[连接失败] {ex.Message}");
                PreviewHintText.Text = $"无法连接 {srv.Name}：{ex.Message}";
            }
        }
        else if (game.RunMode == GameRunMode.Split)
        {
            var srv = FindServer(game.ServerId);
            HomeModelBadge.Text = srv != null
                ? $"分离：{srv.Name}"
                : "分离：未选择服务器";
            PreviewHintText.Text = "分离模式：请先点击右上角「启动游戏」，再输入提示词点击「启动」（画面与操控在本地，推理在远端服务器）";
        }
        else
        {
            ApplyGameKeymap(game);
            RefreshModelBadge();
            PreviewHintText.Text = "本地模式：请先点击右上角「启动游戏」，再输入提示词点击「启动」";
        }
    }

    private void OnRemoteFrameReceived(byte[] jpegBytes)
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                using var ms = new MemoryStream(jpegBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                PreviewImage.Source = bmp;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
            }
            catch { /* skip corrupt frame */ }
        });
    }

    private void OnRemoteTelemetryReceived(int state, double ms, string thought, string error, int dx, int dy, int wheel, string[] keys)
    {
        _remoteAiState = state;
        Dispatcher.BeginInvoke(() =>
        {
            if (_viewingGame?.RunMode != GameRunMode.Hosted) return;
            if (!string.IsNullOrEmpty(thought) && !string.Equals(thought, _lastLoggedThought, StringComparison.Ordinal))
            {
                _lastLoggedThought = thought;
                AppendThought(thought);
            }
            if (!string.IsNullOrEmpty(error) && !string.Equals(error, _lastLoggedError, StringComparison.Ordinal))
            {
                _lastLoggedError = error;
                AppendThought($"[远端异常] {error}");
            }
            MouseDeltaText.Text = $"鼠标 Δ({dx}, {dy}) · 滚轮 {wheel}";
            ActiveKeysPanel.Children.Clear();
            if (keys.Length == 0)
                ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
            else
                foreach (var k in keys) ActiveKeysPanel.Children.Add(MakeKeyCap(k, active: true));
        });
    }

    // --- Direct GUI Mouse/Keyboard Pass-through on Remote Preview ---
    private bool TryGetNormalizedPreviewPoint(MouseEventArgs e, out double nx, out double ny)
    {
        nx = ny = 0;
        if (PreviewImage.ActualWidth <= 1 || PreviewImage.ActualHeight <= 1) return false;
        var pt = e.GetPosition(PreviewImage);
        nx = Math.Clamp(pt.X / PreviewImage.ActualWidth, 0.0, 1.0);
        ny = Math.Clamp(pt.Y / PreviewImage.ActualHeight, 0.0, 1.0);
        return true;
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_remoteSession == null || !_remoteSession.IsConnected || _viewingGame?.RunMode != GameRunMode.Hosted) return;
        var now = DateTime.UtcNow;
        if ((now - _lastMouseMoveSentUtc).TotalMilliseconds < 33) return;
        _lastMouseMoveSentUtc = now;
        if (TryGetNormalizedPreviewPoint(e, out double nx, out double ny))
            _ = _remoteSession.SendGuiMouseMoveAsync(nx, ny);
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_remoteSession == null || !_remoteSession.IsConnected || _viewingGame?.RunMode != GameRunMode.Hosted) return;
        PreviewSurface.Focus();
        if (!TryGetNormalizedPreviewPoint(e, out double nx, out double ny)) return;
        string btn = e.ChangedButton switch
        {
            MouseButton.Right => "RB",
            MouseButton.Middle => "MB",
            _ => "LB"
        };
        _ = _remoteSession.SendGuiMouseButtonAsync(btn, true, nx, ny);
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_remoteSession == null || !_remoteSession.IsConnected || _viewingGame?.RunMode != GameRunMode.Hosted) return;
        if (!TryGetNormalizedPreviewPoint(e, out double nx, out double ny)) return;
        string btn = e.ChangedButton switch
        {
            MouseButton.Right => "RB",
            MouseButton.Middle => "MB",
            _ => "LB"
        };
        _ = _remoteSession.SendGuiMouseButtonAsync(btn, false, nx, ny);
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_remoteSession == null || !_remoteSession.IsConnected || _viewingGame?.RunMode != GameRunMode.Hosted) return;
        _ = _remoteSession.SendGuiWheelAsync(e.Delta > 0 ? 1 : -1);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_remoteSession == null || !_remoteSession.IsConnected || _viewingGame?.RunMode != GameRunMode.Hosted) return;
        if (e.Key == Key.Escape && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            Keyboard.ClearFocus();
            return;
        }
        string k = MapWpfKeyToLumine(e.Key);
        if (!string.IsNullOrEmpty(k))
        {
            _ = _remoteSession.SendGuiKeyAsync(k, true);
            e.Handled = true;
        }
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_remoteSession == null || !_remoteSession.IsConnected || _viewingGame?.RunMode != GameRunMode.Hosted) return;
        string k = MapWpfKeyToLumine(e.Key);
        if (!string.IsNullOrEmpty(k))
        {
            _ = _remoteSession.SendGuiKeyAsync(k, false);
            e.Handled = true;
        }
    }

    private static string MapWpfKeyToLumine(Key k) => k switch
    {
        Key.Space => "Space",
        Key.Return => "Enter",
        Key.Escape => "Esc",
        Key.Tab => "Tab",
        Key.Back => "Backspace",
        Key.LeftShift => "Shift",
        Key.RightShift => "RShift",
        Key.LeftCtrl => "Ctrl",
        Key.RightCtrl => "RCtrl",
        Key.LeftAlt => "Alt",
        Key.RightAlt => "RAlt",
        Key.Up => "Up",
        Key.Down => "Down",
        Key.Left => "Left",
        Key.Right => "Right",
        Key.D0 => "Zero",
        Key.D1 => "One",
        Key.D2 => "Two",
        Key.D3 => "Three",
        Key.D4 => "Four",
        Key.D5 => "Five",
        Key.D6 => "Six",
        Key.D7 => "Seven",
        Key.D8 => "Eight",
        Key.D9 => "Nine",
        >= Key.A and <= Key.Z => k.ToString(),
        >= Key.F1 and <= Key.F12 => k.ToString(),
        _ => string.Empty
    };

    private void ApplyGameKeymap(GameProfile game)
    {
        if (_engine == null) return;
        var km = FindKeymap(game.KeymapGroupId);
        _engine.SetKeyMap(km != null ? km.ToPhysicalOverrides() : new Dictionary<string, string>());
    }

    private string GetRunLocationLabel(GameProfile game)
    {
        if (game.RunMode == GameRunMode.Local) return "本地运行";
        var srv = FindServer(game.ServerId);
        return srv != null
            ? $"{game.ModeLabel} · {srv.Name}"
            : $"{game.ModeLabel} · 未选择服务器";
    }

    private void OpenGameEditor(GameProfile? game)
    {
        _editingGame = game;
        GameEditorTitle.Text = game == null ? "添加游戏" : $"游戏设置 · {game.Name}";
        GameNameBox.Text = game?.Name ?? string.Empty;
        GameExeBox.Text = game?.ExecutablePath ?? string.Empty;
        GameInstallerBox.Text = string.Empty;
        GameUploadProgressPanel.Visibility = Visibility.Collapsed;

        GameKeymapCombo.ItemsSource = null;
        GameKeymapCombo.ItemsSource = _keymaps;
        GameKeymapCombo.SelectedItem = FindKeymap(game?.KeymapGroupId) ?? _keymaps.FirstOrDefault();

        GameTaskCombo.ItemsSource = null;
        GameTaskCombo.ItemsSource = _tasks;
        GameTaskCombo.SelectedItem = FindTask(game?.TaskId);

        GameServerCombo.ItemsSource = null;
        GameServerCombo.ItemsSource = _servers;
        GameServerCombo.SelectedItem = FindServer(game?.ServerId);

        var mode = game?.RunMode ?? GameRunMode.Local;
        ModeLocal.IsChecked = mode == GameRunMode.Local;
        ModeHosted.IsChecked = mode == GameRunMode.Hosted;
        ModeSplit.IsChecked = mode == GameRunMode.Split;
        OnGameModeChanged(this, new RoutedEventArgs());

        GamesListView.Visibility = Visibility.Collapsed;
        GameDetailView.Visibility = Visibility.Collapsed;
        GameEditorView.Visibility = Visibility.Visible;
    }

    private ImageSource? GetExeIcon(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;
        if (_iconCache.TryGetValue(exePath, out var cached)) return cached;

        ImageSource? img = null;
        nint res = SHGetFileInfoW(exePath, 0, out var shfi, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiLargeIcon);
        if (res != nint.Zero && shfi.hIcon != nint.Zero)
        {
            try
            {
                var bmp = Imaging.CreateBitmapSourceFromHIcon(shfi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bmp.Freeze();
                img = bmp;
            }
            catch { }
            finally
            {
                DestroyIcon(shfi.hIcon);
            }
        }
        _iconCache[exePath] = img;
        return img;
    }

    private Border MakeGameIconBadge(GameProfile game)
    {
        var icon = game.RunMode == GameRunMode.Local ? GetExeIcon(game.ExecutablePath) : null;
        var box = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (icon != null)
        {
            box.Child = new Image
            {
                Source = icon,
                Width = 28,
                Height = 28,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else
        {
            string initial = string.IsNullOrWhiteSpace(game.Name) ? "G" : game.Name.Trim()[..1].ToUpperInvariant();
            box.Child = new TextBlock
            {
                Text = initial,
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("TextSecondary"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        return box;
    }

    private void RenderGamesCards()
    {
        GamesCardsPanel.Children.Clear();
        _selectedGameIds.RemoveWhere(id => _games.All(g => g.Id != id));

        CancelGameDeleteButton.Visibility = _gameDeleteMode ? Visibility.Visible : Visibility.Collapsed;
        AddGameButton.Visibility = _gameDeleteMode ? Visibility.Collapsed : Visibility.Visible;
        DeleteGamesButton.Style = (Style)FindResource(_gameDeleteMode ? "DangerButton" : "SecondaryButton");
        DeleteGamesButton.Content = _gameDeleteMode
            ? (_selectedGameIds.Count > 0 ? $"确认删除 ({_selectedGameIds.Count})" : "确认删除")
            : "删除";

        if (_games.Count == 0)
        {
            GamesCardsPanel.Children.Add(MakeEmptyCard("还没有游戏记录，点击右上角「+ 添加游戏」开始创建。"));
            return;
        }

        foreach (var game in _games)
        {
            var card = new Border
            {
                Style = (Style)FindResource("CardStyle"),
                Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var dock = new DockPanel();

            if (_gameDeleteMode)
            {
                var chk = new CheckBox
                {
                    IsChecked = _selectedGameIds.Contains(game.Id),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 14, 0)
                };
                chk.Checked += (_, _) => { _selectedGameIds.Add(game.Id); DeleteGamesButton.Content = $"确认删除 ({_selectedGameIds.Count})"; };
                chk.Unchecked += (_, _) => { _selectedGameIds.Remove(game.Id); DeleteGamesButton.Content = _selectedGameIds.Count > 0 ? $"确认删除 ({_selectedGameIds.Count})" : "确认删除"; };
                DockPanel.SetDock(chk, Dock.Left);
                dock.Children.Add(chk);
            }

            if (!_gameDeleteMode)
            {
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(actions, Dock.Right);

                var viewBtn = new Button
                {
                    Content = "查看",
                    Style = (Style)FindResource("PrimaryButton"),
                    Padding = new Thickness(14, 6, 14, 6),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                viewBtn.Click += (_, _) => OpenGameDetail(game);

                var settingsBtn = new Button
                {
                    Content = "设置",
                    Style = (Style)FindResource("SecondaryButton"),
                    Padding = new Thickness(14, 6, 14, 6)
                };
                settingsBtn.Click += (_, _) => OpenGameEditor(game);

                actions.Children.Add(viewBtn);
                actions.Children.Add(settingsBtn);
                dock.Children.Add(actions);
            }

            // Game Icon (auto-extracted from .exe, or clean monogram fallback)
            var iconBadge = MakeGameIconBadge(game);
            DockPanel.SetDock(iconBadge, Dock.Left);
            dock.Children.Add(iconBadge);

            // Cleanly show ONLY Game Name + Run Address/Location!
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = game.Name, FontSize = 14.5, FontWeight = FontWeights.SemiBold });
            info.Children.Add(new TextBlock
            {
                Text = GetRunLocationLabel(game),
                FontSize = 12,
                Foreground = (Brush)FindResource("TextSecondary"),
                Margin = new Thickness(0, 3, 0, 0)
            });

            dock.Children.Add(info);
            card.Child = dock;
            GamesCardsPanel.Children.Add(card);
        }
    }

    private void OnNewGameClick(object sender, RoutedEventArgs e) => OpenGameEditor(null);
    private void OnBackToGamesClick(object sender, RoutedEventArgs e) => ShowGamesList();

    private void OnCancelGameDeleteClick(object sender, RoutedEventArgs e)
    {
        _gameDeleteMode = false;
        _selectedGameIds.Clear();
        RenderGamesCards();
    }

    private void OnDeleteGamesClick(object sender, RoutedEventArgs e)
    {
        if (!_gameDeleteMode)
        {
            if (_games.Count == 0) return;
            _gameDeleteMode = true;
            _selectedGameIds.Clear();
            RenderGamesCards();
            return;
        }
        if (_selectedGameIds.Count == 0)
        {
            MessageBox.Show("请先勾选要删除的游戏。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = MessageBox.Show($"确定删除选中的 {_selectedGameIds.Count} 个游戏配置吗？此操作不可撤销。",
            "二次确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        foreach (var id in _selectedGameIds) _store.DeleteGame(id);
        _games.RemoveAll(g => _selectedGameIds.Contains(g.Id));
        _selectedGameIds.Clear();
        _gameDeleteMode = false;
        RenderGamesCards();
    }

    private void OnDetailTaskChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDetailTaskEvent || _viewingGame == null) return;
        if (DetailTaskCombo.SelectedItem is ActivityTask task)
        {
            _viewingGame.TaskId = task.Id;
            _store.SaveGame(_viewingGame);
        }
    }

    private void OnDetailLaunchGameClick(object sender, RoutedEventArgs e)
    {
        if (_viewingGame == null) return;
        try { GameCatalogService.LaunchGame(_viewingGame); }
        catch (Exception ex) { MessageBox.Show($"启动游戏失败: {ex.Message}", "启动失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OnBrowseGameExeClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() == true)
        {
            GameExeBox.Text = dlg.FileName;
            if (string.IsNullOrWhiteSpace(GameNameBox.Text))
                GameNameBox.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
        }
    }

    private void OnBrowseGameInstallerClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "安装包/压缩包 (*.exe;*.msi;*.zip;*.tar.gz;*.7z;*.AppImage)|*.exe;*.msi;*.zip;*.tar.gz;*.7z;*.AppImage|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() == true)
        {
            GameInstallerBox.Text = dlg.FileName;
            if (string.IsNullOrWhiteSpace(GameNameBox.Text))
                GameNameBox.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
        }
    }

    private async void OnSaveGameClick(object sender, RoutedEventArgs e)
    {
        var g = _editingGame ?? new GameProfile();
        bool isNew = _editingGame == null;
        g.Name = string.IsNullOrWhiteSpace(GameNameBox.Text) ? "未命名游戏" : GameNameBox.Text.Trim();
        g.RunMode = ModeHosted.IsChecked == true ? GameRunMode.Hosted
                  : ModeSplit.IsChecked == true ? GameRunMode.Split
                  : GameRunMode.Local;
        g.KeymapGroupId = (GameKeymapCombo.SelectedItem as KeymapGroup)?.Id;
        g.TaskId = (GameTaskCombo.SelectedItem as ActivityTask)?.Id;
        g.ServerId = (GameServerCombo.SelectedItem as ServerProfile)?.Id;
        g.ExecutablePath = GameExeBox.Text.Trim();

        if (g.RunMode == GameRunMode.Hosted && !string.IsNullOrWhiteSpace(g.ServerId))
        {
            var srv = FindServer(g.ServerId);
            if (srv != null)
            {
                SaveGameButton.IsEnabled = false;
                try
                {
                    GameUploadProgressPanel.Visibility = Visibility.Visible;
                    GameUploadStatusText.Text = $"正在同步游戏目录到 {srv.Name} ...";
                    var (nativeUrl, _) = await _bootstrap.EnsureConnectedAsync(srv, msg =>
                        Dispatcher.Invoke(() => GameUploadStatusText.Text = msg));
                    var client = new GamerXServerClient(nativeUrl, srv.Token);
                    await client.CreateOrUpdateGameAsync(g, FindKeymap(g.KeymapGroupId), FindTask(g.TaskId));

                    string installerPath = GameInstallerBox.Text.Trim();
                    if (!string.IsNullOrWhiteSpace(installerPath) && File.Exists(installerPath))
                    {
                        var prog = new Progress<double>(p =>
                        {
                            GameUploadProgressBar.Value = p * 100.0;
                            GameUploadStatusText.Text = $"正在上传安装包 {Path.GetFileName(installerPath)} ... {p * 100.0:F1}%";
                        });
                        await client.UploadInstallerAsync(g.Id, installerPath, prog);
                        GameUploadStatusText.Text = "上传完成！保存后可在「查看」页实时画面中直接安装。";
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"同步到远程服务器失败：{ex.Message}\n（本地配置仍已保存）", "远程同步提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                finally
                {
                    SaveGameButton.IsEnabled = true;
                    GameUploadProgressPanel.Visibility = Visibility.Collapsed;
                }
            }
        }

        if (isNew) _games.Add(g);
        _store.SaveGame(g);
        if (_viewingGame?.Id == g.Id) ApplyGameKeymap(g);
        RenderGamesCards();
        ShowGamesList();
    }

    private string ConsumeCurrentInstruction()
    {
        string typed = DirectorInputBox.Text.Trim();
        if (!string.IsNullOrEmpty(typed))
        {
            if (_viewingGame != null)
            {
                _viewingGame.PlayerInstruction = typed;
                _store.SaveGame(_viewingGame);
            }
            return typed;
        }
        return _viewingGame?.PlayerInstruction?.Trim() ?? string.Empty;
    }

    // --- Game Control Actions inside GameDetailView ---
    private async void OnStartControlClick(object sender, RoutedEventArgs e)
    {
        string currentInstruction = ConsumeCurrentInstruction();

        // 1. Hosted Remote Mode: game + inference both run on remote Linux server
        if (_viewingGame?.RunMode == GameRunMode.Hosted)
        {
            if (_remoteSession == null || !_remoteSession.IsConnected)
            {
                AppendThought("[启动失败] 尚未连接到远程服务器，请返回重新打开或检查服务器配置。");
                return;
            }
            var rTask = DetailTaskCombo.SelectedItem as ActivityTask ?? FindTask(_viewingGame.TaskId);
            var rKeymap = FindKeymap(_viewingGame.KeymapGroupId);
            string rPrompt = _promptAssembler.BuildSystemPrompt(_viewingGame, rKeymap, rTask, currentInstruction);
            await _remoteSession.StartAiAsync(rPrompt);
            DirectorInputBox.Clear();
            AppendThought($"[已启动远程托管] {_viewingGame.Name} · 目标「{(string.IsNullOrWhiteSpace(currentInstruction) ? rTask?.Name ?? "默认" : currentInstruction)}」");
            return;
        }

        // 2. Split Mode: game + capture + SendInput run locally on Windows; AI inference runs on remote gamerXserver!
        if (_viewingGame?.RunMode == GameRunMode.Split)
        {
            if (string.IsNullOrWhiteSpace(_viewingGame.ExecutablePath))
            {
                AppendThought("[启动失败] 分离模式需要先在游戏设置中指定本地游戏 .exe 路径。");
                return;
            }
            if (SplitModeRunner.FindGameMainWindow(_viewingGame.ExecutablePath) == nint.Zero)
            {
                AppendThought($"[启动失败] 未检测到目标游戏窗口（{Path.GetFileName(_viewingGame.ExecutablePath)}），请先点击右上角「启动游戏」。");
                return;
            }
            var srv = FindServer(_viewingGame.ServerId);
            if (srv == null)
            {
                AppendThought("[启动失败] 未绑定远端推理服务器，请在游戏设置中选择服务器。");
                return;
            }

            StartButton.IsEnabled = false;
            try
            {
                PreviewHintText.Text = $"正在连接远端推理服务器 {srv.Name} ...";
                var (nativeUrl, _) = await _bootstrap.EnsureConnectedAsync(srv, msg =>
                    Dispatcher.Invoke(() => PreviewHintText.Text = msg));
                var srvClient = new GamerXServerClient(nativeUrl, srv.Token);
                var info = await srvClient.GetInfoAsync();
                if (!info.InferenceReady)
                {
                    var (_, step, _, _) = await srvClient.GetBootstrapStatusAsync();
                    AppendThought($"[启动失败] 远端服务器推理核心尚未就绪（当前：{step}），请等待部署完成。");
                    PreviewHintText.Text = $"远端推理核心未就绪：{step}";
                    return;
                }

                var sTask = DetailTaskCombo.SelectedItem as ActivityTask ?? FindTask(_viewingGame.TaskId);
                var sKeymap = FindKeymap(_viewingGame.KeymapGroupId);
                string sPrompt = _promptAssembler.BuildSystemPrompt(_viewingGame, sKeymap, sTask, currentInstruction);

                _splitRunner?.Dispose();
                var runner = new SplitModeRunner(
                    nativeUrl,
                    srv.Token,
                    sPrompt,
                    _viewingGame.ExecutablePath,
                    sKeymap?.ToPhysicalOverrides(),
                    reasoningMode: sTask?.ReasoningMode ?? true);

                runner.FrameCaptured += OnRemoteFrameReceived;
                runner.ThoughtReceived += t => Dispatcher.BeginInvoke(() => AppendThought(t));
                runner.ErrorReceived += err => Dispatcher.BeginInvoke(() => AppendThought($"[推理异常] {err}"));
                runner.InputTelemetry += (dx, dy, wheel, keys) => Dispatcher.BeginInvoke(() =>
                {
                    MouseDeltaText.Text = $"鼠标 Δ({dx}, {dy}) · 滚轮 {wheel}";
                    ActiveKeysPanel.Children.Clear();
                    if (keys.Length == 0)
                        ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
                    else
                        foreach (var k in keys) ActiveKeysPanel.Children.Add(MakeKeyCap(k, active: true));
                });
                runner.Stopped += () => Dispatcher.BeginInvoke(() =>
                {
                    PauseButton.Content = "暂停";
                    PreviewHintText.Text = "分离模式已停止。";
                });

                if (!runner.TryStart(out var splitErr))
                {
                    runner.Dispose();
                    AppendThought($"[启动失败] {splitErr}");
                    return;
                }

                _splitRunner = runner;
                PauseButton.Content = "暂停";
                DirectorInputBox.Clear();
                AppendThought($"[已启动分离模式] 本地游戏 {_viewingGame.Name} ↔ 远端推理 {srv.Name} ({info.CoreVersion})");
            }
            catch (Exception ex)
            {
                AppendThought($"[启动失败] 连接远端推理服务器失败：{ex.Message}");
            }
            finally
            {
                StartButton.IsEnabled = true;
            }
            return;
        }

        // 3. Local Mode: verify game window BEFORE loading local CUDA engine / GGUF weights!
        string? resolvedLocalExe = null;
        if (_viewingGame != null && !string.IsNullOrWhiteSpace(_viewingGame.ExecutablePath))
        {
            var (hwnd, resolvedExe) = SplitModeRunner.FindGameMainWindowWithProcess(_viewingGame.ExecutablePath);
            if (hwnd == nint.Zero)
            {
                AppendThought($"[启动失败] 未检测到目标游戏窗口（{Path.GetFileName(_viewingGame.ExecutablePath)}），请先点击右上角「启动游戏」再启动推理。");
                return;
            }
            resolvedLocalExe = resolvedExe;
        }

        IGameControlEngine engine;
        try
        {
            engine = EnsureLocalEngine();
        }
        catch (Exception ex)
        {
            AppendThought($"[系统提示] 本地推理引擎初始化失败: {ex.Message}");
            return;
        }

        var model = ActiveModel;
        if (model == null)
        {
            AppendThought("[提示] 尚未下载模型，已为你跳转到「设置」下载并选择模型。");
            TabSettings.IsChecked = true;
            return;
        }

        StartButton.IsEnabled = false;
        try
        {
            if (!model.HasProjector)
            {
                AppendThought("[启动失败] 尚未下载视觉投影文件（mmproj），请前往「设置 → 核心 → 视觉投影」选择并下载。");
                PreviewHintText.Text = "缺少视觉投影文件（mmproj），请在「设置」中自选下载。";
                return;
            }

            if (!engine.IsModelLoaded || !string.Equals(_loadedModelFile, model.FileName, StringComparison.OrdinalIgnoreCase))
            {
                PreviewHintText.Text = $"正在准备 {model.DisplayName}，请稍候...";
                var (loaded, loadErr) = await Task.Run(() =>
                {
                    bool ok = engine.TryLoadModel(
                        model.FullPath,
                        model.PairedMmprojPath,
                        nGpuLayers: _modelLib.Core.GpuLayers,
                        nCtx: 16384,
                        flashAttn: true,
                        out var err,
                        kvCacheType: _modelLib.Core.KvCacheType,
                        nUbatch: _modelLib.Core.NUbatch,
                        temperature: _modelLib.Core.Temperature,
                        topP: _modelLib.Core.TopP);
                    return (ok, err);
                });
                if (!loaded)
                {
                    AppendThought($"[启动失败] 模型准备失败: {loadErr}");
                    PreviewHintText.Text = "模型准备失败，请检查设置中的模型文件。";
                    return;
                }
                _loadedModelFile = model.FileName;
            }

            if (_viewingGame != null)
            {
                ApplyGameKeymap(_viewingGame);
                string? procName = !string.IsNullOrWhiteSpace(resolvedLocalExe)
                    ? resolvedLocalExe
                    : (!string.IsNullOrWhiteSpace(_viewingGame.ExecutablePath)
                        ? Path.GetFileName(_viewingGame.ExecutablePath.Trim())
                        : null);
                engine.SetTargetProcess(procName);
            }

            var selectedTask = DetailTaskCombo.SelectedItem as ActivityTask ?? FindTask(_viewingGame?.TaskId);
            var keymap = FindKeymap(_viewingGame?.KeymapGroupId);

            string prompt = _promptAssembler.BuildSystemPrompt(_viewingGame, keymap, selectedTask, currentInstruction);
            engine.SetReasoningMode(selectedTask?.ReasoningMode ?? true);

            if (engine.TryStartControl(prompt, out var startErr))
            {
                DirectorInputBox.Clear();
                AppendThought($"[已启动] {_viewingGame?.Name ?? "游戏"} · 目标「{(string.IsNullOrWhiteSpace(currentInstruction) ? selectedTask?.Name ?? "默认" : currentInstruction)}」");
            }
            else
                AppendThought($"[启动失败] {startErr}");
        }
        finally
        {
            StartButton.IsEnabled = true;
        }
    }

    private async void OnPauseResumeClick(object sender, RoutedEventArgs e)
    {
        if (_viewingGame?.RunMode == GameRunMode.Hosted && _remoteSession != null && _remoteSession.IsConnected)
        {
            if (_remoteAiState == 1)
            {
                await _remoteSession.PauseAiAsync();
                PauseButton.Content = "继续";
                AppendThought("[已暂停] 远端托管已暂停并释放全部按键。");
            }
            else if (_remoteAiState == 2)
            {
                await _remoteSession.ResumeAiAsync();
                PauseButton.Content = "暂停";
                AppendThought("[已恢复] 远端托管继续执行。");
            }
            return;
        }

        if (_viewingGame?.RunMode == GameRunMode.Split && _splitRunner != null)
        {
            if (_splitRunner.IsRunning)
            {
                _splitRunner.Pause();
                PauseButton.Content = "继续";
                AppendThought("[已暂停] 分离模式已暂停并释放全部按键。");
            }
            else if (_splitRunner.IsPaused)
            {
                _splitRunner.Resume();
                PauseButton.Content = "暂停";
                AppendThought("[已恢复] 分离模式继续执行。");
            }
            return;
        }

        if (_engine == null) return;
        if (_engine.State == ControlState.Running)
        {
            PauseButton.IsEnabled = false;
            try
            {
                await Task.Run(() => _engine.PauseControl());
                PauseButton.Content = "继续";
                AppendThought("[已暂停] 已释放全部按键。");
            }
            finally
            {
                PauseButton.IsEnabled = true;
            }
        }
        else if (_engine.State == ControlState.Paused)
        {
            if (_engine.TryResumeControl(out var err))
            {
                PauseButton.Content = "暂停";
                AppendThought("[已恢复] 继续执行托管。");
            }
            else AppendThought($"[恢复失败] {err}");
        }
    }

    private async void OnStopControlClick(object sender, RoutedEventArgs e)
    {
        if (_viewingGame?.RunMode == GameRunMode.Hosted && _remoteSession != null && _remoteSession.IsConnected)
        {
            await _remoteSession.StopAiAsync();
            _lastLoggedThought = string.Empty;
            _lastLoggedError = string.Empty;
            PauseButton.Content = "暂停";
            MouseDeltaText.Text = "鼠标 Δ(0, 0) · 滚轮 0";
            ActiveKeysPanel.Children.Clear();
            ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
            AppendThought("[已停止] 远端 AI 托管已停止（实时画面保持连接，可继续手工操作 GUI）。");
            return;
        }

        if (_viewingGame?.RunMode == GameRunMode.Split && _splitRunner != null)
        {
            _splitRunner.Dispose();
            _splitRunner = null;
            PauseButton.Content = "暂停";
            PreviewImage.Source = null;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewHintText.Text = "已停止分离模式，输入提示词后点击「启动」可随时重新开始";
            MouseDeltaText.Text = "鼠标 Δ(0, 0) · 滚轮 0";
            ActiveKeysPanel.Children.Clear();
            ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
            AppendThought("[已停止] 分离控制已结束，远端会话状态已重置。");
            return;
        }

        if (_engine == null) return;
        StopButton.IsEnabled = false;
        PauseButton.IsEnabled = false;
        StartButton.IsEnabled = false;
        try
        {
            await Task.Run(() =>
            {
                _engine.StopControl();
                _engine.UnloadModel();
            });
            _loadedModelFile = null;
            _lastLoggedThought = string.Empty;
            _lastLoggedError = string.Empty;
            _lastPreviewSeq = 0;
            PauseButton.Content = "暂停";
            PreviewImage.Source = null;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewHintText.Text = "已停止托管，输入提示词后点击「启动」可随时重新开始";
            MouseDeltaText.Text = "鼠标 Δ(0, 0) · 滚轮 0";
            ActiveKeysPanel.Children.Clear();
            ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
            AppendThought("[已停止] 控制已结束，模型与会话状态已清空。");
        }
        finally
        {
            StopButton.IsEnabled = true;
            PauseButton.IsEnabled = true;
            StartButton.IsEnabled = true;
        }
    }

    private void OnToggleHudClick(object sender, RoutedEventArgs e)
    {
        if (_engine == null) return;
        _hudVisible = !_hudVisible;
        _engine.SetHudVisible(_hudVisible);
        HudToggleButton.Content = _hudVisible ? "关闭悬浮 HUD" : "开启悬浮 HUD";
    }

    private void OnDirectorInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnInjectDirectorClick(sender, new RoutedEventArgs());
        }
    }

    private async void OnInjectDirectorClick(object sender, RoutedEventArgs e)
    {
        string text = DirectorInputBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;

        if (_viewingGame != null)
        {
            _viewingGame.PlayerInstruction = text;
            _store.SaveGame(_viewingGame);
        }

        if (_viewingGame?.RunMode == GameRunMode.Hosted && _remoteSession != null && _remoteSession.IsConnected && _remoteAiState != 0)
        {
            await _remoteSession.InjectDirectorAsync(text);
            AppendThought($"[我] {text}");
            DirectorInputBox.Clear();
            return;
        }
        if (_viewingGame?.RunMode == GameRunMode.Split && _splitRunner != null && (_splitRunner.IsRunning || _splitRunner.IsPaused))
        {
            _splitRunner.InjectDirector(text);
            AppendThought($"[我] {text}");
            DirectorInputBox.Clear();
            return;
        }
        if (_engine != null && _engine.State != ControlState.Idle)
        {
            _engine.InjectDirector(text);
            AppendThought($"[我] {text}");
            DirectorInputBox.Clear();
            return;
        }

        // Not running yet: saved as the initial goal for the next Start
        AppendThought($"[目标] {text}");
        DirectorInputBox.Clear();
    }

    private void OnClearThoughtsClick(object sender, RoutedEventArgs e)
    {
        ThoughtLogBox.Clear();
        _lastLoggedThought = string.Empty;
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (_viewingGame?.RunMode != GameRunMode.Local) return;
        if (_engine == null) return;
        var tel = _engine.GetTelemetry();
        var st = (ControlState)tel.State;

        if (st == ControlState.Running &&
            _engine.TryGetPreviewBgra(_previewBuffer, PreviewWidth, PreviewHeight, out var seq) &&
            seq != _lastPreviewSeq)
        {
            _lastPreviewSeq = seq;
            _previewBitmap ??= new WriteableBitmap(
                (int)PreviewWidth, (int)PreviewHeight, 96, 96, PixelFormats.Bgra32, null);
            _previewBitmap.WritePixels(
                new Int32Rect(0, 0, (int)PreviewWidth, (int)PreviewHeight),
                _previewBuffer,
                (int)PreviewWidth * 4,
                0);
            PreviewImage.Source = _previewBitmap;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
        }

        string thought = _engine.GetLastThought();
        if (!string.IsNullOrEmpty(thought) && !string.Equals(thought, _lastLoggedThought, StringComparison.Ordinal))
        {
            _lastLoggedThought = thought;
            AppendThought(thought);
        }

        string err = _engine.GetLastError();
        if (!string.IsNullOrEmpty(err) && !string.Equals(err, _lastLoggedError, StringComparison.Ordinal))
        {
            _lastLoggedError = err;
            AppendThought($"[推理异常] {err}");
        }

        if (st != ControlState.Running)
        {
            MouseDeltaText.Text = "鼠标 Δ(0, 0) · 滚轮 0";
            ActiveKeysPanel.Children.Clear();
            ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
            return;
        }

        MouseDeltaText.Text = $"鼠标 Δ({tel.LastDx}, {tel.LastDy}) · 滚轮 {tel.LastWheel}";
        ActiveKeysPanel.Children.Clear();
        int count = (int)Math.Min(tel.ActiveKeyCount, (uint)(tel.ActiveKeyIds?.Length ?? 0));
        if (count == 0)
        {
            ActiveKeysPanel.Children.Add(MakeKeyCap("空闲", active: false));
        }
        else
        {
            for (int i = 0; i < count; i++)
                ActiveKeysPanel.Children.Add(MakeKeyCap(NativeEngine.GetKeyName(tel.ActiveKeyIds![i]), active: true));
        }
    }

    private Border MakeKeyCap(string text, bool active) => new()
    {
        Background = active ? (Brush)FindResource("AccentBrush") : new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
        BorderBrush = (Brush)FindResource("BorderSubtle"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 4, 10, 4),
        Margin = new Thickness(0, 0, 6, 0),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = active ? Brushes.White : (Brush)FindResource("TextMuted")
        }
    };

    private void AppendThought(string message)
    {
        ThoughtLogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        ThoughtLogBox.ScrollToEnd();
    }

    // ==================== TAB 2: 任务（创作者模式结构化构建） ====================
    private void ShowTasksList()
    {
        TasksListView.Visibility = Visibility.Visible;
        TaskEditorView.Visibility = Visibility.Collapsed;
    }

    private void OpenTaskEditor(ActivityTask? task)
    {
        _editingTask = task;
        TaskEditorTitle.Text = task == null ? "新建任务" : $"编辑任务 · {task.Name}";
        TaskNameBox.Text = task?.Name ?? string.Empty;
        TaskModeReasoning.IsChecked = task?.ReasoningMode ?? true;
        TaskModeInstant.IsChecked = !(task?.ReasoningMode ?? true);
        TaskGuideBox.Text = task?.GetCombinedGuideText() ?? string.Empty;

        TasksListView.Visibility = Visibility.Collapsed;
        TaskEditorView.Visibility = Visibility.Visible;
    }

    private void RenderTasksCards()
    {
        TasksCardsPanel.Children.Clear();
        _selectedTaskIds.RemoveWhere(id => _tasks.All(t => t.Id != id));

        CancelTaskDeleteButton.Visibility = _taskDeleteMode ? Visibility.Visible : Visibility.Collapsed;
        ImportTaskButton.Visibility = _taskDeleteMode ? Visibility.Collapsed : Visibility.Visible;
        AddTaskButton.Visibility = _taskDeleteMode ? Visibility.Collapsed : Visibility.Visible;
        DeleteTasksButton.Style = (Style)FindResource(_taskDeleteMode ? "DangerButton" : "SecondaryButton");
        DeleteTasksButton.Content = _taskDeleteMode
            ? (_selectedTaskIds.Count > 0 ? $"确认删除 ({_selectedTaskIds.Count})" : "确认删除")
            : "删除";

        if (_tasks.Count == 0)
        {
            TasksCardsPanel.Children.Add(MakeEmptyCard("还没有任务模板，点击右上角「+ 新建任务」或「导入分享」。"));
            return;
        }

        foreach (var task in _tasks)
        {
            var card = new Border
            {
                Style = (Style)FindResource("CardStyle"),
                Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var dock = new DockPanel();

            if (_taskDeleteMode)
            {
                var chk = new CheckBox
                {
                    IsChecked = _selectedTaskIds.Contains(task.Id),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 14, 0)
                };
                chk.Checked += (_, _) => { _selectedTaskIds.Add(task.Id); DeleteTasksButton.Content = $"确认删除 ({_selectedTaskIds.Count})"; };
                chk.Unchecked += (_, _) => { _selectedTaskIds.Remove(task.Id); DeleteTasksButton.Content = _selectedTaskIds.Count > 0 ? $"确认删除 ({_selectedTaskIds.Count})" : "确认删除"; };
                DockPanel.SetDock(chk, Dock.Left);
                dock.Children.Add(chk);
            }

            if (!_taskDeleteMode)
            {
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(actions, Dock.Right);

                var editBtn = new Button { Content = "编辑", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 6, 0) };
                editBtn.Click += (_, _) => OpenTaskEditor(task);

                var exportBtn = new Button { Content = "导出分享", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(12, 6, 12, 6) };
                exportBtn.Click += (_, _) => ExportTask(task);

                actions.Children.Add(editBtn);
                actions.Children.Add(exportBtn);
                dock.Children.Add(actions);
            }

            var info = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock { Text = task.Name, FontSize = 14.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            titleRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
                BorderBrush = (Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock { Text = task.ReasoningMode ? "思考模式" : "极速模式", FontSize = 11, Foreground = (Brush)FindResource("TextSecondary") }
            });
            info.Children.Add(titleRow);
            info.Children.Add(new TextBlock
            {
                Text = task.SummaryText(),
                FontSize = 12,
                Foreground = (Brush)FindResource("TextSecondary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 0, 0)
            });

            dock.Children.Add(info);
            card.Child = dock;
            TasksCardsPanel.Children.Add(card);
        }
    }

    private void OnNewTaskClick(object sender, RoutedEventArgs e) => OpenTaskEditor(null);
    private void OnBackToTasksClick(object sender, RoutedEventArgs e) => ShowTasksList();

    private void OnCancelTaskDeleteClick(object sender, RoutedEventArgs e)
    {
        _taskDeleteMode = false;
        _selectedTaskIds.Clear();
        RenderTasksCards();
    }

    private void OnDeleteTasksClick(object sender, RoutedEventArgs e)
    {
        if (!_taskDeleteMode)
        {
            if (_tasks.Count == 0) return;
            _taskDeleteMode = true;
            _selectedTaskIds.Clear();
            RenderTasksCards();
            return;
        }
        if (_selectedTaskIds.Count == 0)
        {
            MessageBox.Show("请先勾选要删除的任务。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = MessageBox.Show($"确定删除选中的 {_selectedTaskIds.Count} 个任务模板吗？此操作不可撤销。",
            "二次确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        foreach (var id in _selectedTaskIds) _store.DeleteTask(id);
        _tasks.RemoveAll(t => _selectedTaskIds.Contains(t.Id));
        _selectedTaskIds.Clear();
        _taskDeleteMode = false;
        RenderTasksCards();
    }

    private void OnSaveTaskClick(object sender, RoutedEventArgs e)
    {
        var task = _editingTask ?? new ActivityTask();
        if (_editingTask == null) _tasks.Add(task);
        task.Name = string.IsNullOrWhiteSpace(TaskNameBox.Text) ? "未命名任务" : TaskNameBox.Text.Trim();
        task.ReasoningMode = TaskModeReasoning.IsChecked == true;
        task.Guide = TaskGuideBox.Text.Trim();
        task.Blocks.Clear();
        _store.SaveTask(task);
        RenderTasksCards();
        ShowTasksList();
    }

    private void ExportTask(ActivityTask t)
    {
        var dlg = new SaveFileDialog
        {
            FileName = $"{t.Name}.gamerx-task.json",
            Filter = "gamerX 任务分享文件 (*.json)|*.json"
        };
        if (dlg.ShowDialog() == true)
        {
            TaskLibraryService.ExportShareFile(t, dlg.FileName);
            MessageBox.Show("任务流程已导出，可直接发给其他玩家导入使用。", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnImportTaskClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "gamerX 任务分享文件 (*.json)|*.json|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var imported = TaskLibraryService.ImportShareFile(dlg.FileName);
            _tasks.Add(imported);
            _store.SaveTask(imported);
            RenderTasksCards();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"导入失败: {ex.Message}", "导入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ==================== TAB 3: 设置（模型 + 按键映射组 + 服务器） ====================
    private void ShowSettingsMain()
    {
        StopServerEditorPolling();
        SettingsMainView.Visibility = Visibility.Visible;
        LocalCoreEditorView.Visibility = Visibility.Collapsed;
        KeymapEditorView.Visibility = Visibility.Collapsed;
        ServerEditorView.Visibility = Visibility.Collapsed;
        RenderServersCards();
    }

    private void OpenLocalCoreEditor()
    {
        StopServerEditorPolling();
        LoadInferenceSettingsToUi();
        UpdateLocalComponentsUi();
        RebuildUnifiedModels();
        InferenceConfigStatusText.Text = string.Empty;

        SettingsMainView.Visibility = Visibility.Collapsed;
        KeymapEditorView.Visibility = Visibility.Collapsed;
        ServerEditorView.Visibility = Visibility.Collapsed;
        LocalCoreEditorView.Visibility = Visibility.Visible;
    }

    private void StopServerEditorPolling()
    {
        try { _serverEditorPollCts?.Cancel(); } catch { }
        try { _serverEditorPollCts?.Dispose(); } catch { }
        _serverEditorPollCts = null;
    }

    // --- Keymap Groups (Creator Mode) ---
    private void OpenKeymapEditor(KeymapGroup? group)
    {
        _editingKeymap = group;
        KeymapEditorTitle.Text = group == null ? "添加按键映射组" : $"编辑映射组 · {group.Name}";
        KeymapGroupNameBox.Text = group?.Name ?? string.Empty;
        _draftKeyBindings = group != null
            ? group.Bindings.Select(b => new KeyBindingEntry { Key = b.Key, Action = b.Action, RemapTo = b.RemapTo }).ToList()
            : new List<KeyBindingEntry>();
        RenderKeymapRows();

        SettingsMainView.Visibility = Visibility.Collapsed;
        LocalCoreEditorView.Visibility = Visibility.Collapsed;
        ServerEditorView.Visibility = Visibility.Collapsed;
        KeymapEditorView.Visibility = Visibility.Visible;
    }

    private void RenderKeymapRows()
    {
        KeymapRowsPanel.Children.Clear();
        if (_draftKeyBindings.Count == 0)
        {
            KeymapRowsPanel.Children.Add(MakeEmptyCard("暂无按键说明，点击右上角「+ 添加单键」添加。"));
            return;
        }

        var remapOptions = new List<string> { "（不重映射）" };
        remapOptions.AddRange(_supportedKeys);

        foreach (var entry in _draftKeyBindings)
        {
            var rowBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = (Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var keyCombo = new ComboBox
            {
                ItemsSource = _supportedKeys,
                SelectedItem = _supportedKeys.FirstOrDefault(k => string.Equals(k, entry.Key, StringComparison.OrdinalIgnoreCase)) ?? "W",
                Height = 32,
                Padding = new Thickness(8, 4, 8, 4),
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 12,
                Background = Brushes.White
            };
            keyCombo.SelectionChanged += (_, _) =>
            {
                if (keyCombo.SelectedItem is string k) entry.Key = k;
            };
            Grid.SetColumn(keyCombo, 0);

            var actionBox = new TextBox
            {
                Text = entry.Action,
                Height = 32,
                ToolTip = "告诉模型该按键的功能（如：向前移动、冲刺、打开背包）"
            };
            actionBox.TextChanged += (_, _) => entry.Action = actionBox.Text;
            Grid.SetColumn(actionBox, 2);

            var remapCombo = new ComboBox
            {
                ItemsSource = remapOptions,
                SelectedItem = string.IsNullOrWhiteSpace(entry.RemapTo)
                    ? "（不重映射）"
                    : remapOptions.FirstOrDefault(k => string.Equals(k, entry.RemapTo, StringComparison.OrdinalIgnoreCase)) ?? "（不重映射）",
                Height = 32,
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 11.5,
                Background = Brushes.White,
                ToolTip = "可选：物理重映射到另一个按键"
            };
            remapCombo.SelectionChanged += (_, _) =>
            {
                if (remapCombo.SelectedItem is string r)
                    entry.RemapTo = r == "（不重映射）" ? string.Empty : r;
            };
            Grid.SetColumn(remapCombo, 4);

            var rmBtn = new Button
            {
                Content = "×",
                Style = (Style)FindResource("SecondaryButton"),
                Padding = new Thickness(10, 4, 10, 4)
            };
            rmBtn.Click += (_, _) =>
            {
                _draftKeyBindings.Remove(entry);
                RenderKeymapRows();
            };
            Grid.SetColumn(rmBtn, 6);

            grid.Children.Add(keyCombo);
            grid.Children.Add(actionBox);
            grid.Children.Add(remapCombo);
            grid.Children.Add(rmBtn);
            rowBorder.Child = grid;
            KeymapRowsPanel.Children.Add(rowBorder);
        }
    }

    private void OnAddSingleKeyRowClick(object sender, RoutedEventArgs e)
    {
        _draftKeyBindings.Add(new KeyBindingEntry { Key = "W", Action = string.Empty });
        RenderKeymapRows();
    }

    private void RenderKeymapsCards()
    {
        KeymapsCardsPanel.Children.Clear();
        var groups = _keymaps;
        _selectedKeymapIds.RemoveWhere(id => groups.All(g => g.Id != id));

        CancelKeymapDeleteButton.Visibility = _keymapDeleteMode ? Visibility.Visible : Visibility.Collapsed;
        AddKeymapButton.Visibility = _keymapDeleteMode ? Visibility.Collapsed : Visibility.Visible;
        DeleteKeymapsButton.Style = (Style)FindResource(_keymapDeleteMode ? "DangerButton" : "SecondaryButton");
        DeleteKeymapsButton.Content = _keymapDeleteMode
            ? (_selectedKeymapIds.Count > 0 ? $"确认删除 ({_selectedKeymapIds.Count})" : "确认删除")
            : "删除";

        if (groups.Count == 0)
        {
            KeymapsCardsPanel.Children.Add(new TextBlock
            {
                Text = "暂无按键映射组，点击右上角「+ 添加映射组」创建。",
                Foreground = (Brush)FindResource("TextMuted"),
                FontSize = 12.5
            });
            return;
        }

        foreach (var grp in groups)
        {
            var row = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = (Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var dock = new DockPanel();
            if (_keymapDeleteMode)
            {
                var chk = new CheckBox
                {
                    IsChecked = _selectedKeymapIds.Contains(grp.Id),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0)
                };
                chk.Checked += (_, _) => { _selectedKeymapIds.Add(grp.Id); DeleteKeymapsButton.Content = $"确认删除 ({_selectedKeymapIds.Count})"; };
                chk.Unchecked += (_, _) => { _selectedKeymapIds.Remove(grp.Id); DeleteKeymapsButton.Content = _selectedKeymapIds.Count > 0 ? $"确认删除 ({_selectedKeymapIds.Count})" : "确认删除"; };
                DockPanel.SetDock(chk, Dock.Left);
                dock.Children.Add(chk);
            }
            else
            {
                var editBtn = new Button { Content = "编辑", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(10, 4, 10, 4) };
                editBtn.Click += (_, _) => OpenKeymapEditor(grp);
                DockPanel.SetDock(editBtn, Dock.Right);
                dock.Children.Add(editBtn);
            }

            var info = new StackPanel();
            info.Children.Add(new TextBlock { Text = grp.Name, FontSize = 13, FontWeight = FontWeights.SemiBold });
            string keysPreview = string.Join(" · ", grp.Bindings.Take(6).Select(b => $"{b.Key}:{b.Action}"));
            info.Children.Add(new TextBlock
            {
                Text = grp.Bindings.Count > 0 ? keysPreview : "空映射组",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("TextSecondary"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });

            dock.Children.Add(info);
            row.Child = dock;
            KeymapsCardsPanel.Children.Add(row);
        }
    }

    private void OnAddKeymapGroupClick(object sender, RoutedEventArgs e) => OpenKeymapEditor(null);

    private void OnSaveKeymapGroupClick(object sender, RoutedEventArgs e)
    {
        var grp = _editingKeymap ?? new KeymapGroup();
        if (_editingKeymap == null) _keymaps.Add(grp);
        grp.Name = string.IsNullOrWhiteSpace(KeymapGroupNameBox.Text) ? "未命名映射组" : KeymapGroupNameBox.Text.Trim();
        grp.Bindings = _draftKeyBindings
            .Where(b => !string.IsNullOrWhiteSpace(b.Key))
            .Select(b => new KeyBindingEntry { Key = b.Key.Trim(), Action = b.Action.Trim(), RemapTo = b.RemapTo.Trim() })
            .ToList();
        _store.SaveKeymap(grp);
        RenderKeymapsCards();
        ShowSettingsMain();
    }

    private void OnCancelKeymapDeleteClick(object sender, RoutedEventArgs e)
    {
        _keymapDeleteMode = false;
        _selectedKeymapIds.Clear();
        RenderKeymapsCards();
    }

    private void OnDeleteKeymapsClick(object sender, RoutedEventArgs e)
    {
        if (!_keymapDeleteMode)
        {
            if (_keymaps.Count == 0) return;
            _keymapDeleteMode = true;
            _selectedKeymapIds.Clear();
            RenderKeymapsCards();
            return;
        }
        if (_selectedKeymapIds.Count == 0)
        {
            MessageBox.Show("请先勾选要删除的映射组。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = MessageBox.Show($"确定删除选中的 {_selectedKeymapIds.Count} 个按键映射组吗？",
            "二次确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        foreach (var id in _selectedKeymapIds) _store.DeleteKeymap(id);
        _keymaps.RemoveAll(k => _selectedKeymapIds.Contains(k.Id));
        _selectedKeymapIds.Clear();
        _keymapDeleteMode = false;
        RenderKeymapsCards();
    }

    // --- Servers (gamerXserver / SSH auto-bootstrap / Cloudflare) ---
    private void OpenServerEditor(ServerProfile? server)
    {
        StopServerEditorPolling();
        _editingServer = server;
        _serverDownloadedModels = null;
        _serverCatalogModels = new List<RemoteModelEntry>();
        _serverCatalogProjectors = new List<RemoteModelEntry>();
        _serverEditorNativeUrl = server != null ? _bootstrap.GetResolvedUrl(server) : null;

        ServerEditorTitle.Text = server == null ? "添加服务器" : $"服务器核心 · {server.Name}";
        ServerNameBox.Text = server?.Name ?? string.Empty;
        ServerUrlBox.Text = server?.Url ?? string.Empty;
        ServerTokenBox.Text = server?.Token ?? string.Empty;
        ServerSshHostBox.Text = server?.SshHost ?? string.Empty;
        ServerSshPortBox.Text = (server?.SshPort > 0 ? server.SshPort : 22).ToString();
        ServerRemotePortBox.Text = (server?.RemoteServerPort > 0 ? server.RemoteServerPort : 17650).ToString();
        ServerSshUserBox.Text = string.IsNullOrWhiteSpace(server?.SshUser) ? "root" : server!.SshUser;
        ServerSshPasswordBox.Password = server?.SshPassword ?? string.Empty;
        ServerSshKeyBox.Text = server?.SshKeyPath ?? string.Empty;
        ServerAdvancedExpander.IsExpanded = !string.IsNullOrWhiteSpace(server?.SshKeyPath) || !string.IsNullOrWhiteSpace(server?.Token);
        ServerModelRepoBox.Text = string.IsNullOrWhiteSpace(server?.ModelRepoUrl)
            ? _modelLib.Core.RepoUrl
            : server!.ModelRepoUrl;
        ServerModelProgressCard.Visibility = Visibility.Collapsed;
        ServerModelProgressBar.Value = 0;
        ServerModelProgressText.Text = string.Empty;
        ServerCoreSummaryText.Text = "正在读取核心列表...";
        ServerEditorStatusText.Text = string.Empty;

        // Per-server inference parameters & GPU settings
        string srvKv = string.IsNullOrWhiteSpace(server?.KvCacheType) ? "f16" : server!.KvCacheType.Trim().ToLowerInvariant();
        SelectComboByTag(ServerKvCacheTypeCombo, srvKv, 0);
        string srvUb = (server != null && server.NUbatch > 0 ? server.NUbatch : 1024).ToString();
        SelectComboByTag(ServerNUbatchCombo, srvUb, 1);
        string srvGpuTag = (server != null && server.GpuLayers == 0) ? "0" : "99";
        SelectComboByTag(ServerGpuModeCombo, srvGpuTag, 0);
        float srvTemp = server != null ? Math.Clamp(server.Temperature, 0f, 1.5f) : 0.7f;
        float srvTopP = server != null && server.TopP > 0f ? Math.Clamp(server.TopP, 0.1f, 1.0f) : 0.95f;
        ServerTemperatureSlider.Value = srvTemp;
        ServerTopPSlider.Value = srvTopP;
        ServerTemperatureValueText.Text = srvTemp.ToString("0.00");
        ServerTopPValueText.Text = srvTopP.ToString("0.00");

        RebuildServerModelCombos(
            string.IsNullOrWhiteSpace(server?.ModelFile) ? "Lumine2.Q4_K_S.gguf" : server!.ModelFile,
            string.IsNullOrWhiteSpace(server?.ProjectorFile) ? "mmproj-Lumine2.gguf" : server!.ProjectorFile);

        var connType = server?.ConnectionType ?? ServerConnectionType.GamerXServer;
        foreach (ComboBoxItem item in ServerConnTypeCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), connType.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                ServerConnTypeCombo.SelectedItem = item;
                break;
            }
        }
        UpdateServerEditorFields(connType);
        UpdateServerComponentsUi(server, info: null);

        SettingsMainView.Visibility = Visibility.Collapsed;
        LocalCoreEditorView.Visibility = Visibility.Collapsed;
        KeymapEditorView.Visibility = Visibility.Collapsed;
        ServerEditorView.Visibility = Visibility.Visible;

        _ = RefreshServerEditorCoreAsync(server);
    }

    private void UpdateServerComponentsUi(ServerProfile? server, RemoteServerInfo? info)
    {
        if (ServerCompConnText == null) return;
        var green = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
        var amber = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
        var red = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
        var gray = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

        if (info != null)
        {
            ServerCompConnDot.Background = green;
            ServerCompConnText.Text = $"已连接 · gamerXserver v{info.ServerVersion}";

            string gpuStr = string.IsNullOrWhiteSpace(info.GpuInfo) ? "未检测到独立显卡" : info.GpuInfo.Trim();
            bool hasGpu = !string.IsNullOrWhiteSpace(info.GpuInfo) &&
                          !gpuStr.Contains("CPU", StringComparison.OrdinalIgnoreCase) &&
                          !gpuStr.Contains("none", StringComparison.OrdinalIgnoreCase);
            ServerCompGpuDot.Background = hasGpu ? green : amber;
            ServerCompGpuText.Text = gpuStr;
            if (ServerGpuModeCombo.Items.Count > 0 && ServerGpuModeCombo.Items[0] is ComboBoxItem gpuItem)
            {
                gpuItem.Content = hasGpu ? $"GPU 全部卸载 (99 层 · {gpuStr})" : "GPU 全部卸载 (99 层)";
            }

            if (info.InferenceReady)
            {
                ServerCompCoreDot.Background = green;
                string modelShort = string.IsNullOrWhiteSpace(info.ModelFile)
                    ? "已就绪"
                    : Path.GetFileNameWithoutExtension(info.ModelFile);
                ServerCompCoreText.Text = $"{modelShort} · KV {(string.IsNullOrWhiteSpace(info.KvCacheType) ? "F16" : info.KvCacheType.ToUpperInvariant())} · uBatch {(info.NUbatch > 0 ? info.NUbatch : 1024)}";
            }
            else if (!string.IsNullOrWhiteSpace(info.BootstrapStatus) &&
                     info.BootstrapStatus.StartsWith("error", StringComparison.OrdinalIgnoreCase))
            {
                ServerCompCoreDot.Background = red;
                ServerCompCoreText.Text = !string.IsNullOrWhiteSpace(info.BootstrapStep) ? info.BootstrapStep : info.BootstrapStatus;
            }
            else
            {
                ServerCompCoreDot.Background = amber;
                ServerCompCoreText.Text = !string.IsNullOrWhiteSpace(info.BootstrapStep)
                    ? info.BootstrapStep
                    : (string.IsNullOrWhiteSpace(info.CoreVersion) ? "部署/加载中..." : info.CoreVersion);
            }

            ServerCompStackDot.Background = info.SupportsHosted ? green : amber;
            string modeStack = info.SupportsHosted ? "托管 + 分离模式 ✓" : "分离推理模式 ✓";
            ServerCompStackText.Text = $"{modeStack} · Temp {info.Temperature:0.00} · Top-P {info.TopP:0.00}";
        }
        else
        {
            bool hasResolved = server != null && !string.IsNullOrWhiteSpace(_bootstrap.GetResolvedUrl(server));
            ServerCompConnDot.Background = hasResolved ? amber : gray;
            ServerCompConnText.Text = server == null
                ? "新建服务器（保存并连接后检测）"
                : (hasResolved ? "正在检测远端状态..." : "未连接（点击「保存并连接」接入）");

            string cachedGpu = server?.GpuInfo ?? string.Empty;
            ServerCompGpuDot.Background = string.IsNullOrWhiteSpace(cachedGpu) ? gray : green;
            ServerCompGpuText.Text = string.IsNullOrWhiteSpace(cachedGpu) ? "待连接检测" : cachedGpu;
            if (ServerGpuModeCombo.Items.Count > 0 && ServerGpuModeCombo.Items[0] is ComboBoxItem gpuItem)
            {
                gpuItem.Content = string.IsNullOrWhiteSpace(cachedGpu)
                    ? "GPU 全部卸载 (99 层)"
                    : $"GPU 全部卸载 (99 层 · {cachedGpu})";
            }

            string cachedCore = server?.CoreVersion ?? string.Empty;
            ServerCompCoreDot.Background = string.IsNullOrWhiteSpace(cachedCore) ? gray : amber;
            ServerCompCoreText.Text = string.IsNullOrWhiteSpace(cachedCore) ? "待连接检测" : cachedCore;

            ServerCompStackDot.Background = gray;
            ServerCompStackText.Text = server != null
                ? $"KV {(string.IsNullOrWhiteSpace(server.KvCacheType) ? "F16" : server.KvCacheType.ToUpperInvariant())} · Temp {server.Temperature:0.00} · Top-P {server.TopP:0.00}"
                : "待连接检测";
        }
    }

    private async void OnServerRefreshStatusClick(object sender, RoutedEventArgs e)
    {
        ServerRefreshStatusButton.IsEnabled = false;
        try
        {
            await RefreshServerEditorCoreAsync(_editingServer);
        }
        finally
        {
            ServerRefreshStatusButton.IsEnabled = true;
        }
    }

    private ServerConnectionType GetSelectedServerConnType()
    {
        if (ServerConnTypeCombo.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<ServerConnectionType>(item.Tag?.ToString(), out var t))
            return t;
        return ServerConnectionType.GamerXServer;
    }

    private void OnServerConnTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServerUrlFields == null || ServerSshFields == null) return;
        UpdateServerEditorFields(GetSelectedServerConnType());
    }

    private void UpdateServerEditorFields(ServerConnectionType type)
    {
        if (type == ServerConnectionType.Ssh)
        {
            ServerUrlFields.Visibility = Visibility.Collapsed;
            ServerSshFields.Visibility = Visibility.Visible;
            if (ServerSshAdvancedFields != null) ServerSshAdvancedFields.Visibility = Visibility.Visible;
        }
        else
        {
            ServerUrlFields.Visibility = Visibility.Visible;
            ServerSshFields.Visibility = Visibility.Collapsed;
            if (ServerSshAdvancedFields != null) ServerSshAdvancedFields.Visibility = Visibility.Collapsed;
            ServerUrlLabel.Text = type == ServerConnectionType.Cloudflare
                ? "Cloudflare 隧道地址（如 https://xxx.trycloudflare.com）"
                : "gamerXserver 地址（如 http://192.168.1.10:17650）";
        }
    }

    private void OnBrowseSshKeyClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "私钥文件 (*.*)|*.*" };
        if (dlg.ShowDialog() == true) ServerSshKeyBox.Text = dlg.FileName;
    }

    private string? GetSelectedServerModelFile() => (ServerModelFileCombo.SelectedItem as ServerModelOption)?.FileName;
    private string? GetSelectedServerProjectorFile() => (ServerProjectorFileCombo.SelectedItem as ServerModelOption)?.FileName;

    private void RebuildServerModelCombos(string? preferredModel, string? preferredProjector)
    {
        var dl = _serverDownloadedModels;
        var modelOpts = new List<ServerModelOption>();
        var projOpts = new List<ServerModelOption>();
        var seenModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenProjs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (dl != null)
        {
            foreach (var m in dl.Models)
            {
                if (seenModels.Add(m.FileName))
                    modelOpts.Add(new ServerModelOption(m.FileName, m.SizeBytes, true, m.Active, m.Loaded));
            }
            foreach (var p in dl.Projectors)
            {
                if (seenProjs.Add(p.FileName))
                    projOpts.Add(new ServerModelOption(p.FileName, p.SizeBytes, true, p.Active, p.Loaded));
            }
        }

        foreach (var rm in _serverCatalogModels)
        {
            if (seenModels.Add(rm.FileName))
                modelOpts.Add(new ServerModelOption(rm.FileName, rm.SizeBytes, false, false, false));
        }
        foreach (var rp in _serverCatalogProjectors)
        {
            if (seenProjs.Add(rp.FileName))
                projOpts.Add(new ServerModelOption(rp.FileName, rp.SizeBytes, false, false, false));
        }

        if (!string.IsNullOrWhiteSpace(preferredModel) && seenModels.Add(preferredModel))
            modelOpts.Add(new ServerModelOption(preferredModel, 0, false, false, false));
        if (!string.IsNullOrWhiteSpace(preferredProjector) && seenProjs.Add(preferredProjector))
            projOpts.Add(new ServerModelOption(preferredProjector, 0, false, false, false));

        _serverModelOptions = modelOpts;
        _serverProjectorOptions = projOpts;

        _suppressServerModelComboEvent = true;
        ServerModelFileCombo.ItemsSource = null;
        ServerModelFileCombo.ItemsSource = _serverModelOptions;
        ServerModelFileCombo.SelectedItem =
            _serverModelOptions.FirstOrDefault(x => string.Equals(x.FileName, preferredModel, StringComparison.OrdinalIgnoreCase))
            ?? _serverModelOptions.FirstOrDefault(x => x.IsLoaded || x.IsActive)
            ?? _serverModelOptions.FirstOrDefault();

        ServerProjectorFileCombo.ItemsSource = null;
        ServerProjectorFileCombo.ItemsSource = _serverProjectorOptions;
        ServerProjectorFileCombo.SelectedItem =
            _serverProjectorOptions.FirstOrDefault(x => string.Equals(x.FileName, preferredProjector, StringComparison.OrdinalIgnoreCase))
            ?? _serverProjectorOptions.FirstOrDefault(x => x.IsLoaded || x.IsActive)
            ?? _serverProjectorOptions.FirstOrDefault();
        _suppressServerModelComboEvent = false;

        UpdateServerModelActionButtons();
    }

    private void UpdateServerModelActionButtons()
    {
        var selM = ServerModelFileCombo.SelectedItem as ServerModelOption;
        if (selM != null)
        {
            ServerModelActionButton.IsEnabled = !selM.IsLoaded;
            ServerModelActionButton.Content = selM.IsLoaded ? "运行中" : (selM.IsDownloaded ? "启用" : "下载并启用");
            ServerDeleteModelButton.Visibility = selM.IsDownloaded ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ServerModelActionButton.IsEnabled = false;
            ServerModelActionButton.Content = "下载并启用";
            ServerDeleteModelButton.Visibility = Visibility.Collapsed;
        }

        var selP = ServerProjectorFileCombo.SelectedItem as ServerModelOption;
        if (selP != null)
        {
            ServerProjectorActionButton.IsEnabled = !selP.IsLoaded;
            ServerProjectorActionButton.Content = selP.IsLoaded ? "运行中" : (selP.IsDownloaded ? "启用" : "下载并启用");
            ServerDeleteProjectorButton.Visibility = selP.IsDownloaded ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ServerProjectorActionButton.IsEnabled = false;
            ServerProjectorActionButton.Content = "下载并启用";
            ServerDeleteProjectorButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnServerModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressServerModelComboEvent) return;
        UpdateServerModelActionButtons();
    }

    private void OnServerProjectorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressServerModelComboEvent) return;
        UpdateServerModelActionButtons();
    }

    private async Task RefreshServerEditorCoreAsync(ServerProfile? server)
    {
        string repo = ServerModelRepoBox.Text.Trim();
        string curModel = GetSelectedServerModelFile() ?? server?.ModelFile ?? string.Empty;
        string curProj = GetSelectedServerProjectorFile() ?? server?.ProjectorFile ?? string.Empty;

        string? resolvedUrl = _serverEditorNativeUrl;
        if (string.IsNullOrWhiteSpace(resolvedUrl) && server != null)
            resolvedUrl = _bootstrap.GetResolvedUrl(server);

        Task<ServerModelsListDto?> downloadedTask = Task.FromResult<ServerModelsListDto?>(null);
        Task<(string Status, string Step, bool HostedAvailable, List<string> Log)?> bootTask =
            Task.FromResult<(string, string, bool, List<string>)?>(null);
        Task<RemoteServerInfo?> infoTask = Task.FromResult<RemoteServerInfo?>(null);

        if (!string.IsNullOrWhiteSpace(resolvedUrl))
        {
            var client = new GamerXServerClient(resolvedUrl, server?.Token ?? ServerTokenBox.Text.Trim());
            downloadedTask = Task.Run(async () =>
            {
                try { return await client.GetDownloadedModelsAsync(); } catch { return null; }
            });
            bootTask = Task.Run(async () =>
            {
                try { return ((string, string, bool, List<string>)?)await client.GetBootstrapStatusAsync(); } catch { return null; }
            });
            infoTask = Task.Run(async () =>
            {
                try { return await client.GetInfoAsync(); } catch { return null; }
            });
        }

        Task<(List<RemoteModelEntry> Models, List<RemoteModelEntry> Projectors)?> catalogTask =
            string.IsNullOrWhiteSpace(repo)
                ? Task.FromResult<(List<RemoteModelEntry>, List<RemoteModelEntry>)?>(null)
                : Task.Run(async () =>
                {
                    try { return ((List<RemoteModelEntry>, List<RemoteModelEntry>)?)await _modelLib.FetchRemoteCatalogAllAsync(repo); }
                    catch { return null; }
                });

        await Task.WhenAll(downloadedTask, bootTask, infoTask, catalogTask);

        if (_editingServer != server || ServerEditorView.Visibility != Visibility.Visible) return;

        var dl = downloadedTask.Result;
        var cat = catalogTask.Result;
        var boot = bootTask.Result;
        var info = infoTask.Result;
        UpdateServerComponentsUi(server, info);

        if (dl != null)
        {
            _serverDownloadedModels = dl;
            if (!string.IsNullOrWhiteSpace(dl.ActiveModelFile) && string.IsNullOrWhiteSpace(curModel))
                curModel = dl.ActiveModelFile;
            if (!string.IsNullOrWhiteSpace(dl.ActiveProjectorFile) && string.IsNullOrWhiteSpace(curProj))
                curProj = dl.ActiveProjectorFile;
        }
        if (cat.HasValue)
        {
            _serverCatalogModels = cat.Value.Models;
            _serverCatalogProjectors = cat.Value.Projectors;
        }

        RebuildServerModelCombos(curModel, curProj);

        if (dl != null)
        {
            string loaded = !string.IsNullOrWhiteSpace(dl.LoadedModelFile) ? $" · 运行中：{Path.GetFileNameWithoutExtension(dl.LoadedModelFile)}" : string.Empty;
            ServerCoreSummaryText.Text = $"服务端已下载 {dl.Models.Count} 模型 / {dl.Projectors.Count} 投影{loaded}";
        }
        else if (cat.HasValue)
        {
            ServerCoreSummaryText.Text = $"仓库共 {cat.Value.Models.Count} 模型 / {cat.Value.Projectors.Count} 投影（连接服务器后显示已下载状态）";
        }
        else
        {
            ServerCoreSummaryText.Text = "未连接服务器，保存并连接后可查看服务端已下载文件";
        }

        if (boot.HasValue && (boot.Value.Status == "running" || boot.Value.Status == "provisioning") && !string.IsNullOrWhiteSpace(resolvedUrl))
        {
            UpdateServerProgressUi(boot.Value.Step);
            StartServerEditorPolling(resolvedUrl, server?.Token ?? ServerTokenBox.Text.Trim());
        }
        else
        {
            ServerModelProgressCard.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateServerProgressUi(string step)
    {
        ServerModelProgressCard.Visibility = Visibility.Visible;
        ServerModelProgressText.Text = string.IsNullOrWhiteSpace(step) ? "服务端处理中..." : step;
        var m = Regex.Match(step ?? string.Empty, @"(\d{1,3})\s*%");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int pct))
        {
            ServerModelProgressBar.IsIndeterminate = false;
            ServerModelProgressBar.Value = Math.Clamp(pct, 0, 100);
        }
        else
        {
            ServerModelProgressBar.IsIndeterminate = true;
        }
    }

    private void StartServerEditorPolling(string nativeUrl, string token)
    {
        StopServerEditorPolling();
        var cts = new CancellationTokenSource();
        _serverEditorPollCts = cts;
        var editingSnapshot = _editingServer;

        _ = Task.Run(async () =>
        {
            var client = new GamerXServerClient(nativeUrl, token);
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var (status, step, _, _) = await client.GetBootstrapStatusAsync(cts.Token);
                    bool isBusy = status == "running" || status == "provisioning";
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (cts.IsCancellationRequested || ServerEditorView.Visibility != Visibility.Visible) return;
                        if (isBusy)
                        {
                            UpdateServerProgressUi(step);
                        }
                        else
                        {
                            bool isReady = status.StartsWith("ready", StringComparison.OrdinalIgnoreCase)
                                || status.StartsWith("split-only", StringComparison.OrdinalIgnoreCase);
                            ServerModelProgressBar.IsIndeterminate = false;
                            ServerModelProgressBar.Value = isReady ? 100 : 0;
                            ServerModelProgressText.Text = isReady
                                ? "服务端核心已就绪"
                                : $"服务端状态：{step}";
                            if (isReady)
                                ServerModelProgressCard.Visibility = Visibility.Collapsed;
                            _ = RefreshServerEditorCoreAsync(editingSnapshot);
                        }
                    });
                    if (!isBusy) break;
                }
                catch
                {
                    try { await Task.Delay(2000, cts.Token); } catch { break; }
                    continue;
                }
                try { await Task.Delay(1000, cts.Token); } catch { break; }
            }
        }, cts.Token);
    }

    private ServerProfile BuildServerProfileFromEditor()
    {
        var srv = _editingServer ?? new ServerProfile();
        srv.Name = string.IsNullOrWhiteSpace(ServerNameBox.Text) ? "未命名服务器" : ServerNameBox.Text.Trim();
        srv.ConnectionType = GetSelectedServerConnType();
        srv.Url = ServerUrlBox.Text.Trim();
        srv.Token = ServerTokenBox.Text.Trim();
        srv.SshHost = ServerSshHostBox.Text.Trim();
        srv.SshPort = int.TryParse(ServerSshPortBox.Text.Trim(), out int sp) && sp > 0 ? sp : 22;
        srv.RemoteServerPort = int.TryParse(ServerRemotePortBox.Text.Trim(), out int rp) && rp > 0 ? rp : 17650;
        srv.SshUser = string.IsNullOrWhiteSpace(ServerSshUserBox.Text) ? "root" : ServerSshUserBox.Text.Trim();
        srv.SshPassword = ServerSshPasswordBox.Password;
        srv.SshKeyPath = ServerSshKeyBox.Text.Trim();
        srv.ModelRepoUrl = string.IsNullOrWhiteSpace(ServerModelRepoBox.Text) ? _modelLib.Core.RepoUrl : ServerModelRepoBox.Text.Trim();
        srv.ModelFile = GetSelectedServerModelFile()?.Trim() ?? string.Empty;
        srv.ProjectorFile = GetSelectedServerProjectorFile()?.Trim() ?? string.Empty;
        srv.KvCacheType = (ServerKvCacheTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "f16";
        srv.NUbatch = int.TryParse((ServerNUbatchCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int ub) && ub > 0 ? ub : 1024;
        srv.GpuLayers = int.TryParse((ServerGpuModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int gl) ? gl : 99;
        srv.Temperature = (float)Math.Round(ServerTemperatureSlider.Value, 2);
        srv.TopP = (float)Math.Round(ServerTopPSlider.Value, 2);
        return srv;
    }

    private async Task ApplyServerModelSelectionAsync()
    {
        bool isNew = _editingServer == null;
        var srv = BuildServerProfileFromEditor();
        if (isNew)
        {
            _editingServer = srv;
            _servers.Add(srv);
        }
        _store.SaveServer(srv);

        ServerModelActionButton.IsEnabled = false;
        ServerProjectorActionButton.IsEnabled = false;
        ServerEditorStatusText.Text = string.Empty;
        UpdateServerProgressUi("正在连接服务器并下发模型配置...");

        try
        {
            var (nativeUrl, _) = await _bootstrap.EnsureConnectedAsync(srv, msg =>
                Dispatcher.Invoke(() => UpdateServerProgressUi(msg)));
            _serverEditorNativeUrl = nativeUrl;
            var client = new GamerXServerClient(nativeUrl, srv.Token);
            await client.UpdateModelConfigAsync(srv.ModelRepoUrl, srv.ModelFile, srv.ProjectorFile, restartNow: true);
            StartServerEditorPolling(nativeUrl, srv.Token);
            _ = RefreshRealServerStatusAsync(srv, nativeUrl);
        }
        catch (Exception ex)
        {
            ServerModelProgressCard.Visibility = Visibility.Collapsed;
            ServerEditorStatusText.Text = $"下发核心配置失败：{ex.Message}";
            UpdateServerModelActionButtons();
        }
    }

    private async void OnServerModelActionClick(object sender, RoutedEventArgs e) => await ApplyServerModelSelectionAsync();
    private async void OnServerProjectorActionClick(object sender, RoutedEventArgs e) => await ApplyServerModelSelectionAsync();

    private async Task DeleteSelectedServerFileAsync(ServerModelOption? opt)
    {
        if (opt == null || !opt.IsDownloaded || _editingServer == null) return;
        try
        {
            string? url = _serverEditorNativeUrl ?? _bootstrap.GetResolvedUrl(_editingServer);
            if (string.IsNullOrWhiteSpace(url))
            {
                var (nativeUrl, _) = await _bootstrap.EnsureConnectedAsync(_editingServer);
                url = nativeUrl;
                _serverEditorNativeUrl = nativeUrl;
            }
            var client = new GamerXServerClient(url, _editingServer.Token);
            await client.DeleteRemoteModelAsync(opt.FileName);
            ServerEditorStatusText.Text = $"已从服务端删除 {opt.FileName}。";
            await RefreshServerEditorCoreAsync(_editingServer);
        }
        catch (Exception ex)
        {
            ServerEditorStatusText.Text = $"删除服务端文件失败：{ex.Message}";
        }
    }

    private async void OnServerDeleteModelClick(object sender, RoutedEventArgs e) =>
        await DeleteSelectedServerFileAsync(ServerModelFileCombo.SelectedItem as ServerModelOption);

    private async void OnServerDeleteProjectorClick(object sender, RoutedEventArgs e) =>
        await DeleteSelectedServerFileAsync(ServerProjectorFileCombo.SelectedItem as ServerModelOption);

    private async void OnServerRefreshModelsClick(object sender, RoutedEventArgs e)
    {
        ServerRefreshModelsButton.IsEnabled = false;
        ServerCoreSummaryText.Text = "正在刷新服务端与仓库列表...";
        try
        {
            await RefreshServerEditorCoreAsync(_editingServer);
        }
        finally
        {
            ServerRefreshModelsButton.IsEnabled = true;
        }
    }

    private async Task SyncServerGamesAsync(ServerProfile srv, string nativeUrl)
    {
        var client = new GamerXServerClient(nativeUrl, srv.Token);
        var remoteGames = await client.GetGamesAsync();
        srv.SyncedGameCount = remoteGames.Count;
        foreach (var rg in remoteGames)
        {
            var existing = _games.FirstOrDefault(g => g.Id == rg.Id);
            if (existing == null)
            {
                existing = new GameProfile
                {
                    Id = rg.Id,
                    Name = rg.Name,
                    RunMode = GameRunMode.Hosted,
                    ServerId = srv.Id,
                    ExecutablePath = rg.ExecutablePath,
                    PlayerInstruction = rg.PlayerInstruction
                };
                _games.Add(existing);
            }
            else
            {
                existing.Name = rg.Name;
                existing.ServerId = srv.Id;
                existing.RunMode = GameRunMode.Hosted;
                if (!string.IsNullOrWhiteSpace(rg.ExecutablePath)) existing.ExecutablePath = rg.ExecutablePath;
            }
            _store.SaveGame(existing);
        }
        _store.SaveServer(srv);
        RenderGamesCards();
        RenderServersCards();
    }

    private async Task RefreshRealServerStatusAsync(ServerProfile srv, string nativeUrl)
    {
        var client = new GamerXServerClient(nativeUrl, srv.Token);
        var info = await client.GetInfoAsync();
        var (bootStatus, bootStep, _, bootLog) = await client.GetBootstrapStatusAsync();
        string detail = bootLog.Count > 0 ? string.Join("\n", bootLog.TakeLast(8)) : bootStatus;

        if (info.InferenceReady)
        {
            string readyText = info.SupportsHosted ? "已就绪" : "已就绪（仅分离）";
            _serverStatuses[srv.Id] = (readyText, Color.FromRgb(0x16, 0xA3, 0x4A), $"{info.CoreVersion}\n{info.GpuInfo}");
            RenderServersCards();
            return;
        }

        if (bootStatus.StartsWith("error", StringComparison.OrdinalIgnoreCase))
        {
            string failText = !string.IsNullOrWhiteSpace(bootStep) ? bootStep : $"部署失败：{bootStatus}";
            _serverStatuses[srv.Id] = (failText, Color.FromRgb(0xEF, 0x44, 0x44), detail);
            RenderServersCards();
            return;
        }

        string liveStep = !string.IsNullOrWhiteSpace(bootStep)
            ? bootStep
            : (!string.IsNullOrWhiteSpace(info.BootstrapStep)
                ? info.BootstrapStep
                : (bootLog.Count > 0 ? bootLog[^1] : $"状态: {bootStatus}"));
        _serverStatuses[srv.Id] = (liveStep, Color.FromRgb(0xF5, 0x9E, 0x0B), detail);
        RenderServersCards();
        StartBootstrapWatcher(srv, nativeUrl);
    }

    private void StartBootstrapWatcher(ServerProfile srv, string nativeUrl)
    {
        if (!_watchingServerBootstraps.Add(srv.Id)) return;
        _ = Task.Run(async () =>
        {
            string activeUrl = nativeUrl;
            int consecutiveErrors = 0;
            try
            {
                var client = new GamerXServerClient(activeUrl, srv.Token);
                while (true)
                {
                    await Task.Delay(1500);
                    try
                    {
                        var info = await client.GetInfoAsync();
                        var (bootStatus, bootStep, _, bootLog) = await client.GetBootstrapStatusAsync();
                        consecutiveErrors = 0;
                        string detail = bootLog.Count > 0 ? string.Join("\n", bootLog.TakeLast(8)) : bootStatus;

                        if (info.InferenceReady)
                        {
                            string readyText = info.SupportsHosted ? "已就绪" : "已就绪（仅分离）";
                            Dispatcher.Invoke(() =>
                            {
                                _serverStatuses[srv.Id] = (readyText, Color.FromRgb(0x16, 0xA3, 0x4A), $"{info.CoreVersion}\n{info.GpuInfo}");
                                RenderServersCards();
                            });
                            return;
                        }
                        if (bootStatus.StartsWith("error", StringComparison.OrdinalIgnoreCase) ||
                            bootStatus.Equals("failed", StringComparison.OrdinalIgnoreCase))
                        {
                            string failText = !string.IsNullOrWhiteSpace(bootStep) ? bootStep : $"部署失败：{bootStatus}";
                            Dispatcher.Invoke(() =>
                            {
                                _serverStatuses[srv.Id] = (failText, Color.FromRgb(0xEF, 0x44, 0x44), detail);
                                RenderServersCards();
                            });
                            return;
                        }
                        string liveStep = !string.IsNullOrWhiteSpace(bootStep)
                            ? bootStep
                            : (!string.IsNullOrWhiteSpace(info.BootstrapStep)
                                ? info.BootstrapStep
                                : (bootLog.Count > 0 ? bootLog[^1] : $"状态: {bootStatus}"));
                        Dispatcher.Invoke(() =>
                        {
                            _serverStatuses[srv.Id] = (liveStep, Color.FromRgb(0xF5, 0x9E, 0x0B), detail);
                            RenderServersCards();
                        });
                    }
                    catch (Exception ex)
                    {
                        consecutiveErrors++;
                        if (consecutiveErrors == 3)
                        {
                            try
                            {
                                var (reconnectedUrl, _) = await _bootstrap.EnsureConnectedAsync(srv);
                                activeUrl = reconnectedUrl;
                                client = new GamerXServerClient(activeUrl, srv.Token);
                                consecutiveErrors = 0;
                                continue;
                            }
                            catch { }
                        }
                        if (consecutiveErrors >= 6)
                        {
                            Dispatcher.Invoke(() =>
                            {
                                _serverStatuses[srv.Id] = ("状态连接中断（点击「连接」重试）", Color.FromRgb(0xEF, 0x44, 0x44), ex.Message);
                                RenderServersCards();
                            });
                            return;
                        }
                    }
                }
            }
            finally
            {
                _watchingServerBootstraps.Remove(srv.Id);
            }
        });
    }

    private void RenderServersCards()
    {
        ServersCardsPanel.Children.Clear();
        var servers = _servers;
        _selectedServerIds.RemoveWhere(id => servers.All(s => s.Id != id));

        CancelServerDeleteButton.Visibility = _serverDeleteMode ? Visibility.Visible : Visibility.Collapsed;
        AddServerButton.Visibility = _serverDeleteMode ? Visibility.Collapsed : Visibility.Visible;
        DeleteServersButton.Visibility = servers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DeleteServersButton.Style = (Style)FindResource(_serverDeleteMode ? "DangerButton" : "SecondaryButton");
        DeleteServersButton.Content = _serverDeleteMode
            ? (_selectedServerIds.Count > 0 ? $"确认删除 ({_selectedServerIds.Count})" : "确认删除")
            : "删除";

        // 1. Pinned non-deletable Local Core row (always shown first)
        {
            var core = _modelLib.Core;
            var activeModel = ActiveModel;
            bool localReady = activeModel != null;
            var localDotColor = localReady
                ? Color.FromRgb(0x16, 0xA3, 0x4A)
                : Color.FromRgb(0xF5, 0x9E, 0x0B);
            string devLabel = core.GpuLayers == 0 ? "CPU" : "GPU";
            string kvLabel = string.IsNullOrWhiteSpace(core.KvCacheType) ? "F16" : core.KvCacheType.Trim().ToUpperInvariant();
            string modelSummary = activeModel != null ? activeModel.DisplayName : "未下载本地模型";
            string localSummary = $"{modelSummary} · {devLabel} · KV {kvLabel} · Temp {core.Temperature:0.00}";

            string? localTip = null;
            if (_lastPreflight is { } pf)
            {
                string gpu = string.IsNullOrWhiteSpace(pf.GpuName) ? "无独显" : pf.GpuName;
                localTip = $"显卡：{gpu} · CUDA：{(pf.CudaOk ? "可用" : "不可用")} · 屏幕：{pf.ScreenWidth}×{pf.ScreenHeight}";
            }

            var localRow = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = (Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                ToolTip = localTip
            };

            var localDock = new DockPanel { LastChildFill = true };

            if (!_serverDeleteMode)
            {
                var configBtn = new Button
                {
                    Content = "配置",
                    Style = (Style)FindResource("SecondaryButton"),
                    Padding = new Thickness(10, 4, 10, 4)
                };
                configBtn.Click += (_, _) => OpenLocalCoreEditor();
                DockPanel.SetDock(configBtn, Dock.Right);
                localDock.Children.Add(configBtn);
            }
            else
            {
                var lockHint = new TextBlock
                {
                    Text = "不可删除",
                    FontSize = 11.5,
                    Foreground = (Brush)FindResource("TextMuted"),
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(lockHint, Dock.Right);
                localDock.Children.Add(lockHint);
            }

            var localLeft = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center, Cursor = _serverDeleteMode ? Cursors.Arrow : Cursors.Hand };
            if (!_serverDeleteMode)
            {
                localLeft.MouseLeftButtonUp += (_, _) => OpenLocalCoreEditor();
            }

            var localDot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(localDotColor),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            DockPanel.SetDock(localDot, Dock.Left);
            localLeft.Children.Add(localDot);

            var localTitle = new TextBlock
            {
                Text = "本机",
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(localTitle, Dock.Left);
            localLeft.Children.Add(localTitle);

            var localBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xEB, 0xF5, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xDB, 0xFE)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "本机核心",
                    FontSize = 10.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8))
                }
            };
            DockPanel.SetDock(localBadge, Dock.Left);
            localLeft.Children.Add(localBadge);

            localLeft.Children.Add(new TextBlock
            {
                Text = localSummary,
                FontSize = 12,
                Foreground = (Brush)FindResource("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(10, 0, 12, 0)
            });

            localDock.Children.Add(localLeft);
            localRow.Child = localDock;
            ServersCardsPanel.Children.Add(localRow);
        }

        // 2. Remote Server Cores
        foreach (var srv in servers)
        {
            var status = _serverStatuses.TryGetValue(srv.Id, out var st)
                ? st
                : (_bootstrap.GetResolvedUrl(srv) != null
                    ? ("已连接", Color.FromRgb(0x16, 0xA3, 0x4A), null)
                    : ("未连接", Color.FromRgb(0x94, 0xA3, 0xB8), null));

            var row = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = (Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
                ToolTip = string.IsNullOrWhiteSpace(status.Detail) ? null : status.Detail
            };

            var dock = new DockPanel { LastChildFill = true };
            var statusDot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(status.DotColor),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            var statusLabel = new TextBlock
            {
                Text = status.Text,
                FontSize = 12,
                Foreground = (Brush)FindResource("TextSecondary"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(10, 0, 12, 0)
            };

            if (_serverDeleteMode)
            {
                var chk = new CheckBox
                {
                    IsChecked = _selectedServerIds.Contains(srv.Id),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 12, 0)
                };
                chk.Checked += (_, _) => { _selectedServerIds.Add(srv.Id); DeleteServersButton.Content = $"确认删除 ({_selectedServerIds.Count})"; };
                chk.Unchecked += (_, _) => { _selectedServerIds.Remove(srv.Id); DeleteServersButton.Content = _selectedServerIds.Count > 0 ? $"确认删除 ({_selectedServerIds.Count})" : "确认删除"; };
                DockPanel.SetDock(chk, Dock.Left);
                dock.Children.Add(chk);
            }
            else
            {
                var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var syncBtn = new Button { Content = "连接", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
                syncBtn.Click += async (_, _) =>
                {
                    syncBtn.IsEnabled = false;
                    _serverStatuses[srv.Id] = ("连接中...", Color.FromRgb(0xF5, 0x9E, 0x0B), null);
                    statusDot.Background = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                    statusLabel.Text = "连接中...";
                    row.ToolTip = null;
                    try
                    {
                        var (nativeUrl, _) = await _bootstrap.EnsureConnectedAsync(srv, msg =>
                            Dispatcher.Invoke(() =>
                            {
                                _serverStatuses[srv.Id] = (msg, Color.FromRgb(0xF5, 0x9E, 0x0B), null);
                                statusLabel.Text = msg;
                            }));
                        await SyncServerGamesAsync(srv, nativeUrl);
                        await RefreshRealServerStatusAsync(srv, nativeUrl);
                    }
                    catch (Exception ex)
                    {
                        _serverStatuses[srv.Id] = ("连接失败", Color.FromRgb(0xEF, 0x44, 0x44), ex.Message);
                        statusDot.Background = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                        statusLabel.Text = "连接失败";
                        row.ToolTip = ex.Message;
                    }
                    finally
                    {
                        syncBtn.IsEnabled = true;
                    }
                };
                var editBtn = new Button { Content = "配置", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(10, 4, 10, 4) };
                editBtn.Click += (_, _) => OpenServerEditor(srv);
                if (!string.IsNullOrWhiteSpace(status.Detail))
                {
                    var logBtn = new Button
                    {
                        Content = _expandedServerLogs.Contains(srv.Id) ? "收起日志" : "日志",
                        Style = (Style)FindResource("SecondaryButton"),
                        Padding = new Thickness(10, 4, 10, 4),
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    logBtn.Click += (_, _) =>
                    {
                        if (!_expandedServerLogs.Add(srv.Id)) _expandedServerLogs.Remove(srv.Id);
                        RenderServersCards();
                    };
                    btns.Children.Add(logBtn);
                }
                btns.Children.Add(syncBtn);
                btns.Children.Add(editBtn);
                DockPanel.SetDock(btns, Dock.Right);
                dock.Children.Add(btns);
            }

            var left = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center, Cursor = _serverDeleteMode ? Cursors.Arrow : Cursors.Hand };
            if (!_serverDeleteMode)
            {
                left.MouseLeftButtonUp += (_, _) => OpenServerEditor(srv);
            }
            DockPanel.SetDock(statusDot, Dock.Left);
            left.Children.Add(statusDot);
            var nameBlock = new TextBlock
            {
                Text = srv.Name,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(nameBlock, Dock.Left);
            left.Children.Add(nameBlock);
            left.Children.Add(statusLabel);

            dock.Children.Add(left);
            if (_expandedServerLogs.Contains(srv.Id) && !string.IsNullOrWhiteSpace(status.Detail))
            {
                var wrapper = new StackPanel();
                wrapper.Children.Add(dock);
                wrapper.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 10, 0, 0),
                    Child = new TextBlock
                    {
                        Text = status.Detail,
                        FontFamily = (FontFamily)FindResource("MonoFont"),
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
                        TextWrapping = TextWrapping.Wrap
                    }
                });
                row.Child = wrapper;
            }
            else
            {
                row.Child = dock;
            }
            ServersCardsPanel.Children.Add(row);
        }
    }

    private void OnAddServerClick(object sender, RoutedEventArgs e) => OpenServerEditor(null);
    private void OnBackToSettingsClick(object sender, RoutedEventArgs e) => ShowSettingsMain();

    private async void OnSaveServerClick(object sender, RoutedEventArgs e)
    {
        bool isNew = _editingServer == null;
        var srv = BuildServerProfileFromEditor();
        if (isNew)
        {
            _editingServer = srv;
            _servers.Add(srv);
        }
        _store.SaveServer(srv);

        SaveServerButton.IsEnabled = false;
        try
        {
            var (nativeUrl, _) = await _bootstrap.EnsureConnectedAsync(srv, msg =>
                Dispatcher.Invoke(() => ServerEditorStatusText.Text = msg));
            _serverEditorNativeUrl = nativeUrl;
            ServerEditorStatusText.Text = "正在检查服务端环境与游戏列表...";
            await SyncServerGamesAsync(srv, nativeUrl);
            await RefreshRealServerStatusAsync(srv, nativeUrl);
            ShowSettingsMain();
        }
        catch (Exception ex)
        {
            _serverStatuses[srv.Id] = ("连接失败", Color.FromRgb(0xEF, 0x44, 0x44), ex.Message);
            ServerEditorStatusText.Text = $"已保存配置，连接失败：{ex.Message}";
            RenderServersCards();
        }
        finally
        {
            SaveServerButton.IsEnabled = true;
        }
    }

    private void OnCancelServerDeleteClick(object sender, RoutedEventArgs e)
    {
        _serverDeleteMode = false;
        _selectedServerIds.Clear();
        RenderServersCards();
    }

    private void OnDeleteServersClick(object sender, RoutedEventArgs e)
    {
        if (!_serverDeleteMode)
        {
            if (_servers.Count == 0) return;
            _serverDeleteMode = true;
            _selectedServerIds.Clear();
            RenderServersCards();
            return;
        }
        if (_selectedServerIds.Count == 0)
        {
            MessageBox.Show("请先勾选要删除的服务器。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var res = MessageBox.Show($"确定删除选中的 {_selectedServerIds.Count} 个服务器吗？",
            "二次确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        foreach (var id in _selectedServerIds) _store.DeleteServer(id);
        _servers.RemoveAll(s => _selectedServerIds.Contains(s.Id));
        _selectedServerIds.Clear();
        _serverDeleteMode = false;
        RenderServersCards();
    }

    private void OnPreflightClick(object sender, RoutedEventArgs e)
    {
        try { RefreshEnvironmentCheck(); } catch { }
    }

    // --- Unified Model & Projector Dropdowns ---
    private void RebuildUnifiedModels()
    {
        _localModels = _modelLib.ScanLocalModels();
        _localProjectors = _modelLib.ScanLocalProjectors();

        var merged = new List<UnifiedModelOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var local in _localModels)
        {
            var remote = _remoteModels.FirstOrDefault(r => string.Equals(r.FileName, local.FileName, StringComparison.OrdinalIgnoreCase));
            merged.Add(new UnifiedModelOption(local.FileName, local.DisplayName, local.SizeBytes, local, remote));
            seen.Add(local.FileName);
        }

        foreach (var remote in _remoteModels)
        {
            if (seen.Contains(remote.FileName)) continue;
            merged.Add(new UnifiedModelOption(remote.FileName, Path.GetFileNameWithoutExtension(remote.FileName), remote.SizeBytes, null, remote));
        }

        var mergedProj = new List<UnifiedModelOption>();
        var seenProj = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var local in _localProjectors)
        {
            var remote = _remoteProjectors.FirstOrDefault(r => string.Equals(r.FileName, local.FileName, StringComparison.OrdinalIgnoreCase));
            mergedProj.Add(new UnifiedModelOption(local.FileName, local.DisplayName, local.SizeBytes, local, remote));
            seenProj.Add(local.FileName);
        }
        foreach (var remote in _remoteProjectors)
        {
            if (seenProj.Contains(remote.FileName)) continue;
            mergedProj.Add(new UnifiedModelOption(remote.FileName, Path.GetFileNameWithoutExtension(remote.FileName), remote.SizeBytes, null, remote));
        }

        _unifiedModels = merged;
        _unifiedProjectors = mergedProj;
        _suppressModelComboEvent = true;

        UnifiedModelCombo.ItemsSource = null;
        UnifiedModelCombo.ItemsSource = _unifiedModels;
        var preferred = _unifiedModels.FirstOrDefault(m =>
            string.Equals(m.FileName, _modelLib.Core.ActiveModelFile, StringComparison.OrdinalIgnoreCase))
            ?? _unifiedModels.FirstOrDefault(m => m.IsDownloaded)
            ?? _unifiedModels.LastOrDefault();
        if (preferred != null) UnifiedModelCombo.SelectedItem = preferred;

        UnifiedProjectorCombo.ItemsSource = null;
        UnifiedProjectorCombo.ItemsSource = _unifiedProjectors;
        var preferredProj = _unifiedProjectors.FirstOrDefault(p =>
            string.Equals(p.FileName, _modelLib.Core.ActiveProjectorFile, StringComparison.OrdinalIgnoreCase))
            ?? _unifiedProjectors.FirstOrDefault(p => p.IsDownloaded)
            ?? _unifiedProjectors.LastOrDefault();
        if (preferredProj != null) UnifiedProjectorCombo.SelectedItem = preferredProj;

        _suppressModelComboEvent = false;
        UpdateModelActionButtons();
        RefreshModelBadge();
        UpdateLocalComponentsUi();
        if (ServersCardsPanel != null) RenderServersCards();
    }

    private void OnUnifiedModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressModelComboEvent) return;
        if (UnifiedModelCombo.SelectedItem is UnifiedModelOption opt && opt.IsDownloaded)
        {
            _modelLib.Core.ActiveModelFile = opt.FileName;
            _modelLib.SaveCore();
            RefreshModelBadge();
        }
        UpdateModelActionButtons();
    }

    private void OnUnifiedProjectorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressModelComboEvent) return;
        if (UnifiedProjectorCombo.SelectedItem is UnifiedModelOption opt && opt.IsDownloaded)
        {
            _modelLib.Core.ActiveProjectorFile = opt.FileName;
            _modelLib.SaveCore();
            _localModels = _modelLib.ScanLocalModels();
            _loadedModelFile = null; // ensure next Start reloads with new projector
        }
        UpdateModelActionButtons();
    }

    private void UpdateModelActionButtons()
    {
        if (_isDownloading)
        {
            ModelActionButton.Content = "暂停";
            ModelActionButton.Style = (Style)FindResource("SecondaryButton");
            ModelActionButton.IsEnabled = true;
            DeleteModelButton.Visibility = Visibility.Collapsed;

            ProjectorActionButton.Content = "暂停";
            ProjectorActionButton.Style = (Style)FindResource("SecondaryButton");
            ProjectorActionButton.IsEnabled = true;
            DeleteProjectorButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (UnifiedModelCombo.SelectedItem is not UnifiedModelOption opt)
        {
            ModelActionButton.Content = "下载";
            ModelActionButton.Style = (Style)FindResource("PrimaryButton");
            ModelActionButton.IsEnabled = false;
            DeleteModelButton.Visibility = Visibility.Collapsed;
        }
        else if (opt.IsDownloaded)
        {
            ModelActionButton.Content = "✓ 已启用";
            ModelActionButton.Style = (Style)FindResource("SecondaryButton");
            ModelActionButton.IsEnabled = false;
            DeleteModelButton.Visibility = Visibility.Visible;
        }
        else
        {
            ModelActionButton.Content = "下载";
            ModelActionButton.Style = (Style)FindResource("PrimaryButton");
            ModelActionButton.IsEnabled = true;
            DeleteModelButton.Visibility = Visibility.Collapsed;
        }

        if (UnifiedProjectorCombo.SelectedItem is not UnifiedModelOption popt)
        {
            ProjectorActionButton.Content = "下载";
            ProjectorActionButton.Style = (Style)FindResource("PrimaryButton");
            ProjectorActionButton.IsEnabled = false;
            DeleteProjectorButton.Visibility = Visibility.Collapsed;
        }
        else if (popt.IsDownloaded)
        {
            ProjectorActionButton.Content = "✓ 已启用";
            ProjectorActionButton.Style = (Style)FindResource("SecondaryButton");
            ProjectorActionButton.IsEnabled = false;
            DeleteProjectorButton.Visibility = Visibility.Visible;
        }
        else
        {
            ProjectorActionButton.Content = "下载";
            ProjectorActionButton.Style = (Style)FindResource("PrimaryButton");
            ProjectorActionButton.IsEnabled = true;
            DeleteProjectorButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnRefreshRemoteModelsClick(object sender, RoutedEventArgs e) =>
        await RefreshRemoteModelsAsync(silent: false);

    private async Task RefreshRemoteModelsAsync(bool silent)
    {
        string url = RepoUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url)) return;

        _modelLib.Core.RepoUrl = url;
        _modelLib.SaveCore();

        RefreshRemoteButton.IsEnabled = false;
        try
        {
            var (models, projectors) = await _modelLib.FetchRemoteCatalogAllAsync(url);
            _remoteModels = models;
            _remoteProjectors = projectors;
            _remoteProjector = projectors.FirstOrDefault();
            RebuildUnifiedModels();
        }
        catch (Exception ex)
        {
            if (!silent) MessageBox.Show($"刷新核心列表失败：{ex.Message}", "刷新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RefreshRemoteButton.IsEnabled = true;
        }
    }

    private async void OnModelActionClick(object sender, RoutedEventArgs e)
    {
        // Merged Download / Pause button!
        if (_isDownloading)
        {
            _downloadCts?.Cancel();
            return;
        }

        if (UnifiedModelCombo.SelectedItem is not UnifiedModelOption opt || opt.Remote == null || opt.IsDownloaded)
            return;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();
        _isDownloading = true;
        DownloadProgressBar.Value = 0;
        DownloadStatusText.Text = $"准备下载 {opt.DisplayName}...";
        DownloadProgressCard.Visibility = Visibility.Visible;
        UpdateModelActionButtons();

        var progress = new Progress<DownloadProgress>(p =>
        {
            double pct = p.TotalBytes > 0 ? (100.0 * p.BytesDone / p.TotalBytes) : 0;
            DownloadProgressBar.Value = pct;
            DownloadStatusText.Text = $"{p.FileName} · {p.Stage} · {pct:F1}% ({p.BytesDone / (1024.0 * 1024 * 1024):F2} / {p.TotalBytes / (1024.0 * 1024 * 1024):F2} GiB)";
        });

        try
        {
            var selectedProj = UnifiedProjectorCombo.SelectedItem as UnifiedModelOption;
            RemoteModelEntry? projToDownload = (selectedProj != null && !selectedProj.IsDownloaded)
                ? selectedProj.Remote
                : (_localProjectors.Count == 0 ? _remoteProjector : null);

            await _modelLib.DownloadModelWithProjectorAsync(
                opt.Remote, projToDownload, progress, _downloadCts.Token);
            if (projToDownload != null)
            {
                _modelLib.Core.ActiveProjectorFile = projToDownload.FileName;
                _modelLib.SaveCore();
            }
            RebuildUnifiedModels();
        }
        catch (OperationCanceledException)
        {
            // Paused cleanly; next click resumes from .part file.
        }
        catch (Exception ex)
        {
            MessageBox.Show($"下载失败：{ex.Message}", "下载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isDownloading = false;
            DownloadProgressCard.Visibility = Visibility.Collapsed;
            UpdateModelActionButtons();
        }
    }

    private async void OnProjectorActionClick(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            _downloadCts?.Cancel();
            return;
        }

        if (UnifiedProjectorCombo.SelectedItem is not UnifiedModelOption opt || opt.Remote == null || opt.IsDownloaded)
            return;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();
        _isDownloading = true;
        DownloadProgressBar.Value = 0;
        DownloadStatusText.Text = $"准备下载视觉投影 {opt.DisplayName}...";
        DownloadProgressCard.Visibility = Visibility.Visible;
        UpdateModelActionButtons();

        var progress = new Progress<DownloadProgress>(p =>
        {
            double pct = p.TotalBytes > 0 ? (100.0 * p.BytesDone / p.TotalBytes) : 0;
            DownloadProgressBar.Value = pct;
            DownloadStatusText.Text = $"{p.FileName} · {p.Stage} · {pct:F1}% ({p.BytesDone / (1024.0 * 1024):F1} / {p.TotalBytes / (1024.0 * 1024):F1} MB)";
        });

        try
        {
            await _modelLib.DownloadProjectorAsync(opt.Remote, progress, _downloadCts.Token);
            _loadedModelFile = null;
            RebuildUnifiedModels();
        }
        catch (OperationCanceledException)
        {
            // Paused cleanly; next click resumes from .part file.
        }
        catch (Exception ex)
        {
            MessageBox.Show($"下载失败：{ex.Message}", "下载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isDownloading = false;
            DownloadProgressCard.Visibility = Visibility.Collapsed;
            UpdateModelActionButtons();
        }
    }

    private void OnDeleteModelClick(object sender, RoutedEventArgs e)
    {
        if (UnifiedModelCombo.SelectedItem is not UnifiedModelOption opt || opt.Local == null) return;
        var res = MessageBox.Show($"确定删除本地核心「{opt.DisplayName}」吗？",
            "二次确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        _modelLib.DeleteLocalModel(opt.Local);
        RebuildUnifiedModels();
    }

    private void OnDeleteProjectorClick(object sender, RoutedEventArgs e)
    {
        if (UnifiedProjectorCombo.SelectedItem is not UnifiedModelOption opt || opt.Local == null) return;
        var res = MessageBox.Show($"确定删除视觉投影「{opt.DisplayName}」吗？",
            "二次确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        _modelLib.DeleteLocalModel(opt.Local);
        RebuildUnifiedModels();
    }

    private Border MakeEmptyCard(string text) => new()
    {
        Style = (Style)FindResource("CardStyle"),
        Padding = new Thickness(24),
        Child = new TextBlock
        {
            Text = text,
            Foreground = (Brush)FindResource("TextMuted"),
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center
        }
    };
}
