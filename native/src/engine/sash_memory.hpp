#pragma once

#include <cstdint>
#include <deque>
#include <string>
#include <vector>

namespace gamerx::engine {

struct SashConfig {
    int32_t max_reasoning_rounds = 15;
    int32_t max_action_frames = 120;
    int32_t n_ctx = 16384;
    int32_t reserve_tokens = 2048;  // headroom for next image + reply
};

struct SashTurn {
    int32_t pos_start = 0;
    int32_t pos_end = 0;
    int32_t used_cells = 0;
    bool has_thought = false;
    std::string thought_text;
};

struct SashEvictionRange {
    int32_t pos_start = 0;
    int32_t pos_end = 0;
};

struct SashMaintenancePlan {
    bool full_sawtooth_reset = false;
    int32_t keep_system_end = 0;
    std::vector<SashEvictionRange> remove_ranges;
    // If can_shift is true, shift positions >= shift_from by shift_delta (negative).
    bool apply_shift = false;
    int32_t shift_from = 0;
    int32_t shift_delta = 0;
    // For M-RoPE sawtooth reset, replay recent thoughts as lightweight text memory.
    std::vector<std::string> replay_thoughts;
};

class SashMemory {
public:
    explicit SashMemory(SashConfig cfg = {});

    void configure(SashConfig cfg);
    void reset();

    bool system_prompt_matches(const std::string& prompt) const;
    void set_system_prefix(const std::string& prompt, int32_t pos_end, int32_t cells);

    void record_turn(const SashTurn& turn);

    // Plan KV eviction/compaction before encoding the next frame.
    // current_pos_max: llama_memory_seq_pos_max(mem, 0) + 1 (next write pos)
    // current_used_cells: llama_memory_seq_used_cells(mem, 0)
    // can_shift: llama_memory_can_shift(mem)
    SashMaintenancePlan plan_before_next_frame(
        int32_t current_pos_max,
        int32_t current_used_cells,
        bool can_shift) const;
    SashMaintenancePlan plan_full_reset() const;

    // Apply the chosen plan to our internal ledger after KV ops succeed.
    void commit_plan(const SashMaintenancePlan& plan, int32_t post_replay_pos_end = -1);

    int32_t system_pos_end() const { return system_pos_end_; }
    int32_t reasoning_rounds() const;
    int32_t action_frames() const { return static_cast<int32_t>(turns_.size()); }
    int32_t next_pos() const { return next_pos_; }
    void set_next_pos(int32_t pos) { next_pos_ = pos; }

private:
    SashConfig cfg_;
    std::string system_prompt_;
    int32_t system_pos_end_ = 0;
    int32_t system_cells_ = 0;
    int32_t retained_prefix_end_ = 0;
    int32_t next_pos_ = 0;
    std::deque<SashTurn> turns_;
    std::deque<std::string> thought_history_;
};

}  // namespace gamerx::engine
