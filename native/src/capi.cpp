#include "gamerx_capi.h"

#include <algorithm>
#include <cstring>
#include <string>

#include "control/control_loop.hpp"
#include "engine/lumine_engine.hpp"
#include "input/preflight.hpp"
#include "protocol/action_parser.hpp"
#include "protocol/keymap.hpp"

struct gx_engine {
    gamerx::engine::LumineEngine impl;
    gamerx::control::ControlLoop loop;

    gx_engine() : loop(impl) {}
};

namespace {

void copy_str(const std::string& src, char* dst, size_t dst_size) {
    if (!dst || dst_size == 0) {
        return;
    }
    const size_t n = std::min(src.size(), dst_size - 1);
    std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

}  // namespace

extern "C" {

const char* gx_version_string(void) {
    return "0.2.0-native";
}

int32_t gx_llama_backend_info(char* buf, size_t buf_size) {
    if (!buf || buf_size == 0) {
        return -1;
    }
    const std::string info = gamerx::engine::LumineEngine::backend_info();
    copy_str(info, buf, buf_size);
    return static_cast<int32_t>(std::min(info.size(), buf_size - 1));
}

int32_t gx_preflight_check(gx_preflight_report* out_report) {
    if (!out_report) {
        return -1;
    }
    gamerx::input::run_preflight_check(*out_report);
    return 0;
}

int32_t gx_parse_action(
    const char* text,
    gx_action_chunk* out_chunk,
    char* err_buf,
    size_t err_buf_size) {
    if (!text || !out_chunk) {
        copy_str("null argument", err_buf, err_buf_size);
        return -1;
    }
    std::memset(out_chunk, 0, sizeof(*out_chunk));
    auto res = gamerx::protocol::parse_action(text);
    if (!res.ok) {
        copy_str(res.error, err_buf, err_buf_size);
        return -2;
    }
    if (res.chunk.thought.has_value()) {
        out_chunk->has_thought = 1;
        copy_str(*res.chunk.thought, out_chunk->thought, sizeof(out_chunk->thought));
    }
    for (size_t i = 0; i < GX_SLICE_COUNT; ++i) {
        const auto& src = res.chunk.slices[i];
        auto& dst = out_chunk->slices[i];
        dst.dx = src.dx;
        dst.dy = src.dy;
        dst.wheel = src.wheel;
        dst.key_count = static_cast<uint32_t>(
            std::min<size_t>(src.key_ids.size(), GX_MAX_KEYS_PER_SLICE));
        for (uint32_t k = 0; k < dst.key_count; ++k) {
            dst.key_ids[k] = src.key_ids[k];
        }
    }
    return 0;
}

const char* gx_key_name(uint16_t key_id) {
    auto b = gamerx::protocol::lookup_key_by_id(key_id);
    if (!b.has_value()) {
        return nullptr;
    }
    return b->canonical_name.data();
}

uint32_t gx_key_count(void) {
    return gamerx::protocol::kCanonicalKeyCount;
}

gx_engine* gx_engine_create(void) {
    return new gx_engine();
}

void gx_engine_destroy(gx_engine* engine) {
    delete engine;
}

int32_t gx_engine_get_state(const gx_engine* engine) {
    if (!engine) {
        return GX_STATE_IDLE;
    }
    return static_cast<int32_t>(engine->loop.state());
}

int32_t gx_engine_get_telemetry(const gx_engine* engine, gx_telemetry* out_telemetry) {
    if (!engine || !out_telemetry) {
        return -1;
    }
    *out_telemetry = engine->loop.telemetry();
    return 0;
}

int32_t gx_engine_load_model(
    gx_engine* engine,
    const char* model_path,
    const char* mmproj_path,
    int32_t n_gpu_layers,
    int32_t n_ctx,
    uint8_t flash_attn,
    char* err_buf,
    size_t err_buf_size) {
    return gx_engine_load_model_ex(
        engine, model_path, mmproj_path, n_gpu_layers, n_ctx, flash_attn,
        "f16", 1024, 0.7f, 0.95f, err_buf, err_buf_size);
}

int32_t gx_engine_load_model_ex(
    gx_engine* engine,
    const char* model_path,
    const char* mmproj_path,
    int32_t n_gpu_layers,
    int32_t n_ctx,
    uint8_t flash_attn,
    const char* kv_cache_type,
    int32_t n_ubatch,
    float temperature,
    float top_p,
    char* err_buf,
    size_t err_buf_size) {
    if (!engine || !model_path) {
        copy_str("null engine or model_path", err_buf, err_buf_size);
        return -1;
    }
    std::string err;
    const bool ok = engine->impl.load_model(
        model_path,
        mmproj_path ? std::string(mmproj_path) : std::string(),
        n_gpu_layers,
        n_ctx,
        flash_attn != 0,
        err,
        kv_cache_type ? std::string(kv_cache_type) : std::string("f16"),
        n_ubatch,
        temperature,
        top_p);
    if (!ok) {
        copy_str(err, err_buf, err_buf_size);
        return -2;
    }
    return 0;
}

int32_t gx_engine_set_sampling(
    gx_engine* engine,
    float temperature,
    float top_p) {
    if (!engine) {
        return -1;
    }
    return engine->impl.set_sampling_params(temperature, top_p) ? 0 : -1;
}

void gx_engine_unload_model(gx_engine* engine) {
    if (engine) {
        engine->impl.unload_model();
    }
}

uint8_t gx_engine_is_model_loaded(const gx_engine* engine) {
    return (engine && engine->impl.is_model_loaded()) ? 1 : 0;
}

int32_t gx_engine_reset_session(gx_engine* engine) {
    return (engine && engine->impl.reset_session()) ? 0 : -1;
}

int32_t gx_engine_inject_director(gx_engine* engine, const char* instruction) {
    if (!engine || !instruction) {
        return -1;
    }
    engine->impl.inject_director(instruction);
    return 0;
}

int32_t gx_engine_emergency_stop(gx_engine* engine) {
    if (!engine) {
        return -1;
    }
    engine->loop.emergency_stop();
    return 0;
}

int32_t gx_control_start(
    gx_engine* engine,
    const char* system_prompt,
    char* err_buf,
    size_t err_buf_size) {
    if (!engine || !system_prompt) {
        copy_str("null argument", err_buf, err_buf_size);
        return -1;
    }
    std::string err;
    if (!engine->loop.start(system_prompt, err)) {
        copy_str(err, err_buf, err_buf_size);
        return -2;
    }
    return 0;
}

int32_t gx_control_pause(gx_engine* engine) {
    if (!engine) {
        return -1;
    }
    engine->loop.pause();
    return 0;
}

int32_t gx_control_resume(gx_engine* engine, char* err_buf, size_t err_buf_size) {
    if (!engine) {
        copy_str("null engine", err_buf, err_buf_size);
        return -1;
    }
    std::string err;
    if (!engine->loop.resume(err)) {
        copy_str(err, err_buf, err_buf_size);
        return -2;
    }
    return 0;
}

int32_t gx_control_stop(gx_engine* engine) {
    if (!engine) {
        return -1;
    }
    engine->loop.stop();
    return 0;
}

int32_t gx_control_advance_prompt(
    gx_engine* engine,
    const char* new_prompt,
    char* err_buf,
    size_t err_buf_size) {
    if (!engine || !new_prompt) {
        copy_str("null argument", err_buf, err_buf_size);
        return -1;
    }
    std::string err;
    if (!engine->loop.advance_prompt(new_prompt, err)) {
        copy_str(err, err_buf, err_buf_size);
        return -2;
    }
    return 0;
}

int32_t gx_hud_set_visible(gx_engine* engine, uint8_t visible) {
    if (!engine) {
        return -1;
    }
    engine->loop.set_hud_visible(visible != 0);
    return 0;
}

int32_t gx_control_set_keymap(
    gx_engine* engine,
    const uint16_t* from_ids,
    const uint16_t* to_ids,
    uint32_t count) {
    if (!engine) {
        return -1;
    }
    std::unordered_map<uint16_t, uint16_t> map;
    if (count > 0 && from_ids && to_ids) {
        map.reserve(count);
        for (uint32_t i = 0; i < count; ++i) {
            map[from_ids[i]] = to_ids[i];
        }
    }
    engine->loop.set_keymap_overrides(map);
    return 0;
}

int32_t gx_control_set_target_process(gx_engine* engine, const char* process_name) {
    if (!engine) {
        return -1;
    }
    engine->loop.set_target_process(process_name ? std::string(process_name) : std::string());
    return 0;
}

int32_t gx_control_set_reasoning_mode(gx_engine* engine, uint8_t reasoning_mode) {
    if (!engine) {
        return -1;
    }
    engine->loop.set_reasoning_mode(reasoning_mode != 0);
    return 0;
}

uint64_t gx_control_get_executed_count(const gx_engine* engine) {
    return engine ? engine->loop.executed_chunks() : 0;
}

int32_t gx_engine_get_last_thought(const gx_engine* engine, char* buf, size_t buf_size) {
    if (!engine || !buf || buf_size == 0) {
        return -1;
    }
    const std::string t = engine->loop.last_thought();
    copy_str(t, buf, buf_size);
    return static_cast<int32_t>(std::min(t.size(), buf_size - 1));
}

int32_t gx_engine_get_last_error(const gx_engine* engine, char* buf, size_t buf_size) {
    if (!engine || !buf || buf_size == 0) {
        return -1;
    }
    const std::string e = engine->loop.last_error();
    copy_str(e, buf, buf_size);
    return static_cast<int32_t>(std::min(e.size(), buf_size - 1));
}

int32_t gx_get_preview_bgra(
    const gx_engine* engine,
    uint8_t* out_bgra,
    uint32_t out_width,
    uint32_t out_height,
    uint64_t* out_frame_seq) {
    if (!engine || !out_bgra || out_width == 0 || out_height == 0) {
        return -1;
    }
    uint64_t seq = 0;
    if (!engine->loop.copy_preview_bgra(out_bgra, out_width, out_height, seq)) {
        return 1;  // no frame yet
    }
    if (out_frame_seq) {
        *out_frame_seq = seq;
    }
    return 0;
}

int32_t gx_capture_test_frame(
    gx_engine* engine,
    uint32_t* out_src_w,
    uint32_t* out_src_h,
    double* out_capture_ms,
    char* err_buf,
    size_t err_buf_size) {
    if (!engine) {
        copy_str("null engine", err_buf, err_buf_size);
        return -1;
    }
    auto frame = engine->loop.capture_test_frame();
    if (out_src_w) *out_src_w = frame.src_width;
    if (out_src_h) *out_src_h = frame.src_height;
    if (out_capture_ms) *out_capture_ms = frame.capture_ms;
    if (!frame.ok) {
        copy_str(frame.error, err_buf, err_buf_size);
        return -2;
    }
    return 0;
}

int32_t gx_engine_infer_rgb720(
    gx_engine* engine,
    const char* system_prompt,
    const uint8_t* rgb_data,
    uint32_t width,
    uint32_t height,
    int32_t max_tokens,
    gx_action_chunk* out_chunk,
    double* out_inference_ms,
    char* err_buf,
    size_t err_buf_size) {
    if (!engine || !system_prompt || !rgb_data || !out_chunk) {
        copy_str("null argument", err_buf, err_buf_size);
        return -1;
    }
    std::memset(out_chunk, 0, sizeof(*out_chunk));
    auto res = engine->impl.infer_rgb720(system_prompt, rgb_data, width, height, max_tokens);
    if (out_inference_ms) {
        *out_inference_ms = res.inference_ms;
    }
    if (!res.ok) {
        copy_str(res.error, err_buf, err_buf_size);
        return -2;
    }
    if (res.chunk.thought.has_value()) {
        out_chunk->has_thought = 1;
        copy_str(*res.chunk.thought, out_chunk->thought, sizeof(out_chunk->thought));
    }
    for (size_t i = 0; i < GX_SLICE_COUNT; ++i) {
        const auto& src = res.chunk.slices[i];
        auto& dst = out_chunk->slices[i];
        dst.dx = src.dx;
        dst.dy = src.dy;
        dst.wheel = src.wheel;
        dst.key_count = static_cast<uint32_t>(
            std::min<size_t>(src.key_ids.size(), GX_MAX_KEYS_PER_SLICE));
        for (uint32_t k = 0; k < dst.key_count; ++k) {
            dst.key_ids[k] = src.key_ids[k];
        }
    }
    return 0;
}

}  // extern "C"
