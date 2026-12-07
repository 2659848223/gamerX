#pragma once

#include <atomic>
#include <condition_variable>
#include <mutex>
#include <string>
#include <thread>

#include "capture/dxgi_capture.hpp"
#include "engine/lumine_engine.hpp"
#include "gamerx_capi.h"
#include "input/hotkey_hook.hpp"
#include "input/send_input.hpp"
#include "overlay/hud_window.hpp"
#include "protocol/action_parser.hpp"

namespace gamerx::control {

class ControlLoop {
public:
    explicit ControlLoop(engine::LumineEngine& engine);
    ~ControlLoop();

    ControlLoop(const ControlLoop&) = delete;
    ControlLoop& operator=(const ControlLoop&) = delete;

    bool start(const std::string& system_prompt, std::string& error_out);
    void pause();
    bool resume(std::string& error_out);
    void stop();
    void emergency_stop();
    bool advance_prompt(const std::string& new_prompt, std::string& error_out);

    void set_hud_visible(bool visible);
    bool is_hud_visible() const { return hud_.is_visible(); }
    void set_keymap_overrides(const std::unordered_map<uint16_t, uint16_t>& overrides);
    void set_target_process(const std::string& process_name);
    void set_reasoning_mode(bool reasoning_mode);

    gx_control_state state() const;
    gx_telemetry telemetry() const;
    uint64_t executed_chunks() const { return executed_chunks_.load(std::memory_order_acquire); }
    std::string last_thought() const;
    std::string last_error() const;

    // Standalone diagnostic capture (1280x720 RGB) to measure real DXGI latency.
    capture::CaptureFrame capture_test_frame();

    // Copy latest captured frame downscaled to out_width x out_height BGRA32 for WPF preview.
    bool copy_preview_bgra(uint8_t* out_bgra, uint32_t out_width, uint32_t out_height, uint64_t& out_seq) const;

private:
    void start_workers();
    void stop_workers();
    void observe_loop(uint64_t generation);
    void playback_loop(uint64_t generation);
    void refresh_hud();

    engine::LumineEngine& engine_;
    capture::DxgiCapture capture_;
    input::SendInputDriver input_;
    input::EmergencyHotkeyHook hotkey_;
    overlay::HudWindow hud_;

    mutable std::mutex mu_;
    std::string system_prompt_;
    std::string target_process_;
    std::string last_thought_;
    std::string last_error_;

    std::atomic<int32_t> state_{GX_STATE_IDLE};
    std::atomic<uint64_t> generation_{0};
    std::atomic<double> last_capture_ms_{0.0};
    std::atomic<bool> target_focused_{true};
    std::atomic<bool> reasoning_mode_{true};
    std::atomic<uint64_t> executed_chunks_{0};
    std::atomic<void*> target_hwnd_{nullptr};

    // Shared latest chunk between 5 Hz observer and 30 Hz playback thread.
    mutable std::mutex chunk_mu_;
    std::condition_variable chunk_cv_;
    protocol::ActionChunk active_chunk_;
    uint64_t active_chunk_seq_ = 0;
    protocol::ActionSlice last_played_slice_;

    // Shared latest RGB720 frame for WPF live preview.
    mutable std::mutex preview_mu_;
    std::vector<uint8_t> latest_rgb720_;
    uint64_t preview_seq_ = 0;

    std::thread observe_thread_;
    std::thread playback_thread_;
};

}  // namespace gamerx::control
