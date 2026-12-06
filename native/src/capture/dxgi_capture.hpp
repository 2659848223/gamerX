#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace gamerx::capture {

constexpr uint32_t kModelWidth = 1280;
constexpr uint32_t kModelHeight = 720;
constexpr size_t kModelRgbBytes = kModelWidth * kModelHeight * 3;

struct CaptureFrame {
    std::vector<uint8_t> rgb720;  // 1280 * 720 * 3
    uint32_t src_width = 0;
    uint32_t src_height = 0;
    double capture_ms = 0.0;
    bool ok = false;
    std::string error;
};

struct CaptureRect {
    int32_t x = 0;
    int32_t y = 0;
    int32_t width = 0;
    int32_t height = 0;
    bool valid() const { return width >= 64 && height >= 64; }
};

class DxgiCapture {
public:
    DxgiCapture();
    ~DxgiCapture();

    DxgiCapture(const DxgiCapture&) = delete;
    DxgiCapture& operator=(const DxgiCapture&) = delete;

    bool init(std::string& error_out);
    void shutdown();

    // Capture primary display (optionally cropped to a window client rect) and downscale to 1280x720 RGB24.
    CaptureFrame capture_rgb720(uint32_t timeout_ms = 40, const CaptureRect* crop = nullptr);

private:
    struct Impl;
    Impl* impl_ = nullptr;
};

}  // namespace gamerx::capture
