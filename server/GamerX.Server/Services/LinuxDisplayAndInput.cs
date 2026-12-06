using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GamerX.Server.Models;

namespace GamerX.Server.Services;

/// <summary>
/// Linux Hosted Mode display capture (Gamescope headless -> PipeWire -> MediaMTX RTSP)
/// and input injection (persistent Unix socket lease to uinput_daemon.py -> evdev-to-eis -> Gamescope).
/// </summary>
public sealed class LinuxDisplayAndInput : IDisposable
{
    private readonly ServerStorageService _storage;
    private readonly object _frameLock = new();
    private byte[]? _latestJpeg;
    private long _frameSeq;
    private Process? _ffmpeg;
    private CancellationTokenSource? _captureCts;
    private Task? _captureTask;

    private readonly object _inputLock = new();
    private Socket? _uinputSock;
    private StreamReader? _uinputReader;
    private HashSet<string> _heldKeys = new(StringComparer.OrdinalIgnoreCase);
    private double? _lastGuiNormX;
    private double? _lastGuiNormY;

    public bool IsRtspReady => HasRtsp();
    public bool IsUinputReady => File.Exists(_storage.Config.UinputSocketPath);
    public string CaptureBackend => IsRtspReady ? "gamescope-rtsp" : "gamescope-rtsp (未就绪)";
    public string InputBackend => IsUinputReady ? "uinput-evdev-eis" : "uinput-evdev-eis (未就绪)";

    public LinuxDisplayAndInput(ServerStorageService storage)
    {
        _storage = storage;
    }

    private bool HasRtsp()
    {
        try
        {
            using var tcp = new TcpClient();
            var uri = new Uri(_storage.Config.RtspUrl);
            var ar = tcp.BeginConnect(uri.Host, uri.Port > 0 ? uri.Port : 8554, null, null);
            bool ok = ar.AsyncWaitHandle.WaitOne(150);
            if (ok) tcp.EndConnect(ar);
            return ok;
        }
        catch { return false; }
    }

    public void EnsureCaptureStarted()
    {
        lock (_frameLock)
        {
            if (_captureTask != null && !_captureTask.IsCompleted) return;
            _captureCts = new CancellationTokenSource();
            _captureTask = Task.Run(() => CaptureLoopAsync(_captureCts.Token));
        }
    }

    public (byte[]? Jpeg, long Seq) GetLatestFrame()
    {
        lock (_frameLock)
        {
            return (_latestJpeg, _frameSeq);
        }
    }

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!HasRtsp())
                {
                    await Task.Delay(1500, ct);
                    continue;
                }

                string args = $"-loglevel error -rtsp_transport tcp -i \"{_storage.Config.RtspUrl}\" -vf scale=1280:720 -r 15 -q:v 6 -f image2pipe -vcodec mjpeg pipe:1";
                var psi = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                _ffmpeg = proc;
                if (proc == null)
                {
                    await Task.Delay(2000, ct);
                    continue;
                }

                await ReadMjpegStreamAsync(proc.StandardOutput.BaseStream, ct);
                if (!proc.HasExited)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                try { await Task.Delay(1500, ct); } catch { break; }
            }
        }
    }

    private async Task ReadMjpegStreamAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[65536];
        using var frame = new MemoryStream(131072);
        bool inFrame = false;
        byte prev = 0;

        while (!ct.IsCancellationRequested)
        {
            int n = await stream.ReadAsync(buf, 0, buf.Length, ct);
            if (n <= 0) break;

            for (int i = 0; i < n; i++)
            {
                byte b = buf[i];
                if (!inFrame)
                {
                    if (prev == 0xFF && b == 0xD8)
                    {
                        frame.SetLength(0);
                        frame.WriteByte(0xFF);
                        frame.WriteByte(0xD8);
                        inFrame = true;
                    }
                }
                else
                {
                    frame.WriteByte(b);
                    if (prev == 0xFF && b == 0xD9)
                    {
                        byte[] completed = frame.ToArray();
                        lock (_frameLock)
                        {
                            _latestJpeg = completed;
                            _frameSeq++;
                        }
                        inFrame = false;
                    }
                    else if (frame.Length > 2 * 1024 * 1024)
                    {
                        inFrame = false;
                        frame.SetLength(0);
                    }
                }
                prev = b;
            }
        }
    }

    // --- Manual GUI Input Pass-through (via persistent uinput.sock -> evdev-to-eis -> Gamescope) ---
    public void InjectGuiMouseMove(double normX, double normY)
    {
        lock (_inputLock)
        {
            int dx = 0, dy = 0;
            if (_lastGuiNormX.HasValue && _lastGuiNormY.HasValue)
            {
                dx = Math.Clamp((int)Math.Round((normX - _lastGuiNormX.Value) * 1920.0), -10000, 10000);
                dy = Math.Clamp((int)Math.Round((normY - _lastGuiNormY.Value) * 1080.0), -10000, 10000);
            }
            _lastGuiNormX = normX;
            _lastGuiNormY = normY;
            if (dx != 0 || dy != 0)
                SendUinputStateLocked(_heldKeys, dx, dy, 0);
        }
    }

    public void InjectGuiMouseButton(string button, bool down, double normX, double normY)
    {
        lock (_inputLock)
        {
            int dx = 0, dy = 0;
            if (_lastGuiNormX.HasValue && _lastGuiNormY.HasValue)
            {
                dx = Math.Clamp((int)Math.Round((normX - _lastGuiNormX.Value) * 1920.0), -10000, 10000);
                dy = Math.Clamp((int)Math.Round((normY - _lastGuiNormY.Value) * 1080.0), -10000, 10000);
            }
            _lastGuiNormX = normX;
            _lastGuiNormY = normY;

            string key = button.ToUpperInvariant() switch
            {
                "RB" or "RIGHT" => "RB",
                "MB" or "MIDDLE" => "MB",
                _ => "LB"
            };
            if (down) _heldKeys.Add(key);
            else _heldKeys.Remove(key);

            SendUinputStateLocked(_heldKeys, dx, dy, 0);
        }
    }

    public void InjectGuiWheel(int delta)
    {
        if (delta == 0) return;
        lock (_inputLock)
        {
            SendUinputStateLocked(_heldKeys, 0, 0, Math.Clamp(delta, -120, 120));
        }
    }

    public void InjectGuiKey(string keyName, bool down)
    {
        if (string.IsNullOrWhiteSpace(keyName)) return;
        lock (_inputLock)
        {
            if (down) _heldKeys.Add(keyName);
            else _heldKeys.Remove(keyName);
            SendUinputStateLocked(_heldKeys, 0, 0, 0);
        }
    }

    // --- AI 30 Hz Action Slice Injection ---
    public void ApplyActionSlice(ActionSliceDto slice)
    {
        lock (_inputLock)
        {
            _heldKeys = new HashSet<string>(slice.Keys, StringComparer.OrdinalIgnoreCase);
            SendUinputStateLocked(
                _heldKeys,
                Math.Clamp(slice.Dx, -10000, 10000),
                Math.Clamp(slice.Dy, -10000, 10000),
                Math.Clamp(slice.Wheel, -120, 120));
        }
    }

    public void ReleaseAllKeys()
    {
        lock (_inputLock)
        {
            _heldKeys.Clear();
            _lastGuiNormX = null;
            _lastGuiNormY = null;
            SendUinputReleaseLocked();
        }
    }

    private bool EnsureUinputConnectedLocked()
    {
        if (_uinputSock != null && _uinputSock.Connected) return true;
        CloseUinputLocked();

        string path = _storage.Config.UinputSocketPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

        try
        {
            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            {
                SendTimeout = 500,
                ReceiveTimeout = 500
            };
            sock.Connect(new UnixDomainSocketEndPoint(path));
            _uinputSock = sock;
            _uinputReader = new StreamReader(new NetworkStream(sock, ownsSocket: false), Encoding.UTF8, leaveOpen: true);
            return true;
        }
        catch
        {
            CloseUinputLocked();
            return false;
        }
    }

    private void CloseUinputLocked()
    {
        try { _uinputReader?.Dispose(); } catch { }
        try { _uinputSock?.Dispose(); } catch { }
        _uinputReader = null;
        _uinputSock = null;
    }

    private void SendUinputStateLocked(IEnumerable<string> keys, int dx, int dy, int wheel)
    {
        if (!EnsureUinputConnectedLocked()) return;
        try
        {
            var mappedKeys = keys.Select(MapToEvdevKey).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
            // On Linux .NET 8, Stopwatch.GetTimestamp() uses CLOCK_MONOTONIC in nanoseconds.
            long nowNs = Stopwatch.Frequency == 1_000_000_000L
                ? Stopwatch.GetTimestamp()
                : (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));
            long deadlineNs = nowNs + 80_000_000L;

            string line = JsonSerializer.Serialize(new
            {
                op = "state",
                keys = mappedKeys,
                dx,
                dy,
                wheel,
                deadline_ns = deadlineNs
            }) + "\n";

            _uinputSock!.Send(Encoding.UTF8.GetBytes(line));
            _uinputReader!.ReadLine(); // consume "ok\n" or "error\n"
        }
        catch
        {
            CloseUinputLocked();
        }
    }

    private void SendUinputReleaseLocked()
    {
        if (!EnsureUinputConnectedLocked()) return;
        try
        {
            _uinputSock!.Send(Encoding.UTF8.GetBytes("{\"op\":\"release\"}\n"));
            _uinputReader!.ReadLine();
        }
        catch
        {
            CloseUinputLocked();
        }
    }

    private static string MapToEvdevKey(string key) => key.Trim() switch
    {
        "LB" => "BTN_LEFT",
        "RB" => "BTN_RIGHT",
        "MB" => "BTN_MIDDLE",
        "Space" => "KEY_SPACE",
        "Enter" => "KEY_ENTER",
        "Escape" => "KEY_ESC",
        "Tab" => "KEY_TAB",
        "Backspace" => "KEY_BACKSPACE",
        "CapsLock" => "KEY_CAPSLOCK",
        "LeftShift" or "Shift" => "KEY_LEFTSHIFT",
        "RightShift" => "KEY_RIGHTSHIFT",
        "LeftControl" or "Control" => "KEY_LEFTCTRL",
        "RightControl" => "KEY_RIGHTCTRL",
        "LeftAlt" or "Alt" => "KEY_LEFTALT",
        "RightAlt" => "KEY_RIGHTALT",
        "Up" => "KEY_UP",
        "Down" => "KEY_DOWN",
        "Left" => "KEY_LEFT",
        "Right" => "KEY_RIGHT",
        "Insert" => "KEY_INSERT",
        "Delete" => "KEY_DELETE",
        "Home" => "KEY_HOME",
        "End" => "KEY_END",
        "PageUp" => "KEY_PAGEUP",
        "PageDown" => "KEY_PAGEDOWN",
        "Zero" => "KEY_0",
        "One" => "KEY_1",
        "Two" => "KEY_2",
        "Three" => "KEY_3",
        "Four" => "KEY_4",
        "Five" => "KEY_5",
        "Six" => "KEY_6",
        "Seven" => "KEY_7",
        "Eight" => "KEY_8",
        "Nine" => "KEY_9",
        "Semicolon" => "KEY_SEMICOLON",
        "Equal" => "KEY_EQUAL",
        "Comma" => "KEY_COMMA",
        "Minus" => "KEY_MINUS",
        "Period" => "KEY_DOT",
        "Slash" => "KEY_SLASH",
        "Grave" => "KEY_GRAVE",
        "LeftBracket" => "KEY_LEFTBRACE",
        "Backslash" => "KEY_BACKSLASH",
        "RightBracket" => "KEY_RIGHTBRACE",
        "Apostrophe" => "KEY_APOSTROPHE",
        var s when s.Length == 1 && char.IsLetterOrDigit(s[0]) => "KEY_" + s.ToUpperInvariant(),
        var s when s.StartsWith("F") && int.TryParse(s[1..], out int fn) && fn is >= 1 and <= 12 => "KEY_F" + fn,
        _ => string.Empty
    };

    public void Dispose()
    {
        try { _captureCts?.Cancel(); } catch { }
        try { if (_ffmpeg != null && !_ffmpeg.HasExited) _ffmpeg.Kill(entireProcessTree: true); } catch { }
        ReleaseAllKeys();
        lock (_inputLock) CloseUinputLocked();
    }
}
