#include "engine/lumine_engine.hpp"
#include "engine/gpu_sample_token_only.hpp"
#include "protocol/action_grammar.hpp"
#include "protocol/keymap.hpp"

#include <algorithm>
#include <array>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstring>
#include <limits>
#include <memory>
#include <optional>
#include <sstream>
#include <thread>
#include <unordered_set>
#include <vector>

#include "ggml.h"
#include "ggml-backend.h"
#include "llama.h"
#include "mtmd-helper.h"
#include "mtmd.h"

namespace gamerx::engine {

constexpr std::array<std::string_view, 5> kGrammarMarkers = {
    "<|action_start|>", "<|action_sep|>", "<|action_end|>", "<|thought_start|>", "<|thought_end|>"
};

struct ActionGrammarGpuState {
    struct BodyToken {
        llama_token id;
        std::string bytes;
    };
    struct MaskInput {
        ggml_tensor* tensor = nullptr;
        std::optional<protocol::ActionGrammar> uploaded;
    };

    int32_t n_vocab = 0;
    bool configured = false;
    std::array<llama_token, kGrammarMarkers.size()> marker_ids{};
    std::vector<llama_token> end_tokens;
    std::vector<BodyToken> body_tokens;
    std::vector<float> mask;

    protocol::ActionGrammar fsm;
    protocol::ActionGrammar spec_fsm;
    bool has_spec_fsm = false;
    std::vector<MaskInput> main_inputs;
    MaskInput mtp_input;

    void build_mask(const protocol::ActionGrammar& state) {
        constexpr float blocked = -1e30f;
        const bool thought = state.in_thought();
        const bool free = !configured || state.complete();
        std::fill(mask.begin(), mask.end(), free || thought ? 0.0f : blocked);
        if (free) {
            return;
        }
        if (thought) {
            for (const auto token : end_tokens) {
                mask[token] = blocked;
            }
        } else {
            for (const auto& token : body_tokens) {
                if (state.accepts(token.bytes)) {
                    mask[token.id] = 0.0f;
                }
            }
        }
        for (size_t i = 0; i < kGrammarMarkers.size(); ++i) {
            mask[marker_ids[i]] = state.accepts(kGrammarMarkers[i]) ? 0.0f : blocked;
        }
    }

    void upload(MaskInput& input, const protocol::ActionGrammar& state) {
        if (!input.tensor || !input.tensor->buffer || input.uploaded == state) {
            return;
        }
        build_mask(state);
        ggml_backend_tensor_set(input.tensor, mask.data(), 0, ggml_nbytes(input.tensor));
        input.uploaded = state;
    }
};

namespace {

constexpr int32_t kMaxReplyTokens = 1024;
constexpr llama_state_seq_flags kSystemCheckpointFlags =
    LLAMA_STATE_SEQ_FLAGS_PARTIAL_ONLY | LLAMA_STATE_SEQ_FLAGS_ON_DEVICE;

using Clock = std::chrono::steady_clock;

double elapsed_ms(Clock::time_point start) {
    return std::chrono::duration<double, std::milli>(Clock::now() - start).count();
}

struct ActionGrammarBinding {
    ActionGrammarGpuState* state = nullptr;
    bool is_mtp = false;
};

void action_grammar_apply_cpu(llama_sampler* smpl, llama_token_data_array* cur_p) {
    auto* bind = static_cast<ActionGrammarBinding*>(smpl->ctx);
    auto* st = bind ? bind->state : nullptr;
    if (!st || !st->configured || !cur_p || cur_p->size == 0) {
        return;
    }
    st->build_mask(st->fsm);
    const auto& mask = st->mask;
    const size_t n = mask.size();
    size_t legal = 0;
    for (size_t i = 0; i < cur_p->size; ++i) {
        const llama_token id = cur_p->data[i].id;
        if (id >= 0 && static_cast<size_t>(id) < n && mask[id] == 0.0f) {
            ++legal;
        }
    }
    if (legal == 0) return;
    for (size_t i = 0; i < cur_p->size; ++i) {
        const llama_token id = cur_p->data[i].id;
        if (id < 0 || static_cast<size_t>(id) >= n || mask[id] < -1e10f) {
            cur_p->data[i].logit = -std::numeric_limits<float>::infinity();
        }
    }
}

bool action_grammar_backend_init(
    llama_sampler* smpl,
    ggml_backend_buffer_type_t /*buft*/,
    uint32_t /*n_outputs_max_per_seq*/) {
    auto* bind = static_cast<ActionGrammarBinding*>(smpl->ctx);
    return bind && bind->state && bind->state->n_vocab > 0;
}

void action_grammar_backend_apply(
    llama_sampler* smpl,
    ggml_context* ctx,
    ggml_cgraph* /*gf*/,
    llama_sampler_data* data) {
    auto* bind = static_cast<ActionGrammarBinding*>(smpl->ctx);
    auto* st = bind ? bind->state : nullptr;
    if (!st || !data || !data->logits) return;

    if (bind->is_mtp) {
        auto*& input = st->mtp_input.tensor;
        if (!input) {
            input = ggml_new_tensor_1d(ctx, GGML_TYPE_F32, data->logits->ne[0]);
            ggml_set_name(input, "gx_action_mask_mtp");
            ggml_set_input(input);
        }
        data->logits = ggml_add(ctx, data->logits, input);
        return;
    }

    // Allocate an independent GPU mask input tensor per output slot (row 0 = current FSM, row 1 = speculative FSM).
    const size_t slot = st->main_inputs.size();
    ggml_tensor* inp = ggml_new_tensor_1d(ctx, GGML_TYPE_F32, data->logits->ne[0]);
    ggml_format_name(inp, "gx_action_mask_%zu", slot);
    ggml_set_input(inp);
    st->main_inputs.push_back({inp, std::nullopt});
    data->logits = ggml_add(ctx, data->logits, inp);
}

void action_grammar_backend_set_input(llama_sampler* smpl) {
    auto* bind = static_cast<ActionGrammarBinding*>(smpl->ctx);
    auto* st = bind ? bind->state : nullptr;
    if (!st) return;

    if (bind->is_mtp) {
        st->upload(st->mtp_input, st->fsm);
        return;
    }

    for (size_t slot = 0; slot < st->main_inputs.size(); ++slot) {
        const auto& state = (slot == 1 && st->has_spec_fsm) ? st->spec_fsm : st->fsm;
        st->upload(st->main_inputs[slot], state);
    }
}

void action_grammar_backend_reset(llama_sampler* smpl) {
    auto* bind = static_cast<ActionGrammarBinding*>(smpl->ctx);
    auto* st = bind ? bind->state : nullptr;
    if (!st) return;
    if (bind->is_mtp) {
        st->mtp_input = {};
    } else {
        st->main_inputs.clear();
    }
}

void action_grammar_free(llama_sampler* smpl) {
    delete static_cast<ActionGrammarBinding*>(smpl->ctx);
    smpl->ctx = nullptr;
}

llama_sampler_i kActionGrammarIface = {
    /* .name              = */ [](const llama_sampler*) { return "lumine2-action-grammar-gpu"; },
    /* .accept            = */ nullptr,
    /* .apply             = */ action_grammar_apply_cpu,
    /* .reset             = */ nullptr,
    /* .clone             = */ nullptr,
    /* .free              = */ action_grammar_free,
    /* .backend_init      = */ action_grammar_backend_init,
    /* .backend_accept    = */ nullptr,
    /* .backend_apply     = */ action_grammar_backend_apply,
    /* .backend_set_input = */ action_grammar_backend_set_input,
    /* .backend_reset     = */ action_grammar_backend_reset,
    /* .copy_state        = */ nullptr,
};

}  // namespace

void LumineEngine::ensure_backend_initialized() {
    static std::once_flag flag;
    std::call_once(flag, [] {
        ggml_backend_load_all();
        llama_backend_init();
    });
}

std::string LumineEngine::backend_info() {
    ensure_backend_initialized();
    std::ostringstream oss;
    oss << "llama.cpp embedded | devices=" << ggml_backend_dev_count();
    for (size_t i = 0; i < ggml_backend_dev_count(); ++i) {
        ggml_backend_dev_t dev = ggml_backend_dev_get(i);
        if (!dev) {
            continue;
        }
        size_t free_b = 0, total_b = 0;
        ggml_backend_dev_memory(dev, &free_b, &total_b);
        oss << " | [" << ggml_backend_dev_name(dev) << ": "
            << ggml_backend_dev_description(dev)
            << ", " << (total_b / (1024ULL * 1024ULL)) << " MiB]";
    }
    return oss.str();
}

LumineEngine::LumineEngine() {
    ensure_backend_initialized();
}

LumineEngine::~LumineEngine() {
    unload_model();
}

bool LumineEngine::abort_trampoline(void* user_data) {
    auto* self = static_cast<LumineEngine*>(user_data);
    return self && self->abort_requested_.load(std::memory_order_relaxed);
}

bool LumineEngine::load_model(
    const std::string& model_path,
    const std::string& mmproj_path,
    int32_t n_gpu_layers,
    int32_t n_ctx,
    bool flash_attn,
    std::string& error_out) {
    ensure_backend_initialized();
    std::lock_guard<std::mutex> lock(mu_);
    model_loaded_.store(false, std::memory_order_release);
    mtp_device_rows_ = false;
    sash_rebuild_needed_ = false;
    system_checkpoint_.clear();

    if (ctx_) llama_set_sampler(ctx_, 0, nullptr);
    if (ctx_mtp_) llama_set_sampler(ctx_mtp_, 0, nullptr);
    if (gpu_sampler_) { llama_sampler_free(gpu_sampler_); gpu_sampler_ = nullptr; }
    if (gpu_mtp_sampler_) { llama_sampler_free(gpu_mtp_sampler_); gpu_mtp_sampler_ = nullptr; }
    delete grammar_state_;
    grammar_state_ = nullptr;

    if (mtmd_) {
        mtmd_free(mtmd_);
        mtmd_ = nullptr;
    }
    if (ctx_mtp_) {
        llama_free(ctx_mtp_);
        ctx_mtp_ = nullptr;
    }
    if (ctx_) {
        llama_free(ctx_);
        ctx_ = nullptr;
    }
    if (model_) {
        llama_model_free(model_);
        model_ = nullptr;
    }

    abort_requested_.store(false, std::memory_order_release);

    llama_model_params mparams = llama_model_default_params();
    mparams.n_gpu_layers = n_gpu_layers;
    mparams.load_mtp = true;

    model_ = llama_model_load_from_file(model_path.c_str(), mparams);
    if (!model_) {
        error_out = "Failed to load GGUF model: " + model_path;
        return false;
    }

    n_ctx_ = n_ctx > 0 ? n_ctx : 16384;
    n_batch_ = 1024;
    n_embd_ = llama_model_n_embd_out(model_);
    const bool has_mtp = llama_model_n_layer_nextn(model_) > 0;

    llama_context_params cparams = llama_context_default_params();
    cparams.n_ctx = static_cast<uint32_t>(n_ctx_);
    cparams.n_batch = static_cast<uint32_t>(n_batch_);
    cparams.n_ubatch = 512;
    cparams.n_rs_seq = has_mtp ? 4u : 0u;
    cparams.n_outputs_max_per_seq = has_mtp ? 2u : 1u;
    cparams.n_threads = static_cast<int32_t>(std::max(1u, std::thread::hardware_concurrency() / 2));
    cparams.n_threads_batch = cparams.n_threads;
    cparams.flash_attn_type = flash_attn ? LLAMA_FLASH_ATTN_TYPE_ENABLED : LLAMA_FLASH_ATTN_TYPE_AUTO;
    cparams.abort_callback = &LumineEngine::abort_trampoline;
    cparams.abort_callback_data = this;

    ctx_ = llama_init_from_model(model_, cparams);
    if (!ctx_) {
        llama_model_free(model_);
        model_ = nullptr;
        error_out = "Failed to initialize llama_context";
        return false;
    }
    n_batch_ = static_cast<int32_t>(llama_n_batch(ctx_));

    if (has_mtp) {
        llama_context_params mctx_params = llama_context_default_params();
        mctx_params.ctx_type = LLAMA_CONTEXT_TYPE_MTP;
        // The draft sees only the generated suffix of a single turn.
        mctx_params.n_ctx = static_cast<uint32_t>(std::min(n_ctx_, kMaxReplyTokens));
        mctx_params.n_batch = 64;
        mctx_params.n_ubatch = 64;
        mctx_params.n_rs_seq = 0;
        mctx_params.n_threads = cparams.n_threads;
        mctx_params.n_threads_batch = cparams.n_threads;
        mctx_params.flash_attn_type = cparams.flash_attn_type;
        mctx_params.abort_callback = &LumineEngine::abort_trampoline;
        mctx_params.abort_callback_data = this;

        ctx_mtp_ = llama_init_from_model(model_, mctx_params);
        if (ctx_mtp_) {
            llama_set_embeddings_nextn(ctx_, true, /*masked*/ false);
            mtp_device_rows_ = n_gpu_layers != 0 &&
                llama_set_embeddings_nextn_dev(ctx_, true) && llama_set_ctx_state_src(ctx_mtp_, ctx_);
            if (!mtp_device_rows_) {
                llama_set_ctx_state_src(ctx_mtp_, nullptr);
                llama_set_embeddings_nextn_dev(ctx_, false);
                llama_set_embeddings_nextn(ctx_, true, /*masked*/ true);
            }
        }
    }

    if (!mmproj_path.empty()) {
        mtmd_context_params vparams = mtmd_context_params_default();
        vparams.use_gpu = (n_gpu_layers != 0);
        vparams.print_timings = false;
        vparams.n_threads = cparams.n_threads;
        vparams.flash_attn_type = cparams.flash_attn_type;
        vparams.warmup = false;

        mtmd_ = mtmd_init_from_file(mmproj_path.c_str(), model_, vparams);
        if (!mtmd_) {
            if (ctx_mtp_) {
                llama_free(ctx_mtp_);
                ctx_mtp_ = nullptr;
            }
            llama_free(ctx_);
            ctx_ = nullptr;
            llama_model_free(model_);
            model_ = nullptr;
            error_out = "Failed to load vision projector (mmproj): " + mmproj_path;
            return false;
        }
    }

    SashConfig scfg;
    scfg.n_ctx = n_ctx_;
    sash_.configure(scfg);
    sash_.reset();
    steps_since_thought_ = 0;
    total_turns_ = 0;
    last_kv_cells_.store(0, std::memory_order_release);
    sash_reasoning_rounds_.store(0, std::memory_order_release);
    sash_action_frames_.store(0, std::memory_order_release);

    // Only pieces composed of action bytes can participate in a body transition.
    const llama_vocab* vocab = llama_model_get_vocab(model_);
    const int32_t n_vocab = llama_vocab_n_tokens(vocab);
    grammar_state_ = new ActionGrammarGpuState();
    grammar_state_->n_vocab = n_vocab;
    grammar_state_->mask.resize(static_cast<size_t>(n_vocab));
    grammar_state_->configured = true;
    for (size_t i = 0; i < kGrammarMarkers.size(); ++i) {
        const auto marker = kGrammarMarkers[i];
        auto& id = grammar_state_->marker_ids[i];
        if (llama_tokenize(vocab, marker.data(), static_cast<int32_t>(marker.size()), &id, 1, false, true) != 1) {
            grammar_state_->configured = false;
        }
    }

    std::array<bool, 256> action_bytes{};
    for (const unsigned char byte : std::string_view("0123456789+- ")) {
        action_bytes[byte] = true;
    }
    for (uint16_t k = 0; k < protocol::kCanonicalKeyCount; ++k) {
        if (const auto binding = protocol::lookup_key_by_id(k)) {
            for (const unsigned char byte : binding->canonical_name) {
                action_bytes[byte] = true;
            }
        }
    }

    char piece[256];
    for (int32_t id = 0; id < n_vocab; ++id) {
        if (llama_vocab_is_eog(vocab, id)) {
            grammar_state_->end_tokens.push_back(id);
        }
        const int32_t len = llama_token_to_piece(vocab, id, piece, sizeof(piece), 0, true);
        if (len > 0 && std::all_of(piece, piece + len, [&](unsigned char byte) { return action_bytes[byte]; })) {
            grammar_state_->body_tokens.push_back({id, std::string(piece, static_cast<size_t>(len))});
        }
    }

    auto sp = llama_sampler_chain_default_params();
    gpu_sampler_ = llama_sampler_chain_init(sp);
    llama_sampler_chain_add(gpu_sampler_, llama_sampler_init(&kActionGrammarIface, new ActionGrammarBinding{grammar_state_, false}));
    llama_sampler_chain_add(gpu_sampler_, llama_sampler_init_top_p(0.95f, 1));
    llama_sampler_chain_add(gpu_sampler_, llama_sampler_init_dist(rng_seed_++));
    llama_sampler_chain_add(gpu_sampler_, make_gpu_sample_token_only_sampler());
    llama_set_sampler(ctx_, 0, gpu_sampler_);

    if (ctx_mtp_) {
        gpu_mtp_sampler_ = llama_sampler_chain_init(sp);
        llama_sampler_chain_add(gpu_mtp_sampler_, llama_sampler_init(&kActionGrammarIface, new ActionGrammarBinding{grammar_state_, true}));
        llama_sampler_chain_add(gpu_mtp_sampler_, llama_sampler_init_greedy());
        llama_sampler_chain_add(gpu_mtp_sampler_, make_gpu_sample_token_only_sampler());
        llama_set_sampler(ctx_mtp_, 0, gpu_mtp_sampler_);
    }

    model_loaded_.store(true, std::memory_order_release);
    state_.store(GX_STATE_IDLE, std::memory_order_release);
    return true;
}

void LumineEngine::unload_model() {
    abort_requested_.store(true, std::memory_order_release);
    std::lock_guard<std::mutex> lock(mu_);
    model_loaded_.store(false, std::memory_order_release);
    mtp_device_rows_ = false;
    sash_rebuild_needed_ = false;
    system_checkpoint_.clear();
    if (ctx_) llama_set_sampler(ctx_, 0, nullptr);
    if (ctx_mtp_) llama_set_sampler(ctx_mtp_, 0, nullptr);
    if (gpu_sampler_) { llama_sampler_free(gpu_sampler_); gpu_sampler_ = nullptr; }
    if (gpu_mtp_sampler_) { llama_sampler_free(gpu_mtp_sampler_); gpu_mtp_sampler_ = nullptr; }
    delete grammar_state_;
    grammar_state_ = nullptr;
    if (mtmd_) {
        mtmd_free(mtmd_);
        mtmd_ = nullptr;
    }
    if (ctx_mtp_) {
        llama_free(ctx_mtp_);
        ctx_mtp_ = nullptr;
    }
    if (ctx_) {
        llama_free(ctx_);
        ctx_ = nullptr;
    }
    if (model_) {
        llama_model_free(model_);
        model_ = nullptr;
    }
    sash_.reset();
    steps_since_thought_ = 0;
    total_turns_ = 0;
    {
        std::lock_guard<std::mutex> dlock(director_mu_);
        pending_director_.clear();
    }
    last_inference_ms_.store(0.0, std::memory_order_release);
    last_capture_ms_.store(0.0, std::memory_order_release);
    last_kv_cells_.store(0, std::memory_order_release);
    sash_reasoning_rounds_.store(0, std::memory_order_release);
    sash_action_frames_.store(0, std::memory_order_release);
    state_.store(GX_STATE_IDLE, std::memory_order_release);
}

bool LumineEngine::is_model_loaded() const {
    return model_loaded_.load(std::memory_order_acquire);
}

bool LumineEngine::reset_session() {
    std::lock_guard<std::mutex> lock(mu_);
    if (!ctx_) {
        return false;
    }
    llama_memory_t mem = llama_get_memory(ctx_);
    if (mem) {
        llama_memory_clear(mem, true);
    }
    if (ctx_mtp_) {
        if (llama_memory_t mmem = llama_get_memory(ctx_mtp_)) {
            llama_memory_clear(mmem, false);
        }
    }
    sash_rebuild_needed_ = false;
    system_checkpoint_.clear();
    sash_.reset();
    steps_since_thought_ = 0;
    total_turns_ = 0;
    last_kv_cells_.store(0, std::memory_order_release);
    sash_reasoning_rounds_.store(0, std::memory_order_release);
    sash_action_frames_.store(0, std::memory_order_release);
    {
        std::lock_guard<std::mutex> dlock(director_mu_);
        pending_director_.clear();
    }
    return true;
}

void LumineEngine::inject_director(const std::string& instruction) {
    std::lock_guard<std::mutex> dlock(director_mu_);
    pending_director_ = instruction;
}

void LumineEngine::emergency_stop() {
    abort_requested_.store(true, std::memory_order_release);
    state_.store(GX_STATE_EMERGENCY_STOP, std::memory_order_release);
}

bool LumineEngine::eval_text_tokens(
    const std::string& text,
    bool add_special,
    bool logits_last,
    int32_t& n_past,
    std::string& error_out) {
    const llama_vocab* vocab = llama_model_get_vocab(model_);
    int32_t n_tok = -llama_tokenize(
        vocab, text.c_str(), static_cast<int32_t>(text.size()),
        nullptr, 0, add_special, true);
    if (n_tok <= 0) {
        return true;
    }
    std::vector<llama_token> tokens(static_cast<size_t>(n_tok));
    if (llama_tokenize(
            vocab, text.c_str(), static_cast<int32_t>(text.size()),
            tokens.data(), n_tok, add_special, true) < 0) {
        error_out = "llama_tokenize failed";
        return false;
    }

    int32_t offset = 0;
    while (offset < n_tok) {
        if (abort_requested_.load(std::memory_order_relaxed)) {
            error_out = "aborted";
            return false;
        }
        const int32_t chunk = std::min(n_batch_, n_tok - offset);
        llama_batch batch = llama_batch_init(chunk, 0, 1);
        for (int32_t i = 0; i < chunk; ++i) {
            batch.token[i] = tokens[static_cast<size_t>(offset + i)];
            batch.pos[i] = n_past + i;
            batch.n_seq_id[i] = 1;
            batch.seq_id[i][0] = 0;
            batch.logits[i] = (logits_last && (offset + i == n_tok - 1)) ? 1 : 0;
        }
        batch.n_tokens = chunk;
        const int rc = llama_decode(ctx_, batch);
        llama_batch_free(batch);
        if (rc != 0) {
            error_out = (rc == 2) ? "decode aborted" : "llama_decode failed during text prefill";
            return false;
        }
        n_past += chunk;
        offset += chunk;
    }
    return true;
}

bool LumineEngine::eval_system_prefix(
    const std::string& system_prompt, int32_t& n_past, std::string& error_out) {
    system_checkpoint_.clear();
    const std::string sys_block = "<|im_start|>system\n" + system_prompt + "<|im_end|>\n";
    if (!eval_text_tokens(sys_block, true, false, n_past, error_out)) {
        return false;
    }

    char arch[32]{};
    llama_model_meta_val_str(model_, "general.architecture", arch, sizeof(arch));
    if (std::string_view(arch) == "qwen35" && llama_model_is_hybrid(model_)) {
        // Qwen3.5 has full attention. A partial snapshot stores only the GDN state.
        system_checkpoint_.resize(llama_state_seq_get_size_ext(ctx_, 0, kSystemCheckpointFlags));
        if (!system_checkpoint_.empty() &&
            llama_state_seq_get_data_ext(ctx_, system_checkpoint_.data(), system_checkpoint_.size(),
                0, kSystemCheckpointFlags) != system_checkpoint_.size()) {
            system_checkpoint_.clear();
        }
    }
    return true;
}

void LumineEngine::rollback_turn(int32_t start_pos) {
    llama_memory_t mem = llama_get_memory(ctx_);
    if (!mem || !llama_memory_seq_rm(mem, 0, start_pos, -1) ||
        llama_memory_seq_pos_max(mem, 0) + 1 != start_pos) {
        // The recurrent snapshots only cover the most recent microbatch.
        sash_rebuild_needed_ = true;
    }
}

bool LumineEngine::apply_sash_maintenance(const std::string& system_prompt, std::string& error_out) {
    llama_memory_t mem = llama_get_memory(ctx_);
    if (!mem) {
        return true;
    }
    const int32_t next_pos = llama_memory_seq_pos_max(mem, 0) + 1;
    auto plan = sash_rebuild_needed_ || next_pos != sash_.next_pos()
        ? sash_.plan_full_reset()
        : sash_.plan_before_next_frame(next_pos, llama_memory_seq_used_cells(mem, 0), llama_memory_can_shift(mem));
    if (!plan.remove_ranges.empty() && plan.remove_ranges.size() == static_cast<size_t>(sash_.action_frames())) {
        plan = sash_.plan_full_reset();
    }
    for (const auto& range : plan.remove_ranges) {
        if (!llama_memory_seq_rm(mem, 0, range.pos_start, range.pos_end)) {
            sash_rebuild_needed_ = true;
            break;
        }
    }
    if (!plan.full_sawtooth_reset && !sash_rebuild_needed_) {
        if (plan.apply_shift && plan.shift_delta != 0) {
            llama_memory_seq_add(mem, 0, plan.shift_from, -1, plan.shift_delta);
        }
        if (llama_memory_seq_pos_max(mem, 0) + 1 == next_pos + plan.shift_delta) {
            sash_.commit_plan(plan);
            return true;
        }
    }
    if (!plan.full_sawtooth_reset) {
        plan = sash_.plan_full_reset();
    }

    sash_rebuild_needed_ = true;
    int32_t n_past = plan.keep_system_end;
    const bool restored = !system_checkpoint_.empty() &&
        llama_state_seq_set_data_ext(ctx_, system_checkpoint_.data(), system_checkpoint_.size(),
            0, kSystemCheckpointFlags) == system_checkpoint_.size() &&
        llama_memory_seq_rm(mem, 0, n_past, -1) &&
        llama_memory_seq_pos_max(mem, 0) + 1 == n_past &&
        llama_memory_seq_used_cells(mem, 0) == n_past;
    if (!restored) {
        llama_synchronize(ctx_);
        llama_memory_clear(mem, true);
        n_past = 0;
        if (!eval_system_prefix(system_prompt, n_past, error_out)) {
            return false;
        }
        if (n_past != plan.keep_system_end) {
            error_out = "SASH system prefix position changed during recovery";
            system_checkpoint_.clear();
            return false;
        }
    }

    // Leave room for a new image and reply even when the retained thoughts were long.
    const int32_t recap_budget = std::min(n_ctx_ / 4, n_ctx_ - n_past - SashConfig{}.reserve_tokens);
    const auto* vocab = llama_model_get_vocab(model_);
    std::string recap;
    std::string thought_lines;
    for (auto it = plan.replay_thoughts.rbegin(); it != plan.replay_thoughts.rend() && recap_budget > 0; ++it) {
        std::string lines = "- " + *it + "\n" + thought_lines;
        std::string candidate = "<|im_start|>user\nRecent thoughts:\n" + lines + "<|im_end|>\n";
        const int32_t count = -llama_tokenize(vocab, candidate.data(), static_cast<int32_t>(candidate.size()),
            nullptr, 0, false, true);
        if (count > recap_budget) {
            break;
        }
        thought_lines = std::move(lines);
        recap = std::move(candidate);
    }
    if (!recap.empty() && !eval_text_tokens(recap, false, false, n_past, error_out)) {
        return false;
    }
    llama_synchronize(ctx_);
    if (llama_memory_seq_pos_max(mem, 0) + 1 != n_past) {
        error_out = "SASH cache position does not match the replayed prefix";
        return false;
    }
    sash_.commit_plan(plan, n_past);
    sash_rebuild_needed_ = false;
    return true;
}

InferResult LumineEngine::infer_rgb720(
    const std::string& system_prompt,
    const uint8_t* rgb_data,
    uint32_t width,
    uint32_t height,
    int32_t max_tokens,
    int32_t reasoning_mode) {
    InferResult out;
    if (!rgb_data || width == 0 || height == 0) {
        out.error = "Invalid RGB frame buffer";
        return out;
    }

    const auto lock_started = Clock::now();
    std::lock_guard<std::mutex> lock(mu_);
    out.timing.lock_wait_ms = elapsed_ms(lock_started);
    if (!model_ || !ctx_ || !mtmd_) {
        out.error = "Model and vision projector (mmproj) must be loaded before inference";
        return out;
    }

    abort_requested_.store(false, std::memory_order_release);
    const auto t0 = Clock::now();
    const auto finish = [&]() -> InferResult {
        out.inference_ms = elapsed_ms(t0);
        last_inference_ms_.store(out.inference_ms, std::memory_order_release);
        return std::move(out);
    };

    llama_memory_t mem = llama_get_memory(ctx_);

    // 1. Ensure pinned System Prompt prefix matches.
    if (!sash_.system_prompt_matches(system_prompt)) {
        if (mem) {
            llama_synchronize(ctx_);
            llama_memory_clear(mem, true);
        }
        sash_.reset();
        sash_rebuild_needed_ = false;
        steps_since_thought_ = 0;
        total_turns_ = 0;
        last_kv_cells_.store(0, std::memory_order_release);
        sash_reasoning_rounds_.store(0, std::memory_order_release);
        sash_action_frames_.store(0, std::memory_order_release);
        int32_t sys_past = 0;
        const auto prefix_started = Clock::now();
        const bool ok = eval_system_prefix(system_prompt, sys_past, out.error);
        llama_synchronize(ctx_);
        out.timing.prefill_ms += elapsed_ms(prefix_started);
        if (!ok) {
            return finish();
        }
        const int32_t sys_cells = mem ? llama_memory_seq_used_cells(mem, 0) : sys_past;
        sash_.set_system_prefix(system_prompt, sys_past, sys_cells);
    }

    // 2. Run SASH eviction / sawtooth compaction if needed.
    const auto sash_started = Clock::now();
    const bool maintained = apply_sash_maintenance(system_prompt, out.error);
    out.timing.sash_maintenance_ms = elapsed_ms(sash_started);
    if (!maintained) {
        return finish();
    }

    // 3. Build current frame user turn + optional director hot-injection.
    std::string director;
    {
        std::lock_guard<std::mutex> dlock(director_mu_);
        if (!pending_director_.empty()) {
            director = std::move(pending_director_);
            pending_director_.clear();
        }
    }

    bool is_reasoning_mode = true;
    if (reasoning_mode == 0) {
        is_reasoning_mode = false;
    } else if (reasoning_mode > 0) {
        is_reasoning_mode = true;
    } else {
        // Fallback when explicit reasoning_mode is not provided: inspect ONLY the mode declaration section,
        // never the full prompt (which documents both Instant and Adaptive Thinking rules!).
        const size_t mode_pos = system_prompt.rfind("\xE8\xBF\x90\xE8\xA1\x8C\xE6\xA8\xA1\xE5\xBC\x8F**");
        if (mode_pos != std::string::npos) {
            const size_t tail_start = mode_pos + 14;
            const std::string tail = system_prompt.substr(tail_start, 64);
            if (tail.find("Instant") != std::string::npos &&
                (tail.find("Adaptive Thinking") == std::string::npos ||
                 tail.find("Instant") < tail.find("Adaptive Thinking"))) {
                is_reasoning_mode = false;
            }
        } else if (system_prompt.find("Mode: Instant") != std::string::npos) {
            is_reasoning_mode = false;
        }
    }

    // Official Lumine 2 FORCE_THINKING_STEPS=120 + first-frame initial plan + director injection.
    const bool force_thought =
        !director.empty() ||
        (is_reasoning_mode && (total_turns_ == 0 || steps_since_thought_ >= 119));
    const bool force_action_only = !is_reasoning_mode && director.empty();

    std::string turn_prompt = "<|im_start|>user\n";
    turn_prompt += mtmd_default_marker();
    if (!director.empty()) {
        turn_prompt += "\n";
        turn_prompt += director;
    }
    turn_prompt += "<|im_end|>\n<|im_start|>assistant\n";
    if (force_thought) {
        turn_prompt += "<|thought_start|>";
    } else if (force_action_only) {
        turn_prompt += "<|action_start|>";
    }

    const int32_t turn_pos_start = sash_.next_pos();
    const int32_t cells_before = mem ? llama_memory_seq_used_cells(mem, 0) : 0;
    const auto fail_turn = [&](std::string error, bool modified_cache) -> InferResult {
        if (modified_cache) {
            rollback_turn(turn_pos_start);
        }
        if (!director.empty()) {
            std::lock_guard<std::mutex> dlock(director_mu_);
            if (pending_director_.empty()) {
                pending_director_ = std::move(director);
            }
        }
        out.error = std::move(error);
        return finish();
    };

    // 4. Feed raw RGB24 bitmap directly to libmtmd (zero JPEG / Base64 / HTTP).
    const auto prepare_started = Clock::now();
    std::unique_ptr<mtmd_bitmap, decltype(&mtmd_bitmap_free)> bmp(
        mtmd_bitmap_init(width, height, rgb_data), mtmd_bitmap_free);
    if (!bmp) {
        return fail_turn("mtmd_bitmap_init failed", false);
    }

    mtmd_input_text inp{};
    inp.text = turn_prompt.c_str();
    inp.text_len = turn_prompt.size();
    inp.add_special = false;
    inp.parse_special = true;

    std::unique_ptr<mtmd_input_chunks, decltype(&mtmd_input_chunks_free)> chunks(
        mtmd_input_chunks_init(), mtmd_input_chunks_free);
    const mtmd_bitmap* bmp_arr[1] = {bmp.get()};
    const int32_t tok_rc = mtmd_tokenize(mtmd_, chunks.get(), &inp, bmp_arr, 1);
    out.timing.image_prepare_ms = elapsed_ms(prepare_started);
    if (tok_rc != 0) {
        return fail_turn("mtmd_tokenize failed with code " + std::to_string(tok_rc), false);
    }

    // Initialize GPU ACTION_GRAMMAR FSM BEFORE mtmd_helper_eval_chunks so the first token is sampled on GPU!
    ActionGrammarGpuState& grammar_state = *grammar_state_;
    grammar_state.fsm = protocol::ActionGrammar{};
    if (force_thought) {
        grammar_state.fsm.advance_marker(protocol::ActionMarker::ThoughtStart);
    } else if (force_action_only) {
        grammar_state.fsm.advance_marker(protocol::ActionMarker::ActionStart);
    }
    grammar_state.has_spec_fsm = false;
    for (auto& input : grammar_state.main_inputs) {
        input.uploaded.reset();
    }
    grammar_state.mtp_input.uploaded.reset();

    llama_pos n_past = turn_pos_start;
    int32_t eval_rc = 0;
    int32_t first_hidden_row = -1;
    const auto prefill_started = Clock::now();
    const size_t n_chunks = mtmd_input_chunks_size(chunks.get());
    for (size_t i = 0; i < n_chunks && eval_rc == 0; ++i) {
        if (abort_requested_.load(std::memory_order_relaxed)) {
            eval_rc = 2;
            break;
        }
        const auto* chunk = mtmd_input_chunks_get(chunks.get(), i);
        if (mtmd_input_chunk_get_type(chunk) == MTMD_INPUT_CHUNK_TYPE_TEXT) {
            const bool last = i + 1 == n_chunks;
            const size_t n_tokens = mtmd_input_chunk_get_n_tokens(chunk);
            if (last && n_tokens > 0) {
                // The text helper splits at n_batch_, and samples the final token of the final batch.
                first_hidden_row = static_cast<int32_t>((n_tokens - 1) % n_batch_);
            }
            eval_rc = mtmd_helper_eval_chunk_single(mtmd_, ctx_, chunk, n_past, 0, n_batch_, last, &n_past);
        } else {
            const auto vision_started = Clock::now();
            eval_rc = mtmd_encode_chunk(mtmd_, chunk);
            out.timing.vision_encode_ms += elapsed_ms(vision_started);
            if (abort_requested_.load(std::memory_order_relaxed)) {
                eval_rc = 2;
            }
            if (eval_rc == 0) {
                eval_rc = mtmd_helper_decode_image_chunk(mtmd_, ctx_, chunk, mtmd_get_output_embd(mtmd_),
                    n_past, 0, n_batch_, &n_past, nullptr, nullptr);
            }
        }
    }
    llama_synchronize(ctx_);
    out.timing.prefill_ms += std::max(0.0, elapsed_ms(prefill_started) - out.timing.vision_encode_ms);
    chunks.reset();
    bmp.reset();
    if (eval_rc != 0) {
        return fail_turn(abort_requested_.load(std::memory_order_relaxed)
            ? "Inference aborted"
            : "Multimodal prefill failed with code " + std::to_string(eval_rc), true);
    }
    if (first_hidden_row < 0) {
        return fail_turn("Missing assistant prefill tokens", true);
    }

    // 5. Autoregressive decode with the grammar-constrained sampler.
    const llama_vocab* vocab = llama_model_get_vocab(model_);
    const auto decode_started = Clock::now();
    const auto fail_decode = [&](std::string error) -> InferResult {
        out.timing.decode_ms = elapsed_ms(decode_started);
        return fail_turn(std::move(error), true);
    };

    std::string reply;
    if (force_thought) {
        reply = "<|thought_start|>";
    } else if (force_action_only) {
        reply = "<|action_start|>";
    }

    constexpr std::string_view kActionEnd = "<|action_end|>";
    const int32_t limit = std::clamp(max_tokens, 16, kMaxReplyTokens);

    auto append_and_advance_fsm = [&](llama_token tok) -> bool {
        char piece[256];
        const int32_t n_chars = llama_token_to_piece(vocab, tok, piece, sizeof(piece), 0, true);
        if (n_chars > 0) {
            const std::string_view sv(piece, static_cast<size_t>(n_chars));
            reply.append(sv);
            grammar_state.fsm.advance(sv);
        }
        return reply.find(kActionEnd) != std::string::npos;
    };

    llama_memory_t mtp_mem = ctx_mtp_ ? llama_get_memory(ctx_mtp_) : nullptr;
    if (mtp_mem) {
        // Release the previous turn's cells. Attention will only read populated cells.
        llama_memory_clear(mtp_mem, false);
    }

    bool mtp_enabled = (ctx_mtp_ != nullptr && mtp_mem != nullptr && gpu_mtp_sampler_ != nullptr && n_embd_ > 0);
    using BatchPtr = std::unique_ptr<llama_batch_ext, decltype(&llama_batch_ext_free)>;
    BatchPtr target_batch(llama_batch_ext_init(ctx_), llama_batch_ext_free);
    BatchPtr draft_batch(mtp_enabled ? llama_batch_ext_init(ctx_mtp_) : nullptr, llama_batch_ext_free);
    mtp_enabled = mtp_enabled && draft_batch != nullptr;
    if (!target_batch) {
        return fail_decode("Failed to allocate generation batch");
    }

    const auto append_token = [](llama_batch_ext* batch, llama_token token, llama_pos pos, bool logits) {
        const int32_t idx = llama_batch_ext_add_token(batch, 0, token);
        if (idx < 0 || !llama_batch_ext_set_pos(batch, idx, &pos) ||
            !llama_batch_ext_set_output_logits(batch, idx, logits)) {
            return -1;
        }
        return idx;
    };
    const auto append_draft_input = [&](llama_token token, llama_pos pos, int32_t device_row,
                                        int32_t logits_row, bool logits) {
        const int32_t idx = append_token(draft_batch.get(), token, pos, logits);
        if (idx < 0) {
            return false;
        }
        if (mtp_device_rows_) {
            return llama_batch_ext_set_embd_state_row(draft_batch.get(), idx, device_row);
        }
        const auto* hidden = llama_get_embeddings_nextn_ith(ctx_, logits_row);
        return hidden && llama_batch_ext_set_embd_state(draft_batch.get(), idx,
            {hidden, 1, static_cast<size_t>(n_embd_)});
    };

    const llama_pos generation_start = n_past;
    int32_t next_logits_idx = -1;
    int32_t hidden_row = first_hidden_row;
    llama_token accepted_needs_draft_kv = LLAMA_TOKEN_NULL;
    llama_token pending_tok = LLAMA_TOKEN_NULL;
    int32_t step = 0;
    while (step < limit) {
        if (abort_requested_.load(std::memory_order_relaxed)) {
            return fail_decode("Inference aborted");
        }

        llama_token tok = pending_tok;
        pending_tok = LLAMA_TOKEN_NULL;
        if (tok == LLAMA_TOKEN_NULL) {
            tok = llama_sampler_sample(gpu_sampler_, ctx_, next_logits_idx);
        }

        if (llama_vocab_is_eog(vocab, tok)) {
            break;
        }

        const bool finished_tok = append_and_advance_fsm(tok);
        ++step;
        const bool last_token = finished_tok || step >= limit;

        llama_token tok_draft = LLAMA_TOKEN_NULL;
        if (mtp_enabled && !last_token) {
            llama_batch_ext_clear(draft_batch.get());
            const llama_pos pos = n_past - generation_start;
            // After a match, feed the accepted token with the predecessor's target hidden row.
            const bool caught_up = accepted_needs_draft_kv == LLAMA_TOKEN_NULL ||
                append_draft_input(accepted_needs_draft_kv, pos - 1, 0, 0, false);
            if (caught_up && append_draft_input(tok, pos, hidden_row, next_logits_idx, true) &&
                llama_process(ctx_mtp_, LLAMA_PROCESS_TYPE_DECODE, draft_batch.get()) == 0) {
                const llama_token cand = llama_sampler_sample(gpu_mtp_sampler_, ctx_mtp_, -1);
                if (!llama_vocab_is_eog(vocab, cand)) {
                    tok_draft = cand;
                    ++out.timing.mtp_proposals;
                }
            } else {
                mtp_enabled = false;
            }
        }
        accepted_needs_draft_kv = LLAMA_TOKEN_NULL;

        llama_batch_ext_clear(target_batch.get());
        if (append_token(target_batch.get(), tok, n_past, !last_token) < 0) {
            return fail_decode("Failed to prepare target generation batch");
        }
        if (tok_draft != LLAMA_TOKEN_NULL) {
            if (append_token(target_batch.get(), tok_draft, n_past + 1, true) < 0) {
                return fail_decode("Failed to prepare MTP verification batch");
            }
            // Row 1 uses the grammar state that would follow accepting the draft.
            grammar_state.spec_fsm = grammar_state.fsm;
            char dpiece[256];
            const int32_t dn = llama_token_to_piece(vocab, tok_draft, dpiece, sizeof(dpiece), 0, true);
            if (dn > 0) {
                grammar_state.spec_fsm.advance(
                    std::string_view(dpiece, static_cast<size_t>(dn)));
            }
            grammar_state.has_spec_fsm = true;
        }

        const int dec_rc = llama_process(ctx_, LLAMA_PROCESS_TYPE_DECODE, target_batch.get());
        grammar_state.has_spec_fsm = false;
        if (dec_rc != 0) {
            return fail_decode(dec_rc == 2 ? "Inference aborted" :
                (tok_draft == LLAMA_TOKEN_NULL ? "llama_decode failed during generation"
                                             : "llama_decode failed during MTP verification"));
        }
        if (last_token) {
            ++n_past;
            break;
        }

        if (tok_draft != LLAMA_TOKEN_NULL) {
            const llama_token tok_verify = llama_sampler_sample(gpu_sampler_, ctx_, 0);
            if (tok_verify == tok_draft) {
                const bool done_draft = append_and_advance_fsm(tok_draft);
                n_past += 2;
                ++step;
                ++out.timing.mtp_accepted;
                next_logits_idx = 1;
                hidden_row = 1;
                accepted_needs_draft_kv = tok_draft;
                if (done_draft) {
                    break;
                }
            } else {
                if (!mem || !llama_memory_seq_rm(mem, 0, n_past + 1, -1) ||
                    llama_memory_seq_pos_max(mem, 0) != n_past) {
                    return fail_decode("MTP rejection could not restore the target cache");
                }
                ++n_past;
                next_logits_idx = 0;
                hidden_row = 0;
                pending_tok = tok_verify;
            }
        } else {
            ++n_past;
            next_logits_idx = -1;
            hidden_row = 0;
        }
    }

    // Commit the turn only after validating the action and closing the assistant message.
    auto parsed = protocol::parse_action(reply);
    out.raw_reply = std::move(reply);
    if (!parsed.ok) {
        std::string preview = out.raw_reply.size() > 180 ? out.raw_reply.substr(0, 180) + "..." : out.raw_reply;
        for (char& c : preview) {
            if (c == '\r' || c == '\n') c = ' ';
        }
        return fail_decode(parsed.error + " | raw: " + preview);
    }

    if (abort_requested_.load(std::memory_order_relaxed)) {
        return fail_decode("Inference aborted");
    }
    std::string close_err;
    if (!eval_text_tokens("<|im_end|>\n", false, false, n_past, close_err)) {
        return fail_decode(std::move(close_err));
    }
    llama_synchronize(ctx_);
    out.timing.decode_ms = elapsed_ms(decode_started);
    if (abort_requested_.load(std::memory_order_relaxed)) {
        return fail_decode("Inference aborted");
    }
    if (mem && llama_memory_seq_pos_max(mem, 0) + 1 != n_past) {
        return fail_decode("Target cache position does not match the completed turn");
    }

    const int32_t cells_after = mem ? llama_memory_seq_used_cells(mem, 0) : n_past;
    last_kv_cells_.store(cells_after, std::memory_order_release);
    SashTurn rec;
    rec.pos_start = turn_pos_start;
    rec.pos_end = n_past;
    rec.used_cells = std::max(0, cells_after - cells_before);
    rec.has_thought = parsed.chunk.thought.has_value();
    if (rec.has_thought) {
        rec.thought_text = *parsed.chunk.thought;
    }
    sash_.record_turn(rec);
    ++total_turns_;
    if (rec.has_thought) {
        steps_since_thought_ = 0;
    } else {
        ++steps_since_thought_;
    }
    sash_reasoning_rounds_.store(sash_.reasoning_rounds(), std::memory_order_release);
    sash_action_frames_.store(sash_.action_frames(), std::memory_order_release);

    out.chunk = std::move(parsed.chunk);
    out.ok = true;
    return finish();
}

gx_control_state LumineEngine::state() const {
    return static_cast<gx_control_state>(state_.load(std::memory_order_acquire));
}

gx_telemetry LumineEngine::telemetry() const {
    gx_telemetry t{};
    t.state = state_.load(std::memory_order_acquire);
    t.model_loaded = model_loaded_.load(std::memory_order_acquire) ? 1 : 0;
    t.hud_visible = 0;
    t.inference_ms = last_inference_ms_.load(std::memory_order_acquire);
    t.capture_ms = last_capture_ms_.load(std::memory_order_acquire);
    t.sash_reasoning_rounds = sash_reasoning_rounds_.load(std::memory_order_acquire);
    t.sash_action_frames = sash_action_frames_.load(std::memory_order_acquire);
    return t;
}

}  // namespace gamerx::engine
