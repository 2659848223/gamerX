#pragma once

#include <atomic>
#include <mutex>
#include <string>
#include <thread>

namespace gamerx::overlay {

class HudWindow {
public:
    HudWindow() = default;
    ~HudWindow();

    HudWindow(const HudWindow&) = delete;
    HudWindow& operator=(const HudWindow&) = delete;

    void set_visible(bool visible);
    bool is_visible() const { return visible_.load(std::memory_order_acquire); }

    void update_text(const std::string& headline, const std::string& detail);
    void shutdown();

private:
    void ensure_started();

    std::atomic<bool> started_{false};
    std::atomic<bool> visible_{false};
    std::mutex text_mu_;
    std::string headline_ = "IDLE | Ctrl+F12 急停";
    std::string detail_ = "等待启动控制";

    void* hwnd_ = nullptr;
    unsigned long thread_id_ = 0;
    std::thread thread_;
};

}  // namespace gamerx::overlay
