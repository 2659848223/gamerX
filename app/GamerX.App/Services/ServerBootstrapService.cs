using System.IO;
using System.Security.Cryptography;
using Renci.SshNet;

namespace GamerX.App.Services;

/// <summary>
/// Resolves any ServerProfile (gamerXserver native, SSH, or Cloudflare) into a reachable native
/// gamerXserver base URL. For SSH profiles, automatically checks if ~/.gamerxserver/gamerXserver
/// exists on the Linux server; if not, uploads the bundled linux-x64 binary via SFTP, launches it,
/// and opens a local SSH port forward so the client speaks native gamerXserver protocol transparently.
/// </summary>
public sealed class ServerBootstrapService : IDisposable
{
    private sealed class SshTunnelEntry : IDisposable
    {
        public SshClient Client { get; init; } = null!;
        public ForwardedPortLocal Forward { get; init; } = null!;
        public string LocalUrl { get; init; } = string.Empty;

        public void Dispose()
        {
            try { Forward.Stop(); Forward.Dispose(); } catch { }
            try { Client.Disconnect(); Client.Dispose(); } catch { }
        }
    }

    private readonly Dictionary<string, SshTunnelEntry> _tunnels = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _localServerBinaryPath;

    public ServerBootstrapService()
    {
        _localServerBinaryPath = Path.Combine(AppContext.BaseDirectory, "server", "gamerXserver");
    }

    public async Task<(string NativeUrl, string StatusLog)> EnsureConnectedAsync(
        ServerProfile profile,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (profile.ConnectionType == ServerConnectionType.GamerXServer ||
            profile.ConnectionType == ServerConnectionType.Cloudflare)
        {
            string url = NormalizeUrl(profile.Url);
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException("请填写服务器连接地址。");

            onProgress?.Invoke($"正在连接 {url} ...");
            var client = new GamerXServerClient(url, profile.Token);
            var info = await client.GetInfoAsync(ct);
            await SyncModelConfigIfNeededAsync(client, profile, info, onProgress, ct);
            UpdateProfileInfo(profile, info);
            return (url, $"已直连 gamerXserver v{info.ServerVersion} · {info.CoreVersion}");
        }

        // SSH connection: check -> upload if missing -> start -> forward -> native connect
        return await Task.Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(profile.SshHost))
                throw new InvalidOperationException("请填写 SSH 主机地址。");

            if (_tunnels.TryGetValue(profile.Id, out var existing) && existing.Client.IsConnected && existing.Forward.IsStarted)
            {
                try
                {
                    var testClient = new GamerXServerClient(existing.LocalUrl, profile.Token);
                    var info = await testClient.GetInfoAsync(ct);
                    await SyncModelConfigIfNeededAsync(testClient, profile, info, onProgress, ct);
                    UpdateProfileInfo(profile, info);
                    return (existing.LocalUrl, $"复用 SSH 隧道 · gamerXserver v{info.ServerVersion}");
                }
                catch
                {
                    existing.Dispose();
                    _tunnels.Remove(profile.Id);
                }
            }

            var authMethods = new List<AuthenticationMethod>();
            if (!string.IsNullOrWhiteSpace(profile.SshKeyPath) && File.Exists(profile.SshKeyPath))
            {
                var keyFile = string.IsNullOrEmpty(profile.SshPassword)
                    ? new PrivateKeyFile(profile.SshKeyPath)
                    : new PrivateKeyFile(profile.SshKeyPath, profile.SshPassword);
                authMethods.Add(new PrivateKeyAuthenticationMethod(profile.SshUser, keyFile));
            }
            if (!string.IsNullOrEmpty(profile.SshPassword))
            {
                authMethods.Add(new PasswordAuthenticationMethod(profile.SshUser, profile.SshPassword));
            }
            if (authMethods.Count == 0)
                throw new InvalidOperationException("SSH 连接需要填写密码或有效的私钥文件路径。");

            var connInfo = new ConnectionInfo(profile.SshHost.Trim(), profile.SshPort > 0 ? profile.SshPort : 22, profile.SshUser.Trim(), authMethods.ToArray())
            {
                Timeout = TimeSpan.FromSeconds(15)
            };

            onProgress?.Invoke($"正在通过 SSH 连接 {profile.SshUser}@{profile.SshHost}:{profile.SshPort} ...");
            var ssh = new SshClient(connInfo)
            {
                KeepAliveInterval = TimeSpan.FromSeconds(15)
            };
            ssh.Connect();

            try
            {
                int remotePort = profile.RemoteServerPort > 0 ? profile.RemoteServerPort : 17650;
                string homeDir = ssh.RunCommand("echo $HOME").Result.Trim();
                if (string.IsNullOrWhiteSpace(homeDir)) homeDir = "/root";
                string remoteDir = $"{homeDir}/.gamerxserver";
                string remoteBin = $"{remoteDir}/gamerXserver";

                // 1. Check if gamerXserver is installed and matches local binary hash
                if (!File.Exists(_localServerBinaryPath))
                    throw new FileNotFoundException($"本地缺少 Linux 服务端安装包：{_localServerBinaryPath}");

                string localSha;
                await using (var hfs = File.OpenRead(_localServerBinaryPath))
                {
                    localSha = Convert.ToHexString(await SHA256.HashDataAsync(hfs, ct)).ToLowerInvariant();
                }

                string remoteSha = ssh.RunCommand($"test -x \"{remoteBin}\" && sha256sum \"{remoteBin}\" | awk '{{print $1}}' || echo MISSING").Result.Trim().ToLowerInvariant();
                bool needUpload = !string.Equals(remoteSha, localSha, StringComparison.Ordinal);

                if (needUpload)
                {
                    bool isUpgrade = remoteSha != "missing" && !string.IsNullOrEmpty(remoteSha);
                    onProgress?.Invoke(isUpgrade ? "检测到新版 gamerXserver，正在上传更新..." : "远端未检测到 gamerXserver，正在上传安装...");
                    ssh.RunCommand($"mkdir -p \"{remoteDir}\"");

                    string remoteTmp = $"{remoteBin}.new";
                    long totalBytes = new FileInfo(_localServerBinaryPath).Length;
                    int lastPct = -1;
                    using var sftp = new SftpClient(connInfo);
                    sftp.Connect();
                    await using (var fs = File.OpenRead(_localServerBinaryPath))
                    {
                        sftp.UploadFile(fs, remoteTmp, true, uploaded =>
                        {
                            if (totalBytes > 0)
                            {
                                int pct = (int)Math.Min(100, uploaded * 100UL / (ulong)totalBytes);
                                if (pct != lastPct)
                                {
                                    lastPct = pct;
                                    onProgress?.Invoke($"{(isUpgrade ? "更新" : "上传")} gamerXserver ({pct}%)...");
                                }
                            }
                        });
                    }
                    sftp.Disconnect();

                    // Use exact process name (-x), NEVER pkill -f with path (which kills this SSH subshell itself!)
                    ssh.RunCommand("pkill -x gamerXserver 2>/dev/null || true");
                    await Task.Delay(500, ct);
                    var mvCmd = ssh.RunCommand($"mv -f \"{remoteTmp}\" \"{remoteBin}\" && chmod +x \"{remoteBin}\"");
                    if (mvCmd.ExitStatus != 0)
                        throw new InvalidOperationException($"替换远端 gamerXserver 失败：{mvCmd.Error}");
                    onProgress?.Invoke("gamerXserver 已就位，正在启动服务...");
                }
                else
                {
                    onProgress?.Invoke("已安装最新版 gamerXserver，正在检查服务...");
                }

                // 2. Ensure gamerXserver is running on remotePort
                string alive = needUpload ? "DOWN" : ssh.RunCommand($"curl -fsS --max-time 2 http://127.0.0.1:{remotePort}/api/info >/dev/null 2>&1 && echo UP || echo DOWN").Result.Trim();
                if (!string.Equals(alive, "UP", StringComparison.Ordinal))
                {
                    string tokenEnv = string.IsNullOrWhiteSpace(profile.Token) ? "" : $"GAMERX_API_TOKEN='{profile.Token.Replace("'", "'\\''")}' ";
                    string repoEnv = string.IsNullOrWhiteSpace(profile.ModelRepoUrl) ? "" : $"GAMERX_MODEL_REPO='{profile.ModelRepoUrl.Replace("'", "'\\''")}' ";
                    string modelEnv = string.IsNullOrWhiteSpace(profile.ModelFile) ? "" : $"GAMERX_MODEL_FILE='{profile.ModelFile.Replace("'", "'\\''")}' ";
                    string projEnv = string.IsNullOrWhiteSpace(profile.ProjectorFile) ? "" : $"GAMERX_PROJECTOR_FILE='{profile.ProjectorFile.Replace("'", "'\\''")}' ";
                    string kvEnv = $"GAMERX_KV_CACHE='{(string.IsNullOrWhiteSpace(profile.KvCacheType) ? "f16" : profile.KvCacheType)}' ";
                    string ubEnv = $"GAMERX_N_UBATCH={(profile.NUbatch > 0 ? profile.NUbatch : 1024)} ";
                    string gpuEnv = $"GAMERX_GPU_LAYERS={Math.Clamp(profile.GpuLayers, 0, 999)} ";
                    string tempEnv = $"GAMERX_TEMPERATURE={profile.Temperature.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} ";
                    string topPEnv = $"GAMERX_TOP_P={(profile.TopP > 0 ? profile.TopP : 0.95f).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} ";
                    string launchCmd = $"nohup env GAMERX_PORT={remotePort} {tokenEnv}{repoEnv}{modelEnv}{projEnv}{kvEnv}{ubEnv}{gpuEnv}{tempEnv}{topPEnv}\"{remoteBin}\" > \"{remoteDir}/server.log\" 2>&1 < /dev/null &";
                    ssh.RunCommand(launchCmd);

                    // Wait up to 8 seconds for service readiness
                    bool started = false;
                    for (int i = 0; i < 16; i++)
                    {
                        await Task.Delay(500, ct);
                        string probe = ssh.RunCommand($"curl -fsS --max-time 2 http://127.0.0.1:{remotePort}/api/info >/dev/null 2>&1 && echo UP || echo DOWN").Result.Trim();
                        if (string.Equals(probe, "UP", StringComparison.Ordinal))
                        {
                            started = true;
                            break;
                        }
                    }
                    if (!started)
                    {
                        string logTail = ssh.RunCommand($"tail -n 20 \"{remoteDir}/server.log\" 2>/dev/null || true").Result.Trim();
                        throw new InvalidOperationException($"远端 gamerXserver 启动超时。日志：{logTail}");
                    }
                }

                // 3. Establish local SSH port forward -> native gamerXserver HTTP/WS protocol
                var forward = new ForwardedPortLocal("127.0.0.1", 0, "127.0.0.1", (uint)remotePort);
                ssh.AddForwardedPort(forward);
                forward.Start();

                string localUrl = $"http://127.0.0.1:{forward.BoundPort}";
                _tunnels[profile.Id] = new SshTunnelEntry { Client = ssh, Forward = forward, LocalUrl = localUrl };

                onProgress?.Invoke("正在切换到 gamerXserver 原生连接...");
                var nativeClient = new GamerXServerClient(localUrl, profile.Token);
                var info = await nativeClient.GetInfoAsync(ct);
                await SyncModelConfigIfNeededAsync(nativeClient, profile, info, onProgress, ct);
                UpdateProfileInfo(profile, info);
                return (localUrl, $"已通过 SSH 自动接入 gamerXserver v{info.ServerVersion} · {info.CoreVersion}");
            }
            catch
            {
                try { ssh.Disconnect(); ssh.Dispose(); } catch { }
                throw;
            }
        }, ct);
    }

    public string? GetResolvedUrl(ServerProfile profile)
    {
        if (profile.ConnectionType == ServerConnectionType.Ssh)
        {
            return _tunnels.TryGetValue(profile.Id, out var t) && t.Client.IsConnected && t.Forward.IsStarted
                ? t.LocalUrl
                : null;
        }
        return NormalizeUrl(profile.Url);
    }

    private static async Task SyncModelConfigIfNeededAsync(
        GamerXServerClient client,
        ServerProfile profile,
        RemoteServerInfo info,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        bool hasDesiredModel = !string.IsNullOrWhiteSpace(profile.ModelFile);
        bool hasDesiredProj = !string.IsNullOrWhiteSpace(profile.ProjectorFile);
        bool differs = false;
        if (!hasDesiredModel && !hasDesiredProj)
        {
            if (!string.IsNullOrWhiteSpace(info.ModelRepoUrl)) profile.ModelRepoUrl = info.ModelRepoUrl;
            if (!string.IsNullOrWhiteSpace(info.ModelFile)) profile.ModelFile = info.ModelFile;
            if (!string.IsNullOrWhiteSpace(info.ProjectorFile)) profile.ProjectorFile = info.ProjectorFile;
        }
        else
        {
            string normProfileRepo = NormalizeRepoUrl(profile.ModelRepoUrl);
            string normInfoRepo = NormalizeRepoUrl(info.ModelRepoUrl);
            differs =
                (!string.IsNullOrWhiteSpace(normProfileRepo) && !string.Equals(normProfileRepo, normInfoRepo, StringComparison.OrdinalIgnoreCase)) ||
                (hasDesiredModel && !string.Equals(profile.ModelFile, info.ModelFile, StringComparison.OrdinalIgnoreCase)) ||
                (hasDesiredProj && !string.Equals(profile.ProjectorFile, info.ProjectorFile, StringComparison.OrdinalIgnoreCase));

            if (differs)
            {
                onProgress?.Invoke($"正在同步服务端量化版本：{profile.ModelFile} + {profile.ProjectorFile} ...");
                await client.UpdateModelConfigAsync(normProfileRepo, profile.ModelFile, profile.ProjectorFile, restartNow: true, ct);
            }
        }

        string desiredKv = string.IsNullOrWhiteSpace(profile.KvCacheType) ? "f16" : profile.KvCacheType.Trim().ToLowerInvariant();
        int desiredCtx = Math.Clamp(profile.NCtx > 0 ? profile.NCtx : 65536, 4096, 262144);
        int desiredUbatch = profile.NUbatch > 0 ? profile.NUbatch : 1024;
        int desiredGpuLayers = Math.Clamp(profile.GpuLayers, 0, 999);
        float desiredTemp = Math.Clamp(profile.Temperature, 0f, 2f);
        float desiredTopP = Math.Clamp(profile.TopP > 0f ? profile.TopP : 0.95f, 0.05f, 1f);

        bool inferDiffers =
            !string.Equals(desiredKv, info.KvCacheType, StringComparison.OrdinalIgnoreCase) ||
            (info.NCtx > 0 && desiredCtx != info.NCtx) ||
            desiredUbatch != info.NUbatch ||
            desiredGpuLayers != info.NGpuLayers ||
            Math.Abs(desiredTemp - info.Temperature) > 0.005f ||
            Math.Abs(desiredTopP - info.TopP) > 0.005f;
        if (inferDiffers)
        {
            try
            {
                onProgress?.Invoke($"正在同步服务端推理参数 (Ctx={desiredCtx}, KV={desiredKv}, uBatch={desiredUbatch}, Temp={desiredTemp:0.00})...");
                await client.UpdateInferenceConfigAsync(
                    desiredKv, desiredUbatch, desiredTemp, desiredTopP,
                    reloadIfNeeded: !differs, ct: ct, nGpuLayers: desiredGpuLayers, nCtx: desiredCtx);
            }
            catch { /* older server without /api/config/inference */ }
        }
    }

    private static string NormalizeRepoUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim().TrimEnd('/');
        int idx = s.IndexOf("/tree/", StringComparison.OrdinalIgnoreCase);
        if (idx > 0) s = s[..idx];
        return s;
    }

    private static void UpdateProfileInfo(ServerProfile profile, RemoteServerInfo info)
    {
        profile.ServerVersion = info.ServerVersion;
        profile.CoreVersion = info.InferenceReady
            ? info.CoreVersion
            : (string.IsNullOrWhiteSpace(info.BootstrapStatus) ? info.CoreVersion : $"环境部署中: {info.BootstrapStatus}");
        profile.GpuInfo = info.GpuInfo;
        profile.SyncedGameCount = info.GameCount;
    }

    private static string NormalizeUrl(string raw)
    {
        string s = raw?.Trim().TrimEnd('/') ?? string.Empty;
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            s = "http://" + s;
        return s;
    }

    public void Dispose()
    {
        foreach (var t in _tunnels.Values) t.Dispose();
        _tunnels.Clear();
    }
}
