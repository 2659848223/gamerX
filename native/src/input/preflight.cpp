#include "input/preflight.hpp"

#include <cstring>
#include <string>

#ifdef _WIN32
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <Windows.h>
#  include <dxgi1_2.h>
#  include <wrl/client.h>
#endif

#include "ggml-backend.h"

namespace gamerx::input {

namespace {

std::string wide_to_utf8(const wchar_t* wstr) {
    if (!wstr || !*wstr) {
        return {};
    }
    int len = WideCharToMultiByte(CP_UTF8, 0, wstr, -1, nullptr, 0, nullptr, nullptr);
    if (len <= 1) {
        return {};
    }
    std::string out(static_cast<size_t>(len - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wstr, -1, out.data(), len, nullptr, nullptr);
    return out;
}

}  // namespace

void run_preflight_check(gx_preflight_report& out_report) {
    std::memset(&out_report, 0, sizeof(out_report));

#ifdef _WIN32
    // Query physical primary display resolution via EnumDisplaySettingsW.
    DEVMODEW dm{};
    dm.dmSize = sizeof(dm);
    if (EnumDisplaySettingsW(nullptr, ENUM_CURRENT_SETTINGS, &dm)) {
        out_report.screen_width = static_cast<int32_t>(dm.dmPelsWidth);
        out_report.screen_height = static_cast<int32_t>(dm.dmPelsHeight);
    } else {
        out_report.screen_width = GetSystemMetrics(SM_CXSCREEN);
        out_report.screen_height = GetSystemMetrics(SM_CYSCREEN);
    }
    out_report.resolution_ok =
        (out_report.screen_width == 1920 && out_report.screen_height == 1080) ? 1 : 0;

    // Query system DPI (96 DPI == 100% scaling).
    HDC hdc = GetDC(nullptr);
    if (hdc) {
        out_report.dpi_x = GetDeviceCaps(hdc, LOGPIXELSX);
        out_report.dpi_y = GetDeviceCaps(hdc, LOGPIXELSY);
        ReleaseDC(nullptr, hdc);
    }
    out_report.dpi_ok = (out_report.dpi_x == 96 && out_report.dpi_y == 96) ? 1 : 0;

    // Query "Enhance pointer precision" (mouse[2] == 0 means disabled).
    int mouse_params[3] = {0, 0, 1};
    if (SystemParametersInfoW(SPI_GETMOUSE, 0, mouse_params, 0)) {
        out_report.pointer_accel_disabled = (mouse_params[2] == 0) ? 1 : 0;
    }

    // Check DXGI & enumerate primary discrete GPU.
    Microsoft::WRL::ComPtr<IDXGIFactory1> factory;
    if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) {
        out_report.dxgi_ok = 1;
        Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
        SIZE_T best_vram = 0;
        std::string best_name;
        for (UINT idx = 0; factory->EnumAdapters1(idx, &adapter) != DXGI_ERROR_NOT_FOUND; ++idx) {
            DXGI_ADAPTER_DESC1 desc{};
            if (SUCCEEDED(adapter->GetDesc1(&desc))) {
                if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) == 0 &&
                    desc.DedicatedVideoMemory >= best_vram) {
                    best_vram = desc.DedicatedVideoMemory;
                    best_name = wide_to_utf8(desc.Description);
                    if (desc.VendorId == 0x10DE) {
                        out_report.cuda_ok = 1;
                    }
                }
            }
            adapter.Reset();
        }
        out_report.vram_total_mb = static_cast<uint64_t>(best_vram / (1024ULL * 1024ULL));
        std::strncpy(out_report.gpu_name, best_name.c_str(), sizeof(out_report.gpu_name) - 1);
    }
#endif
}

}  // namespace gamerx::input
