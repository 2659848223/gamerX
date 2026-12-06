#pragma once

#include <cstdint>
#include <optional>
#include <string_view>

namespace gamerx::protocol {

enum class InputKind : uint8_t {
    Keyboard = 0,
    MouseLeft = 1,
    MouseRight = 2,
    MouseMiddle = 3,
};

struct KeyBinding {
    uint16_t id;
    std::string_view canonical_name;
    InputKind kind;
    uint16_t scan_code;
    bool extended;
};

constexpr uint32_t kCanonicalKeyCount = 85;

// Look up a canonical Lumine 2 key or accepted alias (case-insensitive).
std::optional<KeyBinding> lookup_key(std::string_view name);

// Look up by numeric id in [0, kCanonicalKeyCount).
std::optional<KeyBinding> lookup_key_by_id(uint16_t id);

}  // namespace gamerx::protocol
