#include "protocol/action_parser.hpp"
#include "protocol/keymap.hpp"

#include <algorithm>
#include <cctype>
#include <charconv>
#include <cmath>
#include <cstdlib>

namespace gamerx::protocol {
namespace {

constexpr std::string_view kActionStart = "<|action_start|>";
constexpr std::string_view kActionSep = "<|action_sep|>";
constexpr std::string_view kActionEnd = "<|action_end|>";
constexpr std::string_view kThoughtStart = "<|thought_start|>";
constexpr std::string_view kThoughtEnd = "<|thought_end|>";

std::string_view trim_ascii(std::string_view s) {
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.front()))) {
        s.remove_prefix(1);
    }
    while (!s.empty() && std::isspace(static_cast<unsigned char>(s.back()))) {
        s.remove_suffix(1);
    }
    return s;
}

std::vector<std::string_view> split_ws(std::string_view s) {
    std::vector<std::string_view> tokens;
    size_t i = 0;
    while (i < s.size()) {
        while (i < s.size() && std::isspace(static_cast<unsigned char>(s[i]))) {
            ++i;
        }
        size_t start = i;
        while (i < s.size() && !std::isspace(static_cast<unsigned char>(s[i]))) {
            ++i;
        }
        if (i > start) {
            tokens.push_back(s.substr(start, i - start));
        }
    }
    return tokens;
}

bool contains_marker(std::string_view s) {
    return s.find(kThoughtStart) != std::string_view::npos ||
           s.find(kThoughtEnd) != std::string_view::npos ||
           s.find(kActionStart) != std::string_view::npos ||
           s.find(kActionSep) != std::string_view::npos ||
           s.find(kActionEnd) != std::string_view::npos;
}

bool parse_int32_exact(std::string_view token, int32_t& out) {
    if (token.empty()) {
        return false;
    }
    size_t idx = 0;
    bool neg = false;
    if (token[0] == '+' || token[0] == '-') {
        neg = (token[0] == '-');
        idx = 1;
        if (idx == token.size()) {
            return false;
        }
    }
    for (size_t i = idx; i < token.size(); ++i) {
        if (!std::isdigit(static_cast<unsigned char>(token[i]))) {
            return false;
        }
    }
    int32_t val = 0;
    auto [ptr, ec] = std::from_chars(token.data() + (token[0] == '+' ? 1 : 0),
                                     token.data() + token.size(), val);
    if (ec != std::errc{} || ptr != token.data() + token.size()) {
        return false;
    }
    (void)neg;
    out = val;
    return true;
}

std::vector<int32_t> split_total(int32_t total, size_t count) {
    std::vector<int32_t> parts(count, 0);
    if (count == 0) {
        return parts;
    }
    const int32_t sign = (total < 0) ? -1 : 1;
    const int32_t abs_total = std::abs(total);
    const int32_t base = abs_total / static_cast<int32_t>(count);
    const int32_t rem = abs_total % static_cast<int32_t>(count);
    for (size_t i = 0; i < count; ++i) {
        parts[i] = sign * (base + (static_cast<int32_t>(i) < rem ? 1 : 0));
    }
    return parts;
}

std::string strip_qwen_thinking(std::string_view input) {
    // Matches official Lumine2 action_protocol._strip_qwen_thinking:
    // remove complete <think>...</think> blocks, then any dangling <think>... tail or </think>.
    std::string out;
    out.reserve(input.size());
    size_t pos = 0;
    constexpr std::string_view kOpen = "<think>";
    constexpr std::string_view kClose = "</think>";
    while (pos < input.size()) {
        const size_t open_pos = input.find(kOpen, pos);
        if (open_pos == std::string_view::npos) {
            out.append(input.substr(pos));
            break;
        }
        out.append(input.substr(pos, open_pos - pos));
        const size_t close_pos = input.find(kClose, open_pos + kOpen.size());
        if (close_pos == std::string_view::npos) {
            // Unclosed <think>: discard trailing native thinking text.
            break;
        }
        pos = close_pos + kClose.size();
    }
    // Strip any stray </think>
    size_t stray = 0;
    while ((stray = out.find(kClose, stray)) != std::string::npos) {
        out.erase(stray, kClose.size());
    }
    return out;
}

}  // namespace

ParseResult parse_action(std::string_view text) {
    ParseResult result;
    const std::string cleaned = strip_qwen_thinking(text);
    std::string_view trimmed = trim_ascii(cleaned);

    const size_t action_pos = trimmed.find(kActionStart);
    if (action_pos == std::string_view::npos || !trimmed.ends_with(kActionEnd)) {
        result.error = "Expected one complete Lumine 2 action block";
        return result;
    }

    const std::string_view prefix = trim_ascii(trimmed.substr(0, action_pos));
    if (!prefix.empty()) {
        if (!prefix.starts_with(kThoughtStart) || !prefix.ends_with(kThoughtEnd)) {
            result.error = "Expected an optional delimited thought before the action";
            return result;
        }
        std::string_view thought = prefix.substr(
            kThoughtStart.size(), prefix.size() - kThoughtStart.size() - kThoughtEnd.size());
        thought = trim_ascii(thought);
        if (thought.empty() || contains_marker(thought)) {
            result.error = "Expected one nonempty thought block";
            return result;
        }
        result.chunk.thought = std::string(thought);
    }

    std::string_view body = trimmed.substr(
        action_pos + kActionStart.size(),
        trimmed.size() - (action_pos + kActionStart.size()) - kActionEnd.size());

    std::vector<std::string_view> fields;
    size_t cursor = 0;
    while (true) {
        const size_t sep = body.find(kActionSep, cursor);
        if (sep == std::string_view::npos) {
            fields.push_back(body.substr(cursor));
            break;
        }
        fields.push_back(body.substr(cursor, sep - cursor));
        cursor = sep + kActionSep.size();
    }

    if (fields.size() < 2 || fields.size() > 1 + kSliceCount) {
        result.error = "Expected between 1 and 6 key fields";
        return result;
    }

    const auto mouse_tokens = split_ws(fields[0]);
    int32_t dx = 0, dy = 0, wheel = 0;
    if (mouse_tokens.size() != 3 ||
        !parse_int32_exact(mouse_tokens[0], dx) ||
        !parse_int32_exact(mouse_tokens[1], dy) ||
        !parse_int32_exact(mouse_tokens[2], wheel)) {
        result.error = "Mouse field must contain exactly three ASCII integers: dx dy wheel";
        return result;
    }
    if (std::abs(dx) > kMaxMouseDelta || std::abs(dy) > kMaxMouseDelta ||
        std::abs(wheel) > kMaxWheelDelta) {
        result.error = "Mouse input exceeds the Lumine 2 protocol limits";
        return result;
    }

    const size_t supplied = fields.size() - 1;
    const auto dx_parts = split_total(dx, kSliceCount);
    const auto dy_parts = split_total(dy, kSliceCount);
    auto wheel_parts = split_total(wheel, supplied);
    wheel_parts.resize(kSliceCount, 0);

    for (size_t i = 0; i < kSliceCount; ++i) {
        auto& slice = result.chunk.slices[i];
        slice.dx = dx_parts[i];
        slice.dy = dy_parts[i];
        slice.wheel = wheel_parts[i];
        slice.key_ids.clear();
        if (i < supplied) {
            for (std::string_view tok : split_ws(fields[i + 1])) {
                auto binding = lookup_key(tok);
                if (!binding.has_value()) {
                    result.error = "Unsupported Lumine 2 key: " + std::string(tok);
                    return result;
                }
                if (std::find(slice.key_ids.begin(), slice.key_ids.end(), binding->id) ==
                    slice.key_ids.end()) {
                    slice.key_ids.push_back(binding->id);
                }
            }
            std::sort(slice.key_ids.begin(), slice.key_ids.end());
        }
    }

    result.ok = true;
    return result;
}

}  // namespace gamerx::protocol
