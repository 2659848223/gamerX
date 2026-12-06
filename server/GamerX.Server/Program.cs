using GamerX.Server.Models;
using GamerX.Server.Services;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var storage = new ServerStorageService();
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = null; // Support arbitrarily large streaming game installer uploads
    k.ListenAnyIP(storage.Config.Port);
});

builder.Services.AddSingleton(storage);
builder.Services.AddSingleton<NativeLumineEngine>();
builder.Services.AddSingleton<LumineInferenceClient>();
builder.Services.AddSingleton<LinuxDisplayAndInput>();
builder.Services.AddSingleton<LinuxEnvProvisioner>();
builder.Services.AddSingleton<HostedSessionManager>();

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

// Automatically provision CUDA inference + Gamescope/PipeWire/uinput on Linux startup
app.Services.GetRequiredService<LinuxEnvProvisioner>().TriggerIfNeeded();

// Optional Bearer / X-Api-Token auth middleware
app.Use(async (ctx, next) =>
{
    string expected = storage.Config.ApiToken;
    if (!string.IsNullOrWhiteSpace(expected))
    {
        string? auth = ctx.Request.Headers.Authorization.FirstOrDefault();
        string? qTok = ctx.Request.Query["token"].FirstOrDefault();
        bool ok = string.Equals(auth, $"Bearer {expected}", StringComparison.Ordinal) ||
                  string.Equals(qTok, expected, StringComparison.Ordinal);
        if (!ok)
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "Unauthorized" });
            return;
        }
    }
    await next();
});

// 1. Server & Core Info
app.MapGet("/api/info", async (
    ServerStorageService store,
    LumineInferenceClient infer,
    LinuxDisplayAndInput io,
    LinuxEnvProvisioner provisioner,
    CancellationToken ct) =>
{
    var (ready, coreName, coreVersion) = await infer.ProbeCoreAsync(ct);
    return Results.Ok(new ServerInfoResponse
    {
        ServerVersion = "1.0.0",
        Platform = OperatingSystem.IsLinux() ? "linux-x64" : "dev-host",
        Hostname = Environment.MachineName,
        GpuInfo = infer.ProbeGpuInfo(),
        CoreName = coreName,
        CoreVersion = coreVersion,
        InferenceReady = ready,
        InferenceEndpoint = store.Config.LumineModelUrl,
        CaptureBackend = io.CaptureBackend,
        InputBackend = io.InputBackend,
        BootstrapStatus = provisioner.Status,
        BootstrapStep = provisioner.CurrentStep,
        ModelRepoUrl = store.Config.ModelRepoUrl,
        ModelFile = store.Config.DefaultModelFile,
        ProjectorFile = store.Config.DefaultProjectorFile,
        GameCount = store.ListGames().Count,
        SupportsHosted = provisioner.HostedStackAvailable,
        SupportsSplit = true,
        KvCacheType = store.Config.KvCacheType,
        NCtx = store.Config.NCtx,
        NUbatch = store.Config.NUbatch,
        NGpuLayers = store.Config.NGpuLayers,
        Temperature = store.Config.Temperature,
        TopP = store.Config.TopP
    });
});

app.MapGet("/api/config/inference", (ServerStorageService store) => Results.Ok(new
{
    kvCacheType = store.Config.KvCacheType,
    nCtx = store.Config.NCtx,
    nUbatch = store.Config.NUbatch,
    nGpuLayers = store.Config.NGpuLayers,
    temperature = store.Config.Temperature,
    topP = store.Config.TopP
}));

app.MapPost("/api/config/inference", (
    UpdateInferenceConfigPayload payload,
    ServerStorageService store,
    NativeLumineEngine native,
    LinuxEnvProvisioner provisioner) =>
{
    bool needsReload = store.UpdateInferenceConfig(payload.KvCacheType, payload.NUbatch, payload.Temperature, payload.TopP, payload.NGpuLayers, payload.NCtx);
    if (native.IsModelLoaded && !needsReload)
    {
        native.SetSampling(store.Config.Temperature, store.Config.TopP);
    }
    else if (needsReload && payload.ReloadIfNeeded && OperatingSystem.IsLinux())
    {
        _ = provisioner.TriggerAsync(forceRestartInference: true);
    }
    return Results.Ok(new
    {
        ok = true,
        reloading = needsReload && payload.ReloadIfNeeded && OperatingSystem.IsLinux(),
        kvCacheType = store.Config.KvCacheType,
        nCtx = store.Config.NCtx,
        nUbatch = store.Config.NUbatch,
        nGpuLayers = store.Config.NGpuLayers,
        temperature = store.Config.Temperature,
        topP = store.Config.TopP
    });
});

app.MapGet("/api/config/model", (ServerStorageService store) => Results.Ok(new
{
    modelRepoUrl = store.Config.ModelRepoUrl,
    modelFile = store.Config.DefaultModelFile,
    projectorFile = store.Config.DefaultProjectorFile
}));

app.MapGet("/api/models", (ServerStorageService store, NativeLumineEngine native) =>
{
    var models = new List<object>();
    var projectors = new List<object>();
    if (Directory.Exists(store.Config.ModelsDir))
    {
        foreach (var path in Directory.GetFiles(store.Config.ModelsDir, "*.gguf", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            string name = Path.GetFileName(path);
            long size = new FileInfo(path).Length;
            bool isProj = name.Contains("mmproj", StringComparison.OrdinalIgnoreCase);
            bool active = isProj
                ? string.Equals(name, store.Config.DefaultProjectorFile, StringComparison.OrdinalIgnoreCase)
                : string.Equals(name, store.Config.DefaultModelFile, StringComparison.OrdinalIgnoreCase);
            bool loaded = isProj
                ? string.Equals(name, native.LoadedProjectorFile, StringComparison.OrdinalIgnoreCase)
                : string.Equals(name, native.LoadedModelFile, StringComparison.OrdinalIgnoreCase);
            var item = new { fileName = name, sizeBytes = size, active, loaded };
            if (isProj) projectors.Add(item);
            else models.Add(item);
        }
    }
    return Results.Ok(new
    {
        models,
        projectors,
        activeModelFile = store.Config.DefaultModelFile,
        activeProjectorFile = store.Config.DefaultProjectorFile,
        loadedModelFile = native.LoadedModelFile,
        loadedProjectorFile = native.LoadedProjectorFile
    });
});

app.MapDelete("/api/models/{fileName}", (string fileName, ServerStorageService store, NativeLumineEngine native) =>
{
    string safe = Path.GetFileName(fileName ?? string.Empty);
    if (string.IsNullOrWhiteSpace(safe) || !safe.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Invalid model filename" });

    string full = Path.Combine(store.Config.ModelsDir, safe);
    if (!File.Exists(full))
        return Results.NotFound(new { error = "Model file not found" });

    if (string.Equals(safe, native.LoadedModelFile, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(safe, native.LoadedProjectorFile, StringComparison.OrdinalIgnoreCase))
    {
        native.UnloadModel();
    }
    File.Delete(full);
    return Results.Ok(new { deleted = true, fileName = safe });
});

app.MapPost("/api/config/model", (
    UpdateModelConfigPayload payload,
    ServerStorageService store,
    LinuxEnvProvisioner provisioner) =>
{
    store.UpdateModelConfig(payload.ModelRepoUrl, payload.ModelFile, payload.ProjectorFile);
    if (payload.RestartNow && OperatingSystem.IsLinux())
    {
        _ = provisioner.TriggerAsync(forceRestartInference: true);
    }
    return Results.Ok(new
    {
        ok = true,
        modelRepoUrl = store.Config.ModelRepoUrl,
        modelFile = store.Config.DefaultModelFile,
        projectorFile = store.Config.DefaultProjectorFile,
        bootstrapStatus = provisioner.Status
    });
});

app.MapGet("/api/bootstrap", (LinuxEnvProvisioner provisioner) =>
    Results.Ok(new
    {
        status = provisioner.Status,
        step = provisioner.CurrentStep,
        hostedAvailable = provisioner.HostedStackAvailable,
        log = provisioner.GetLogSnapshot()
    }));

app.MapPost("/api/bootstrap", (LinuxEnvProvisioner provisioner) =>
{
    _ = provisioner.TriggerAsync();
    return Results.Ok(new { status = provisioner.Status });
});

// 2. Game List & CRUD + Streaming Installer Upload
app.MapGet("/api/games", (ServerStorageService store) => Results.Ok(store.ListGames()));

app.MapPost("/api/games", (CreateGamePayload payload, ServerStorageService store) =>
{
    var rec = store.SaveGame(payload);
    return Results.Ok(rec);
});

app.MapPost("/api/games/{id}/installer", async (
    string id,
    HttpRequest req,
    ServerStorageService store,
    CancellationToken ct) =>
{
    var bodyLimit = req.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (bodyLimit != null) bodyLimit.MaxRequestBodySize = null;

    string fileName = req.Query["filename"].FirstOrDefault()
        ?? req.Headers["X-File-Name"].FirstOrDefault()
        ?? "installer.bin";
    string savedPath = await store.SaveInstallerStreamAsync(id, fileName, req.Body, ct);
    return Results.Ok(new { id, fileName = Path.GetFileName(savedPath), savedPath });
});

app.MapDelete("/api/games/{id}", (string id, ServerStorageService store) =>
{
    bool deleted = store.DeleteGame(id);
    return deleted ? Results.Ok(new { deleted = true, id }) : Results.NotFound(new { error = "Game not found" });
});

// 3. Split Mode Inference Endpoints (game runs on local Windows, inference runs on this Linux server)
app.MapPost("/api/infer/session", (
    InferSessionRequest req,
    LumineInferenceClient infer) =>
{
    bool ok = infer.SetSession(req.SystemPrompt, req.ReasoningMode);
    return Results.Ok(new { ok });
});

app.MapPost("/api/infer/step-bin", async (
    HttpRequest httpReq,
    LumineInferenceClient infer,
    CancellationToken ct) =>
{
    using var ms = new MemoryStream();
    await httpReq.Body.CopyToAsync(ms, ct);
    byte[] jpegBytes = ms.ToArray();
    if (jpegBytes.Length == 0)
        return Results.BadRequest(new { ok = false, error = "Empty image body" });

    string? director = null;
    if (httpReq.Headers.TryGetValue("X-Director-B64", out var dirB64) && !string.IsNullOrWhiteSpace(dirB64))
    {
        try { director = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(dirB64.ToString())); } catch { }
    }
    int maxTokens = 512;
    if (httpReq.Headers.TryGetValue("X-Max-Tokens", out var mt) && int.TryParse(mt.ToString(), out int parsedMax))
        maxTokens = parsedMax;

    bool? reasoningMode = null;
    if (httpReq.Headers.TryGetValue("X-Reasoning-Mode", out var rm))
    {
        string s = rm.ToString().Trim();
        if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) reasoningMode = false;
        else if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) reasoningMode = true;
    }

    var res = await infer.InferBinaryStepAsync(jpegBytes, director, maxTokens, reasoningMode, ct);
    return Results.Ok(res);
});

app.MapPost("/api/infer/step", async (
    InferStepRequest req,
    LumineInferenceClient infer,
    CancellationToken ct) =>
{
    var res = await infer.InferStepAsync(req, ct);
    return Results.Ok(res);
});

app.MapPost("/api/infer/reset", async (LumineInferenceClient infer, CancellationToken ct) =>
{
    await infer.ResetSessionAsync(ct);
    return Results.Ok(new { reset = true });
});

// 4. Hosted Mode WebSocket (live screen + direct GUI mouse/keyboard + AI control)
app.Map("/ws/games/{id}", async (
    string id,
    HttpContext ctx,
    HostedSessionManager sessions,
    CancellationToken ct) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = 400;
        return;
    }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await sessions.HandleWebSocketAsync(id, ws, ct);
});

Console.WriteLine($"[gamerXserver] Listening on http://{storage.Config.BindHost}:{storage.Config.Port} (data: {storage.DataDir})");
app.Run();
