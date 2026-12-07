#pragma once

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <vector>

#include "engine/sash_memory.hpp"
#include "gamerx_capi.h"
#include "protocol/action_parser.hpp"

struct llama_model;
struct llama_context;
struct llama_sampler;
struct mtmd_context;
struct mtmd_input_chunk;
struct mtmd_input_chunks;
struct ggml_tensor;

namespace gamerx::engine {

struct ActionGrammarGpuState;
struct CachedEpisode;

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
        std::string& error_out,
        const std::string& kv_cache_type = "f16",
        int32_t n_ubatch = 1024,
        float temperature = 1.0f,
        float top_p = 0.95f);

    bool set_sampling_params(float temperature, float top_p);
    std::string active_kv_cache_type() const;
    int32_t active_n_ubatch() const;
    float active_temperature() const;
    float active_top_p() const;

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
    bool capture_partial_checkpoint(std::vector<uint8_t>& out_buf);
    bool restore_partial_checkpoint(const std::vector<uint8_t>& buf, int32_t expected_pos);
    bool replay_episode_locked(const CachedEpisode& ep, int32_t& n_past, std::string& error_out);
    bool compact_episodes_locked(const std::string& system_prompt, bool force_full_rebuild, std::string& error_out);
    void start_compact_worker();
    void stop_compact_worker();
    void cancel_pending_compaction();
    void compact_worker_loop();
    void rollback_turn(int32_t start_pos);
    void rebuild_samplers_locked();
    int32_t decode_image_chunk_gpu_direct(
        const mtmd_input_chunk* chunk,
        const ggml_tensor* embd_dev,
        int32_t& n_past);
    std::optional<int32_t> try_prefill_frame_batch(const mtmd_input_chunks* chunks,
        int32_t& n_past, int32_t& last_row, bool& sparse_logits, double& vision_ms);

    mutable std::mutex mu_;
    llama_model* model_ = nullptr;
    llama_context* ctx_ = nullptr;
    llama_context* ctx_mtp_ = nullptr;
    mtmd_context* mtmd_ = nullptr;
    llama_sampler* gpu_sampler_ = nullptr;
    llama_sampler* gpu_mtp_sampler_ = nullptr;
    ActionGrammarGpuState* grammar_state_ = nullptr;
    int32_t n_embd_ = 0;
    int32_t n_embd_inp_ = 0;
    int32_t mtp_n_ctx_ = 2048;
    int32_t mtp_pos_ = 0;
    bool mtp_device_rows_ = false;
    bool sash_rebuild_needed_ = false;
    std::vector<uint8_t> system_checkpoint_;
    std::vector<uint8_t> boundary_checkpoint_;
    int32_t boundary_pos_end_ = 0;
    std::deque<std::unique_ptr<CachedEpisode>> episodes_;
    bool episodes_evicted_since_compact_ = false;

    // Post-response async SASH compaction worker (runs between frames while client plays 200ms actions).
    std::mutex compact_mu_;
    std::condition_variable compact_cv_;
    std::thread compact_thread_;
    bool compact_stop_ = false;
    bool compact_pending_ = false;
    bool compact_force_full_ = false;
    std::string compact_prompt_;

    int32_t n_ctx_ = 16384;
    int32_t n_batch_ = 2048;
    int32_t n_ubatch_ = 1024;
    std::string kv_cache_type_ = "f16";
    float temperature_ = 1.0f;
    float top_p_ = 0.95f;
    bool vision_gpu_direct_ = false;
    bool sparse_target_ready_ = false;
    bool sparse_mtp_ready_ = false;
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
