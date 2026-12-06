@echo off
setlocal
set VSLANG=1033

set "VCVARS=C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvars64.bat"
if not exist "%VCVARS%" (
    echo [ERROR] vcvars64.bat not found at %VCVARS%
    exit /b 1
)
call "%VCVARS%" || exit /b 1

set "CUDA_PATH=C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v12.8"
set "PATH=%CUDA_PATH%\bin;%PATH%"

cmake -S "%~dp0." -B "%~dp0build" -G Ninja ^
    -DCMAKE_BUILD_TYPE=Release ^
    -DCMAKE_C_COMPILER=cl.exe ^
    -DCMAKE_CXX_COMPILER=cl.exe ^
    -DCUDAToolkit_ROOT="C:/Program Files/NVIDIA GPU Computing Toolkit/CUDA/v12.8" ^
    -DCMAKE_CUDA_COMPILER="C:/Program Files/NVIDIA GPU Computing Toolkit/CUDA/v12.8/bin/nvcc.exe" ^
    -DCMAKE_CUDA_ARCHITECTURES=75 || exit /b 1

rem Always recompile gamerx_core/protocol objs (2s) so header changes never suffer from localized MSVC /showIncludes mismatch in Ninja.
if exist "%~dp0build\CMakeFiles\gamerx_core.dir" del /s /q "%~dp0build\CMakeFiles\gamerx_core.dir\*.obj" >nul 2>&1
if exist "%~dp0build\CMakeFiles\gamerx_protocol.dir" del /s /q "%~dp0build\CMakeFiles\gamerx_protocol.dir\*.obj" >nul 2>&1

cmake --build "%~dp0build" --target gamerx_core gamerx_protocol_tests || exit /b 1
echo [OK] Build succeeded.
