#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

#include "engine/sash_memory.hpp"
#include "gamerx_capi.h"
#include "protocol/action_parser.hpp"

struct llama_model;
struct llama_context;
struct llama_sampler;
struct mtmd_context;

namespace gamerx::engine {

struct ActionGrammarGpuState;

struct InferTiming {
    double lock_wait_ms = 0.0;
    double image_prepare_ms = 0.0;
    double vision_encode_ms = 0.0;
    double prefill_ms = 0.0;
    double decode_ms = 0.0;
    double sash_maintenance_ms = 0.0;
    uint32_t mtp_proposals = 0;
    uint32_t mtp_accepted = 0;
};

struct InferResult {
    bool ok = false;
    protocol::ActionChunk chunk;
    std::string raw_reply;
    std::string error;
    double inference_ms = 0.0;
    InferTiming timing;
};

class LumineEngine {
public:
    LumineEngine();
    ~LumineEngine();

    LumineEngine(const LumineEngine&) = delete;
    LumineEngine& operator=(const LumineEngine&) = delete;

    static void ensure_backend_initialized();
    static std::string backend_info();

    bool load_model(
        const std::string& model_path,
        const std::string& mmproj_path,
        int32_t n_gpu_layers,
        int32_t n_ctx,
        bool flash_attn,
        std::string& error_out);

    void unload_model();
    bool is_model_loaded() const;

    bool reset_session();
    void inject_director(const std::string& instruction);
    void emergency_stop();

    InferResult infer_rgb720(
        const std::string& system_prompt,
        const uint8_t* rgb_data,
        uint32_t width,
        uint32_t height,
        int32_t max_tokens = 512,
        int32_t reasoning_mode = -1);

    gx_control_state state() const;
    gx_telemetry telemetry() const;

private:
    static bool abort_trampoline(void* user_data);

    bool eval_text_tokens(
        const std::string& text,
        bool add_special,
        bool logits_last,
        int32_t& n_past,
        std::string& error_out);

    bool apply_sash_maintenance(const std::string& system_prompt, std::string& error_out);
    bool eval_system_prefix(const std::string& system_prompt, int32_t& n_past, std::string& error_out);
    void rollback_turn(int32_t start_pos);

    mutable std::mutex mu_;
    llama_model* model_ = nullptr;
    llama_context* ctx_ = nullptr;
    llama_context* ctx_mtp_ = nullptr;
    mtmd_context* mtmd_ = nullptr;
    llama_sampler* gpu_sampler_ = nullptr;
    llama_sampler* gpu_mtp_sampler_ = nullptr;
    ActionGrammarGpuState* grammar_state_ = nullptr;
    int32_t n_embd_ = 0;
    bool mtp_device_rows_ = false;
    bool sash_rebuild_needed_ = false;
    std::vector<uint8_t> system_checkpoint_;

    int32_t n_ctx_ = 16384;
    int32_t n_batch_ = 1024;
    SashMemory sash_;
    int32_t steps_since_thought_ = 0;
    int32_t total_turns_ = 0;
    uint32_t rng_seed_ = 1337u;

    std::atomic<bool> abort_requested_{false};
    std::atomic<bool> model_loaded_{false};
    std::atomic<int32_t> state_{GX_STATE_IDLE};

    mutable std::mutex director_mu_;
    std::string pending_director_;
    std::atomic<double> last_inference_ms_{0.0};
    std::atomic<double> last_capture_ms_{0.0};
    std::atomic<int32_t> last_kv_cells_{0};
    std::atomic<int32_t> sash_reasoning_rounds_{0};
    std::atomic<int32_t> sash_action_frames_{0};
};

}  // namespace gamerx::engine
