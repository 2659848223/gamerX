#include "engine/sash_memory.hpp"
#include "protocol/action_grammar.hpp"
#include "protocol/action_parser.hpp"
#include "protocol/keymap.hpp"

#include <cstdlib>
#include <iostream>
#include <numeric>
#include <string>
#include <string_view>
#include <vector>

namespace {

using namespace gamerx::protocol;

int failures = 0;

void expect(bool cond, std::string_view msg) {
    if (!cond) {
        std::cerr << "[FAIL] " << msg << "\n";
        ++failures;
    }
}

void test_keymap() {
    expect(kCanonicalKeyCount == 85, "canonical key count must be 85");
    for (uint16_t id = 0; id < kCanonicalKeyCount; ++id) {
        auto b = lookup_key_by_id(id);
        expect(b.has_value(), "every key id 0..84 must resolve");
        if (b.has_value()) {
            auto roundtrip = lookup_key(b->canonical_name);
            expect(roundtrip.has_value() && roundtrip->id == id, "canonical name roundtrip");
        }
    }

    auto lmb = lookup_key("LMB");
    expect(lmb.has_value() && lmb->canonical_name == "LB" && lmb->kind == InputKind::MouseLeft,
           "LMB alias -> LB");

    auto esc = lookup_key("escape");
    expect(esc.has_value() && esc->canonical_name == "Esc" && esc->scan_code == 0x01,
           "escape alias -> Esc");

    auto rctrl = lookup_key("ctrlright");
    expect(rctrl.has_value() && rctrl->canonical_name == "RCtrl" && rctrl->extended,
           "ctrlright alias -> RCtrl extended");

    auto unknown = lookup_key("NonExistentKey");
    expect(!unknown.has_value(), "unknown key must return nullopt");
}

void test_action_parser() {
    const std::string_view sample =
        "<|thought_start|>Move forward and turn right.<|thought_end|>"
        "<|action_start|>13 -7 5<|action_sep|>W Shift<|action_sep|>W<|action_sep|>W LMB<|action_end|>";

    auto res = parse_action(sample);
    expect(res.ok, "valid action with thought must parse");
    expect(res.chunk.thought.has_value() && *res.chunk.thought == "Move forward and turn right.",
           "thought extracted cleanly");

    int32_t sum_dx = 0, sum_dy = 0, sum_wheel = 0;
    for (const auto& s : res.chunk.slices) {
        sum_dx += s.dx;
        sum_dy += s.dy;
        sum_wheel += s.wheel;
    }
    expect(sum_dx == 13, "dx conserved across 6 slices");
    expect(sum_dy == -7, "dy conserved across 6 slices");
    expect(sum_wheel == 5, "wheel conserved across supplied slices");
    expect(res.chunk.slices[0].key_ids.size() == 2, "slice 0 has W and Shift");
    expect(res.chunk.slices[2].key_ids.size() == 2, "slice 2 has W and LB");
    expect(res.chunk.slices[3].key_ids.empty(), "omitted trailing slice 3 has no keys");
    expect(res.chunk.slices[3].wheel == 0, "omitted trailing slice 3 has 0 wheel");

    auto bad_missing_end = parse_action("<|action_start|>0 0 0<|action_sep|>W");
    expect(!bad_missing_end.ok, "missing action_end must fail");

    auto bad_key = parse_action("<|action_start|>0 0 0<|action_sep|>HyperKey<|action_end|>");
    expect(!bad_key.ok, "unsupported key must fail");

    auto bad_mouse = parse_action("<|action_start|>99999 0 0<|action_sep|>W<|action_end|>");
    expect(!bad_mouse.ok, "out-of-range mouse delta must fail");

    auto with_think = parse_action(
        "<think>internal qwen scratchpad</think>\n"
        "<|thought_start|>往前走<|thought_end|>"
        "<|action_start|>6 0 0<|action_sep|>W<|action_sep|>W<|action_sep|>W<|action_sep|>W<|action_sep|>W<|action_sep|>W<|action_end|>");
    expect(with_think.ok, "action preceded by <think>...</think> must parse cleanly");
    expect(with_think.chunk.thought.has_value() && *with_think.chunk.thought == "往前走", "thought preserved after <think> strip");
}

void test_action_grammar() {
    using enum ActionMarker;

    ActionGrammar grammar;
    expect(!grammar.accepts("text") && !grammar.accepts("") && !grammar.accepts_marker(ImEnd),
           "only action start or thought start can open a reply");
    expect(grammar.advance_marker(ThoughtStart) && grammar.in_thought(), "thought start enters thought");
    expect(grammar.advance_text("观察位置。") && grammar.advance_text("<|thought_end|>"),
           "ordinary thought bytes are free text, even when they spell a marker");
    expect(grammar.in_thought() && !grammar.accepts_marker(ActionStart) && !grammar.accepts_marker(ActionEnd),
           "registered action markers are illegal inside a thought");
    expect(grammar.advance_marker(ThoughtEnd) && !grammar.in_thought() && !grammar.accepts_text(" "),
           "thought end requires an immediate action start");
    expect(grammar.advance_marker(ActionStart), "action starts after thought end");

    expect(grammar.advance_text("  +12  -") && !grammar.accepts_text(" "),
           "integer pieces may span tokens but sign must be followed by digits");
    auto signed_integer = grammar;
    expect(!grammar.advance_text("34 ?") && grammar == signed_integer,
           "invalid bytes cannot commit a partial token transition");
    expect(grammar.advance_text("34 0 ") && !grammar.accepts_text("1") && grammar.advance_marker(ActionSep),
           "mouse header ends after exactly three integers");

    expect(grammar.advance_text(" W F") && !grammar.accepts_text("00") && grammar.advance_text("12"),
           "digits are legal only as part of a complete canonical key name");
    expect(!grammar.accepts_text("W") && !grammar.accepts_text(" LMB") && !grammar.accepts_text(" 7"),
           "joined key repeats, legacy aliases, and bare digits are rejected");
    expect(grammar.advance_text(" W W   ") && !grammar.accepts_marker(ActionEnd) && grammar.advance_marker(ActionSep),
           "complete space-delimited keys are allowed and early action end is rejected");
    expect(grammar.advance_text("Page") && !grammar.accepts_marker(ActionSep) && grammar.advance_text("Up"),
           "a partial canonical key must be completed before closing its slot");
    expect(grammar.advance_marker(ActionSep) && grammar.advance_marker(ActionSep) &&
           grammar.advance_marker(ActionSep) && grammar.advance_marker(ActionSep),
           "empty slots are permitted");
    expect(!grammar.accepts_marker(ActionSep) && grammar.advance_text(" \\ ;") &&
           grammar.advance_marker(ActionEnd) && grammar.complete(),
           "sixth slot accepts canonical punctuation and must close the action");
    expect(!grammar.accepts_text("x") && grammar.advance_marker(ImEnd) && grammar.advance_text("\r\n"),
           "only the official chat terminator and line breaks may follow the action");
}

void test_sash_memory() {
    using namespace gamerx::engine;

    // 1. 1D-RoPE shifting compaction when action_frames hits cap.
    SashConfig cfg;
    cfg.max_reasoning_rounds = 3;
    cfg.max_action_frames = 4;
    cfg.n_ctx = 4096;
    cfg.reserve_tokens = 512;

    SashMemory mem(cfg);
    mem.set_system_prefix("sys", 100, 100);
    expect(mem.system_prompt_matches("sys"), "system prompt pinned");
    expect(!mem.system_prompt_matches("other"), "changed prompt must not match");

    int32_t pos = 100;
    for (int i = 0; i < 4; ++i) {
        SashTurn t;
        t.pos_start = pos;
        t.pos_end = pos + 50;
        t.used_cells = 50;
        t.has_thought = (i % 2 == 0);
        if (t.has_thought) t.thought_text = "thought-" + std::to_string(i);
        mem.record_turn(t);
        pos += 50;
    }
    expect(mem.action_frames() == 4, "recorded 4 frames");
    expect(mem.reasoning_rounds() == 2, "recorded 2 reasoning rounds");

    auto shift_plan = mem.plan_before_next_frame(pos, pos, /*can_shift=*/true);
    expect(!shift_plan.full_sawtooth_reset, "1D RoPE should use incremental shift");
    expect(shift_plan.remove_ranges.size() == 1, "should evict 1 oldest frame");
    expect(shift_plan.apply_shift && shift_plan.shift_delta == -50, "shift delta == -50");
    mem.commit_plan(shift_plan);
    expect(mem.action_frames() == 3, "3 frames remain after eviction");
    expect(mem.next_pos() == 250, "next_pos compacted to 250");
    auto forced = mem.plan_full_reset();
    expect(forced.full_sawtooth_reset, "explicit recovery plans a full reset");
    expect(forced.keep_system_end == 100, "explicit recovery preserves system prefix");
    expect(forced.replay_thoughts == std::vector<std::string>{"thought-0", "thought-2"},
           "recap includes thoughts from evicted frames");

    // 2. M-RoPE (can_shift == false) Sawtooth Reset at context ceiling.
    SashMemory mrope(cfg);
    mrope.set_system_prefix("sys", 100, 100);
    pos = 100;
    for (int i = 0; i < 5; ++i) {
        SashTurn t;
        t.pos_start = pos;
        t.pos_end = pos + 700;
        t.used_cells = 700;
        t.has_thought = true;
        t.thought_text = "plan-" + std::to_string(i);
        mrope.record_turn(t);
        pos += 700;
    }
    auto saw = mrope.plan_before_next_frame(pos, pos, /*can_shift=*/false);
    expect(saw.full_sawtooth_reset, "M-RoPE at pos ceiling triggers sawtooth reset");
    expect(saw.keep_system_end == 100, "system prompt prefix preserved");
    expect(saw.replay_thoughts == std::vector<std::string>{"plan-2", "plan-3", "plan-4"},
           "replays most recent thoughts in order up to max_reasoning_rounds");
    mrope.commit_plan(saw, 160);
    expect(mrope.action_frames() == 0, "frame turns cleared after sawtooth reset");
    expect(mrope.next_pos() == 160, "next_pos set to post-replay position");
    mrope.commit_plan(mrope.plan_before_next_frame(160, 160, /*can_shift=*/false));
    expect(mrope.next_pos() == 160, "no-op maintenance keeps the post-replay cursor");

    mrope.record_turn({160, 200, 40, true, "plan-5"});
    mrope.record_turn({200, 3600, 3400, false, {}});
    auto repeated = mrope.plan_before_next_frame(3600, 3600, /*can_shift=*/false);
    expect(repeated.full_sawtooth_reset, "repeated position pressure triggers another reset");
    expect(repeated.replay_thoughts == std::vector<std::string>{"plan-3", "plan-4", "plan-5"},
           "repeated reset preserves the bounded chronological recap");
    mrope.commit_plan(repeated, 170);
    expect(mrope.plan_full_reset().replay_thoughts == repeated.replay_thoughts,
           "explicit recovery retains the recap even with no action frames");

    mrope.set_system_prefix("new system prompt", 80, 80);
    expect(mrope.plan_full_reset().replay_thoughts.empty(), "a new system prompt clears the recap");
}

}  // namespace

int main() {
    test_keymap();
    test_action_parser();
    test_action_grammar();
    test_sash_memory();
    if (failures > 0) {
        std::cerr << failures << " test(s) failed.\n";
        return EXIT_FAILURE;
    }
    std::cout << "All gamerx protocol tests passed!\n";
    return EXIT_SUCCESS;
}
