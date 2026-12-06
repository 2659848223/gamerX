#include "input/hotkey_hook.hpp"

#include <mutex>

#ifdef _WIN32
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <Windows.h>
#endif

namespace gamerx::input {

#ifdef _WIN32
namespace {

std::mutex g_cb_mutex;
std::function<void()> g_trigger_cb;

LRESULT CALLBACK low_level_keyboard_proc(int nCode, WPARAM wParam, LPARAM lParam) {
    if (nCode == HC_ACTION && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN)) {
        const auto* kb = reinterpret_cast<const KBDLLHOOKSTRUCT*>(lParam);
        if (kb && kb->vkCode == VK_F12) {
            const bool ctrl_down = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
            if (ctrl_down) {
                std::function<void()> cb;
                {
                    std::lock_guard<std::mutex> lock(g_cb_mutex);
                    cb = g_trigger_cb;
                }
                if (cb) {
                    cb();
                }
            }
        }
    }
    return CallNextHookEx(nullptr, nCode, wParam, lParam);
}

}  // namespace

EmergencyHotkeyHook::~EmergencyHotkeyHook() {
    stop();
}

void EmergencyHotkeyHook::start(std::function<void()> on_trigger) {
    stop();
    {
        std::lock_guard<std::mutex> lock(g_cb_mutex);
        g_trigger_cb = std::move(on_trigger);
    }
    running_.store(true, std::memory_order_release);
    thread_ = std::thread([this] {
        thread_id_ = GetCurrentThreadId();
        HHOOK hook = SetWindowsHookExW(WH_KEYBOARD_LL, low_level_keyboard_proc, GetModuleHandleW(nullptr), 0);
        MSG msg{};
        while (running_.load(std::memory_order_acquire) && GetMessageW(&msg, nullptr, 0, 0) > 0) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if (hook) {
            UnhookWindowsHookEx(hook);
        }
    });
}

void EmergencyHotkeyHook::stop() {
    if (!running_.exchange(false, std::memory_order_acq_rel)) {
        return;
    }
    if (thread_id_ != 0) {
        PostThreadMessageW(thread_id_, WM_QUIT, 0, 0);
    }
    if (thread_.joinable()) {
        thread_.join();
    }
    thread_id_ = 0;
    std::lock_guard<std::mutex> lock(g_cb_mutex);
    g_trigger_cb = nullptr;
}
#else
EmergencyHotkeyHook::~EmergencyHotkeyHook() {}
void EmergencyHotkeyHook::start(std::function<void()>) {}
void EmergencyHotkeyHook::stop() {}
#endif

}  // namespace gamerx::input
