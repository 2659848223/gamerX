#include "control/control_loop.hpp"

#include <chrono>
#include <exception>
#include <iomanip>
#include <sstream>

#ifdef _WIN32
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <Windows.h>
#  include <TlHelp32.h>
#  include <timeapi.h>
#endif

namespace gamerx::control {
namespace {

#ifdef _WIN32
std::string to_lower_ascii(std::string s) {
    for (char& c : s) {
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    }
    return s;
}

HWND find_main_window_for_process(const std::string& process_name) {
    if (process_name.empty()) return nullptr;
    const std::string target = to_lower_ascii(process_name);
    std::string stem = target;
    if (stem.size() > 4 && stem.substr(stem.size() - 4) == ".exe") {
        stem.resize(stem.size() - 4);
    }

    struct ProcEntry { DWORD pid; DWORD ppid; std::string exe; };
    std::vector<ProcEntry> all_procs;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap != INVALID_HANDLE_VALUE) {
        PROCESSENTRY32 pe{};
        pe.dwSize = sizeof(pe);
        if (Process32First(snap, &pe)) {
            do {
                all_procs.push_back({pe.th32ProcessID, pe.th32ParentProcessID, to_lower_ascii(pe.szExeFile)});
            } while (Process32Next(snap, &pe));
        }
        CloseHandle(snap);
    }

    std::vector<DWORD> pids;
    auto has_pid = [&](DWORD p) {
        for (DWORD x : pids) if (x == p) return true;
        return false;
    };
    for (const auto& e : all_procs) {
        if (e.exe == target ||
            e.exe.rfind(stem + "-", 0) == 0 ||
            e.exe.rfind(stem + "_", 0) == 0) {
            pids.push_back(e.pid);
        }
    }
    // Expand to child processes (e.g. Unreal launcher -> *-Win64-Shipping.exe)
    bool added = true;
    while (added) {
        added = false;
        for (const auto& e : all_procs) {
            if (has_pid(e.ppid) && !has_pid(e.pid)) {
                pids.push_back(e.pid);
                added = true;
            }
        }
    }
    if (pids.empty()) return nullptr;

    struct SearchCtx {
        const std::vector<DWORD>* pids;
        HWND best = nullptr;
        int64_t best_area = 0;
    } ctx{&pids, nullptr, 0};

    EnumWindows([](HWND hwnd, LPARAM lp) -> BOOL {
        auto* sc = reinterpret_cast<SearchCtx*>(lp);
        if (!IsWindowVisible(hwnd)) return TRUE;
        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        bool match = false;
        for (DWORD p : *sc->pids) {
            if (p == pid) { match = true; break; }
        }
        if (!match) return TRUE;
        int64_t area = 0;
        RECT rc{};
        if (!IsIconic(hwnd) && GetClientRect(hwnd, &rc)) {
            area = static_cast<int64_t>(rc.right - rc.left) * static_cast<int64_t>(rc.bottom - rc.top);
        } else {
            WINDOWPLACEMENT wp{};
            wp.length = sizeof(wp);
            if (GetWindowPlacement(hwnd, &wp)) {
                const auto& nr = wp.rcNormalPosition;
                area = static_cast<int64_t>(nr.right - nr.left) * static_cast<int64_t>(nr.bottom - nr.top);
            }
        }
        if (area > sc->best_area) {
            sc->best_area = area;
            sc->best = hwnd;
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&ctx));

    return ctx.best;
}

void focus_window(HWND hwnd) {
    if (!hwnd || !IsWindow(hwnd)) return;
    if (IsIconic(hwnd)) {
        ShowWindow(hwnd, SW_RESTORE);
    }
    SetForegroundWindow(hwnd);
}

bool get_client_capture_rect(HWND hwnd, capture::CaptureRect& out) {
    if (!hwnd || !IsWindow(hwnd) || IsIconic(hwnd)) return false;
    RECT rc{};
    if (!GetClientRect(hwnd, &rc)) return false;
    POINT tl{rc.left, rc.top};
    POINT br{rc.right, rc.bottom};
    if (!ClientToScreen(hwnd, &tl) || !ClientToScreen(hwnd, &br)) return false;
    out.x = tl.x;
    out.y = tl.y;
    out.width = br.x - tl.x;
    out.height = br.y - tl.y;
    return out.valid();
}

bool is_frame_all_black(const std::vector<uint8_t>& rgb) {
    if (rgb.size() < 300) return true;
    const size_t step = std::max<size_t>(3, (rgb.size() / 2000) / 3 * 3);
    for (size_t i = 0; i + 2 < rgb.size(); i += step) {
        if (rgb[i] > 4 || rgb[i + 1] > 4 || rgb[i + 2] > 4) return false;
    }
    return true;
}
#endif

}  // namespace

ControlLoop::ControlLoop(engine::LumineEngine& engine) : engine_(engine) {}

ControlLoop::~ControlLoop() {
    stop();
    hud_.shutdown();
}

bool ControlLoop::start(const std::string& system_prompt, std::string& error_out) {
    if (system_prompt.empty()) {
        error_out = "System prompt must not be empty";
        return false;
    }
    if (!engine_.is_model_loaded()) {
        error_out = "Load a GGUF model and mmproj before starting control";
        return false;
    }
    stop_workers();
    engine_.reset_session();
    {
        std::lock_guard<std::mutex> lock(mu_);
        system_prompt_ = system_prompt;
        last_thought_.clear();
        last_error_.clear();
    }
    hotkey_.start([this] { this->emergency_stop(); });
#ifdef _WIN32
    {
        std::string proc;
        {
            std::lock_guard<std::mutex> lock(mu_);
            proc = target_process_;
        }
        if (!proc.empty()) {
            HWND hwnd = find_main_window_for_process(proc);
            if (!hwnd) {
                hotkey_.stop();
                error_out = "Target game window not found (" + proc + "). Please launch the game first.";
                return false;
            }
            target_hwnd_.store(hwnd, std::memory_order_release);
            focus_window(hwnd);
            // Wait up to 600ms for foreground transition + 150ms for DWM/game frame presentation
            for (int w = 0; w < 30; ++w) {
                if (GetForegroundWindow() == hwnd) break;
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(150));
            target_focused_.store(GetForegroundWindow() == hwnd, std::memory_order_release);
        } else {
            target_hwnd_.store(nullptr, std::memory_order_release);
            target_focused_.store(true, std::memory_order_release);
        }
    }
#endif
    executed_chunks_.store(0, std::memory_order_release);
    state_.store(GX_STATE_RUNNING, std::memory_order_release);
    start_workers();
    refresh_hud();
    return true;
}

void ControlLoop::pause() {
    if (state_.load(std::memory_order_acquire) != GX_STATE_RUNNING) {
        return;
    }
    state_.store(GX_STATE_PAUSED, std::memory_order_release);
    generation_.fetch_add(1, std::memory_order_acq_rel);
    chunk_cv_.notify_all();
    engine_.emergency_stop();
    input_.release_all_keys();
    stop_workers();
    refresh_hud();
}

bool ControlLoop::resume(std::string& error_out) {
    if (state_.load(std::memory_order_acquire) != GX_STATE_PAUSED) {
        error_out = "Control loop is not paused";
        return false;
    }
    executed_chunks_.store(0, std::memory_order_release);
    state_.store(GX_STATE_RUNNING, std::memory_order_release);
    start_workers();
    refresh_hud();
    return true;
}

void ControlLoop::stop() {
    state_.store(GX_STATE_IDLE, std::memory_order_release);
    generation_.fetch_add(1, std::memory_order_acq_rel);
    chunk_cv_.notify_all();
    engine_.emergency_stop();
    input_.release_all_keys();
    hotkey_.stop();
    stop_workers();
    capture_.shutdown();
    engine_.reset_session();
    {
        std::lock_guard<std::mutex> lock(mu_);
        last_thought_.clear();
        last_error_.clear();
    }
    {
        std::lock_guard<std::mutex> lock(chunk_mu_);
        active_chunk_ = protocol::ActionChunk{};
        active_chunk_seq_ = 0;
        last_played_slice_ = protocol::ActionSlice{};
    }
    {
        std::lock_guard<std::mutex> lock(preview_mu_);
        latest_rgb720_.clear();
        preview_seq_ = 0;
    }
    last_capture_ms_.store(0.0, std::memory_order_release);
    executed_chunks_.store(0, std::memory_order_release);
    refresh_hud();
}

void ControlLoop::emergency_stop() {
    // Immediate fail-safe: latch state, abort llama_decode, release all keys (< 5 ms).
    state_.store(GX_STATE_EMERGENCY_STOP, std::memory_order_release);
    generation_.fetch_add(1, std::memory_order_acq_rel);
    chunk_cv_.notify_all();
    engine_.emergency_stop();
    input_.release_all_keys();
    refresh_hud();
}

bool ControlLoop::advance_prompt(const std::string& new_prompt, std::string& error_out) {
    const bool was_running = (state_.load(std::memory_order_acquire) == GX_STATE_RUNNING);
    if (was_running) {
        pause();
    }
    input_.release_all_keys();
    engine_.reset_session();
    {
        std::lock_guard<std::mutex> lock(mu_);
        system_prompt_ = new_prompt;
    }
    if (was_running) {
        return resume(error_out);
    }
    return true;
}

void ControlLoop::set_hud_visible(bool visible) {
    hud_.set_visible(visible);
    if (visible) {
        refresh_hud();
    }
}

void ControlLoop::set_keymap_overrides(const std::unordered_map<uint16_t, uint16_t>& overrides) {
    input_.set_keymap_overrides(overrides);
}

void ControlLoop::set_target_process(const std::string& process_name) {
    std::lock_guard<std::mutex> lock(mu_);
    target_process_ = process_name;
    target_hwnd_.store(nullptr, std::memory_order_release);
}

void ControlLoop::set_reasoning_mode(bool reasoning_mode) {
    reasoning_mode_.store(reasoning_mode, std::memory_order_release);
}

gx_control_state ControlLoop::state() const {
    return static_cast<gx_control_state>(state_.load(std::memory_order_acquire));
}

gx_telemetry ControlLoop::telemetry() const {
    gx_telemetry t = engine_.telemetry();
    t.state = state_.load(std::memory_order_acquire);
    t.hud_visible = hud_.is_visible() ? 1 : 0;
    t.capture_ms = last_capture_ms_.load(std::memory_order_acquire);
    {
        std::lock_guard<std::mutex> lock(chunk_mu_);
        t.last_dx = last_played_slice_.dx;
        t.last_dy = last_played_slice_.dy;
        t.last_wheel = last_played_slice_.wheel;
        const size_t n = std::min<size_t>(last_played_slice_.key_ids.size(), GX_MAX_KEYS_PER_SLICE);
        t.active_key_count = static_cast<uint32_t>(n);
        for (size_t i = 0; i < n; ++i) {
            t.active_key_ids[i] = last_played_slice_.key_ids[i];
        }
    }
    return t;
}

std::string ControlLoop::last_thought() const {
    std::lock_guard<std::mutex> lock(mu_);
    return last_thought_;
}

std::string ControlLoop::last_error() const {
    std::lock_guard<std::mutex> lock(mu_);
    return last_error_;
}

capture::CaptureFrame ControlLoop::capture_test_frame() {
    auto frame = capture_.capture_rgb720(40);
    if (frame.ok) {
        last_capture_ms_.store(frame.capture_ms, std::memory_order_release);
        std::lock_guard<std::mutex> lock(preview_mu_);
        latest_rgb720_ = frame.rgb720;
        ++preview_seq_;
    }
    return frame;
}

bool ControlLoop::copy_preview_bgra(
    uint8_t* out_bgra,
    uint32_t out_width,
    uint32_t out_height,
    uint64_t& out_seq) const {
    if (!out_bgra || out_width == 0 || out_height == 0) {
        return false;
    }
    std::lock_guard<std::mutex> lock(preview_mu_);
    if (latest_rgb720_.size() != capture::kModelRgbBytes) {
        return false;
    }
    out_seq = preview_seq_;
    const uint32_t x_step = (capture::kModelWidth << 16) / out_width;
    const uint32_t y_step = (capture::kModelHeight << 16) / out_height;
    for (uint32_t y = 0; y < out_height; ++y) {
        const uint32_t sy = (y * y_step) >> 16;
        const uint8_t* src_row = latest_rgb720_.data() + static_cast<size_t>(sy) * capture::kModelWidth * 3;
        uint8_t* dst_row = out_bgra + static_cast<size_t>(y) * out_width * 4;
        uint32_t sx_fp = 0;
        for (uint32_t x = 0; x < out_width; ++x) {
            const uint32_t sx = sx_fp >> 16;
            const uint8_t* px = src_row + static_cast<size_t>(sx) * 3;
            dst_row[0] = px[2];  // B
            dst_row[1] = px[1];  // G
            dst_row[2] = px[0];  // R
            dst_row[3] = 255;    // A
            dst_row += 4;
            sx_fp += x_step;
        }
    }
    return true;
}

void ControlLoop::start_workers() {
    stop_workers();
    const uint64_t gen = generation_.fetch_add(1, std::memory_order_acq_rel) + 1;
    observe_thread_ = std::thread(&ControlLoop::observe_loop, this, gen);
    playback_thread_ = std::thread(&ControlLoop::playback_loop, this, gen);
}

void ControlLoop::stop_workers() {
    if (observe_thread_.joinable()) {
        observe_thread_.join();
    }
    if (playback_thread_.joinable()) {
        playback_thread_.join();
    }
}

void ControlLoop::observe_loop(uint64_t generation) {
    constexpr auto kStep = std::chrono::milliseconds(200);  // 5 Hz
    constexpr int kInvalidResetThreshold = 5;  // Official INVALID_ACTION_RESET_THRESHOLD
    int consecutive_errors = 0;
    bool got_non_black_frame = false;
    int black_retries = 0;

    while (generation_.load(std::memory_order_acquire) == generation &&
           state_.load(std::memory_order_acquire) == GX_STATE_RUNNING) {
        const auto tick_start = std::chrono::steady_clock::now();

        capture::CaptureRect crop{};
        bool use_crop = false;
#ifdef _WIN32
        std::string proc;
        {
            std::lock_guard<std::mutex> lock(mu_);
            proc = target_process_;
        }
        if (!proc.empty()) {
            HWND hwnd = static_cast<HWND>(target_hwnd_.load(std::memory_order_acquire));
            if (!hwnd || !IsWindow(hwnd)) {
                hwnd = find_main_window_for_process(proc);
                target_hwnd_.store(hwnd, std::memory_order_release);
            }
            if (!hwnd) {
                // Bound game process closed: release all keys and stop immediately (never capture desktop!)
                target_focused_.store(false, std::memory_order_release);
                input_.release_all_keys();
                {
                    std::lock_guard<std::mutex> lock(mu_);
                    last_error_ = "Game window closed; control stopped automatically.";
                }
                state_.store(GX_STATE_IDLE, std::memory_order_release);
                break;
            }
            const bool focused = (GetForegroundWindow() == hwnd);
            target_focused_.store(focused, std::memory_order_release);
            if (!focused) {
                // User switched away from the game: release keys and wait without interfering.
                input_.release_all_keys();
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
                continue;
            }
            use_crop = get_client_capture_rect(hwnd, crop);
        }
#endif

        auto frame = capture_.capture_rgb720(30, use_crop ? &crop : nullptr);
        if (!frame.ok) {
            std::lock_guard<std::mutex> lock(mu_);
            last_error_ = frame.error;
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
            continue;
        }
#ifdef _WIN32
        if (!got_non_black_frame) {
            if (is_frame_all_black(frame.rgb720) && black_retries < 8) {
                ++black_retries;
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
                continue;
            }
            got_non_black_frame = true;
        }
#endif
        last_capture_ms_.store(frame.capture_ms, std::memory_order_release);
        {
            std::lock_guard<std::mutex> lock(preview_mu_);
            latest_rgb720_ = frame.rgb720;
            ++preview_seq_;
        }

        std::string prompt;
        {
            std::lock_guard<std::mutex> lock(mu_);
            prompt = system_prompt_;
        }

        engine::InferResult res;
        try {
            res = engine_.infer_rgb720(
                prompt,
                frame.rgb720.data(),
                capture::kModelWidth,
                capture::kModelHeight,
                512,
                reasoning_mode_.load(std::memory_order_acquire) ? 1 : 0);
        } catch (const std::exception& e) {
            res.ok = false;
            res.error = e.what();
        }

        if (generation_.load(std::memory_order_acquire) != generation ||
            state_.load(std::memory_order_acquire) != GX_STATE_RUNNING) {
            break;
        }

        if (res.ok) {
            consecutive_errors = 0;
            {
                std::lock_guard<std::mutex> lock(chunk_mu_);
                active_chunk_ = res.chunk;
                ++active_chunk_seq_;
            }
            chunk_cv_.notify_one();
            if (res.chunk.thought.has_value()) {
                std::lock_guard<std::mutex> lock(mu_);
                last_thought_ = *res.chunk.thought;
            }
        } else {
            ++consecutive_errors;
            {
                std::lock_guard<std::mutex> lock(mu_);
                last_error_ = res.error;
            }
            if (consecutive_errors >= kInvalidResetThreshold) {
                consecutive_errors = 0;
                engine_.reset_session();
            }
        }

        refresh_hud();

        const auto elapsed = std::chrono::steady_clock::now() - tick_start;
        if (elapsed < kStep) {
            std::this_thread::sleep_for(kStep - elapsed);
        }
    }
}

void ControlLoop::playback_loop(uint64_t generation) {
#ifdef _WIN32
    timeBeginPeriod(1);
#endif
    constexpr auto kSlicePeriod = std::chrono::microseconds(33333);  // 30 Hz
    constexpr auto kHandoffGrace = std::chrono::milliseconds(100);   // Official INPUT_HANDOFF_GRACE_SECONDS
    uint64_t seen_seq = 0;
    size_t slice_idx = protocol::kSliceCount;
    protocol::ActionChunk local_chunk{};
    bool holding_after_batch = false;
    auto next_deadline = std::chrono::steady_clock::now();
    auto batch_finished_at = next_deadline;

    while (generation_.load(std::memory_order_acquire) == generation &&
           state_.load(std::memory_order_acquire) == GX_STATE_RUNNING) {
        if (!target_focused_.load(std::memory_order_acquire)) {
            input_.release_all_keys();
            holding_after_batch = false;
            slice_idx = protocol::kSliceCount;
            std::unique_lock<std::mutex> lock(chunk_mu_);
            seen_seq = active_chunk_seq_;  // Discard stale actions arriving while unfocused
            chunk_cv_.wait_for(lock, std::chrono::milliseconds(30), [&] {
                return generation_.load(std::memory_order_acquire) != generation ||
                       state_.load(std::memory_order_acquire) != GX_STATE_RUNNING ||
                       target_focused_.load(std::memory_order_acquire);
            });
            continue;
        }

        {
            std::unique_lock<std::mutex> lock(chunk_mu_);
            if (active_chunk_seq_ != seen_seq) {
                seen_seq = active_chunk_seq_;
                local_chunk = active_chunk_;
                slice_idx = 0;
                holding_after_batch = false;
                next_deadline = std::chrono::steady_clock::now();
            } else if (slice_idx >= protocol::kSliceCount) {
                if (holding_after_batch) {
                    const auto grace_end = batch_finished_at + kHandoffGrace;
                    chunk_cv_.wait_until(lock, grace_end, [&] {
                        return active_chunk_seq_ != seen_seq ||
                               generation_.load(std::memory_order_acquire) != generation ||
                               state_.load(std::memory_order_acquire) != GX_STATE_RUNNING ||
                               !target_focused_.load(std::memory_order_acquire);
                    });
                } else {
                    chunk_cv_.wait_for(lock, std::chrono::milliseconds(50), [&] {
                        return active_chunk_seq_ != seen_seq ||
                               generation_.load(std::memory_order_acquire) != generation ||
                               state_.load(std::memory_order_acquire) != GX_STATE_RUNNING ||
                               !target_focused_.load(std::memory_order_acquire);
                    });
                }
                if (active_chunk_seq_ != seen_seq) {
                    seen_seq = active_chunk_seq_;
                    local_chunk = active_chunk_;
                    slice_idx = 0;
                    holding_after_batch = false;
                    next_deadline = std::chrono::steady_clock::now();
                }
            }
        }

        if (generation_.load(std::memory_order_acquire) != generation ||
            state_.load(std::memory_order_acquire) != GX_STATE_RUNNING) {
            break;
        }

        if (!target_focused_.load(std::memory_order_acquire)) {
            continue;
        }

        if (slice_idx < protocol::kSliceCount) {
            const auto now = std::chrono::steady_clock::now();
            if (slice_idx > 0 && now < next_deadline) {
                std::unique_lock<std::mutex> lock(chunk_mu_);
                chunk_cv_.wait_until(lock, next_deadline, [&] {
                    return active_chunk_seq_ != seen_seq ||
                           generation_.load(std::memory_order_acquire) != generation ||
                           state_.load(std::memory_order_acquire) != GX_STATE_RUNNING ||
                           !target_focused_.load(std::memory_order_acquire);
                });
                if (active_chunk_seq_ != seen_seq ||
                    !target_focused_.load(std::memory_order_acquire) ||
                    generation_.load(std::memory_order_acquire) != generation ||
                    state_.load(std::memory_order_acquire) != GX_STATE_RUNNING) {
                    continue;
                }
            }

            const bool is_first_slice = (slice_idx == 0);
            const auto& slice = local_chunk.slices[slice_idx++];
            input_.apply_slice(slice);
            if (is_first_slice) {
                executed_chunks_.fetch_add(1, std::memory_order_relaxed);
            }
            {
                std::lock_guard<std::mutex> lock(chunk_mu_);
                last_played_slice_ = slice;
            }
            if (slice_idx == protocol::kSliceCount) {
                holding_after_batch = true;
                batch_finished_at = std::chrono::steady_clock::now();
            } else {
                next_deadline += kSlicePeriod;
            }
        } else if (holding_after_batch && std::chrono::steady_clock::now() >= batch_finished_at + kHandoffGrace) {
            input_.release_all_keys();
            holding_after_batch = false;
            std::lock_guard<std::mutex> lock(chunk_mu_);
            last_played_slice_ = protocol::ActionSlice{};
        }
    }

    input_.release_all_keys();
#ifdef _WIN32
    timeEndPeriod(1);
#endif
}

void ControlLoop::refresh_hud() {
    if (!hud_.is_visible()) {
        return;
    }
    const auto t = telemetry();
    const char* st = "IDLE";
    switch (t.state) {
        case GX_STATE_RUNNING: st = "RUNNING"; break;
        case GX_STATE_PAUSED: st = "PAUSED"; break;
        case GX_STATE_EMERGENCY_STOP: st = "EMERGENCY STOP"; break;
        default: break;
    }
    std::ostringstream head;
    head << st << " | 推理 " << std::fixed << std::setprecision(0) << t.inference_ms
         << " ms | 抓帧 " << std::setprecision(1) << t.capture_ms
         << " ms | Ctrl+F12 急停";

    std::string detail;
    {
        std::lock_guard<std::mutex> lock(mu_);
        detail = last_thought_.empty() ? "等待模型思考..." : last_thought_;
    }
    hud_.update_text(head.str(), detail);
}

}  // namespace gamerx::control
