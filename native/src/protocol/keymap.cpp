#include "protocol/keymap.hpp"

#include <algorithm>
#include <array>
#include <cctype>
#include <string>
#include <unordered_map>

namespace gamerx::protocol {
namespace {

constexpr std::array<KeyBinding, kCanonicalKeyCount> kBindings = {{
    {0,  "LB",          InputKind::MouseLeft,   0x00, false},
    {1,  "RB",          InputKind::MouseRight,  0x00, false},
    {2,  "MB",          InputKind::MouseMiddle, 0x00, false},
    {3,  "A",           InputKind::Keyboard,    0x1E, false},
    {4,  "B",           InputKind::Keyboard,    0x30, false},
    {5,  "C",           InputKind::Keyboard,    0x2E, false},
    {6,  "D",           InputKind::Keyboard,    0x20, false},
    {7,  "E",           InputKind::Keyboard,    0x12, false},
    {8,  "F",           InputKind::Keyboard,    0x21, false},
    {9,  "G",           InputKind::Keyboard,    0x22, false},
    {10, "H",           InputKind::Keyboard,    0x23, false},
    {11, "I",           InputKind::Keyboard,    0x17, false},
    {12, "J",           InputKind::Keyboard,    0x24, false},
    {13, "K",           InputKind::Keyboard,    0x25, false},
    {14, "L",           InputKind::Keyboard,    0x26, false},
    {15, "M",           InputKind::Keyboard,    0x32, false},
    {16, "N",           InputKind::Keyboard,    0x31, false},
    {17, "O",           InputKind::Keyboard,    0x18, false},
    {18, "P",           InputKind::Keyboard,    0x19, false},
    {19, "Q",           InputKind::Keyboard,    0x10, false},
    {20, "R",           InputKind::Keyboard,    0x13, false},
    {21, "S",           InputKind::Keyboard,    0x1F, false},
    {22, "T",           InputKind::Keyboard,    0x14, false},
    {23, "U",           InputKind::Keyboard,    0x16, false},
    {24, "V",           InputKind::Keyboard,    0x2F, false},
    {25, "W",           InputKind::Keyboard,    0x11, false},
    {26, "X",           InputKind::Keyboard,    0x2D, false},
    {27, "Y",           InputKind::Keyboard,    0x15, false},
    {28, "Z",           InputKind::Keyboard,    0x2C, false},
    {29, "Zero",        InputKind::Keyboard,    0x0B, false},
    {30, "One",         InputKind::Keyboard,    0x02, false},
    {31, "Two",         InputKind::Keyboard,    0x03, false},
    {32, "Three",       InputKind::Keyboard,    0x04, false},
    {33, "Four",        InputKind::Keyboard,    0x05, false},
    {34, "Five",        InputKind::Keyboard,    0x06, false},
    {35, "Six",         InputKind::Keyboard,    0x07, false},
    {36, "Seven",       InputKind::Keyboard,    0x08, false},
    {37, "Eight",       InputKind::Keyboard,    0x09, false},
    {38, "Nine",        InputKind::Keyboard,    0x0A, false},
    {39, "F1",          InputKind::Keyboard,    0x3B, false},
    {40, "F2",          InputKind::Keyboard,    0x3C, false},
    {41, "F3",          InputKind::Keyboard,    0x3D, false},
    {42, "F4",          InputKind::Keyboard,    0x3E, false},
    {43, "F5",          InputKind::Keyboard,    0x3F, false},
    {44, "F6",          InputKind::Keyboard,    0x40, false},
    {45, "F7",          InputKind::Keyboard,    0x41, false},
    {46, "F8",          InputKind::Keyboard,    0x42, false},
    {47, "F9",          InputKind::Keyboard,    0x43, false},
    {48, "F10",         InputKind::Keyboard,    0x44, false},
    {49, "F11",         InputKind::Keyboard,    0x57, false},
    {50, "F12",         InputKind::Keyboard,    0x58, false},
    {51, "Esc",         InputKind::Keyboard,    0x01, false},
    {52, "Tab",         InputKind::Keyboard,    0x0F, false},
    {53, "Caps",        InputKind::Keyboard,    0x3A, false},
    {54, "Shift",       InputKind::Keyboard,    0x2A, false},
    {55, "Ctrl",        InputKind::Keyboard,    0x1D, false},
    {56, "Alt",         InputKind::Keyboard,    0x38, false},
    {57, "RShift",      InputKind::Keyboard,    0x36, false},
    {58, "RCtrl",       InputKind::Keyboard,    0x1D, true},
    {59, "RAlt",        InputKind::Keyboard,    0x38, true},
    {60, "Space",       InputKind::Keyboard,    0x39, false},
    {61, "Enter",       InputKind::Keyboard,    0x1C, false},
    {62, "Backspace",   InputKind::Keyboard,    0x0E, false},
    {63, "Insert",      InputKind::Keyboard,    0x52, true},
    {64, "Delete",      InputKind::Keyboard,    0x53, true},
    {65, "Home",        InputKind::Keyboard,    0x47, true},
    {66, "End",         InputKind::Keyboard,    0x4F, true},
    {67, "PageUp",      InputKind::Keyboard,    0x49, true},
    {68, "PageDown",    InputKind::Keyboard,    0x51, true},
    {69, "Up",          InputKind::Keyboard,    0x48, true},
    {70, "Down",        InputKind::Keyboard,    0x50, true},
    {71, "Left",        InputKind::Keyboard,    0x4B, true},
    {72, "Right",       InputKind::Keyboard,    0x4D, true},
    {73, "PrintScreen", InputKind::Keyboard,    0x37, true},
    {74, ";",           InputKind::Keyboard,    0x27, false},
    {75, "=",           InputKind::Keyboard,    0x0D, false},
    {76, ",",           InputKind::Keyboard,    0x33, false},
    {77, "-",           InputKind::Keyboard,    0x0C, false},
    {78, ".",           InputKind::Keyboard,    0x34, false},
    {79, "/",           InputKind::Keyboard,    0x35, false},
    {80, "`",           InputKind::Keyboard,    0x29, false},
    {81, "[",           InputKind::Keyboard,    0x1A, false},
    {82, "\\",          InputKind::Keyboard,    0x2B, false},
    {83, "]",           InputKind::Keyboard,    0x1B, false},
    {84, "'",           InputKind::Keyboard,    0x28, false},
}};

std::string to_lower_ascii(std::string_view input) {
    std::string out;
    out.reserve(input.size());
    for (unsigned char c : input) {
        out.push_back(static_cast<char>(std::tolower(c)));
    }
    return out;
}

const std::unordered_map<std::string, uint16_t>& spelling_table() {
    static const std::unordered_map<std::string, uint16_t> table = [] {
        std::unordered_map<std::string, uint16_t> map;
        map.reserve(kCanonicalKeyCount + 24);
        for (const auto& b : kBindings) {
            map.emplace(to_lower_ascii(b.canonical_name), b.id);
        }
        auto alias = [&](std::string_view from, std::string_view canonical) {
            auto it = map.find(to_lower_ascii(canonical));
            if (it != map.end()) {
                map.emplace(to_lower_ascii(from), it->second);
            }
        };
        alias("0", "Zero");
        alias("1", "One");
        alias("2", "Two");
        alias("3", "Three");
        alias("4", "Four");
        alias("5", "Five");
        alias("6", "Six");
        alias("7", "Seven");
        alias("8", "Eight");
        alias("9", "Nine");
        alias("lmb", "LB");
        alias("rmb", "RB");
        alias("mmb", "MB");
        alias("escape", "Esc");
        alias("capslock", "Caps");
        alias("lalt", "Alt");
        alias("lctrl", "Ctrl");
        alias("lshift", "Shift");
        alias("altright", "RAlt");
        alias("ctrlright", "RCtrl");
        alias("shiftright", "RShift");
        return map;
    }();
    return table;
}

}  // namespace

std::optional<KeyBinding> lookup_key(std::string_view name) {
    const auto& table = spelling_table();
    auto it = table.find(to_lower_ascii(name));
    if (it == table.end()) {
        return std::nullopt;
    }
    return kBindings[it->second];
}

std::optional<KeyBinding> lookup_key_by_id(uint16_t id) {
    if (id >= kBindings.size()) {
        return std::nullopt;
    }
    return kBindings[id];
}

}  // namespace gamerx::protocol
