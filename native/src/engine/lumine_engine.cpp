#include "engine/lumine_engine.hpp"
#include "engine/gpu_sample_token_only.hpp"
#include "protocol/action_grammar.hpp"
#include "protocol/keymap.hpp"

#include <algorithm>
#include <array>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <memory>
#include <optional>
#include <sstream>
#include <thread>
#include <unordered_map>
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
constexpr size_t kMarkerActionStart  = 0;
constexpr size_t kMarkerActionSep    = 1;
constexpr size_t kMarkerActionEnd    = 2;
constexpr size_t kMarkerThoughtStart = 3;
constexpr size_t kMarkerThoughtEnd   = 4;

struct CachedEpisode {
    std::vector<mtmd_input_chunk*> pre_chunks;
    mtmd_input_chunk* image_chunk = nullptr;
    std::vector<float> vision_embd;
    std::string post_text;
    std::string thought_text;

    CachedEpisode() = default;
    ~CachedEpisode() {
        for (auto* c : pre_chunks) {
            if (c) mtmd_input_chunk_free(c);
        }
        if (image_chunk) {
            mtmd_input_chunk_free(image_chunk);
        }
    }
    CachedEpisode(const CachedEpisode&) = delete;
    CachedEpisode& operator=(const CachedEpisode&) = delete;
};

struct ActionGrammarGpuState {
    struct BodyToken {
        llama_token id;
        int32_t sparse_idx = -1;
        std::string bytes;
    };
    struct MaskInput {
        ggml_tensor* tensor = nullptr;
        std::optional<protocol::ActionGrammar> uploaded;
        int64_t uploaded_width = 0;
    };

    int32_t n_vocab = 0;
    bool configured = false;
    std::array<llama_token, kGrammarMarkers.size()> marker_ids{};
    std::array<int32_t, kGrammarMarkers.size()> marker_sparse_idx{};
    std::vector<llama_token> end_tokens;
    std::vector<int32_t> end_sparse_idx;
    std::vector<BodyToken> body_tokens;
    std::vector<int32_t> sparse_ids;
    std::vector<float> mask;
    std::vector<float> sparse_mask;

    protocol::ActionGrammar fsm;
    std::array<protocol::ActionGrammar, 4> slot_fsms{};
    size_t active_slot_count = 0;
    protocol::ActionGrammar mtp_fsm;
    bool use_mtp_fsm = false;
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

    void build_sparse_mask(const protocol::ActionGrammar& state) {
        constexpr float blocked = -1e30f;
        const bool free = !configured || state.complete();
        std::fill(sparse_mask.begin(), sparse_mask.end(), free ? 0.0f : blocked);
        if (free) {
            return;
        }
        for (const auto& token : body_tokens) {
            if (token.sparse_idx >= 0 && state.accepts(token.bytes)) {
                sparse_mask[static_cast<size_t>(token.sparse_idx)] = 0.0f;
            }
        }
        for (size_t i = 0; i < kGrammarMarkers.size(); ++i) {
            const int32_t sidx = marker_sparse_idx[i];
            if (sidx >= 0) {
                sparse_mask[static_cast<size_t>(sidx)] = state.accepts(kGrammarMarkers[i]) ? 0.0f : blocked;
            }
        }
    }

    void upload(MaskInput& input, const protocol::ActionGrammar& state) {
        if (!input.tensor || !input.tensor->buffer) {
            return;
        }
        const int64_t width = input.tensor->ne[0];
        if (input.uploaded == state && input.uploaded_width == width) {
            return;
        }
        if (!sparse_ids.empty() && width == static_cast<int64_t>(sparse_ids.size())) {
            build_sparse_mask(state);
            ggml_backend_tensor_set(input.tensor, sparse_mask.data(), 0, ggml_nbytes(input.tensor));
        } else {
            build_mask(state);
            ggml_backend_tensor_set(input.tensor, mask.data(), 0, ggml_nbytes(input.tensor));
        }
        input.uploaded = state;
        input.uploaded_width = width;
    }
};

namespace {

constexpr int32_t kMaxReplyTokens = 1024;
constexpr int32_t kMaxMtpDraftHops = 3;  // T=4 verification (1 target + 3 chained MTP hops)
// Use host-backed PARTIAL_ONLY (not ON_DEVICE) so system_checkpoint_ and boundary_checkpoint_
// can coexist without invalidating each other (~25 MB for 24L GDN state, <1 ms on PCIe 4/5).
constexpr llama_state_seq_flags kPartialCheckpointFlags = LLAMA_STATE_SEQ_FLAGS_PARTIAL_ONLY;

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

    // Allocate an independent GPU mask input tensor per output slot (row 0 = current FSM, row 1..3 = speculative FSMs).
    const size_t slot = st->main_inputs.size();
    ggml_tensor* inp = ggml_new_tensor_1d(ctx, GGML_TYPE_F32, data->logits->ne[0]);
    ggml_format_name(inp, "gx_action_mask_%zu", slot);
    ggml_set_input(inp);
    st->main_inputs.push_back({inp, std::nullopt, 0});
    data->logits = ggml_add(ctx, data->logits, inp);
}

void action_grammar_backend_set_input(llama_sampler* smpl) {
    auto* bind = static_cast<ActionGrammarBinding*>(smpl->ctx);
    auto* st = bind ? bind->state : nullptr;
    if (!st) return;

    if (bind->is_mtp) {
        st->upload(st->mtp_input, st->use_mtp_fsm ? st->mtp_fsm : st->fsm);
        return;
    }

    for (size_t slot = 0; slot < st->main_inputs.size(); ++slot) {
        const auto& state = (slot < st->active_slot_count) ? st->slot_fsms[slot] : st->fsm;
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
    start_compact_worker();
}

LumineEngine::~LumineEngine() {
    unload_model();
    stop_compact_worker();
}

void LumineEngine::start_compact_worker() {
    std::lock_guard<std::mutex> lk(compact_mu_);
    if (compact_thread_.joinable()) return;
    compact_stop_ = false;
    compact_pending_ = false;
    compact_thread_ = std::thread(&LumineEngine::compact_worker_loop, this);
}

void LumineEngine::stop_compact_worker() {
    {
        std::lock_guard<std::mutex> lk(compact_mu_);
        compact_stop_ = true;
        compact_pending_ = false;
    }
    compact_cv_.notify_all();
    if (compact_thread_.joinable()) {
        compact_thread_.join();
    }
}

void LumineEngine::cancel_pending_compaction() {
    std::lock_guard<std::mutex> lk(compact_mu_);
    compact_pending_ = false;
    compact_force_full_ = false;
}

void LumineEngine::compact_worker_loop() {
    while (true) {
        std::string prompt;
        bool force_full = false;
        {
            std::unique_lock<std::mutex> lk(compact_mu_);
            compact_cv_.wait(lk, [&] { return compact_stop_ || compact_pending_; });
            if (compact_stop_) return;
            compact_pending_ = false;
            force_full = compact_force_full_;
            compact_force_full_ = false;
            prompt = compact_prompt_;
        }

        std::lock_guard<std::mutex> lock(mu_);
        if (!model_ || !ctx_ || !mtmd_ || abort_requested_.load(std::memory_order_relaxed)) {
            continue;
        }
        if (!sash_.system_prompt_matches(prompt)) {
            continue;
        }
        std::string err;
        if (!compact_episodes_locked(prompt, force_full, err)) {
            sash_rebuild_needed_ = true;
        }
    }
}

bool LumineEngine::abort_trampoline(void* user_data) {
    auto* self = static_cast<LumineEngine*>(user_data);
    return self && self->abort_requested_.load(std::memory_order_relaxed);
}

static ggml_type parse_kv_cache_type(const std::string& name, std::string& canonical_out) {
    std::string lower;
    lower.reserve(name.size());
    for (unsigned char c : name) {
        lower.push_back(static_cast<char>(std::tolower(c)));
    }
    if (lower == "bf16") {
        canonical_out = "bf16";
        return GGML_TYPE_BF16;
    }
    if (lower == "fp8" || lower == "f8" || lower == "f8_e4m3" || lower == "e4m3") {
        canonical_out = "fp8";
        return GGML_TYPE_F8_E4M3;
    }
    if (lower == "q8_0" || lower == "q8") {
        canonical_out = "q8_0";
        return GGML_TYPE_Q8_0;
    }
    if (lower == "q4_0" || lower == "q4") {
        canonical_out = "q4_0";
        return GGML_TYPE_Q4_0;
    }
    canonical_out = "f16";
    return GGML_TYPE_F16;
}

bool LumineEngine::load_model(
    const std::string& model_path,
    const std::string& mmproj_path,
    int32_t n_gpu_layers,
    int32_t n_ctx,
    bool flash_attn,
    std::string& error_out,
    const std::string& kv_cache_type,
    int32_t n_ubatch,
    float temperature,
    float top_p) {
    ensure_backend_initialized();
    cancel_pending_compaction();
    std::lock_guard<std::mutex> lock(mu_);
    model_loaded_.store(false, std::memory_order_release);
    mtp_device_rows_ = false;
    vision_gpu_direct_ = false;
    sparse_target_ready_ = false;
    sparse_mtp_ready_ = false;
    mtp_pos_ = 0;
    sash_rebuild_needed_ = false;
    system_checkpoint_.clear();
    boundary_checkpoint_.clear();
    boundary_pos_end_ = 0;
    episodes_.clear();
    episodes_evicted_since_compact_ = false;

    if (ctx_) {
        llama_set_sparse_lm_head_active(ctx_, false);
        llama_set_external_embd_dev(ctx_, nullptr);
        llama_set_sampler(ctx_, 0, nullptr);
    }
    if (ctx_mtp_) {
        llama_set_sparse_lm_head_active(ctx_mtp_, false);
        llama_set_sampler(ctx_mtp_, 0, nullptr);
    }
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
    n_ubatch_ = std::clamp(n_ubatch > 0 ? n_ubatch : 1024, 256, 4096);
    n_batch_ = std::max(2048, n_ubatch_);
    temperature_ = std::clamp(temperature, 0.0f, 2.0f);
    top_p_ = std::clamp(top_p, 0.05f, 1.0f);
    ggml_type kv_type = parse_kv_cache_type(kv_cache_type, kv_cache_type_);
    n_embd_ = llama_model_n_embd_out(model_);
    n_embd_inp_ = llama_model_n_embd_inp(model_);
    const bool has_mtp = llama_model_n_layer_nextn(model_) > 0;

    llama_context_params cparams = llama_context_default_params();
    cparams.n_ctx = static_cast<uint32_t>(n_ctx_);
    cparams.n_batch = static_cast<uint32_t>(n_batch_);
    cparams.n_ubatch = static_cast<uint32_t>(n_ubatch_);
    cparams.n_rs_seq = has_mtp ? static_cast<uint32_t>(kMaxMtpDraftHops + 1) : 0u;
    cparams.n_outputs_max_per_seq = has_mtp ? static_cast<uint32_t>(kMaxMtpDraftHops + 1) : 1u;
    cparams.n_threads = static_cast<int32_t>(std::max(1u, std::thread::hardware_concurrency() / 2));
    cparams.n_threads_batch = cparams.n_threads;
    cparams.type_k = kv_type;
    cparams.type_v = kv_type;
    // Quantized / FP8 V cache requires FlashAttention enabled.
    const bool need_fa = flash_attn || kv_type == GGML_TYPE_F8_E4M3 || ggml_is_quantized(kv_type);
    cparams.flash_attn_type = need_fa ? LLAMA_FLASH_ATTN_TYPE_ENABLED : LLAMA_FLASH_ATTN_TYPE_AUTO;
    cparams.abort_callback = &LumineEngine::abort_trampoline;
    cparams.abort_callback_data = this;

    ctx_ = llama_init_from_model(model_, cparams);
    if (!ctx_ && kv_type != GGML_TYPE_F16) {
        // Graceful fallback to F16 KV cache if the device/build does not support the requested KV type.
        kv_type = GGML_TYPE_F16;
        kv_cache_type_ = "f16";
        cparams.type_k = GGML_TYPE_F16;
        cparams.type_v = GGML_TYPE_F16;
        ctx_ = llama_init_from_model(model_, cparams);
    }
    if (!ctx_) {
        llama_model_free(model_);
        model_ = nullptr;
        error_out = "Failed to initialize llama_context";
        return false;
    }
    n_batch_ = static_cast<int32_t>(llama_n_batch(ctx_));
    n_ubatch_ = static_cast<int32_t>(llama_n_ubatch(ctx_));

    if (has_mtp) {
        llama_context_params mctx_params = llama_context_default_params();
        mctx_params.ctx_type = LLAMA_CONTEXT_TYPE_MTP;
        // Bounded rolling MTP KV window across turns so Hop 0 retains recent action context.
        mtp_n_ctx_ = std::min(n_ctx_, 2048);
        mctx_params.n_ctx = static_cast<uint32_t>(mtp_n_ctx_);
        mctx_params.n_batch = 64;
        mctx_params.n_ubatch = 64;
        mctx_params.n_rs_seq = 0;
        mctx_params.n_threads = cparams.n_threads;
        mctx_params.n_threads_batch = cparams.n_threads;
        mctx_params.type_k = kv_type;
        mctx_params.type_v = kv_type;
        mctx_params.flash_attn_type = cparams.flash_attn_type;
        mctx_params.abort_callback = &LumineEngine::abort_trampoline;
        mctx_params.abort_callback_data = this;

        ctx_mtp_ = llama_init_from_model(model_, mctx_params);
        if (!ctx_mtp_ && kv_type != GGML_TYPE_F16) {
            mctx_params.type_k = GGML_TYPE_F16;
            mctx_params.type_v = GGML_TYPE_F16;
            ctx_mtp_ = llama_init_from_model(model_, mctx_params);
        }
        if (ctx_mtp_) {
            llama_set_embeddings_nextn(ctx_, true, /*masked*/ false);
            // Enable masked nextn output on ctx_mtp_ for multi-hop chaining (Hop 1 -> Hop 2 -> Hop 3).
            llama_set_embeddings_nextn(ctx_mtp_, true, /*masked*/ true);
            mtp_device_rows_ = n_gpu_layers != 0 &&
                llama_set_embeddings_nextn_dev(ctx_, true) && llama_set_ctx_state_src(ctx_mtp_, ctx_);
            if (!mtp_device_rows_) {
                llama_set_ctx_state_src(ctx_mtp_, nullptr);
                llama_set_embeddings_nextn_dev(ctx_, false);
                llama_set_embeddings_nextn(ctx_, true, /*masked*/ true);
            }
            mtp_pos_ = 0;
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
        // Enable GPU-direct vision prefill (skip 14 MB D2H + H2D PCIe round-trip on every frame).
        vision_gpu_direct_ = (n_gpu_layers != 0);
        mtmd_set_keep_embd_on_device(mtmd_, vision_gpu_direct_);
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

    // Build exact ActionGrammar token subset + compact Sparse Action LM Head (~600-1200 rows out of 248k).
    const llama_vocab* vocab = llama_model_get_vocab(model_);
    const int32_t n_vocab = llama_vocab_n_tokens(vocab);
    grammar_state_ = new ActionGrammarGpuState();
    grammar_state_->n_vocab = n_vocab;
    grammar_state_->mask.resize(static_cast<size_t>(n_vocab));
    grammar_state_->marker_sparse_idx.fill(-1);
    grammar_state_->configured = true;
    for (size_t i = 0; i < kGrammarMarkers.size(); ++i) {
        const auto marker = kGrammarMarkers[i];
        auto& id = grammar_state_->marker_ids[i];
        if (llama_tokenize(vocab, marker.data(), static_cast<int32_t>(marker.size()), &id, 1, false, true) != 1) {
            grammar_state_->configured = false;
        }
    }

    std::vector<std::string_view> canonical_keys;
    canonical_keys.reserve(protocol::kCanonicalKeyCount);
    std::array<bool, 256> action_bytes{};
    std::array<bool, 256> num_bytes{};
    for (const unsigned char byte : std::string_view("0123456789+- ")) {
        action_bytes[byte] = true;
        num_bytes[byte] = true;
    }
    for (uint16_t k = 0; k < protocol::kCanonicalKeyCount; ++k) {
        if (const auto binding = protocol::lookup_key_by_id(k)) {
            canonical_keys.push_back(binding->canonical_name);
            for (const unsigned char byte : binding->canonical_name) {
                action_bytes[byte] = true;
            }
        }
    }
    auto is_possible_key_piece = [&](std::string_view sv) -> bool {
        size_t pos = 0;
        while (pos < sv.size()) {
            while (pos < sv.size() && sv[pos] == ' ') ++pos;
            if (pos >= sv.size()) break;
            const size_t start = pos;
            while (pos < sv.size() && sv[pos] != ' ') ++pos;
            const std::string_view run = sv.substr(start, pos - start);
            bool matched = false;
            for (const auto key : canonical_keys) {
                if (key.find(run) != std::string_view::npos) {
                    matched = true;
                    break;
                }
            }
            if (!matched) return false;
        }
        return true;
    };

    std::unordered_map<int32_t, int32_t> tok_to_sparse;
    auto register_sparse = [&](int32_t id) -> int32_t {
        if (id < 0 || id >= n_vocab) return -1;
        auto it = tok_to_sparse.find(id);
        if (it != tok_to_sparse.end()) return it->second;
        const int32_t sidx = static_cast<int32_t>(grammar_state_->sparse_ids.size());
        grammar_state_->sparse_ids.push_back(id);
        tok_to_sparse.emplace(id, sidx);
        return sidx;
    };

    if (grammar_state_->configured) {
        for (size_t i = 0; i < kGrammarMarkers.size(); ++i) {
            grammar_state_->marker_sparse_idx[i] = register_sparse(grammar_state_->marker_ids[i]);
        }
    }

    char piece[256];
    for (int32_t id = 0; id < n_vocab; ++id) {
        if (llama_vocab_is_eog(vocab, id)) {
            grammar_state_->end_tokens.push_back(id);
            grammar_state_->end_sparse_idx.push_back(register_sparse(id));
        }
        const int32_t len = llama_token_to_piece(vocab, id, piece, sizeof(piece), 0, true);
        if (len > 0) {
            const std::string_view sv(piece, static_cast<size_t>(len));
            const bool all_action = std::all_of(sv.begin(), sv.end(),
                [&](unsigned char b) { return action_bytes[b]; });
            if (all_action) {
                const bool all_num = std::all_of(sv.begin(), sv.end(),
                    [&](unsigned char b) { return num_bytes[b]; });
                if (all_num || is_possible_key_piece(sv)) {
                    const int32_t sidx = register_sparse(id);
                    grammar_state_->body_tokens.push_back({id, sidx, std::string(sv)});
                }
            }
        }
    }
    grammar_state_->sparse_mask.resize(grammar_state_->sparse_ids.size(), 0.0f);

    if (grammar_state_->configured && !grammar_state_->sparse_ids.empty() &&
        static_cast<int32_t>(grammar_state_->sparse_ids.size()) < n_vocab / 4) {
        sparse_target_ready_ = llama_set_sparse_lm_head(
            ctx_, grammar_state_->sparse_ids.data(), static_cast<int32_t>(grammar_state_->sparse_ids.size()));
        if (ctx_mtp_) {
            sparse_mtp_ready_ = llama_set_sparse_lm_head(
                ctx_mtp_, grammar_state_->sparse_ids.data(), static_cast<int32_t>(grammar_state_->sparse_ids.size()));
        }
    }

    rebuild_samplers_locked();

    model_loaded_.store(true, std::memory_order_release);
    state_.store(GX_STATE_IDLE, std::memory_order_release);
    return true;
}

void LumineEngine::rebuild_samplers_locked() {
    if (!ctx_ || !grammar_state_) return;
    llama_set_sampler(ctx_, 0, nullptr);
    if (ctx_mtp_) llama_set_sampler(ctx_mtp_, 0, nullptr);
    if (gpu_sampler_) { llama_sampler_free(gpu_sampler_); gpu_sampler_ = nullptr; }
    if (gpu_mtp_sampler_) { llama_sampler_free(gpu_mtp_sampler_); gpu_mtp_sampler_ = nullptr; }

    auto sp = llama_sampler_chain_default_params();
    gpu_sampler_ = llama_sampler_chain_init(sp);
    llama_sampler_chain_add(gpu_sampler_, llama_sampler_init(&kActionGrammarIface, new ActionGrammarBinding{grammar_state_, false}));
    if (temperature_ <= 0.001f) {
        llama_sampler_chain_add(gpu_sampler_, llama_sampler_init_greedy());
    } else {
        // Match official Lumine 2 order: ActionGrammar mask -> logits / temperature -> top_p -> categorical sample.
        llama_sampler_chain_add(gpu_sampler_, llama_sampler_init_temp(temperature_));
        if (top_p_ < 0.999f) {
            llama_sampler_chain_add(gpu_sampler_, llama_sampler_init_top_p(top_p_, 1));
        }
        llama_sampler_chain_add(gpu_sampler_, llama_sampler_init_dist(rng_seed_++));
    }
    llama_sampler_chain_add(gpu_sampler_, make_gpu_sample_token_only_sampler());
    llama_set_sampler(ctx_, 0, gpu_sampler_);

    if (ctx_mtp_) {
        gpu_mtp_sampler_ = llama_sampler_chain_init(sp);
        llama_sampler_chain_add(gpu_mtp_sampler_, llama_sampler_init(&kActionGrammarIface, new ActionGrammarBinding{grammar_state_, true}));
        llama_sampler_chain_add(gpu_mtp_sampler_, llama_sampler_init_greedy());
        llama_sampler_chain_add(gpu_mtp_sampler_, make_gpu_sample_token_only_sampler());
        llama_set_sampler(ctx_mtp_, 0, gpu_mtp_sampler_);
    }
}

bool LumineEngine::set_sampling_params(float temperature, float top_p) {
    std::lock_guard<std::mutex> lock(mu_);
    temperature_ = std::clamp(temperature, 0.0f, 2.0f);
    top_p_ = std::clamp(top_p, 0.05f, 1.0f);
    if (model_loaded_.load(std::memory_order_acquire) && ctx_ && grammar_state_) {
        rebuild_samplers_locked();
    }
    return true;
}

std::string LumineEngine::active_kv_cache_type() const {
    std::lock_guard<std::mutex> lock(mu_);
    return kv_cache_type_;
}

int32_t LumineEngine::active_n_ubatch() const {
    std::lock_guard<std::mutex> lock(mu_);
    return n_ubatch_;
}

float LumineEngine::active_temperature() const {
    std::lock_guard<std::mutex> lock(mu_);
    return temperature_;
}

float LumineEngine::active_top_p() const {
    std::lock_guard<std::mutex> lock(mu_);
    return top_p_;
}

int32_t LumineEngine::decode_image_chunk_gpu_direct(
    const mtmd_input_chunk* chunk,
    const ggml_tensor* embd_dev,
    int32_t& n_past) {
    if (!mtmd_ || !ctx_ || !chunk || !embd_dev) {
        return -1;
    }
    const auto chunk_type = mtmd_input_chunk_get_type(chunk);
    if (chunk_type != MTMD_INPUT_CHUNK_TYPE_IMAGE) {
        return -1;
    }
    const auto* image_tokens = mtmd_input_chunk_get_tokens_image(chunk);
    if (!image_tokens) {
        return -1;
    }
    const int32_t n_tokens = static_cast<int32_t>(mtmd_image_tokens_get_n_tokens(image_tokens));
    if (n_tokens <= 0 || embd_dev->ne[1] < n_tokens) {
        return -1;
    }

    const bool use_mrope = mtmd_decode_use_mrope(mtmd_);
    std::vector<mtmd_decoder_pos> rel_pos;
    if (use_mrope) {
        rel_pos.resize(static_cast<size_t>(n_tokens));
        mtmd_helper_image_get_decoder_pos(image_tokens, n_past, rel_pos.data());
    }

    const bool use_non_causal = mtmd_decode_use_non_causal(mtmd_, chunk);
    if (use_non_causal) {
        llama_set_causal_attn(ctx_, false);
    }

    using BatchPtr = std::unique_ptr<llama_batch_ext, decltype(&llama_batch_ext_free)>;
    BatchPtr batch(llama_batch_ext_init(ctx_), llama_batch_ext_free);
    int32_t rc = batch ? 0 : -1;

    llama_set_external_embd_dev(ctx_, embd_dev);
    const int32_t step_limit = std::max(1, n_batch_);
    for (int32_t off = 0; off < n_tokens && rc == 0; off += step_limit) {
        const int32_t cnt = std::min(step_limit, n_tokens - off);
        llama_batch_ext_clear(batch.get());
        for (int32_t j = 0; j < cnt; ++j) {
            const int32_t tok_idx = off + j;
            const int32_t bidx = llama_batch_ext_add_embd_row(batch.get(), 0, tok_idx);
            if (bidx < 0) {
                rc = -1;
                break;
            }
            if (use_mrope) {
                const auto& rp = rel_pos[static_cast<size_t>(tok_idx)];
                const llama_pos p[4] = {
                    static_cast<llama_pos>(rp.t),
                    static_cast<llama_pos>(rp.y),
                    static_cast<llama_pos>(rp.x),
                    static_cast<llama_pos>(rp.z)
                };
                if (!llama_batch_ext_set_pos(batch.get(), bidx, p)) {
                    rc = -1;
                    break;
                }
            } else {
                const llama_pos p = n_past + tok_idx;
                if (!llama_batch_ext_set_pos(batch.get(), bidx, &p)) {
                    rc = -1;
                    break;
                }
            }
            if (!llama_batch_ext_set_output_logits(batch.get(), bidx, false)) {
                rc = -1;
                break;
            }
        }
        if (rc == 0) {
            rc = llama_process(ctx_, LLAMA_PROCESS_TYPE_DECODE, batch.get());
        }
    }
    llama_set_external_embd_dev(ctx_, nullptr);
    if (use_non_causal) {
        llama_set_causal_attn(ctx_, true);
    }
    if (rc == 0) {
        n_past += static_cast<int32_t>(mtmd_input_chunk_get_n_pos(chunk));
    }
    return rc;
}

std::optional<int32_t> LumineEngine::try_prefill_frame_batch(const mtmd_input_chunks* chunks,
    int32_t& n_past, int32_t& last_row, bool& sparse_logits, double& vision_ms) {
    static const bool enabled = [] {
        const char* option = std::getenv("GAMERX_COMBINED_PREFILL");
        return option && std::strcmp(option, "1") == 0;
    }();
    if (!enabled || !vision_gpu_direct_ || mtmd_input_chunks_size(chunks) != 3 ||
        !mtmd_decode_use_mrope(mtmd_) || abort_requested_.load(std::memory_order_relaxed)) {
        return std::nullopt;
    }

    char architecture[32] = {};
    llama_model_meta_val_str(model_, "general.architecture", architecture, sizeof(architecture));
    if (std::string_view(architecture) != "qwen35" && std::string_view(architecture) != "qwen35moe") {
        return std::nullopt;
    }

    const auto* image_chunk = mtmd_input_chunks_get(chunks, 1);
    const auto* image = mtmd_input_chunk_get_tokens_image(image_chunk);
    size_t prefix_count = 0;
    size_t suffix_count = 0;
    const auto* prefix = mtmd_input_chunk_get_tokens_text(mtmd_input_chunks_get(chunks, 0), &prefix_count);
    const auto* suffix = mtmd_input_chunk_get_tokens_text(mtmd_input_chunks_get(chunks, 2), &suffix_count);
    const size_t image_count = image ? mtmd_image_tokens_get_n_tokens(image) : 0;
    if (!prefix || !suffix || !prefix_count || !suffix_count || !image_count ||
        mtmd_decode_use_non_causal(mtmd_, image_chunk) ||
        prefix_count + image_count + suffix_count > llama_n_ubatch(ctx_)) {
        return std::nullopt;
    }

    const auto vision_started = Clock::now();
    const int32_t encode_rc = mtmd_encode_chunk(mtmd_, image_chunk);
    vision_ms += elapsed_ms(vision_started);
    if (abort_requested_.load(std::memory_order_relaxed)) {
        return 2;
    }
    if (encode_rc != 0) {
        return encode_rc;
    }
    const auto* rows = mtmd_get_output_embd_tensor(mtmd_);
    if (!rows || rows->ne[0] != n_embd_inp_ || rows->ne[1] != static_cast<int64_t>(image_count) ||
        rows->type != GGML_TYPE_F32 || !ggml_is_contiguous(rows) || ggml_n_dims(rows) > 2) {
        return std::nullopt;
    }

    using BatchPtr = std::unique_ptr<llama_batch_ext, decltype(&llama_batch_ext_free)>;
    BatchPtr batch(llama_batch_ext_init(ctx_), llama_batch_ext_free);
    if (!batch) {
        return -1;
    }
    llama_pos position = n_past;
    const auto add_text = [&](const llama_token* tokens, size_t count) {
        int32_t last = -1;
        for (size_t i = 0; i < count; ++i) {
            last = llama_batch_ext_add_token(batch.get(), 0, tokens[i]);
            if (last < 0 || !llama_batch_ext_set_pos(batch.get(), last, &position)) {
                return -1;
            }
            ++position;
        }
        return last;
    };
    if (add_text(prefix, prefix_count) < 0) {
        return -1;
    }
    std::vector<mtmd_decoder_pos> positions(image_count);
    mtmd_helper_image_get_decoder_pos(image, position, positions.data());
    for (const auto& pos : positions) {
        const int32_t index = llama_batch_ext_add_external_embd(batch.get(), 0);
        const llama_pos mrope[] = {static_cast<llama_pos>(pos.t), static_cast<llama_pos>(pos.y),
                                   static_cast<llama_pos>(pos.x), static_cast<llama_pos>(pos.z)};
        if (index < 0 || !llama_batch_ext_set_pos(batch.get(), index, mrope)) {
            return -1;
        }
    }
    position += static_cast<llama_pos>(mtmd_input_chunk_get_n_pos(image_chunk));
    last_row = add_text(suffix, suffix_count);
    if (last_row < 0 || !llama_batch_ext_set_output_logits(batch.get(), last_row, true)) {
        return -1;
    }

    sparse_logits = sparse_target_ready_;
    llama_set_sparse_lm_head_active(ctx_, sparse_logits);
    llama_set_external_embd_dev(ctx_, rows);
    const int32_t rc = llama_process(ctx_, LLAMA_PROCESS_TYPE_DECODE, batch.get());
    llama_set_external_embd_dev(ctx_, nullptr);
    if (rc == 0) {
        n_past = position;
    }
    return rc;
}

void LumineEngine::unload_model() {
    abort_requested_.store(true, std::memory_order_release);
    cancel_pending_compaction();
    std::lock_guard<std::mutex> lock(mu_);
    model_loaded_.store(false, std::memory_order_release);
    mtp_device_rows_ = false;
    vision_gpu_direct_ = false;
    sparse_target_ready_ = false;
    sparse_mtp_ready_ = false;
    mtp_pos_ = 0;
    sash_rebuild_needed_ = false;
    system_checkpoint_.clear();
    boundary_checkpoint_.clear();
    boundary_pos_end_ = 0;
    episodes_.clear();
    episodes_evicted_since_compact_ = false;
    if (ctx_) {
        llama_set_sparse_lm_head_active(ctx_, false);
        llama_set_external_embd_dev(ctx_, nullptr);
        llama_set_sampler(ctx_, 0, nullptr);
    }
    if (ctx_mtp_) {
        llama_set_sparse_lm_head_active(ctx_mtp_, false);
        llama_set_sampler(ctx_mtp_, 0, nullptr);
    }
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
    cancel_pending_compaction();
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
    mtp_pos_ = 0;
    sash_rebuild_needed_ = false;
    system_checkpoint_.clear();
    boundary_checkpoint_.clear();
    boundary_pos_end_ = 0;
    episodes_.clear();
    episodes_evicted_since_compact_ = false;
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
    if (!logits_last && ctx_) {
        llama_set_sparse_lm_head_active(ctx_, false);
    }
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

bool LumineEngine::capture_partial_checkpoint(std::vector<uint8_t>& out_buf) {
    out_buf.clear();
    char arch[32]{};
    llama_model_meta_val_str(model_, "general.architecture", arch, sizeof(arch));
    if (std::string_view(arch) != "qwen35" || !llama_model_is_hybrid(model_)) {
        return false;
    }
    const size_t sz = llama_state_seq_get_size_ext(ctx_, 0, kPartialCheckpointFlags);
    if (sz == 0) {
        return false;
    }
    out_buf.resize(sz);
    if (llama_state_seq_get_data_ext(ctx_, out_buf.data(), out_buf.size(), 0, kPartialCheckpointFlags) != sz) {
        out_buf.clear();
        return false;
    }
    return true;
}

bool LumineEngine::restore_partial_checkpoint(const std::vector<uint8_t>& buf, int32_t expected_pos) {
    llama_memory_t mem = llama_get_memory(ctx_);
    if (!mem || buf.empty()) {
        return false;
    }
    if (llama_state_seq_set_data_ext(ctx_, buf.data(), buf.size(), 0, kPartialCheckpointFlags) != buf.size()) {
        return false;
    }
    return llama_memory_seq_rm(mem, 0, expected_pos, -1) &&
           llama_memory_seq_pos_max(mem, 0) + 1 == expected_pos &&
           llama_memory_seq_used_cells(mem, 0) >= expected_pos;
}

bool LumineEngine::eval_system_prefix(
    const std::string& system_prompt, int32_t& n_past, std::string& error_out) {
    system_checkpoint_.clear();
    boundary_checkpoint_.clear();
    boundary_pos_end_ = 0;
    const std::string sys_block = "<|im_start|>system\n" + system_prompt + "<|im_end|>\n";
    if (!eval_text_tokens(sys_block, true, false, n_past, error_out)) {
        return false;
    }
    capture_partial_checkpoint(system_checkpoint_);
    boundary_checkpoint_ = system_checkpoint_;
    boundary_pos_end_ = n_past;
    return true;
}

bool LumineEngine::replay_episode_locked(
    const CachedEpisode& ep, int32_t& n_past, std::string& error_out) {
    llama_pos pos = n_past;
    for (const auto* chunk : ep.pre_chunks) {
        if (!chunk) continue;
        const int32_t rc = mtmd_helper_eval_chunk_single(mtmd_, ctx_, chunk, pos, 0, n_batch_, false, &pos);
        if (rc != 0) {
            error_out = "SASH cached episode pre-chunk replay failed";
            return false;
        }
    }
    if (ep.image_chunk && !ep.vision_embd.empty()) {
        const int32_t rc = mtmd_helper_decode_image_chunk(
            mtmd_, ctx_, ep.image_chunk, const_cast<float*>(ep.vision_embd.data()),
            pos, 0, n_batch_, &pos, nullptr, nullptr);
        if (rc != 0) {
            error_out = "SASH cached episode vision replay failed";
            return false;
        }
    }
    n_past = static_cast<int32_t>(pos);
    if (!ep.post_text.empty() && !eval_text_tokens(ep.post_text, false, false, n_past, error_out)) {
        return false;
    }
    return true;
}

bool LumineEngine::compact_episodes_locked(
    const std::string& system_prompt, bool force_full_rebuild, std::string& error_out) {
    llama_memory_t mem = llama_get_memory(ctx_);
    if (!mem) return true;
    llama_set_sparse_lm_head_active(ctx_, false);
    if (ctx_mtp_) llama_set_sparse_lm_head_active(ctx_mtp_, false);

    const int32_t sys_end = sash_.system_pos_end();
    // Enforce multimodal context budget so we always leave >=4096 tokens for new action frames.
    const int32_t max_ep_budget = std::max(1, (n_ctx_ - sys_end - 4096) / 960);
    const size_t max_episodes = static_cast<size_t>(std::min(15, max_ep_budget));
    while (episodes_.size() > max_episodes) {
        episodes_.pop_front();
        episodes_evicted_since_compact_ = true;
    }

    int32_t n_past = boundary_pos_end_;
    bool replayed = false;

    // Fast path: incremental sawtooth compaction — rewind 24L GDN + 8L KV to boundary_checkpoint_,
    // replay ONLY the single newest reasoning episode using its cached vision embedding (0 ms ViT!).
    if (!force_full_rebuild && !episodes_evicted_since_compact_ &&
        !episodes_.empty() && !boundary_checkpoint_.empty() && boundary_pos_end_ >= sys_end) {
        if (restore_partial_checkpoint(boundary_checkpoint_, boundary_pos_end_)) {
            n_past = boundary_pos_end_;
            if (replay_episode_locked(*episodes_.back(), n_past, error_out)) {
                replayed = true;
            }
        }
    }

    // Full multimodal prefix rebuild (when oldest episode slid out of 15-round window or recovery needed).
    if (!replayed) {
        n_past = sys_end;
        if (!restore_partial_checkpoint(system_checkpoint_, sys_end)) {
            llama_synchronize(ctx_);
            llama_memory_clear(mem, true);
            n_past = 0;
            if (!eval_system_prefix(system_prompt, n_past, error_out)) {
                return false;
            }
        }
        for (const auto& ep : episodes_) {
            if (ep && !replay_episode_locked(*ep, n_past, error_out)) {
                return false;
            }
        }
    }

    llama_synchronize(ctx_);
    if (llama_memory_seq_pos_max(mem, 0) + 1 != n_past) {
        error_out = "SASH multimodal compaction position mismatch";
        return false;
    }

    capture_partial_checkpoint(boundary_checkpoint_);
    boundary_pos_end_ = n_past;
    episodes_evicted_since_compact_ = false;
    sash_rebuild_needed_ = false;

    if (ctx_mtp_) {
        if (llama_memory_t mmem = llama_get_memory(ctx_mtp_)) {
            llama_memory_clear(mmem, false);
        }
    }
    mtp_pos_ = 0;

    auto plan = sash_.plan_full_reset();
    sash_.commit_plan(plan, n_past);
    last_kv_cells_.store(llama_memory_seq_used_cells(mem, 0), std::memory_order_release);
    sash_reasoning_rounds_.store(static_cast<int32_t>(episodes_.size()), std::memory_order_release);
    sash_action_frames_.store(0, std::memory_order_release);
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
    if (!plan.full_sawtooth_reset && plan.remove_ranges.empty()) {
        return true;
    }
    // For hybrid 24L GDN + 8L GQA Qwen3.5, always perform clean multimodal checkpoint compaction
    // rather than partial middle-range seq_rm (which cannot cleanly erase recurrent GDN state).
    return compact_episodes_locked(system_prompt, /*force_full_rebuild*/ true, error_out);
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
    std::unique_lock<std::mutex> lock(mu_);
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
        if (ctx_mtp_) {
            if (llama_memory_t mmem = llama_get_memory(ctx_mtp_)) {
                llama_memory_clear(mmem, false);
            }
        }
        mtp_pos_ = 0;
        episodes_.clear();
        episodes_evicted_since_compact_ = false;
        boundary_checkpoint_.clear();
        boundary_pos_end_ = 0;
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

    // Initialize GPU ACTION_GRAMMAR FSM BEFORE prefill so the first token is sampled on GPU!
    ActionGrammarGpuState& grammar_state = *grammar_state_;
    grammar_state.fsm = protocol::ActionGrammar{};
    grammar_state.active_slot_count = 0;
    grammar_state.use_mtp_fsm = false;
    for (auto& input : grammar_state.main_inputs) {
        input.uploaded.reset();
    }
    grammar_state.mtp_input.uploaded.reset();

    // Capture multimodal episode chunks + vision embeddings in reasoning mode for zero-ViT SASH replay.
    std::unique_ptr<CachedEpisode> turn_episode = is_reasoning_mode ? std::make_unique<CachedEpisode>() : nullptr;
    bool seen_image_chunk = false;

    llama_pos n_past = turn_pos_start;
    int32_t eval_rc = 0;
    int32_t first_hidden_row = -1;
    bool last_target_was_sparse = false;
    const auto prefill_started = Clock::now();
    const size_t n_chunks = mtmd_input_chunks_size(chunks.get());
    const auto combined = force_action_only
        ? try_prefill_frame_batch(chunks.get(), n_past, first_hidden_row, last_target_was_sparse, out.timing.vision_encode_ms)
        : std::nullopt;
    if (combined) {
        eval_rc = *combined;
    }
    for (size_t i = 0; i < n_chunks && eval_rc == 0 && !combined; ++i) {
        if (abort_requested_.load(std::memory_order_relaxed)) {
            eval_rc = 2;
            break;
        }
        const auto* chunk = mtmd_input_chunks_get(chunks.get(), i);
        if (mtmd_input_chunk_get_type(chunk) == MTMD_INPUT_CHUNK_TYPE_TEXT) {
            const bool last = i + 1 == n_chunks;
            const size_t n_tokens = mtmd_input_chunk_get_n_tokens(chunk);
            if (turn_episode && !seen_image_chunk) {
                if (auto* cloned = mtmd_input_chunk_copy(chunk)) {
                    turn_episode->pre_chunks.push_back(cloned);
                }
            }
            if (last && n_tokens > 0) {
                // The text helper splits at n_batch_, and samples the final token of the final batch.
                first_hidden_row = static_cast<int32_t>((n_tokens - 1) % n_batch_);
            }
            const bool chunk_sparse = last && sparse_target_ready_ && !grammar_state.fsm.in_thought();
            llama_set_sparse_lm_head_active(ctx_, chunk_sparse);
            eval_rc = mtmd_helper_eval_chunk_single(mtmd_, ctx_, chunk, n_past, 0, n_batch_, last, &n_past);
            if (last) {
                last_target_was_sparse = chunk_sparse;
            }
        } else {
            seen_image_chunk = true;
            const auto vision_started = Clock::now();
            eval_rc = mtmd_encode_chunk(mtmd_, chunk);
            out.timing.vision_encode_ms += elapsed_ms(vision_started);
            if (abort_requested_.load(std::memory_order_relaxed)) {
                eval_rc = 2;
            }
            if (eval_rc == 0) {
                llama_set_sparse_lm_head_active(ctx_, false);
                const ggml_tensor* embd_dev = vision_gpu_direct_ ? mtmd_get_output_embd_tensor(mtmd_) : nullptr;
                if (embd_dev != nullptr) {
                    // GPU-direct vision prefill (0 D2H, 0 H2D!). Host copy for SASH is deferred until thought commits.
                    if (turn_episode) {
                        turn_episode->image_chunk = mtmd_input_chunk_copy(chunk);
                    }
                    eval_rc = decode_image_chunk_gpu_direct(chunk, embd_dev, n_past);
                } else {
                    float* embd_ptr = mtmd_get_output_embd(mtmd_);
                    if (turn_episode && embd_ptr && n_embd_inp_ > 0) {
                        const size_t n_img_toks = mtmd_input_chunk_get_n_tokens(chunk);
                        const size_t n_floats = n_img_toks * static_cast<size_t>(n_embd_inp_);
                        turn_episode->image_chunk = mtmd_input_chunk_copy(chunk);
                        turn_episode->vision_embd.assign(embd_ptr, embd_ptr + n_floats);
                    }
                    eval_rc = mtmd_helper_decode_image_chunk(mtmd_, ctx_, chunk, embd_ptr,
                        n_past, 0, n_batch_, &n_past, nullptr, nullptr);
                }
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

    // 5. Autoregressive decode with official Lumine 2 checkpointed format-guard retry
    //    (snapshot pre-decode GDN/KV -> early-stop & rollback-resample on runaway/malformed thought).
    const llama_vocab* vocab = llama_model_get_vocab(model_);
    const auto decode_started = Clock::now();
    const auto fail_decode = [&](std::string error) -> InferResult {
        out.timing.decode_ms = elapsed_ms(decode_started);
        return fail_turn(std::move(error), true);
    };

    const llama_pos prefill_end_pos = n_past;
    const bool prefill_was_sparse = last_target_was_sparse;
    std::vector<uint8_t> prefill_checkpoint;
    if (is_reasoning_mode || !director.empty()) {
        capture_partial_checkpoint(prefill_checkpoint);
    }

    std::string reply;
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

    // Bounded rolling MTP KV window: retain recent action/thought tokens across turns!
    llama_memory_t mtp_mem = ctx_mtp_ ? llama_get_memory(ctx_mtp_) : nullptr;
    if (mtp_mem && (mtp_pos_ < 0 || mtp_pos_ + 256 >= mtp_n_ctx_)) {
        llama_memory_clear(mtp_mem, false);
        mtp_pos_ = 0;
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
    const auto advance_fsm_token = [&](protocol::ActionGrammar& g, llama_token t) {
        char pbuf[256];
        const int32_t pn = llama_token_to_piece(vocab, t, pbuf, sizeof(pbuf), 0, true);
        if (pn > 0) {
            g.advance(std::string_view(pbuf, static_cast<size_t>(pn)));
        }
    };

    struct AcceptedDraftKv {
        llama_token token = LLAMA_TOKEN_NULL;
        int32_t target_row = 0;
    };
    std::vector<AcceptedDraftKv> accepted_for_draft_kv;
    accepted_for_draft_kv.reserve(kMaxMtpDraftHops);
    std::vector<float> mtp_chain_h(static_cast<size_t>(std::max(0, n_embd_)));

    const auto decode_sampled = [&](llama_token raw, bool was_sparse) -> llama_token {
        if (!was_sparse) return raw;
        if (raw >= 0 && static_cast<size_t>(raw) < grammar_state.sparse_ids.size()) {
            return grammar_state.sparse_ids[static_cast<size_t>(raw)];
        }
        return LLAMA_TOKEN_NULL;
    };

    constexpr int32_t kMinActionReserve = 64;
    constexpr int32_t kMaxDecodeRetries = 2;
    const int32_t max_thought_tokens = std::max(32, std::min(320, limit - kMinActionReserve));
    std::vector<llama_token> recent_thought_tokens;
    recent_thought_tokens.reserve(static_cast<size_t>(max_thought_tokens) + 8);
    bool thought_degenerated = false;
    const auto is_thought_looping = [](const std::vector<llama_token>& toks) -> bool {
        const size_t n = toks.size();
        for (size_t period = 1; period <= 6; ++period) {
            if (n < period * 4) continue;
            bool match = true;
            for (size_t i = 0; i < period * 3; ++i) {
                if (toks[n - 1 - i] != toks[n - 1 - i - period]) {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    };

    llama_token retry_first_tok = LLAMA_TOKEN_NULL;
    if (grammar_state.configured) {
        if (force_thought && grammar_state.marker_ids[kMarkerThoughtStart] != LLAMA_TOKEN_NULL) {
            retry_first_tok = grammar_state.marker_ids[kMarkerThoughtStart];
        } else if (force_action_only && grammar_state.marker_ids[kMarkerActionStart] != LLAMA_TOKEN_NULL) {
            retry_first_tok = grammar_state.marker_ids[kMarkerActionStart];
        }
    }

    protocol::ParseResult parsed;
    for (int32_t attempt = 0; attempt <= kMaxDecodeRetries; ++attempt) {
        reply.clear();
        grammar_state.fsm = protocol::ActionGrammar{};
        grammar_state.active_slot_count = 0;
        grammar_state.use_mtp_fsm = false;
        recent_thought_tokens.clear();
        accepted_for_draft_kv.clear();
        thought_degenerated = false;
        bool aborted_for_retry = false;

        int32_t next_logits_idx = -1;
        int32_t hidden_row = first_hidden_row;
        llama_token pending_tok = retry_first_tok;
        last_target_was_sparse = prefill_was_sparse;
        int32_t step = 0;
        while (step < limit) {
            if (abort_requested_.load(std::memory_order_relaxed)) {
                return fail_decode("Inference aborted");
            }

            const bool was_in_thought = grammar_state.fsm.in_thought();
            const bool looping_thought = was_in_thought && is_thought_looping(recent_thought_tokens);
            const bool thought_over_budget =
                was_in_thought && static_cast<int32_t>(recent_thought_tokens.size()) >= max_thought_tokens;
            const bool can_rollback_retry = (attempt < kMaxDecodeRetries) && !prefill_checkpoint.empty();

            if ((looping_thought || thought_over_budget) && can_rollback_retry) {
                aborted_for_retry = true;
                break;
            }

            const bool force_close_thought =
                (looping_thought || thought_over_budget) &&
                grammar_state.configured &&
                grammar_state.marker_ids[kMarkerThoughtEnd] != LLAMA_TOKEN_NULL;

            llama_token tok = pending_tok;
            pending_tok = LLAMA_TOKEN_NULL;
            if (force_close_thought) {
                thought_degenerated = true;
                tok = grammar_state.marker_ids[kMarkerThoughtEnd];
                accepted_for_draft_kv.clear();
            } else if (tok == LLAMA_TOKEN_NULL) {
                tok = decode_sampled(llama_sampler_sample(gpu_sampler_, ctx_, next_logits_idx), last_target_was_sparse);
            }

            if (tok == LLAMA_TOKEN_NULL || llama_vocab_is_eog(vocab, tok)) {
                break;
            }

            const bool finished_tok = append_and_advance_fsm(tok);
            if (was_in_thought && grammar_state.fsm.in_thought()) {
                recent_thought_tokens.push_back(tok);
            }
            ++step;
            const bool last_token = finished_tok || step >= limit;

            // Multi-hop MTP speculative drafting: T=4 (3 hops) in action phase with Sparse LM Head,
            // T=2 (1 hop, 100% GPU-direct) in thought phase.
            // On retry step 0, skip MTP once because ctx_'s hidden buffer was overwritten by the prior attempt.
            std::array<llama_token, kMaxMtpDraftHops> drafts{};
            std::array<protocol::ActionGrammar, kMaxMtpDraftHops + 1> chain_fsms{};
            chain_fsms[0] = grammar_state.fsm;
            int32_t n_drafts = 0;

            const bool allow_mtp_step = mtp_enabled && !(attempt > 0 && step == 1);
            if (allow_mtp_step && !last_token && !force_close_thought && !grammar_state.fsm.complete()) {
                const bool in_thought = grammar_state.fsm.in_thought();
                const int32_t phase_hops = in_thought ? 1 : kMaxMtpDraftHops;
                const int32_t max_hops = std::min(phase_hops, std::max(0, limit - step));
                if (max_hops > 0) {
                    const int32_t needed_slots = static_cast<int32_t>(accepted_for_draft_kv.size()) + 1 + max_hops;
                    if (mtp_pos_ + needed_slots >= mtp_n_ctx_) {
                        llama_memory_clear(mtp_mem, false);
                        mtp_pos_ = 0;
                        accepted_for_draft_kv.clear();
                    }

                    const bool mtp_sparse = sparse_mtp_ready_ && !in_thought;
                    llama_set_sparse_lm_head_active(ctx_mtp_, mtp_sparse);

                    // Hop 0: catch up any accepted drafts using true target device hidden rows + draft first hop.
                    llama_batch_ext_clear(draft_batch.get());
                    bool ok_hop0 = true;
                    for (const auto& entry : accepted_for_draft_kv) {
                        if (!append_draft_input(entry.token, mtp_pos_++, entry.target_row, entry.target_row, false)) {
                            ok_hop0 = false;
                            break;
                        }
                    }
                    if (ok_hop0) {
                        ok_hop0 = append_draft_input(tok, mtp_pos_++, hidden_row, next_logits_idx, true);
                    }
                    const llama_pos mtp_pos_after_hop0 = mtp_pos_;
                    grammar_state.mtp_fsm = chain_fsms[0];
                    grammar_state.use_mtp_fsm = true;

                    if (ok_hop0 && llama_process(ctx_mtp_, LLAMA_PROCESS_TYPE_DECODE, draft_batch.get()) == 0) {
                        const llama_token cand0 = decode_sampled(llama_sampler_sample(gpu_mtp_sampler_, ctx_mtp_, -1), mtp_sparse);
                        if (cand0 != LLAMA_TOKEN_NULL && !llama_vocab_is_eog(vocab, cand0)) {
                            drafts[0] = cand0;
                            n_drafts = 1;
                            ++out.timing.mtp_proposals;
                            chain_fsms[1] = chain_fsms[0];
                            advance_fsm_token(chain_fsms[1], cand0);

                            // Chained Hops 1 .. max_hops-1 using ctx_mtp_'s own masked nextn hidden state.
                            // Stage h_mtp into ctx_'s scratch row (n_batch_) -> 100% CUDA Graph reuse on ctx_mtp_!
                            bool added_tentative_kv = false;
                            for (int32_t hop = 1; hop < max_hops && !chain_fsms[n_drafts].complete(); ++hop) {
                                if (chain_fsms[n_drafts].in_thought() != in_thought) {
                                    break;
                                }
                                const float* h_mtp = llama_get_embeddings_nextn_ith(ctx_mtp_, -1);
                                if (!h_mtp) break;

                                llama_batch_ext_clear(draft_batch.get());
                                const int32_t idx = append_token(draft_batch.get(), drafts[hop - 1], mtp_pos_after_hop0 + (hop - 1), true);
                                if (idx < 0) break;

                                bool set_ok = false;
                                if (mtp_device_rows_) {
                                    set_ok = llama_set_embeddings_nextn_rows(ctx_, n_batch_, 1, h_mtp) &&
                                             llama_batch_ext_set_embd_state_row(draft_batch.get(), idx, n_batch_);
                                } else {
                                    std::memcpy(mtp_chain_h.data(), h_mtp, static_cast<size_t>(n_embd_) * sizeof(float));
                                    set_ok = llama_batch_ext_set_embd_state(draft_batch.get(), idx,
                                        {mtp_chain_h.data(), 1, static_cast<size_t>(n_embd_)});
                                }
                                if (!set_ok) break;

                                grammar_state.mtp_fsm = chain_fsms[n_drafts];
                                if (llama_process(ctx_mtp_, LLAMA_PROCESS_TYPE_DECODE, draft_batch.get()) != 0) {
                                    break;
                                }
                                added_tentative_kv = true;
                                const llama_token cand_h = decode_sampled(llama_sampler_sample(gpu_mtp_sampler_, ctx_mtp_, -1), mtp_sparse);
                                if (cand_h == LLAMA_TOKEN_NULL || llama_vocab_is_eog(vocab, cand_h)) {
                                    break;
                                }
                                drafts[n_drafts] = cand_h;
                                ++n_drafts;
                                ++out.timing.mtp_proposals;
                                chain_fsms[n_drafts] = chain_fsms[n_drafts - 1];
                                advance_fsm_token(chain_fsms[n_drafts], cand_h);
                            }

                            // Remove tentative draft-conditioned KV cells; accepted drafts will be replayed with true target hidden rows.
                            if (added_tentative_kv) {
                                llama_memory_seq_rm(mtp_mem, 0, mtp_pos_after_hop0, -1);
                            }
                        }
                    } else {
                        mtp_enabled = false;
                    }
                    grammar_state.use_mtp_fsm = false;
                }
            }
            accepted_for_draft_kv.clear();

            // Single parallel target verification batch: [tok, drafts[0..n_drafts-1]] with independent GPU grammar masks.
            llama_batch_ext_clear(target_batch.get());
            if (append_token(target_batch.get(), tok, n_past, !last_token) < 0) {
                return fail_decode("Failed to prepare target generation batch");
            }
            for (int32_t j = 0; j < n_drafts; ++j) {
                if (append_token(target_batch.get(), drafts[j], n_past + 1 + j, true) < 0) {
                    return fail_decode("Failed to prepare MTP verification batch");
                }
            }
            bool target_sparse = sparse_target_ready_ && !last_token;
            for (int32_t slot = 0; slot <= n_drafts; ++slot) {
                grammar_state.slot_fsms[static_cast<size_t>(slot)] = chain_fsms[static_cast<size_t>(slot)];
                if (chain_fsms[static_cast<size_t>(slot)].in_thought()) {
                    target_sparse = false;
                }
            }
            grammar_state.active_slot_count = static_cast<size_t>(1 + n_drafts);
            llama_set_sparse_lm_head_active(ctx_, target_sparse);

            const int dec_rc = llama_process(ctx_, LLAMA_PROCESS_TYPE_DECODE, target_batch.get());
            grammar_state.active_slot_count = 0;
            last_target_was_sparse = target_sparse;
            if (dec_rc != 0) {
                return fail_decode(dec_rc == 2 ? "Inference aborted" :
                    (n_drafts == 0 ? "llama_decode failed during generation"
                                   : "llama_decode failed during MTP verification"));
            }
            if (last_token) {
                ++n_past;
                break;
            }

            if (n_drafts > 0) {
                int32_t accepted = 0;
                bool finished_in_verify = false;
                for (int32_t j = 0; j < n_drafts; ++j) {
                    const llama_token tok_verify = decode_sampled(llama_sampler_sample(gpu_sampler_, ctx_, j), last_target_was_sparse);
                    if (tok_verify == drafts[j]) {
                        const bool draft_was_in_thought = grammar_state.fsm.in_thought();
                        const bool done_draft = append_and_advance_fsm(drafts[j]);
                        if (draft_was_in_thought && grammar_state.fsm.in_thought()) {
                            recent_thought_tokens.push_back(drafts[j]);
                        }
                        accepted_for_draft_kv.push_back({drafts[j], j});
                        ++accepted;
                        ++step;
                        ++out.timing.mtp_accepted;
                        if (done_draft || step >= limit) {
                            finished_in_verify = true;
                            break;
                        }
                    } else {
                        pending_tok = tok_verify;
                        break;
                    }
                }

                const int32_t rejected = n_drafts - accepted;
                if (rejected > 0) {
                    const llama_pos keep_end = n_past + 1 + accepted;
                    if (!mem || !llama_memory_seq_rm(mem, 0, keep_end, -1) ||
                        llama_memory_seq_pos_max(mem, 0) != keep_end - 1) {
                        return fail_decode("MTP rejection could not restore the target cache");
                    }
                }
                n_past += 1 + accepted;
                next_logits_idx = accepted;
                hidden_row = accepted;
                if (finished_in_verify) {
                    break;
                }
            } else {
                ++n_past;
                next_logits_idx = -1;
                hidden_row = 0;
            }
        }

        if (!aborted_for_retry) {
            parsed = protocol::parse_action(reply);
            if (parsed.ok) {
                break;
            }
        }

        if (attempt >= kMaxDecodeRetries || prefill_checkpoint.empty() ||
            !restore_partial_checkpoint(prefill_checkpoint, prefill_end_pos)) {
            if (aborted_for_retry) {
                parsed = protocol::parse_action(reply);
            }
            break;
        }
        n_past = prefill_end_pos;
        if (mtp_mem) {
            llama_memory_clear(mtp_mem, false);
            mtp_pos_ = 0;
        }

        // Official Lumine 2 format-guard retry: retry clean thinking once when sampling is stochastic,
        // then fall back to clean action-only so the control loop never stalls on a bad thought.
        if (attempt == 0 && is_reasoning_mode && temperature_ > 0.001f &&
            grammar_state.configured && grammar_state.marker_ids[kMarkerThoughtStart] != LLAMA_TOKEN_NULL) {
            retry_first_tok = grammar_state.marker_ids[kMarkerThoughtStart];
        } else if (grammar_state.configured && grammar_state.marker_ids[kMarkerActionStart] != LLAMA_TOKEN_NULL) {
            retry_first_tok = grammar_state.marker_ids[kMarkerActionStart];
        } else {
            break;
        }
    }

    // Commit the turn only after validating the action and closing the assistant message.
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
    const int32_t action_frames_before = sash_.action_frames();
    sash_.record_turn(rec);
    ++total_turns_;
    if (rec.has_thought) {
        steps_since_thought_ = 0;
    } else {
        ++steps_since_thought_;
    }

    // Official Lumine 2 SASH Sawtooth Reset on new thought:
    // Retain the cached multimodal episode (vision_embd + thought + action) and compact asynchronously
    // AFTER returning the action to the client so action delivery incurs 0 ms compaction stall!
    bool schedule_async_compact = false;
    bool schedule_force_full = false;
    if (is_reasoning_mode && rec.has_thought && !thought_degenerated && turn_episode && turn_episode->image_chunk) {
        // Lazily read vision embedding from GPU ONLY on turns that actually produced a thought (~5% of frames).
        if (turn_episode->vision_embd.empty() && vision_gpu_direct_ && n_embd_inp_ > 0) {
            const size_t n_img_toks = mtmd_input_chunk_get_n_tokens(turn_episode->image_chunk);
            const size_t n_floats = n_img_toks * static_cast<size_t>(n_embd_inp_);
            turn_episode->vision_embd.resize(n_floats);
            if (!mtmd_copy_output_embd_to_host(mtmd_, turn_episode->vision_embd.data(), n_floats)) {
                turn_episode->vision_embd.clear();
            }
        }
        turn_episode->thought_text = rec.thought_text;
        turn_episode->post_text = "<|vision_end|>";
        if (!director.empty()) {
            turn_episode->post_text += "\n";
            turn_episode->post_text += director;
        }
        turn_episode->post_text += "<|im_end|>\n<|im_start|>assistant\n";
        turn_episode->post_text += out.raw_reply;
        turn_episode->post_text += "<|im_end|>\n";

        const int32_t max_ep_budget = std::max(1, (n_ctx_ - sash_.system_pos_end() - 4096) / 960);
        const size_t max_episodes = static_cast<size_t>(std::min(15, max_ep_budget));
        if (episodes_.size() >= max_episodes) {
            episodes_.pop_front();
            episodes_evicted_since_compact_ = true;
            schedule_force_full = true;
        }
        episodes_.push_back(std::move(turn_episode));

        if (action_frames_before == 0 && !schedule_force_full) {
            // Already sitting directly at the clean prefix boundary — capture 24L GDN snapshot in <1 ms, zero replay!
            capture_partial_checkpoint(boundary_checkpoint_);
            boundary_pos_end_ = n_past;
            auto reset_plan = sash_.plan_full_reset();
            sash_.commit_plan(reset_plan, n_past);
        } else {
            schedule_async_compact = true;
        }
    }

    sash_reasoning_rounds_.store(static_cast<int32_t>(episodes_.size()), std::memory_order_release);
    sash_action_frames_.store(sash_.action_frames(), std::memory_order_release);

    out.chunk = std::move(parsed.chunk);
    out.ok = true;
    auto result = finish();

    if (schedule_async_compact) {
        lock.unlock();
        {
            std::lock_guard<std::mutex> clk(compact_mu_);
            compact_prompt_ = system_prompt;
            compact_force_full_ = schedule_force_full;
            compact_pending_ = true;
        }
        compact_cv_.notify_one();
    }
    return result;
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
