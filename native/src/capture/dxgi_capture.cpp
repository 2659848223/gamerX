#include "capture/dxgi_capture.hpp"

#include <algorithm>
#include <chrono>
#include <cstring>

#ifdef _WIN32
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <Windows.h>
#  include <d3d11.h>
#  include <dxgi1_2.h>
#  include <wrl/client.h>
#endif

namespace gamerx::capture {

#ifdef _WIN32
using Microsoft::WRL::ComPtr;

namespace {

void downscale_bgra_to_rgb720(
    const uint8_t* src,
    uint32_t src_w,
    uint32_t src_h,
    uint32_t src_pitch,
    const CaptureRect* crop,
    uint8_t* dst_rgb) {
    uint32_t rx = 0, ry = 0, rw = src_w, rh = src_h;
    if (crop && crop->valid()) {
        int32_t x0 = std::clamp<int32_t>(crop->x, 0, static_cast<int32_t>(src_w));
        int32_t y0 = std::clamp<int32_t>(crop->y, 0, static_cast<int32_t>(src_h));
        int32_t x1 = std::clamp<int32_t>(crop->x + crop->width, 0, static_cast<int32_t>(src_w));
        int32_t y1 = std::clamp<int32_t>(crop->y + crop->height, 0, static_cast<int32_t>(src_h));
        if (x1 - x0 >= 64 && y1 - y0 >= 64) {
            rx = static_cast<uint32_t>(x0);
            ry = static_cast<uint32_t>(y0);
            rw = static_cast<uint32_t>(x1 - x0);
            rh = static_cast<uint32_t>(y1 - y0);
        }
    }

    const uint32_t x_step = (rw << 16) / kModelWidth;
    const uint32_t y_step = (rh << 16) / kModelHeight;

    for (uint32_t y = 0; y < kModelHeight; ++y) {
        const uint32_t sy = ry + ((y * y_step) >> 16);
        const uint8_t* row = src + static_cast<size_t>(sy) * src_pitch + static_cast<size_t>(rx) * 4;
        uint8_t* out = dst_rgb + static_cast<size_t>(y) * kModelWidth * 3;
        uint32_t sx_fp = 0;
        for (uint32_t x = 0; x < kModelWidth; ++x) {
            const uint32_t sx = sx_fp >> 16;
            const uint8_t* px = row + static_cast<size_t>(sx) * 4;
            out[0] = px[2];  // R
            out[1] = px[1];  // G
            out[2] = px[0];  // B
            out += 3;
            sx_fp += x_step;
        }
    }
}

}  // namespace

struct DxgiCapture::Impl {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIOutputDuplication> duplication;
    ComPtr<ID3D11Texture2D> staging;
    uint32_t width = 0;
    uint32_t height = 0;
    std::vector<uint8_t> last_rgb720;
    bool dxgi_unavailable = false;
    std::chrono::steady_clock::time_point next_dxgi_retry{};

    // Persistent GDI DIBSection fallback (fast ~10 ms instead of re-allocating per frame).
    HDC gdi_mem_dc = nullptr;
    HBITMAP gdi_dib = nullptr;
    uint8_t* gdi_bits = nullptr;
    int gdi_w = 0;
    int gdi_h = 0;

    bool init_duplication(std::string& error_out) {
        shutdown_dxgi();
        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        HRESULT hr = D3D11CreateDevice(
            nullptr,
            D3D_DRIVER_TYPE_HARDWARE,
            nullptr,
            0,
            nullptr,
            0,
            D3D11_SDK_VERSION,
            &device,
            &fl,
            &context);
        if (FAILED(hr)) {
            error_out = "D3D11CreateDevice failed";
            return false;
        }

        ComPtr<IDXGIDevice> dxgi_device;
        if (FAILED(device.As(&dxgi_device))) {
            error_out = "QueryInterface IDXGIDevice failed";
            return false;
        }
        ComPtr<IDXGIAdapter> adapter;
        if (FAILED(dxgi_device->GetAdapter(&adapter))) {
            error_out = "IDXGIDevice::GetAdapter failed";
            return false;
        }
        ComPtr<IDXGIOutput> output;
        if (FAILED(adapter->EnumOutputs(0, &output))) {
            error_out = "No primary DXGI output found";
            return false;
        }
        ComPtr<IDXGIOutput1> output1;
        if (FAILED(output.As(&output1))) {
            error_out = "QueryInterface IDXGIOutput1 failed";
            return false;
        }
        hr = output1->DuplicateOutput(device.Get(), &duplication);
        if (FAILED(hr)) {
            error_out = "IDXGIOutput1::DuplicateOutput failed";
            return false;
        }

        DXGI_OUTDUPL_DESC desc{};
        duplication->GetDesc(&desc);
        width = desc.ModeDesc.Width;
        height = desc.ModeDesc.Height;

        D3D11_TEXTURE2D_DESC td{};
        td.Width = width;
        td.Height = height;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_STAGING;
        td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(device->CreateTexture2D(&td, nullptr, &staging))) {
            error_out = "CreateTexture2D staging failed";
            return false;
        }
        dxgi_unavailable = false;
        return true;
    }

    bool fallback_gdi(CaptureFrame& out, const CaptureRect* crop) {
        const int w = GetSystemMetrics(SM_CXSCREEN);
        const int h = GetSystemMetrics(SM_CYSCREEN);
        if (w <= 0 || h <= 0) {
            return false;
        }
        HDC screen_dc = GetDC(nullptr);
        if (!gdi_mem_dc || gdi_w != w || gdi_h != h) {
            shutdown_gdi();
            gdi_mem_dc = CreateCompatibleDC(screen_dc);
            BITMAPINFO bmi{};
            bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = w;
            bmi.bmiHeader.biHeight = -h;  // top-down
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = BI_RGB;
            void* bits = nullptr;
            gdi_dib = CreateDIBSection(gdi_mem_dc, &bmi, DIB_RGB_COLORS, &bits, nullptr, 0);
            gdi_bits = static_cast<uint8_t*>(bits);
            SelectObject(gdi_mem_dc, gdi_dib);
            gdi_w = w;
            gdi_h = h;
        }
        BitBlt(gdi_mem_dc, 0, 0, w, h, screen_dc, 0, 0, SRCCOPY);
        ReleaseDC(nullptr, screen_dc);

        out.rgb720.resize(kModelRgbBytes);
        downscale_bgra_to_rgb720(gdi_bits, static_cast<uint32_t>(w), static_cast<uint32_t>(h),
                                 static_cast<uint32_t>(w) * 4, crop, out.rgb720.data());
        last_rgb720 = out.rgb720;
        out.src_width = static_cast<uint32_t>(w);
        out.src_height = static_cast<uint32_t>(h);
        out.ok = true;
        return true;
    }

    void shutdown_dxgi() {
        staging.Reset();
        duplication.Reset();
        context.Reset();
        device.Reset();
        width = 0;
        height = 0;
    }

    void shutdown_gdi() {
        if (gdi_dib) {
            DeleteObject(gdi_dib);
            gdi_dib = nullptr;
        }
        if (gdi_mem_dc) {
            DeleteDC(gdi_mem_dc);
            gdi_mem_dc = nullptr;
        }
        gdi_bits = nullptr;
        gdi_w = 0;
        gdi_h = 0;
    }

    void shutdown() {
        shutdown_dxgi();
        shutdown_gdi();
        dxgi_unavailable = false;
    }
};

DxgiCapture::DxgiCapture() : impl_(new Impl()) {}
DxgiCapture::~DxgiCapture() {
    delete impl_;
}

bool DxgiCapture::init(std::string& error_out) {
    return impl_->init_duplication(error_out);
}

void DxgiCapture::shutdown() {
    impl_->shutdown();
}

CaptureFrame DxgiCapture::capture_rgb720(uint32_t timeout_ms, const CaptureRect* crop) {
    CaptureFrame out;
    const auto t0 = std::chrono::steady_clock::now();

    if (!impl_->duplication) {
        const bool can_try = !impl_->dxgi_unavailable || (t0 >= impl_->next_dxgi_retry);
        std::string err;
        if (!can_try || !impl_->init_duplication(err)) {
            if (can_try) {
                impl_->dxgi_unavailable = true;
                impl_->next_dxgi_retry = t0 + std::chrono::seconds(5);
            }
            if (impl_->fallback_gdi(out, crop)) {
                out.capture_ms = std::chrono::duration<double, std::milli>(
                                     std::chrono::steady_clock::now() - t0)
                                     .count();
                return out;
            }
            out.error = err;
            return out;
        }
    }

    DXGI_OUTDUPL_FRAME_INFO info{};
    ComPtr<IDXGIResource> resource;
    HRESULT hr = DXGI_ERROR_WAIT_TIMEOUT;
    // Skip uncommitted initial DXGI frames (LastPresentTime == 0 && AccumulatedFrames == 0)
    // which are blank black surfaces immediately after DuplicateOutput().
    for (int attempt = 0; attempt < 5; ++attempt) {
        resource.Reset();
        info = {};
        hr = impl_->duplication->AcquireNextFrame(attempt == 0 ? timeout_ms : 40, &info, &resource);
        if (SUCCEEDED(hr) && info.LastPresentTime.QuadPart == 0 && info.AccumulatedFrames == 0) {
            impl_->duplication->ReleaseFrame();
            hr = DXGI_ERROR_WAIT_TIMEOUT;
            continue;
        }
        break;
    }

    if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
        if (!impl_->last_rgb720.empty()) {
            out.rgb720 = impl_->last_rgb720;
            out.src_width = impl_->width;
            out.src_height = impl_->height;
            out.ok = true;
        } else {
            impl_->fallback_gdi(out, crop);
        }
        out.capture_ms = std::chrono::duration<double, std::milli>(
                             std::chrono::steady_clock::now() - t0)
                             .count();
        return out;
    }

    if (hr == DXGI_ERROR_ACCESS_LOST) {
        std::string reinit_err;
        impl_->init_duplication(reinit_err);
        impl_->fallback_gdi(out, crop);
        out.capture_ms = std::chrono::duration<double, std::milli>(
                             std::chrono::steady_clock::now() - t0)
                             .count();
        return out;
    }

    if (FAILED(hr)) {
        impl_->fallback_gdi(out, crop);
        out.capture_ms = std::chrono::duration<double, std::milli>(
                             std::chrono::steady_clock::now() - t0)
                             .count();
        return out;
    }

    ComPtr<ID3D11Texture2D> frame_tex;
    hr = resource.As(&frame_tex);
    if (SUCCEEDED(hr)) {
        impl_->context->CopyResource(impl_->staging.Get(), frame_tex.Get());
        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (SUCCEEDED(impl_->context->Map(impl_->staging.Get(), 0, D3D11_MAP_READ, 0, &mapped))) {
            out.rgb720.resize(kModelRgbBytes);
            downscale_bgra_to_rgb720(
                static_cast<const uint8_t*>(mapped.pData),
                impl_->width,
                impl_->height,
                mapped.RowPitch,
                crop,
                out.rgb720.data());
            impl_->context->Unmap(impl_->staging.Get(), 0);
            impl_->last_rgb720 = out.rgb720;
            out.src_width = impl_->width;
            out.src_height = impl_->height;
            out.ok = true;
        }
    }
    impl_->duplication->ReleaseFrame();

    out.capture_ms = std::chrono::duration<double, std::milli>(
                         std::chrono::steady_clock::now() - t0)
                         .count();
    return out;
}
#else
struct DxgiCapture::Impl {};
DxgiCapture::DxgiCapture() : impl_(new Impl()) {}
DxgiCapture::~DxgiCapture() { delete impl_; }
bool DxgiCapture::init(std::string& error_out) { error_out = "Windows only"; return false; }
void DxgiCapture::shutdown() {}
CaptureFrame DxgiCapture::capture_rgb720(uint32_t, const CaptureRect*) { return {}; }
#endif

}  // namespace gamerx::capture
