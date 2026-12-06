#pragma once

#include <array>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace gamerx::protocol {

constexpr size_t kSliceCount = 6;
constexpr int32_t kMaxMouseDelta = 10000;
constexpr int32_t kMaxWheelDelta = 120;

struct ActionSlice {
    int32_t dx = 0;
    int32_t dy = 0;
    int32_t wheel = 0;
    std::vector<uint16_t> key_ids;
};

struct ActionChunk {
    std::array<ActionSlice, kSliceCount> slices;
    std::optional<std::string> thought;
};

struct ParseResult {
    bool ok = false;
    ActionChunk chunk;
    std::string error;
};

ParseResult parse_action(std::string_view text);

}  // namespace gamerx::protocol
