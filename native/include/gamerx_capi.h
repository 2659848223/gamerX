#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef _WIN32
#  ifdef GAMERX_CORE_EXPORTS
#    define GX_API __declspec(dllexport)
#  else
#    define GX_API __declspec(dllimport)
#  endif
#else
#  define GX_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define GX_SLICE_COUNT 6
#define GX_MAX_KEYS_PER_SLICE 16
#define GX_MAX_THOUGHT_BYTES 2048
#define GX_MAX_ERROR_BYTES 512

typedef enum gx_control_state {
    GX_STATE_IDLE = 0,
    GX_STATE_RUNNING = 1,
    GX_STATE_PAUSED = 2,
    GX_STATE_EMERGENCY_STOP = 3
} gx_control_state;

typedef struct gx_preflight_report {
    int32_t screen_width;
    int32_t screen_height;
    int32_t dpi_x;
    int32_t dpi_y;
    uint8_t resolution_ok;
    uint8_t dpi_ok;
    uint8_t pointer_accel_disabled;
    uint8_t dxgi_ok;
    uint8_t cuda_ok;
    uint8_t _pad[3];
    uint64_t vram_total_mb;
    char gpu_name[128];
} gx_preflight_report;

typedef struct gx_action_slice {
    int32_t dx;
    int32_t dy;
    int32_t wheel;
    uint32_t key_count;
    uint16_t key_ids[GX_MAX_KEYS_PER_SLICE];
} gx_action_slice;

typedef struct gx_action_chunk {
    gx_action_slice slices[GX_SLICE_COUNT];
    uint8_t has_thought;
    uint8_t _pad[3];
    char thought[GX_MAX_THOUGHT_BYTES];
} gx_action_chunk;

typedef struct gx_telemetry {
    int32_t state;
    uint8_t model_loaded;
    uint8_t hud_visible;
    uint8_t _pad[2];
    double inference_ms;
    double capture_ms;
    int32_t sash_reasoning_rounds;
    int32_t sash_action_frames;
    int32_t last_dx;
    int32_t last_dy;
    int32_t last_wheel;
    uint32_t active_key_count;
    uint16_t active_key_ids[GX_MAX_KEYS_PER_SLICE];
} gx_telemetry;

typedef struct gx_engine gx_engine;

GX_API const char* gx_version_string(void);
GX_API int32_t gx_llama_backend_info(char* buf, size_t buf_size);

GX_API int32_t gx_preflight_check(gx_preflight_report* out_report);

GX_API int32_t gx_parse_action(
    const char* text,
    gx_action_chunk* out_chunk,
    char* err_buf,
    size_t err_buf_size);

GX_API const char* gx_key_name(uint16_t key_id);
GX_API uint32_t gx_key_count(void);

GX_API gx_engine* gx_engine_create(void);
GX_API void gx_engine_destroy(gx_engine* engine);

GX_API int32_t gx_engine_get_state(const gx_engine* engine);
GX_API int32_t gx_engine_get_telemetry(const gx_engine* engine, gx_telemetry* out_telemetry);

GX_API int32_t gx_engine_load_model(
    gx_engine* engine,
    const char* model_path,
    const char* mmproj_path,
    int32_t n_gpu_layers,
    int32_t n_ctx,
    uint8_t flash_attn,
    char* err_buf,
    size_t err_buf_size);

GX_API int32_t gx_engine_load_model_ex(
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
    size_t err_buf_size);

GX_API int32_t gx_engine_set_sampling(
    gx_engine* engine,
    float temperature,
    float top_p);

GX_API void gx_engine_unload_model(gx_engine* engine);
GX_API uint8_t gx_engine_is_model_loaded(const gx_engine* engine);
GX_API int32_t gx_engine_reset_session(gx_engine* engine);
GX_API int32_t gx_engine_inject_director(gx_engine* engine, const char* instruction);
GX_API int32_t gx_engine_emergency_stop(gx_engine* engine);

GX_API int32_t gx_control_start(
    gx_engine* engine,
    const char* system_prompt,
    char* err_buf,
    size_t err_buf_size);
GX_API int32_t gx_control_pause(gx_engine* engine);
GX_API int32_t gx_control_resume(gx_engine* engine, char* err_buf, size_t err_buf_size);
GX_API int32_t gx_control_stop(gx_engine* engine);
GX_API int32_t gx_control_advance_prompt(
    gx_engine* engine,
    const char* new_prompt,
    char* err_buf,
    size_t err_buf_size);
GX_API int32_t gx_hud_set_visible(gx_engine* engine, uint8_t visible);
GX_API int32_t gx_control_set_keymap(
    gx_engine* engine,
    const uint16_t* from_ids,
    const uint16_t* to_ids,
    uint32_t count);

// Bind target game executable process name (e.g. "demoTencent.exe") for automatic focus,
// foreground gating, and client-rect capture cropping. Pass NULL or "" to disable.
GX_API int32_t gx_control_set_target_process(gx_engine* engine, const char* process_name);
GX_API int32_t gx_control_set_reasoning_mode(gx_engine* engine, uint8_t reasoning_mode);
GX_API uint64_t gx_control_get_executed_count(const gx_engine* engine);
GX_API int32_t gx_engine_get_last_thought(const gx_engine* engine, char* buf, size_t buf_size);
GX_API int32_t gx_engine_get_last_error(const gx_engine* engine, char* buf, size_t buf_size);
GX_API int32_t gx_get_preview_bgra(
    const gx_engine* engine,
    uint8_t* out_bgra,
    uint32_t out_width,
    uint32_t out_height,
    uint64_t* out_frame_seq);
GX_API int32_t gx_capture_test_frame(
    gx_engine* engine,
    uint32_t* out_src_w,
    uint32_t* out_src_h,
    double* out_capture_ms,
    char* err_buf,
    size_t err_buf_size);

GX_API int32_t gx_engine_infer_rgb720(
    gx_engine* engine,
    const char* system_prompt,
    const uint8_t* rgb_data,
    uint32_t width,
    uint32_t height,
    int32_t max_tokens,
    gx_action_chunk* out_chunk,
    double* out_inference_ms,
    char* err_buf,
    size_t err_buf_size);

#ifdef __cplusplus
}
#endif
