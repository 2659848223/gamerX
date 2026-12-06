$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $PSScriptRoot "GamerX.Server/Resources"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$outTar = Join-Path $outDir "gamerx_native_src.tar.gz"
$stage = Join-Path ([System.IO.Path]::GetTempPath()) ("gamerx_native_stage_" + [guid]::NewGuid().ToString("N"))

try {
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item -Force (Join-Path $root "native/CMakeLists.server.txt") (Join-Path $stage "CMakeLists.txt")

    $dirs = @(
        "native/include",
        "native/src/engine",
        "native/src/protocol",
        "third_party/llama.cpp/cmake",
        "third_party/llama.cpp/ggml",
        "third_party/llama.cpp/include",
        "third_party/llama.cpp/src",
        "third_party/llama.cpp/tools/mtmd",
        "third_party/llama.cpp/vendor"
    )
    foreach ($rel in $dirs) {
        $src = Join-Path $root $rel
        $dst = Join-Path $stage $rel
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
        Copy-Item -Recurse -Force $src $dst
    }

    $files = @(
        "native/src/server_capi.cpp",
        "third_party/llama.cpp/CMakeLists.txt",
        "third_party/llama.cpp/LICENSE"
    )
    foreach ($rel in $files) {
        $src = Join-Path $root $rel
        $dst = Join-Path $stage $rel
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
        Copy-Item -Force $src $dst
    }

    # Remove unneeded mtmd tests and cpp-httplib (keep mtmd/debug because mtmd.cpp includes debug/mtmd-debug.h!)
    foreach ($junk in @(
        "third_party/llama.cpp/tools/mtmd/tests",
        "third_party/llama.cpp/vendor/cpp-httplib"
    )) {
        $p = Join-Path $stage $junk
        if (Test-Path $p) { Remove-Item -Recurse -Force $p }
    }

    if (Test-Path $outTar) { Remove-Item -Force $outTar }
    Push-Location $stage
    try {
        & tar -czf $outTar .
        if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE" }
    } finally {
        Pop-Location
    }

    $fi = Get-Item $outTar
    Write-Output ("PACKED: {0} ({1:N2} MB)" -f $fi.FullName, ($fi.Length / 1MB))
} finally {
    if (Test-Path $stage) { Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue }
}
