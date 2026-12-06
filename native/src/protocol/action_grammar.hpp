#pragma once

#include "protocol/action_parser.hpp"
#include "protocol/keymap.hpp"

#include <array>
#include <cstdint>
#include <string_view>
#include <vector>

namespace gamerx::protocol {

enum class ActionMarker : uint8_t {
    ActionStart,
    ActionEnd,
    ActionSep,
    ThoughtStart,
    ThoughtEnd,
    ImEnd,
};

class ActionGrammar {
public:
    bool operator==(const ActionGrammar&) const = default;

    bool in_thought() const { return stage_ == Stage::Thought; }

    bool complete() const {
        return stage_ == Stage::Done || stage_ == Stage::Closed || stage_ == Stage::Tail;
    }

    // With token IDs available, pass ordinary token bytes and registered markers separately.
    bool advance_text(std::string_view bytes) {
        if (bytes.empty()) {
            return false;
        }
        if (in_thought()) {
            return true;
        }

        ActionGrammar next = *this;
        for (unsigned char byte : bytes) {
            if (!next.step_byte(byte)) {
                return false;
            }
        }
        *this = next;
        return true;
    }

    bool advance_marker(ActionMarker marker) {
        switch (stage_) {
        case Stage::Initial:
            if (marker == ActionMarker::ThoughtStart) {
                stage_ = Stage::Thought;
                return true;
            }
            [[fallthrough]];
        case Stage::ExpectAction:
            if (marker == ActionMarker::ActionStart) {
                stage_ = Stage::NumberStart;
                return true;
            }
            break;
        case Stage::Thought:
            if (marker == ActionMarker::ThoughtEnd) {
                stage_ = Stage::ExpectAction;
                return true;
            }
            break;
        case Stage::NumberDigits:
            if (field_ != 2) {
                break;
            }
            [[fallthrough]];
        case Stage::HeaderDone:
            if (marker == ActionMarker::ActionSep) {
                field_ = 0;
                stage_ = Stage::Slot;
                return true;
            }
            break;
        case Stage::Slot:
            if (!key_finished()) {
                break;
            }
            if (field_ + 1u < kSliceCount && marker == ActionMarker::ActionSep) {
                ++field_;
                key_node_ = 0;
                return true;
            }
            if (field_ + 1u == kSliceCount && marker == ActionMarker::ActionEnd) {
                field_ = 0;
                key_node_ = 0;
                stage_ = Stage::Done;
                return true;
            }
            break;
        case Stage::Done:
            if (marker == ActionMarker::ImEnd) {
                stage_ = Stage::Closed;
                return true;
            }
            break;
        default:
            break;
        }
        return false;
    }

    // Convenience for callers passing a complete marker spelling or one ordinary token.
    bool advance(std::string_view piece) {
        constexpr std::array<std::string_view, 6> markers = {
            "<|action_start|>", "<|action_end|>", "<|action_sep|>",
            "<|thought_start|>", "<|thought_end|>", "<|im_end|>",
        };
        if (!piece.empty() && piece.front() == '<') {
            for (size_t index = 0; index < markers.size(); ++index) {
                if (piece == markers[index]) {
                    return advance_marker(static_cast<ActionMarker>(index));
                }
            }
        }
        return advance_text(piece);
    }

    bool accepts(std::string_view piece) const {
        ActionGrammar next = *this;
        return next.advance(piece);
    }

    bool accepts_text(std::string_view bytes) const {
        ActionGrammar next = *this;
        return next.advance_text(bytes);
    }

    bool accepts_marker(ActionMarker marker) const {
        ActionGrammar next = *this;
        return next.advance_marker(marker);
    }

private:
    enum class Stage : uint8_t {
        Initial,
        Thought,
        ExpectAction,
        NumberStart,
        NumberSign,
        NumberDigits,
        HeaderDone,
        Slot,
        Done,
        Closed,
        Tail,
    };

    struct KeyNode {
        std::array<uint16_t, 128> edges{};
        bool terminal = false;
    };

    static const std::vector<KeyNode>& key_trie() {
        static const auto trie = [] {
            std::vector<KeyNode> nodes(1);
            for (uint16_t id = 0; id < kCanonicalKeyCount; ++id) {
                const auto binding = lookup_key_by_id(id);
                uint16_t node = 0;
                for (unsigned char byte : binding->canonical_name) {
                    auto next = nodes[node].edges[byte];
                    if (next == 0) {
                        next = static_cast<uint16_t>(nodes.size());
                        nodes[node].edges[byte] = next;
                        nodes.emplace_back();
                    }
                    node = next;
                }
                nodes[node].terminal = true;
            }
            return nodes;
        }();
        return trie;
    }

    bool key_finished() const {
        return key_node_ == 0 || key_trie()[key_node_].terminal;
    }

    bool step_byte(unsigned char byte) {
        const bool digit = byte >= '0' && byte <= '9';
        switch (stage_) {
        case Stage::NumberStart:
            if (byte == ' ') {
                return true;
            }
            if (byte == '+' || byte == '-') {
                stage_ = Stage::NumberSign;
                return true;
            }
            [[fallthrough]];
        case Stage::NumberSign:
            if (digit) {
                stage_ = Stage::NumberDigits;
                return true;
            }
            return false;
        case Stage::NumberDigits:
            if (byte == ' ') {
                if (field_ < 2) {
                    ++field_;
                    stage_ = Stage::NumberStart;
                } else {
                    stage_ = Stage::HeaderDone;
                }
                return true;
            }
            return digit;
        case Stage::HeaderDone:
            return byte == ' ';
        case Stage::Slot:
            if (byte == ' ' && key_finished()) {
                key_node_ = 0;
                return true;
            }
            if (byte < 128) {
                const auto next = key_trie()[key_node_].edges[byte];
                if (next != 0) {
                    key_node_ = next;
                    return true;
                }
            }
            return false;
        case Stage::Done:
        case Stage::Closed:
        case Stage::Tail:
            if (byte == '\n' || byte == '\r') {
                stage_ = Stage::Tail;
                return true;
            }
            return false;
        default:
            return false;
        }
    }

    Stage stage_ = Stage::Initial;
    uint8_t field_ = 0;  // Header integer index or action slot index.
    uint16_t key_node_ = 0;
};

}  // namespace gamerx::protocol
