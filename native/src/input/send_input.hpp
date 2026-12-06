#pragma once

#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <unordered_set>

#include "protocol/action_parser.hpp"

namespace gamerx::input {

class SendInputDriver {
public:
    SendInputDriver() = default;
    ~SendInputDriver();

    SendInputDriver(const SendInputDriver&) = delete;
    SendInputDriver& operator=(const SendInputDriver&) = delete;

    void set_keymap_overrides(const std::unordered_map<uint16_t, uint16_t>& overrides);

    // Execute one 33.3ms slice: diff held keys and inject relative mouse delta/wheel.
    void apply_slice(const protocol::ActionSlice& slice);

    // Immediately release every currently held key and mouse button (< 1 ms).
    void release_all_keys();

private:
    uint16_t remap(uint16_t key_id) const;

    std::mutex mu_;
    std::unordered_map<uint16_t, uint16_t> overrides_;
    std::unordered_set<uint16_t> held_keys_;
};

}  // namespace gamerx::input
