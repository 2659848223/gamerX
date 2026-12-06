#include "engine/sash_memory.hpp"

#include <algorithm>

namespace gamerx::engine {

SashMemory::SashMemory(SashConfig cfg) {
    configure(cfg);
}

void SashMemory::configure(SashConfig cfg) {
    cfg.max_reasoning_rounds = std::max(0, cfg.max_reasoning_rounds);
    cfg_ = cfg;
    while (thought_history_.size() > static_cast<size_t>(cfg_.max_reasoning_rounds)) {
        thought_history_.pop_front();
    }
}

void SashMemory::reset() {
    system_prompt_.clear();
    system_pos_end_ = 0;
    system_cells_ = 0;
    retained_prefix_end_ = 0;
    next_pos_ = 0;
    turns_.clear();
    thought_history_.clear();
}

bool SashMemory::system_prompt_matches(const std::string& prompt) const {
    return system_pos_end_ > 0 && system_prompt_ == prompt;
}

void SashMemory::set_system_prefix(const std::string& prompt, int32_t pos_end, int32_t cells) {
    system_prompt_ = prompt;
    system_pos_end_ = pos_end;
    system_cells_ = cells;
    retained_prefix_end_ = pos_end;
    next_pos_ = pos_end;
    turns_.clear();
    thought_history_.clear();
}

void SashMemory::record_turn(const SashTurn& turn) {
    // Preserve the latest thoughts even after their original KV ranges are evicted.
    const auto max_thoughts = static_cast<size_t>(cfg_.max_reasoning_rounds);
    if (turn.has_thought && !turn.thought_text.empty() && max_thoughts > 0) {
        if (thought_history_.size() == max_thoughts) {
            thought_history_.pop_front();
        }
        thought_history_.push_back(turn.thought_text);
    }
    turns_.push_back(turn);
    if (turn.pos_end > next_pos_) {
        next_pos_ = turn.pos_end;
    }
}

int32_t SashMemory::reasoning_rounds() const {
    int32_t count = 0;
    for (const auto& t : turns_) {
        if (t.has_thought) {
            ++count;
        }
    }
    return count;
}

SashMaintenancePlan SashMemory::plan_full_reset() const {
    SashMaintenancePlan plan;
    plan.full_sawtooth_reset = true;
    plan.keep_system_end = system_pos_end_;
    plan.replay_thoughts.assign(thought_history_.begin(), thought_history_.end());
    return plan;
}

SashMaintenancePlan SashMemory::plan_before_next_frame(
    int32_t current_pos_max,
    int32_t current_used_cells,
    bool can_shift) const {
    SashMaintenancePlan plan;
    if (turns_.empty()) {
        return plan;
    }

    const int32_t safe_budget = std::max(512, cfg_.n_ctx - cfg_.reserve_tokens);
    const bool hit_pos_ceiling = current_pos_max >= safe_budget;

    // For M-RoPE models (can_shift == false), when physical position ceiling is reached,
    // perform a SASH Sawtooth Reset: keep pinned System Prompt [0, system_pos_end_),
    // drop all frame KVs, and replay the last <= max_reasoning_rounds thoughts as compact text.
    if (!can_shift && hit_pos_ceiling) {
        return plan_full_reset();
    }

    // Incremental eviction: trim oldest turns when action_frames >= max_action_frames,
    // reasoning_rounds > max_reasoning_rounds, or used_cells >= safe_budget.
    int32_t remaining_frames = static_cast<int32_t>(turns_.size());
    int32_t remaining_thoughts = reasoning_rounds();
    int32_t est_cells = current_used_cells;

    size_t evict_count = 0;

    while (evict_count < turns_.size() &&
           (remaining_frames >= cfg_.max_action_frames ||
            remaining_thoughts > cfg_.max_reasoning_rounds ||
            est_cells >= safe_budget)) {
        const auto& t = turns_[evict_count];
        plan.remove_ranges.push_back({t.pos_start, t.pos_end});
        est_cells = std::max(system_cells_, est_cells - t.used_cells);
        --remaining_frames;
        if (t.has_thought) {
            --remaining_thoughts;
        }
        ++evict_count;
    }

    if (evict_count > 0 && can_shift && evict_count < turns_.size()) {
        const int32_t first_kept_pos = turns_[evict_count].pos_start;
        if (first_kept_pos > retained_prefix_end_) {
            plan.apply_shift = true;
            plan.shift_from = first_kept_pos;
            plan.shift_delta = retained_prefix_end_ - first_kept_pos;
        }
    }
    return plan;
}

void SashMemory::commit_plan(const SashMaintenancePlan& plan, int32_t post_replay_pos_end) {
    if (plan.full_sawtooth_reset) {
        turns_.clear();
        retained_prefix_end_ = std::max(system_pos_end_, post_replay_pos_end);
        next_pos_ = retained_prefix_end_;
        return;
    }

    const size_t n_remove = std::min(plan.remove_ranges.size(), turns_.size());
    for (size_t i = 0; i < n_remove; ++i) {
        turns_.pop_front();
    }

    if (plan.apply_shift && plan.shift_delta != 0) {
        for (auto& t : turns_) {
            if (t.pos_start >= plan.shift_from) {
                t.pos_start += plan.shift_delta;
                t.pos_end += plan.shift_delta;
            }
        }
        next_pos_ = std::max(retained_prefix_end_, next_pos_ + plan.shift_delta);
    } else if (n_remove > 0 && turns_.empty()) {
        next_pos_ = retained_prefix_end_;
    }
}

}  // namespace gamerx::engine
