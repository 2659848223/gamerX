#pragma once

#include <atomic>
#include <functional>
#include <thread>

namespace gamerx::input {

// Global low-level keyboard hook listening for Ctrl+F12 emergency stop.
class EmergencyHotkeyHook {
public:
    EmergencyHotkeyHook() = default;
    ~EmergencyHotkeyHook();

    EmergencyHotkeyHook(const EmergencyHotkeyHook&) = delete;
    EmergencyHotkeyHook& operator=(const EmergencyHotkeyHook&) = delete;

    void start(std::function<void()> on_trigger);
    void stop();

private:
    std::atomic<bool> running_{false};
    unsigned long thread_id_ = 0;
    std::thread thread_;
};

}  // namespace gamerx::input
