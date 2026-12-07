using System.Runtime.InteropServices;
using System.Text;
using GamerX.App.Abstractions;

namespace GamerX.App.Interop;

public enum ControlState : int
{
    Idle = 0,
    Running = 1,
    Paused = 2,
    EmergencyStop = 3
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct PreflightReport
{
    public int ScreenWidth;
    public int ScreenHeight;
    public int DpiX;
    public int DpiY;
    public byte ResolutionOk;
    public byte DpiOk;
    public byte PointerAccelDisabled;
    public byte DxgiOk;
    public byte CudaOk;
    private byte _pad0;
    private byte _pad1;
    private byte _pad2;
    public ulong VramTotalMb;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string GpuName;
}

[StructLayout(LayoutKind.Sequential)]
public struct ActionSlice
{
    public int Dx;
    public int Dy;
    public int Wheel;
    public uint KeyCount;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
    public ushort[] KeyIds;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct ActionChunk
{
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
    public ActionSlice[] Slices;

    public byte HasThought;
    private byte _pad0;
    private byte _pad1;
    private byte _pad2;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 2048)]
    public string Thought;
}

[StructLayout(LayoutKind.Sequential)]
public struct EngineTelemetry
{
    public int State;
    public byte ModelLoaded;
    public byte HudVisible;
    private byte _pad0;
    private byte _pad1;
    public double InferenceMs;
    public double CaptureMs;
    public int SashReasoningRounds;
    public int SashActionFrames;
    public int LastDx;
    public int LastDy;
    public int LastWheel;
    public uint ActiveKeyCount;

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
    public ushort[] ActiveKeyIds;
}

internal static class NativeMethods
{
    private const string DllName = "gamerx_core.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint gx_version_string();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_llama_backend_info(byte[] buf, nuint bufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_preflight_check(out PreflightReport outReport);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_parse_action(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text,
        out ActionChunk outChunk,
        byte[] errBuf,
        nuint errBufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint gx_key_name(ushort keyId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint gx_key_count();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint gx_engine_create();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void gx_engine_destroy(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_get_state(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_get_telemetry(nint engine, out EngineTelemetry outTelemetry);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_load_model(
        nint engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? mmprojPath,
        int nGpuLayers,
        int nCtx,
        byte flashAttn,
        byte[] errBuf,
        nuint errBufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_load_model_ex(
        nint engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? mmprojPath,
        int nGpuLayers,
        int nCtx,
        byte flashAttn,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string kvCacheType,
        int nUbatch,
        float temperature,
        float topP,
        byte[] errBuf,
        nuint errBufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_set_sampling(
        nint engine,
        float temperature,
        float topP);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void gx_engine_unload_model(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte gx_engine_is_model_loaded(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_reset_session(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_inject_director(
        nint engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string instruction);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_emergency_stop(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_start(
        nint engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string systemPrompt,
        byte[] errBuf,
        nuint errBufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_pause(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_resume(nint engine, byte[] errBuf, nuint errBufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_stop(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_advance_prompt(
        nint engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPrompt,
        byte[] errBuf,
        nuint errBufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_hud_set_visible(nint engine, byte visible);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_set_keymap(
        nint engine,
        ushort[]? fromIds,
        ushort[]? toIds,
        uint count);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_set_target_process(
        nint engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? processName);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_control_set_reasoning_mode(
        nint engine,
        byte reasoningMode);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ulong gx_control_get_executed_count(nint engine);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_get_last_thought(nint engine, byte[] buf, nuint bufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_get_last_error(nint engine, byte[] buf, nuint bufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_get_preview_bgra(
        nint engine,
        byte[] outBgra,
        uint outWidth,
        uint outHeight,
        out ulong outFrameSeq);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_capture_test_frame(
        nint engine,
        out uint outSrcW,
        out uint outSrcH,
        out double outCaptureMs,
        byte[] errBuf,
        nuint errBufSize);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int gx_engine_infer_rgb720(
        nint engine,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string systemPrompt,
        byte[] rgbData,
        uint width,
        uint height,
        int maxTokens,
        out ActionChunk outChunk,
        out double outInferenceMs,
        byte[] errBuf,
        nuint errBufSize);
}

public sealed class NativeEngine : IGameControlEngine
{
    private nint _handle;

    static NativeEngine()
    {
        EnsureCudaRuntimeOnPath();
    }

    private static void EnsureCudaRuntimeOnPath()
    {
        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var candidates = new List<string>();

        var cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cudaPath))
        {
            candidates.Add(System.IO.Path.Combine(cudaPath, "bin"));
        }

        const string cudaRoot = @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA";
        if (System.IO.Directory.Exists(cudaRoot))
        {
            foreach (var dir in System.IO.Directory.GetDirectories(cudaRoot, "v12.*").OrderByDescending(d => d))
            {
                candidates.Add(System.IO.Path.Combine(dir, "bin"));
            }
        }

        var toAdd = candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(d => System.IO.Directory.Exists(d) &&
                        !currentPath.Contains(d, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (toAdd.Count > 0)
        {
            Environment.SetEnvironmentVariable("PATH", string.Join(";", toAdd) + ";" + currentPath);
        }
    }

    public NativeEngine()
    {
        _handle = NativeMethods.gx_engine_create();
        if (_handle == nint.Zero)
        {
            throw new InvalidOperationException("Failed to create native gamerX engine.");
        }
    }

    public static string Version =>
        Marshal.PtrToStringUTF8(NativeMethods.gx_version_string()) ?? "unknown";

    public static uint KeyCount => NativeMethods.gx_key_count();

    public static string GetKeyName(ushort id) =>
        Marshal.PtrToStringUTF8(NativeMethods.gx_key_name(id)) ?? $"#{id}";

    public static string GetBackendInfo()
    {
        var buf = new byte[1024];
        int n = NativeMethods.gx_llama_backend_info(buf, (nuint)buf.Length);
        return n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : "unavailable";
    }

    public static PreflightReport RunPreflight()
    {
        int rc = NativeMethods.gx_preflight_check(out var report);
        if (rc != 0)
        {
            throw new InvalidOperationException($"Preflight failed with code {rc}");
        }
        return report;
    }

    public static bool TryParseAction(string text, out ActionChunk chunk, out string error)
    {
        var errBuf = new byte[512];
        int rc = NativeMethods.gx_parse_action(text, out chunk, errBuf, (nuint)errBuf.Length);
        if (rc == 0)
        {
            error = string.Empty;
            return true;
        }
        int len = Array.IndexOf(errBuf, (byte)0);
        error = Encoding.UTF8.GetString(errBuf, 0, len >= 0 ? len : errBuf.Length);
        return false;
    }

    public ControlState State => (ControlState)NativeMethods.gx_engine_get_state(_handle);
    public bool IsModelLoaded => NativeMethods.gx_engine_is_model_loaded(_handle) != 0;

    public EngineTelemetry GetTelemetry()
    {
        NativeMethods.gx_engine_get_telemetry(_handle, out var telemetry);
        return telemetry;
    }

    public bool TryLoadModel(
        string modelPath,
        string? mmprojPath,
        int nGpuLayers,
        int nCtx,
        bool flashAttn,
        out string error)
        => TryLoadModel(modelPath, mmprojPath, nGpuLayers, nCtx, flashAttn, out error, "f16", 1024, 0.0f, 0.95f);

    public bool TryLoadModel(
        string modelPath,
        string? mmprojPath,
        int nGpuLayers,
        int nCtx,
        bool flashAttn,
        out string error,
        string kvCacheType,
        int nUbatch = 1024,
        float temperature = 0.0f,
        float topP = 0.95f)
    {
        var errBuf = new byte[512];
        int rc = NativeMethods.gx_engine_load_model_ex(
            _handle,
            modelPath,
            mmprojPath,
            nGpuLayers,
            nCtx,
            flashAttn ? (byte)1 : (byte)0,
            string.IsNullOrWhiteSpace(kvCacheType) ? "f16" : kvCacheType,
            nUbatch > 0 ? nUbatch : 1024,
            temperature,
            topP,
            errBuf,
            (nuint)errBuf.Length);
        if (rc == 0)
        {
            error = string.Empty;
            return true;
        }
        int len = Array.IndexOf(errBuf, (byte)0);
        error = Encoding.UTF8.GetString(errBuf, 0, len >= 0 ? len : errBuf.Length);
        return false;
    }

    public bool SetSampling(float temperature, float topP)
        => NativeMethods.gx_engine_set_sampling(_handle, temperature, topP) == 0;

    public void UnloadModel() => NativeMethods.gx_engine_unload_model(_handle);
    public bool ResetSession() => NativeMethods.gx_engine_reset_session(_handle) == 0;
    public void InjectDirector(string instruction) => NativeMethods.gx_engine_inject_director(_handle, instruction);
    public void EmergencyStop() => NativeMethods.gx_engine_emergency_stop(_handle);
    public void PauseControl() => NativeMethods.gx_control_pause(_handle);
    public void StopControl() => NativeMethods.gx_control_stop(_handle);
    public void SetHudVisible(bool visible) => NativeMethods.gx_hud_set_visible(_handle, visible ? (byte)1 : (byte)0);

    public bool TryAdvancePrompt(string newPrompt, out string error)
    {
        var errBuf = new byte[512];
        int rc = NativeMethods.gx_control_advance_prompt(_handle, newPrompt, errBuf, (nuint)errBuf.Length);
        if (rc == 0) { error = string.Empty; return true; }
        int len = Array.IndexOf(errBuf, (byte)0);
        error = Encoding.UTF8.GetString(errBuf, 0, len >= 0 ? len : errBuf.Length);
        return false;
    }

    public void SetKeyMap(IReadOnlyDictionary<string, string> nameOverrides)
    {
        var nameToId = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        uint count = KeyCount;
        for (ushort i = 0; i < count; i++)
        {
            nameToId[GetKeyName(i)] = i;
        }
        var fromList = new List<ushort>();
        var toList = new List<ushort>();
        foreach (var (fromName, toName) in nameOverrides)
        {
            if (nameToId.TryGetValue(fromName.Trim(), out var fid) &&
                nameToId.TryGetValue(toName.Trim(), out var tid) &&
                fid != tid)
            {
                fromList.Add(fid);
                toList.Add(tid);
            }
        }
        NativeMethods.gx_control_set_keymap(
            _handle,
            fromList.Count > 0 ? fromList.ToArray() : null,
            toList.Count > 0 ? toList.ToArray() : null,
            (uint)fromList.Count);
    }

    public void SetTargetProcess(string? processName)
    {
        NativeMethods.gx_control_set_target_process(_handle, string.IsNullOrWhiteSpace(processName) ? null : processName.Trim());
    }

    public void SetReasoningMode(bool reasoningMode)
    {
        NativeMethods.gx_control_set_reasoning_mode(_handle, reasoningMode ? (byte)1 : (byte)0);
    }

    public ulong GetExecutedCount()
    {
        try { return NativeMethods.gx_control_get_executed_count(_handle); }
        catch (EntryPointNotFoundException) { return 0; }
    }

    public bool TryStartControl(string systemPrompt, out string error)
    {
        var errBuf = new byte[512];
        int rc = NativeMethods.gx_control_start(_handle, systemPrompt, errBuf, (nuint)errBuf.Length);
        if (rc == 0) { error = string.Empty; return true; }
        int len = Array.IndexOf(errBuf, (byte)0);
        error = Encoding.UTF8.GetString(errBuf, 0, len >= 0 ? len : errBuf.Length);
        return false;
    }

    public bool TryResumeControl(out string error)
    {
        var errBuf = new byte[512];
        int rc = NativeMethods.gx_control_resume(_handle, errBuf, (nuint)errBuf.Length);
        if (rc == 0) { error = string.Empty; return true; }
        int len = Array.IndexOf(errBuf, (byte)0);
        error = Encoding.UTF8.GetString(errBuf, 0, len >= 0 ? len : errBuf.Length);
        return false;
    }

    public string GetLastThought()
    {
        var buf = new byte[2048];
        int n = NativeMethods.gx_engine_get_last_thought(_handle, buf, (nuint)buf.Length);
        return n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : string.Empty;
    }

    public string GetLastError()
    {
        var buf = new byte[512];
        int n = NativeMethods.gx_engine_get_last_error(_handle, buf, (nuint)buf.Length);
        return n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : string.Empty;
    }

    public bool TryGetPreviewBgra(byte[] outBgra, uint width, uint height, out ulong frameSeq) =>
        NativeMethods.gx_get_preview_bgra(_handle, outBgra, width, height, out frameSeq) == 0;

    public bool TryCaptureTestFrame(out uint srcW, out uint srcH, out double captureMs, out string error)
    {
        var errBuf = new byte[512];
        int rc = NativeMethods.gx_capture_test_frame(_handle, out srcW, out srcH, out captureMs, errBuf, (nuint)errBuf.Length);
        if (rc == 0) { error = string.Empty; return true; }
        int len = Array.IndexOf(errBuf, (byte)0);
        error = Encoding.UTF8.GetString(errBuf, 0, len >= 0 ? len : errBuf.Length);
        return false;
    }

    public bool TryInferRgb720(
        string systemPrompt,
        byte[] rgbData,
        uint width,
        uint height,
        out ActionChunk chunk,
        out double inferenceMs,
        out string error,
        int maxTokens = 512)
    {
        var errBuf = new byte[512];
        int rc = NativeMethods.gx_engine_infer_rgb720(
            _handle,
            systemPrompt,
            rgbData,
            width,
            height,
            maxTokens,
            out chunk,
            out inferenceMs,
            errBuf,
            (nuint)errBuf.Length);
        if (rc == 0)
        {
            error = string.Empty;
            return true;
        }
        int len = Array.IndexOf(errBuf, (byte)0);
        error = Encoding.UTF8.GetString(errBuf, 0, len >= 0 ? len : errBuf.Length);
        return false;
    }

    public void Dispose()
    {
        if (_handle != nint.Zero)
        {
            NativeMethods.gx_engine_destroy(_handle);
            _handle = nint.Zero;
        }
    }
}
