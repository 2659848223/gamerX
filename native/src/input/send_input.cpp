#include "input/send_input.hpp"

#include <vector>

#include "protocol/keymap.hpp"

#ifdef _WIN32
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <Windows.h>
#endif

namespace gamerx::input {

namespace {

#ifdef _WIN32
void append_key_input(std::vector<INPUT>& batch, const protocol::KeyBinding& binding, bool down) {
    INPUT in{};
    switch (binding.kind) {
        case protocol::InputKind::Keyboard:
            in.type = INPUT_KEYBOARD;
            in.ki.wScan = binding.scan_code;
            in.ki.dwFlags = KEYEVENTF_SCANCODE | (binding.extended ? KEYEVENTF_EXTENDEDKEY : 0) |
                            (down ? 0 : KEYEVENTF_KEYUP);
            batch.push_back(in);
            break;
        case protocol::InputKind::MouseLeft:
            in.type = INPUT_MOUSE;
            in.mi.dwFlags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
            batch.push_back(in);
            break;
        case protocol::InputKind::MouseRight:
            in.type = INPUT_MOUSE;
            in.mi.dwFlags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
            batch.push_back(in);
            break;
        case protocol::InputKind::MouseMiddle:
            in.type = INPUT_MOUSE;
            in.mi.dwFlags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
            batch.push_back(in);
            break;
    }
}
#endif

}  // namespace

SendInputDriver::~SendInputDriver() {
    release_all_keys();
}

void SendInputDriver::set_keymap_overrides(const std::unordered_map<uint16_t, uint16_t>& overrides) {
    std::lock_guard<std::mutex> lock(mu_);
    overrides_ = overrides;
}

uint16_t SendInputDriver::remap(uint16_t key_id) const {
    auto it = overrides_.find(key_id);
    return (it != overrides_.end()) ? it->second : key_id;
}

void SendInputDriver::apply_slice(const protocol::ActionSlice& slice) {
    std::lock_guard<std::mutex> lock(mu_);
#ifdef _WIN32
    std::unordered_set<uint16_t> target;
    target.reserve(slice.key_ids.size());
    for (uint16_t raw_id : slice.key_ids) {
        target.insert(remap(raw_id));
    }

    std::vector<INPUT> batch;
    batch.reserve(held_keys_.size() + target.size() + 2);

    // 1. Release keys that are no longer held.
    for (uint16_t id : held_keys_) {
        if (target.find(id) == target.end()) {
            if (auto b = protocol::lookup_key_by_id(id); b.has_value()) {
                append_key_input(batch, *b, false);
            }
        }
    }

    // 2. Press newly held keys.
    for (uint16_t id : target) {
        if (held_keys_.find(id) == held_keys_.end()) {
            if (auto b = protocol::lookup_key_by_id(id); b.has_value()) {
                append_key_input(batch, *b, true);
            }
        }
    }

    // 3. Relative mouse movement and wheel.
    if (slice.dx != 0 || slice.dy != 0) {
        INPUT in{};
        in.type = INPUT_MOUSE;
        in.mi.dx = slice.dx;
        in.mi.dy = slice.dy;
        in.mi.dwFlags = MOUSEEVENTF_MOVE;
        batch.push_back(in);
    }
    if (slice.wheel != 0) {
        INPUT in{};
        in.type = INPUT_MOUSE;
        in.mi.mouseData = static_cast<DWORD>(slice.wheel * WHEEL_DELTA);
        in.mi.dwFlags = MOUSEEVENTF_WHEEL;
        batch.push_back(in);
    }

    if (!batch.empty()) {
        SendInput(static_cast<UINT>(batch.size()), batch.data(), sizeof(INPUT));
    }
    held_keys_ = std::move(target);
#else
    (void)slice;
#endif
}

void SendInputDriver::release_all_keys() {
    std::lock_guard<std::mutex> lock(mu_);
#ifdef _WIN32
    if (held_keys_.empty()) {
        return;
    }
    std::vector<INPUT> batch;
    batch.reserve(held_keys_.size());
    for (uint16_t id : held_keys_) {
        if (auto b = protocol::lookup_key_by_id(id); b.has_value()) {
            append_key_input(batch, *b, false);
        }
    }
    if (!batch.empty()) {
        SendInput(static_cast<UINT>(batch.size()), batch.data(), sizeof(INPUT));
    }
    held_keys_.clear();
#endif
}

}  // namespace gamerx::input
