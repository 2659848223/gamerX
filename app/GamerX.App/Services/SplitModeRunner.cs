using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GamerX.App.Services;

public sealed record LightweightPreflight(
    int ScreenWidth,
    int ScreenHeight,
    int DpiX,
    int DpiY,
    bool ResolutionOk,
    bool DpiOk,
    bool PointerAccelDisabled,
    bool CudaOk,
    string GpuName,
    ulong VramTotalMb);

/// <summary>
/// Shared zero-CUDA Win32 utilities (game HWND detection, lightweight environment preflight)
/// and the Split Mode runner (local Windows game capture + SendInput paired with remote
/// gamerXserver /api/infer/step inference — 0 MB local VRAM, 0 CUDA DLLs loaded).
/// </summary>
public sealed class SplitModeRunner : IDisposable
{
    #region Win32 Interop
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int LOGPIXELSX = 88;
    private const int LOGPIXELSY = 90;
    private const uint SPI_GETMOUSE = 0x0003;
    private const int SW_RESTORE = 9;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref POINT pt);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, [Out] int[] pvParam, uint fWinIni);
    [DllImport("user32.dll")] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(nint hdc, int nIndex);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdcDest, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);
    #endregion

    public static readonly IReadOnlyList<string> OfficialCanonicalKeys =
    [
        "A","B","C","D","E","F","G","H","I","J","K","L","M","N","O","P","Q","R","S","T","U","V","W","X","Y","Z",
        "Zero","One","Two","Three","Four","Five","Six","Seven","Eight","Nine",
        "F1","F2","F3","F4","F5","F6","F7","F8","F9","F10","F11","F12",
        "Escape","Tab","CapsLock","LeftShift","LeftControl","LeftAlt","RightShift","RightControl","RightAlt",
        "Space","Enter","Backspace","Insert","Delete","Home","End","PageUp","PageDown",
        "Up","Down","Left","Right","PrintScreen","Semicolon","Equal","Comma","Minus","Period","Slash",
        "Grave","LeftBracket","Backslash","RightBracket","Apostrophe","LB","RB","MB"
    ];

    private static readonly Dictionary<string, (ushort Scan, bool Ext)> ScanCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Escape"] = (0x01, false), ["Esc"] = (0x01, false),
        ["One"] = (0x02, false), ["1"] = (0x02, false), ["Two"] = (0x03, false), ["2"] = (0x03, false),
        ["Three"] = (0x04, false), ["3"] = (0x04, false), ["Four"] = (0x05, false), ["4"] = (0x05, false),
        ["Five"] = (0x06, false), ["5"] = (0x06, false), ["Six"] = (0x07, false), ["6"] = (0x07, false),
        ["Seven"] = (0x08, false), ["7"] = (0x08, false), ["Eight"] = (0x09, false), ["8"] = (0x09, false),
        ["Nine"] = (0x0A, false), ["9"] = (0x0A, false), ["Zero"] = (0x0B, false), ["0"] = (0x0B, false),
        ["Minus"] = (0x0C, false), ["Equal"] = (0x0D, false), ["Backspace"] = (0x0E, false), ["Tab"] = (0x0F, false),
        ["Q"] = (0x10, false), ["W"] = (0x11, false), ["E"] = (0x12, false), ["R"] = (0x13, false),
        ["T"] = (0x14, false), ["Y"] = (0x15, false), ["U"] = (0x16, false), ["I"] = (0x17, false),
        ["O"] = (0x18, false), ["P"] = (0x19, false), ["LeftBracket"] = (0x1A, false), ["RightBracket"] = (0x1B, false),
        ["Enter"] = (0x1C, false), ["LeftControl"] = (0x1D, false), ["Control"] = (0x1D, false), ["Ctrl"] = (0x1D, false),
        ["A"] = (0x1E, false), ["S"] = (0x1F, false), ["D"] = (0x20, false), ["F"] = (0x21, false),
        ["G"] = (0x22, false), ["H"] = (0x23, false), ["J"] = (0x24, false), ["K"] = (0x25, false),
        ["L"] = (0x26, false), ["Semicolon"] = (0x27, false), ["Apostrophe"] = (0x28, false), ["Grave"] = (0x29, false),
        ["LeftShift"] = (0x2A, false), ["Shift"] = (0x2A, false), ["Backslash"] = (0x2B, false),
        ["Z"] = (0x2C, false), ["X"] = (0x2D, false), ["C"] = (0x2E, false), ["V"] = (0x2F, false),
        ["B"] = (0x30, false), ["N"] = (0x31, false), ["M"] = (0x32, false), ["Comma"] = (0x33, false),
        ["Period"] = (0x34, false), ["Slash"] = (0x35, false), ["RightShift"] = (0x36, false),
        ["LeftAlt"] = (0x38, false), ["Alt"] = (0x38, false), ["Space"] = (0x39, false), ["CapsLock"] = (0x3A, false),
        ["F1"] = (0x3B, false), ["F2"] = (0x3C, false), ["F3"] = (0x3D, false), ["F4"] = (0x3E, false),
        ["F5"] = (0x3F, false), ["F6"] = (0x40, false), ["F7"] = (0x41, false), ["F8"] = (0x42, false),
        ["F9"] = (0x43, false), ["F10"] = (0x44, false), ["F11"] = (0x57, false), ["F12"] = (0x58, false),
        ["RightControl"] = (0x1D, true), ["RightAlt"] = (0x38, true),
        ["Home"] = (0x47, true), ["Up"] = (0x48, true), ["PageUp"] = (0x49, true),
        ["Left"] = (0x4B, true), ["Right"] = (0x4D, true), ["End"] = (0x4F, true),
        ["Down"] = (0x50, true), ["PageDown"] = (0x51, true), ["Insert"] = (0x52, true), ["Delete"] = (0x53, true)
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT lpwndpl);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint hObject);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static string? TryGetProcessImagePath(uint pid)
    {
        nint h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == nint.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint cap = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref cap) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    public static nint FindGameMainWindow(string? executablePath) =>
        FindGameMainWindowWithProcess(executablePath).Hwnd;

    /// <summary>
    /// Finds the real game window for an executable path, automatically handling launcher stubs
    /// and Unreal Engine shipping binaries (e.g. demoTencent.exe -> demoTencent-Win64-Shipping.exe),
    /// child processes, same-folder binaries, and minimized windows.
    /// </summary>
    public static (nint Hwnd, string? ResolvedExeName) FindGameMainWindowWithProcess(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return (nint.Zero, null);
        string fullExe = executablePath.Trim();
        string baseName = Path.GetFileNameWithoutExtension(fullExe);
        string? gameDir = Path.GetDirectoryName(fullExe);
        if (!string.IsNullOrWhiteSpace(gameDir) && !gameDir.EndsWith(Path.DirectorySeparatorChar))
            gameDir += Path.DirectorySeparatorChar;
        if (string.IsNullOrWhiteSpace(baseName)) return (nint.Zero, null);

        // Snapshot all processes to resolve exact matches, UE *-Shipping names, child processes, and same-folder executables
        var allProcs = new List<(uint Pid, uint ParentPid, string ExeFile)>();
        nint snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap != nint.Zero && snap != (nint)(-1))
        {
            try
            {
                var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (Process32FirstW(snap, ref pe))
                {
                    do { allProcs.Add((pe.th32ProcessID, pe.th32ParentProcessID, pe.szExeFile ?? string.Empty)); }
                    while (Process32NextW(snap, ref pe));
                }
            }
            finally { CloseHandle(snap); }
        }

        var pidToExe = new Dictionary<uint, string>();
        var candidatePids = new HashSet<uint>();
        foreach (var (pid, _, exeFile) in allProcs)
        {
            pidToExe[pid] = exeFile;
            string stem = Path.GetFileNameWithoutExtension(exeFile);
            if (stem.Equals(baseName, StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith(baseName + "-", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith(baseName + "_", StringComparison.OrdinalIgnoreCase))
            {
                candidatePids.Add(pid);
            }
        }

        // Expand to descendant processes (launcher -> real game child process)
        bool added = true;
        while (added)
        {
            added = false;
            foreach (var (pid, ppid, _) in allProcs)
            {
                if (candidatePids.Contains(ppid) && candidatePids.Add(pid))
                    added = true;
            }
        }

        // Also match any running process whose binary lives under the same game directory
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            foreach (var (pid, _, _) in allProcs)
            {
                if (candidatePids.Contains(pid)) continue;
                string? imgPath = TryGetProcessImagePath(pid);
                if (!string.IsNullOrWhiteSpace(imgPath) &&
                    imgPath.StartsWith(gameDir, StringComparison.OrdinalIgnoreCase))
                {
                    candidatePids.Add(pid);
                }
            }
        }

        if (candidatePids.Count == 0) return (nint.Zero, null);

        nint best = nint.Zero;
        long bestArea = 0;
        uint bestPid = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!candidatePids.Contains(pid)) return true;

            long area = 0;
            if (!IsIconic(hwnd) && GetClientRect(hwnd, out var rc))
            {
                area = (long)(rc.Right - rc.Left) * (rc.Bottom - rc.Top);
            }
            else
            {
                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                if (GetWindowPlacement(hwnd, ref wp))
                {
                    var nr = wp.rcNormalPosition;
                    area = (long)(nr.Right - nr.Left) * (nr.Bottom - nr.Top);
                }
            }

            if (area > bestArea)
            {
                bestArea = area;
                best = hwnd;
                bestPid = pid;
            }
            return true;
        }, nint.Zero);

        return best != nint.Zero
            ? (best, pidToExe.TryGetValue(bestPid, out var exe) ? exe : null)
            : (nint.Zero, null);
    }

    public static LightweightPreflight RunLightweightPreflight()
    {
        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);
        int dpiX = 96, dpiY = 96;
        nint hdc = GetDC(nint.Zero);
        if (hdc != nint.Zero)
        {
            dpiX = GetDeviceCaps(hdc, LOGPIXELSX);
            dpiY = GetDeviceCaps(hdc, LOGPIXELSY);
            ReleaseDC(nint.Zero, hdc);
        }
        int[] mp = [0, 0, 1];
        bool accelOff = SystemParametersInfoW(SPI_GETMOUSE, 0, mp, 0) && mp[2] == 0;

        string gpuName = string.Empty;
        ulong vramMb = 0;
        bool cudaOk = false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name,memory.total --format=csv,noheader,nounits",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p != null)
            {
                string line = p.StandardOutput.ReadToEnd().Split('\n')[0].Trim();
                p.WaitForExit(1500);
                var parts = line.Split(',');
                if (parts.Length >= 2)
                {
                    gpuName = parts[0].Trim();
                    ulong.TryParse(parts[1].Trim(), out vramMb);
                    cudaOk = !string.IsNullOrWhiteSpace(gpuName);
                }
            }
        }
        catch { /* no nvidia-smi on local PC is fine for Split/Hosted */ }

        return new LightweightPreflight(
            w, h, dpiX, dpiY,
            w == 1920 && h == 1080,
            dpiX == 96 && dpiY == 96,
            accelOff, cudaOk, gpuName, vramMb);
    }

    private sealed class InferSliceDto
    {
        public int Dx { get; set; }
        public int Dy { get; set; }
        public int Wheel { get; set; }
        public List<string> Keys { get; set; } = new();
    }

    private sealed class InferStepRespDto
    {
        public bool Ok { get; set; }
        public string? Thought { get; set; }
        public List<InferSliceDto> Slices { get; set; } = new();
        public double InferenceMs { get; set; }
        public string? Error { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly object _mu = new();
    private readonly object _chunkLock = new();
    private readonly SemaphoreSlim _chunkSignal = new(0, 1);
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _systemPrompt;
    private readonly bool _reasoningMode;
    private readonly string _executablePath;
    private readonly Dictionary<string, string> _keymapOverrides;

    private CancellationTokenSource? _cts;
    private Task? _observeTask;
    private Task? _playbackTask;
    private volatile int _state; // 0=idle, 1=running, 2=paused
    private long _controlEpoch;
    private bool _useBinaryEndpoint = true;
    private string? _pendingDirector;

    private List<InferSliceDto> _activeChunk = new();
    private long _activeChunkSeq;
    private long _executedCount;
    private HashSet<string> _heldKeys = new(StringComparer.OrdinalIgnoreCase);

    public bool IsRunning => _state == 1;
    public bool IsPaused => _state == 2;

    public event Action<byte[]>? FrameCaptured;
    public event Action<string>? ThoughtReceived;
    public event Action<string>? ErrorReceived;
    public event Action<int, int, int, string[]>? InputTelemetry;
    public event Action<long>? ActionExecuted;
    public event Action? Stopped;

    public SplitModeRunner(
        string serverBaseUrl,
        string token,
        string systemPrompt,
        string executablePath,
        Dictionary<string, string>? keymapOverrides = null,
        bool reasoningMode = true)
    {
        _baseUrl = serverBaseUrl.TrimEnd('/');
        _systemPrompt = systemPrompt;
        _reasoningMode = reasoningMode;
        _executablePath = executablePath;
        _keymapOverrides = keymapOverrides ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        if (!string.IsNullOrWhiteSpace(token))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public bool TryStart(out string error)
    {
        nint hwnd = FindGameMainWindow(_executablePath);
        if (hwnd == nint.Zero)
        {
            error = $"未检测到目标游戏窗口（{Path.GetFileName(_executablePath)}），请先点击「启动游戏」";
            return false;
        }

        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
        for (int i = 0; i < 30; i++)
        {
            if (GetForegroundWindow() == hwnd) break;
            Thread.Sleep(20);
        }
        Thread.Sleep(150);

        _cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _executedCount, 0);
        _state = 1;
        _observeTask = Task.Run(() => ObserveLoopAsync(hwnd, _cts.Token));
        _playbackTask = Task.Run(() => PlaybackLoopAsync(hwnd, _cts.Token));
        error = string.Empty;
        return true;
    }

    private void SignalPlayback()
    {
        try
        {
            if (_chunkSignal.CurrentCount == 0)
                _chunkSignal.Release();
        }
        catch { }
    }

    public void Pause()
    {
        if (_state != 1) return;
        _state = 2;
        Interlocked.Increment(ref _controlEpoch);
        ReleaseAllKeys();
        SignalPlayback();
    }

    public void Resume()
    {
        if (_state != 2) return;
        _state = 1;
        SignalPlayback();
    }

    public void InjectDirector(string text)
    {
        lock (_mu) _pendingDirector = text;
    }

    public void Stop()
    {
        _state = 0;
        Interlocked.Increment(ref _controlEpoch);
        try { _cts?.Cancel(); } catch { }
        SignalPlayback();
        ReleaseAllKeys();
    }

    /// <summary>
    /// Gracefully stops observe/playback loops so no in-flight step can race after reset,
    /// then awaits POST /api/infer/reset on the remote server so KV/GDN/SASH state is guaranteed cleared.
    /// </summary>
    public async Task StopAndResetAsync()
    {
        Stop();
        var tasks = new List<Task>(2);
        if (_observeTask != null) tasks.Add(_observeTask);
        if (_playbackTask != null) tasks.Add(_playbackTask);
        if (tasks.Count > 0)
        {
            try { await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(1500)); } catch { }
        }
        try
        {
            using var resetCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resp = await _http.PostAsync($"{_baseUrl}/api/infer/reset", null, resetCts.Token);
        }
        catch { }
    }

    private async Task PushSessionConfigAsync(CancellationToken ct)
    {
        try
        {
            string sessionBody = JsonSerializer.Serialize(new
            {
                systemPrompt = _systemPrompt,
                reasoningMode = _reasoningMode
            });
            using var resp = await _http.PostAsync(
                $"{_baseUrl}/api/infer/session",
                new StringContent(sessionBody, Encoding.UTF8, "application/json"),
                ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _useBinaryEndpoint = false;
                await _http.PostAsync($"{_baseUrl}/api/infer/reset", null, ct);
            }
        }
        catch { }
    }

    private async Task ObserveLoopAsync(nint initialHwnd, CancellationToken ct)
    {
        nint hwnd = initialHwnd;
        bool gotNonBlack = false;
        int blackRetries = 0;
        int consecutiveErrors = 0;

        await PushSessionConfigAsync(ct);

        while (!ct.IsCancellationRequested && _state != 0)
        {
            if (_state == 2)
            {
                await Task.Delay(100, ct);
                continue;
            }

            if (!IsWindow(hwnd) || !IsWindowVisible(hwnd))
            {
                hwnd = FindGameMainWindow(_executablePath);
                if (hwnd == nint.Zero)
                {
                    ReleaseAllKeys();
                    ErrorReceived?.Invoke("游戏窗口已关闭，已自动停止远程服务器控制。");
                    _state = 0;
                    SignalPlayback();
                    Stopped?.Invoke();
                    return;
                }
            }

            if (GetForegroundWindow() != hwnd)
            {
                Interlocked.Increment(ref _controlEpoch);
                ReleaseAllKeys();
                await Task.Delay(120, ct);
                continue;
            }

            var sw = Stopwatch.StartNew();
            long reqEpoch = Interlocked.Read(ref _controlEpoch);
            if (!TryCaptureClientRect720(hwnd, out byte[]? jpeg, out bool allBlack) || jpeg == null)
            {
                await Task.Delay(100, ct);
                continue;
            }

            if (!gotNonBlack)
            {
                if (allBlack && blackRetries < 8)
                {
                    blackRetries++;
                    await Task.Delay(100, ct);
                    continue;
                }
                gotNonBlack = true;
            }

            FrameCaptured?.Invoke(jpeg);

            string? director;
            lock (_mu)
            {
                director = _pendingDirector;
                _pendingDirector = null;
            }

            try
            {
                HttpResponseMessage resp;
                if (_useBinaryEndpoint)
                {
                    using var reqMsg = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/infer/step-bin")
                    {
                        Content = new ByteArrayContent(jpeg)
                    };
                    reqMsg.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    reqMsg.Headers.Add("X-Max-Tokens", "512");
                    reqMsg.Headers.Add("X-Reasoning-Mode", _reasoningMode ? "1" : "0");
                    if (!string.IsNullOrWhiteSpace(director))
                        reqMsg.Headers.Add("X-Director-B64", Convert.ToBase64String(Encoding.UTF8.GetBytes(director.Trim())));
                    resp = await _http.SendAsync(reqMsg, ct);
                    if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        resp.Dispose();
                        _useBinaryEndpoint = false;
                        string fallbackBody = JsonSerializer.Serialize(new
                        {
                            systemPrompt = _systemPrompt,
                            imageBase64Jpeg = Convert.ToBase64String(jpeg),
                            directorInstruction = director,
                            maxTokens = 512,
                            reasoningMode = _reasoningMode
                        });
                        resp = await _http.PostAsync(
                            $"{_baseUrl}/api/infer/step",
                            new StringContent(fallbackBody, Encoding.UTF8, "application/json"),
                            ct);
                    }
                }
                else
                {
                    string body = JsonSerializer.Serialize(new
                    {
                        systemPrompt = _systemPrompt,
                        imageBase64Jpeg = Convert.ToBase64String(jpeg),
                        directorInstruction = director,
                        maxTokens = 512,
                        reasoningMode = _reasoningMode
                    });
                    resp = await _http.PostAsync(
                        $"{_baseUrl}/api/infer/step",
                        new StringContent(body, Encoding.UTF8, "application/json"),
                        ct);
                }

                using (resp)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct);
                    var dto = JsonSerializer.Deserialize<InferStepRespDto>(json, JsonOpts);
                    if (dto != null && dto.Ok && dto.Slices.Count > 0)
                    {
                        consecutiveErrors = 0;
                        // Drop stale actions if paused, unfocused, or window switched while waiting for inference.
                        if (_state == 1 &&
                            Interlocked.Read(ref _controlEpoch) == reqEpoch &&
                            GetForegroundWindow() == hwnd)
                        {
                            lock (_chunkLock)
                            {
                                _activeChunk = dto.Slices;
                                _activeChunkSeq++;
                            }
                            SignalPlayback();
                        }
                        if (!string.IsNullOrWhiteSpace(dto.Thought))
                            ThoughtReceived?.Invoke(dto.Thought);
                    }
                    else
                    {
                        consecutiveErrors++;
                        ErrorReceived?.Invoke(dto?.Error ?? $"远端推理失败 HTTP {(int)resp.StatusCode}");
                        if (consecutiveErrors >= 5)
                        {
                            consecutiveErrors = 0;
                            await PushSessionConfigAsync(ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                ErrorReceived?.Invoke($"远端推理通信异常: {ex.Message}");
                await Task.Delay(300, ct);
            }

            long rem = 200 - sw.ElapsedMilliseconds;
            if (rem > 0)
            {
                try { await Task.Delay((int)rem, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task PlaybackLoopAsync(nint hwnd, CancellationToken ct)
    {
        timeBeginPeriod(1);
        try
        {
            const double slicePeriodMs = 1000.0 / 30.0; // 33.333 ms per slice
            const double handoffGraceMs = 100.0;
            long seenSeq = 0;
            List<InferSliceDto> local = new();
            int idx = 0;
            bool holdingGrace = false;
            double chunkStartMs = 0;
            double graceEndMs = 0;
            var clock = Stopwatch.StartNew();

            while (!ct.IsCancellationRequested && _state != 0)
            {
                if (_state != 1 || GetForegroundWindow() != hwnd)
                {
                    ReleaseAllKeys();
                    holdingGrace = false;
                    idx = local.Count;
                    lock (_chunkLock) seenSeq = _activeChunkSeq; // Discard stale actions while paused/unfocused
                    try { await _chunkSignal.WaitAsync(30, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }

                bool hasNew = false;
                lock (_chunkLock)
                {
                    if (_activeChunkSeq != seenSeq)
                    {
                        seenSeq = _activeChunkSeq;
                        local = _activeChunk;
                        idx = 0;
                        holdingGrace = false;
                        chunkStartMs = clock.Elapsed.TotalMilliseconds;
                        hasNew = true;
                    }
                }

                if (idx < local.Count)
                {
                    // Slice 0 executes IMMEDIATELY on arrival (zero wait!); slices 1..5 use absolute Stopwatch deadlines.
                    if (!hasNew && idx > 0)
                    {
                        double deadlineMs = chunkStartMs + idx * slicePeriodMs;
                        double remainingMs = deadlineMs - clock.Elapsed.TotalMilliseconds;
                        if (remainingMs > 2.0)
                        {
                            try
                            {
                                bool wokeEarly = await _chunkSignal.WaitAsync((int)Math.Floor(remainingMs - 1.0), ct);
                                if (wokeEarly) continue; // New chunk arrived or paused/stopped -> re-evaluate immediately
                            }
                            catch (OperationCanceledException) { break; }
                        }
                        while (!ct.IsCancellationRequested && _state == 1 && clock.Elapsed.TotalMilliseconds < deadlineMs)
                        {
                            if (Volatile.Read(ref _activeChunkSeq) != seenSeq) break;
                            Thread.SpinWait(100);
                        }
                        if (Volatile.Read(ref _activeChunkSeq) != seenSeq || _state != 1 || GetForegroundWindow() != hwnd)
                            continue;
                    }

                    bool isFirstSlice = idx == 0;
                    var sl = local[idx++];
                    ApplySlice(sl);
                    if (isFirstSlice)
                    {
                        ActionExecuted?.Invoke(Interlocked.Increment(ref _executedCount));
                    }
                    if (idx >= local.Count)
                    {
                        holdingGrace = true;
                        graceEndMs = clock.Elapsed.TotalMilliseconds + handoffGraceMs;
                    }
                    continue;
                }

                if (holdingGrace)
                {
                    double remGrace = graceEndMs - clock.Elapsed.TotalMilliseconds;
                    if (remGrace <= 0)
                    {
                        ReleaseAllKeys();
                        holdingGrace = false;
                    }
                    else
                    {
                        try { await _chunkSignal.WaitAsync(Math.Max(1, (int)Math.Ceiling(remGrace)), ct); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                else
                {
                    try { await _chunkSignal.WaitAsync(50, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }
            ReleaseAllKeys();
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private void ApplySlice(InferSliceDto slice)
    {
        var inputs = new List<INPUT>();
        var target = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string k in slice.Keys)
        {
            string mapped = _keymapOverrides.TryGetValue(k, out var ov) ? ov : k;
            target.Add(mapped);
        }

        lock (_mu)
        {
            foreach (string old in _heldKeys)
            {
                if (!target.Contains(old)) AddKeyEvent(inputs, old, down: false);
            }
            foreach (string k in target)
            {
                if (!_heldKeys.Contains(k)) AddKeyEvent(inputs, k, down: true);
            }
            _heldKeys = target;
        }

        if (slice.Dx != 0 || slice.Dy != 0)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION { mi = new MOUSEINPUT { dx = slice.Dx, dy = slice.Dy, dwFlags = MOUSEEVENTF_MOVE } }
            });
        }
        if (slice.Wheel != 0)
        {
            inputs.Add(new INPUT
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION { mi = new MOUSEINPUT { mouseData = unchecked((uint)(slice.Wheel * 120)), dwFlags = MOUSEEVENTF_WHEEL } }
            });
        }

        if (inputs.Count > 0)
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());

        InputTelemetry?.Invoke(slice.Dx, slice.Dy, slice.Wheel, slice.Keys.ToArray());
    }

    private void ReleaseAllKeys()
    {
        var inputs = new List<INPUT>();
        lock (_mu)
        {
            if (_heldKeys.Count == 0) return;
            foreach (string k in _heldKeys) AddKeyEvent(inputs, k, down: false);
            _heldKeys.Clear();
        }
        if (inputs.Count > 0)
            SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        InputTelemetry?.Invoke(0, 0, 0, Array.Empty<string>());
    }

    private static void AddKeyEvent(List<INPUT> inputs, string key, bool down)
    {
        if (key.Equals("LB", StringComparison.OrdinalIgnoreCase))
        {
            inputs.Add(new INPUT { type = INPUT_MOUSE, U = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP } } });
            return;
        }
        if (key.Equals("RB", StringComparison.OrdinalIgnoreCase))
        {
            inputs.Add(new INPUT { type = INPUT_MOUSE, U = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP } } });
            return;
        }
        if (key.Equals("MB", StringComparison.OrdinalIgnoreCase))
        {
            inputs.Add(new INPUT { type = INPUT_MOUSE, U = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP } } });
            return;
        }
        if (ScanCodes.TryGetValue(key, out var sc))
        {
            uint flags = KEYEVENTF_SCANCODE | (sc.Ext ? KEYEVENTF_EXTENDEDKEY : 0) | (down ? 0 : KEYEVENTF_KEYUP);
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, U = new INPUTUNION { ki = new KEYBDINPUT { wScan = sc.Scan, dwFlags = flags } } });
        }
    }

    private static bool TryCaptureClientRect720(nint hwnd, out byte[]? jpegBytes, out bool allBlack)
    {
        jpegBytes = null;
        allBlack = true;
        if (!GetClientRect(hwnd, out var rc)) return false;
        int cw = rc.Right - rc.Left;
        int ch = rc.Bottom - rc.Top;
        if (cw < 64 || ch < 64) return false;

        var tl = new POINT { X = rc.Left, Y = rc.Top };
        if (!ClientToScreen(hwnd, ref tl)) return false;

        nint screenDc = GetDC(nint.Zero);
        if (screenDc == nint.Zero) return false;
        nint memDc = nint.Zero;
        nint dib = nint.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = cw,
                    biHeight = -ch,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            dib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, nint.Zero, 0);
            if (dib == nint.Zero || bitsPtr == nint.Zero) return false;
            SelectObject(memDc, dib);
            BitBlt(memDc, 0, 0, cw, ch, screenDc, tl.X, tl.Y, SRCCOPY);

            const int dstW = 1280, dstH = 720;
            byte[] src = new byte[cw * ch * 4];
            Marshal.Copy(bitsPtr, src, 0, src.Length);

            byte[] dst = new byte[dstW * dstH * 3];
            int nonBlackHits = 0;
            for (int y = 0; y < dstH; y++)
            {
                int sy = (int)((long)y * ch / dstH);
                int srcRow = sy * cw * 4;
                int dstRow = y * dstW * 3;
                for (int x = 0; x < dstW; x++)
                {
                    int sx = (int)((long)x * cw / dstW);
                    int sp = srcRow + sx * 4;
                    byte b = src[sp], g = src[sp + 1], r = src[sp + 2];
                    int dp = dstRow + x * 3;
                    dst[dp] = b;
                    dst[dp + 1] = g;
                    dst[dp + 2] = r;
                    if (nonBlackHits < 8 && (r > 4 || g > 4 || b > 4)) nonBlackHits++;
                }
            }
            allBlack = nonBlackHits == 0;

            var bs = BitmapSource.Create(dstW, dstH, 96, 96, PixelFormats.Bgr24, null, dst, dstW * 3);
            var enc = new JpegBitmapEncoder { QualityLevel = 80 };
            enc.Frames.Add(BitmapFrame.Create(bs));
            using var ms = new MemoryStream(65536);
            enc.Save(ms);
            jpegBytes = ms.ToArray();
            return true;
        }
        finally
        {
            if (dib != nint.Zero) DeleteObject(dib);
            if (memDc != nint.Zero) DeleteDC(memDc);
            ReleaseDC(nint.Zero, screenDc);
        }
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
        _http.Dispose();
    }
}
