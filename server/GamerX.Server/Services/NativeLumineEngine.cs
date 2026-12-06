using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GamerX.Server.Models;

namespace GamerX.Server.Services;

/// <summary>
/// In-process P/Invoke wrapper for the embedded Linux CUDA Lumine 2 engine (libgamerx_infer.so).
/// Runs the exact same patched llama.cpp + mtmd + ACTION_GRAMMAR + 1-head MTP engine as Windows locally.
/// </summary>
public sealed class NativeLumineEngine : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint CreateFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DestroyFn(nint h);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BackendInfoFn(byte[] buf, nuint cap);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int LoadModelFn(
        nint h,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mmprojPath,
        int nGpuLayers,
        int nCtx,
        int flashAttn,
        byte[] errBuf,
        nuint errCap);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int LoadModelExFn(
        nint h,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mmprojPath,
        int nGpuLayers,
        int nCtx,
        int flashAttn,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string kvCacheType,
        int nUbatch,
        float temperature,
        float topP,
        byte[] errBuf,
        nuint errCap);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetSamplingFn(nint h, float temperature, float topP);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UnloadModelFn(nint h);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int IsLoadedFn(nint h);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ResetFn(nint h);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void InjectDirectorFn(nint h, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetSessionFn(
        nint h,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string systemPrompt,
        int reasoningMode);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InferJpegFn(
        nint h,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string systemPrompt,
        byte[] jpegBytes,
        int jpegLen,
        int maxTokens,
        byte[] jsonOut,
        nuint jsonCap);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InferJpegExFn(
        nint h,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string systemPrompt,
        byte[] jpegBytes,
        int jpegLen,
        int maxTokens,
        int reasoningMode,
        byte[] jsonOut,
        nuint jsonCap);

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly object _mu = new();
    private nint _libHandle;
    private nint _engineHandle;
    private CreateFn? _create;
    private DestroyFn? _destroy;
    private BackendInfoFn? _backendInfo;
    private LoadModelFn? _loadModel;
    private LoadModelExFn? _loadModelEx;
    private SetSamplingFn? _setSampling;
    private UnloadModelFn? _unloadModel;
    private IsLoadedFn? _isLoaded;
    private ResetFn? _reset;
    private InjectDirectorFn? _injectDirector;
    private SetSessionFn? _setSession;
    private InferJpegFn? _inferJpeg;
    private InferJpegExFn? _inferJpegEx;

    public string LoadedModelFile { get; private set; } = string.Empty;
    public string LoadedProjectorFile { get; private set; } = string.Empty;
    public string BackendInfo { get; private set; } = string.Empty;

    public bool IsLibraryLoaded
    {
        get { lock (_mu) return _libHandle != nint.Zero && _engineHandle != nint.Zero; }
    }

    public bool IsModelLoaded
    {
        get
        {
            lock (_mu)
            {
                return _engineHandle != nint.Zero && _isLoaded != null && _isLoaded(_engineHandle) != 0;
            }
        }
    }

    public bool EnsureLibraryLoaded(string soPath, out string error)
    {
        lock (_mu)
        {
            if (_libHandle != nint.Zero && _engineHandle != nint.Zero)
            {
                error = string.Empty;
                return true;
            }

            try
            {
                if (!File.Exists(soPath))
                {
                    error = $"未找到内嵌推理库: {soPath}";
                    return false;
                }

                _libHandle = NativeLibrary.Load(soPath);
                _create = GetExport<CreateFn>("gx_srv_create");
                _destroy = GetExport<DestroyFn>("gx_srv_destroy");
                _backendInfo = GetExport<BackendInfoFn>("gx_srv_backend_info");
                _loadModel = GetExport<LoadModelFn>("gx_srv_load_model");
                _loadModelEx = TryGetExport<LoadModelExFn>("gx_srv_load_model_ex");
                _setSampling = TryGetExport<SetSamplingFn>("gx_srv_set_sampling");
                _unloadModel = GetExport<UnloadModelFn>("gx_srv_unload_model");
                _isLoaded = GetExport<IsLoadedFn>("gx_srv_is_loaded");
                _reset = GetExport<ResetFn>("gx_srv_reset");
                _injectDirector = GetExport<InjectDirectorFn>("gx_srv_inject_director");
                _setSession = TryGetExport<SetSessionFn>("gx_srv_set_session");
                _inferJpeg = GetExport<InferJpegFn>("gx_srv_infer_jpeg");
                _inferJpegEx = TryGetExport<InferJpegExFn>("gx_srv_infer_jpeg_ex");

                _engineHandle = _create();
                if (_engineHandle == nint.Zero)
                {
                    error = "gx_srv_create 返回空句柄";
                    return false;
                }

                var infoBuf = new byte[512];
                _backendInfo(infoBuf, (nuint)infoBuf.Length);
                BackendInfo = ReadCString(infoBuf);
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = $"加载内嵌推理库失败: {ex.Message}";
                return false;
            }
        }
    }

    public bool LoadModel(
        string soPath,
        string modelPath,
        string mmprojPath,
        int nGpuLayers,
        int nCtx,
        bool flashAttn,
        out string error,
        string kvCacheType = "f16",
        int nUbatch = 1024,
        float temperature = 0.0f,
        float topP = 0.95f)
    {
        if (!EnsureLibraryLoaded(soPath, out error)) return false;

        lock (_mu)
        {
            var errBuf = new byte[1024];
            int rc = _loadModelEx != null
                ? _loadModelEx(_engineHandle, modelPath, mmprojPath, nGpuLayers, nCtx, flashAttn ? 1 : 0,
                    kvCacheType, nUbatch, temperature, topP, errBuf, (nuint)errBuf.Length)
                : _loadModel!(_engineHandle, modelPath, mmprojPath, nGpuLayers, nCtx, flashAttn ? 1 : 0,
                    errBuf, (nuint)errBuf.Length);
            if (rc != 0)
            {
                error = ReadCString(errBuf);
                if (string.IsNullOrWhiteSpace(error)) error = $"gx_srv_load_model 返回错误码 {rc}";
                return false;
            }

            LoadedModelFile = Path.GetFileName(modelPath);
            LoadedProjectorFile = Path.GetFileName(mmprojPath);
            error = string.Empty;
            return true;
        }
    }

    public void UnloadModel()
    {
        lock (_mu)
        {
            if (_engineHandle != nint.Zero && _unloadModel != null)
                _unloadModel(_engineHandle);
            LoadedModelFile = string.Empty;
            LoadedProjectorFile = string.Empty;
        }
    }

    public bool SetSampling(float temperature, float topP)
    {
        lock (_mu)
        {
            if (_engineHandle == nint.Zero || _setSampling == null) return false;
            return _setSampling(_engineHandle, temperature, topP) == 0;
        }
    }

    public bool ResetSession()
    {
        lock (_mu)
        {
            return _engineHandle != nint.Zero && _reset != null && _reset(_engineHandle) == 0;
        }
    }

    public void InjectDirector(string instruction)
    {
        lock (_mu)
        {
            if (_engineHandle != nint.Zero && _injectDirector != null && !string.IsNullOrWhiteSpace(instruction))
                _injectDirector(_engineHandle, instruction);
        }
    }

    public bool SetSession(string systemPrompt, bool? reasoningMode)
    {
        lock (_mu)
        {
            if (_engineHandle == nint.Zero) return false;
            int mode = reasoningMode.HasValue ? (reasoningMode.Value ? 1 : 0) : -1;
            if (_setSession != null)
                return _setSession(_engineHandle, systemPrompt ?? string.Empty, mode) == 0;
            return _reset != null && _reset(_engineHandle) == 0;
        }
    }

    public InferStepResponse InferJpeg(
        string? systemPrompt,
        byte[] jpegBytes,
        string? directorInstruction,
        int maxTokens,
        bool? reasoningMode = null)
    {
        lock (_mu)
        {
            if (_engineHandle == nint.Zero || (_inferJpeg == null && _inferJpegEx == null) || _isLoaded == null || _isLoaded(_engineHandle) == 0)
                return new InferStepResponse { Ok = false, Error = "内嵌推理核心尚未加载模型" };

            if (!string.IsNullOrWhiteSpace(directorInstruction))
                _injectDirector?.Invoke(_engineHandle, directorInstruction.Trim());

            var outBuf = new byte[65536];
            int clampedMax = Math.Clamp(maxTokens, 16, 1024);
            int mode = reasoningMode.HasValue ? (reasoningMode.Value ? 1 : 0) : -1;
            if (_inferJpegEx != null)
                _inferJpegEx(_engineHandle, systemPrompt ?? string.Empty, jpegBytes, jpegBytes.Length, clampedMax, mode, outBuf, (nuint)outBuf.Length);
            else
                _inferJpeg!(_engineHandle, systemPrompt ?? string.Empty, jpegBytes, jpegBytes.Length, clampedMax, outBuf, (nuint)outBuf.Length);
            string json = ReadCString(outBuf);
            try
            {
                return JsonSerializer.Deserialize<InferStepResponse>(json, JsonOpts)
                    ?? new InferStepResponse { Ok = false, Error = "内嵌推理返回空 JSON" };
            }
            catch (Exception ex)
            {
                return new InferStepResponse { Ok = false, Error = $"解析内嵌推理结果失败: {ex.Message}" };
            }
        }
    }

    private T GetExport<T>(string name) where T : Delegate
    {
        nint ptr = NativeLibrary.GetExport(_libHandle, name);
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    private T? TryGetExport<T>(string name) where T : Delegate
    {
        return NativeLibrary.TryGetExport(_libHandle, name, out nint ptr)
            ? Marshal.GetDelegateForFunctionPointer<T>(ptr)
            : null;
    }

    private static string ReadCString(byte[] buf)
    {
        int len = Array.IndexOf<byte>(buf, 0);
        if (len < 0) len = buf.Length;
        return Encoding.UTF8.GetString(buf, 0, len);
    }

    public void Dispose()
    {
        lock (_mu)
        {
            if (_engineHandle != nint.Zero && _destroy != null)
            {
                try { _destroy(_engineHandle); } catch { }
                _engineHandle = nint.Zero;
            }
            if (_libHandle != nint.Zero)
            {
                try { NativeLibrary.Free(_libHandle); } catch { }
                _libHandle = nint.Zero;
            }
        }
    }
}
