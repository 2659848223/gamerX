#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <locale>
#include <memory>
#include <sstream>
#include <string>
#include <vector>

#include "engine/lumine_engine.hpp"
#include "protocol/keymap.hpp"
#include "stb/stb_image.h"

#ifdef _WIN32
#  define GX_SRV_API __declspec(dllexport)
#else
#  define GX_SRV_API __attribute__((visibility("default")))
#endif

namespace {

void copy_str(char* dst, size_t cap, const std::string& src) {
    if (!dst || cap == 0) return;
    size_t n = std::min(src.size(), cap - 1);
    std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

std::string json_escape(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 16);
    for (unsigned char c : s) {
        switch (c) {
            case '"':  out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b";  break;
            case '\f': out += "\\f";  break;
            case '\n': out += "\\n";  break;
            case '\r': out += "\\r";  break;
            case '\t': out += "\\t";  break;
            default:
                if (c < 0x20) {
                    char buf[8];
                    std::snprintf(buf, sizeof(buf), "\\u%04x", c);
                    out += buf;
                } else {
                    out.push_back(static_cast<char>(c));
                }
                break;
        }
    }
    return out;
}

std::vector<uint8_t> resize_rgb_bilinear(
    const uint8_t* src, int src_w, int src_h, int dst_w, int dst_h) {
    std::vector<uint8_t> dst(static_cast<size_t>(dst_w) * dst_h * 3);
    const float scale_x = static_cast<float>(src_w) / static_cast<float>(dst_w);
    const float scale_y = static_cast<float>(src_h) / static_cast<float>(dst_h);
    for (int y = 0; y < dst_h; ++y) {
        float sy = (y + 0.5f) * scale_y - 0.5f;
        int y0 = std::clamp(static_cast<int>(sy), 0, src_h - 1);
        int y1 = std::min(y0 + 1, src_h - 1);
        float wy = std::clamp(sy - y0, 0.0f, 1.0f);
        for (int x = 0; x < dst_w; ++x) {
            float sx = (x + 0.5f) * scale_x - 0.5f;
            int x0 = std::clamp(static_cast<int>(sx), 0, src_w - 1);
            int x1 = std::min(x0 + 1, src_w - 1);
            float wx = std::clamp(sx - x0, 0.0f, 1.0f);

            const uint8_t* p00 = src + (static_cast<size_t>(y0) * src_w + x0) * 3;
            const uint8_t* p10 = src + (static_cast<size_t>(y0) * src_w + x1) * 3;
            const uint8_t* p01 = src + (static_cast<size_t>(y1) * src_w + x0) * 3;
            const uint8_t* p11 = src + (static_cast<size_t>(y1) * src_w + x1) * 3;
            uint8_t* out = dst.data() + (static_cast<size_t>(y) * dst_w + x) * 3;
            for (int c = 0; c < 3; ++c) {
                float top = p00[c] * (1.0f - wx) + p10[c] * wx;
                float bot = p01[c] * (1.0f - wx) + p11[c] * wx;
                out[c] = static_cast<uint8_t>(std::clamp(top * (1.0f - wy) + bot * wy + 0.5f, 0.0f, 255.0f));
            }
        }
    }
    return dst;
}

}  // namespace

struct gx_srv_engine {
    gamerx::engine::LumineEngine engine;
    std::string session_prompt;
    int32_t session_reasoning_mode = -1;
};

extern "C" {

GX_SRV_API gx_srv_engine* gx_srv_create(void) {
    gamerx::engine::LumineEngine::ensure_backend_initialized();
    return new gx_srv_engine();
}

GX_SRV_API void gx_srv_destroy(gx_srv_engine* h) {
    delete h;
}

GX_SRV_API int32_t gx_srv_backend_info(char* buf, size_t cap) {
    gamerx::engine::LumineEngine::ensure_backend_initialized();
    copy_str(buf, cap, gamerx::engine::LumineEngine::backend_info());
    return 0;
}

GX_SRV_API int32_t gx_srv_load_model_ex(
    gx_srv_engine* h,
    const char* model_path,
    const char* mmproj_path,
    int32_t n_gpu_layers,
    int32_t n_ctx,
    int32_t flash_attn,
    const char* kv_cache_type,
    int32_t n_ubatch,
    float temperature,
    float top_p,
    char* err_buf,
    size_t err_cap) {
    if (!h || !model_path || !mmproj_path) {
        copy_str(err_buf, err_cap, "Invalid arguments to gx_srv_load_model_ex");
        return -1;
    }
    std::string err;
    bool ok = h->engine.load_model(
        model_path,
        mmproj_path,
        n_gpu_layers,
        n_ctx,
        flash_attn != 0,
        err,
        kv_cache_type ? std::string(kv_cache_type) : std::string("f16"),
        n_ubatch,
        temperature,
        top_p);
    if (!ok) {
        copy_str(err_buf, err_cap, err);
        return -1;
    }
    copy_str(err_buf, err_cap, "");
    return 0;
}

GX_SRV_API int32_t gx_srv_load_model(
    gx_srv_engine* h,
    const char* model_path,
    const char* mmproj_path,
    int32_t n_gpu_layers,
    int32_t n_ctx,
    int32_t flash_attn,
    char* err_buf,
    size_t err_cap) {
    return gx_srv_load_model_ex(
        h, model_path, mmproj_path, n_gpu_layers, n_ctx, flash_attn,
        "f16", 1024, 1.0f, 0.95f, err_buf, err_cap);
}

GX_SRV_API int32_t gx_srv_set_sampling(
    gx_srv_engine* h,
    float temperature,
    float top_p) {
    if (!h) return -1;
    return h->engine.set_sampling_params(temperature, top_p) ? 0 : -1;
}

GX_SRV_API void gx_srv_unload_model(gx_srv_engine* h) {
    if (h) h->engine.unload_model();
}

GX_SRV_API int32_t gx_srv_is_loaded(gx_srv_engine* h) {
    return (h && h->engine.is_model_loaded()) ? 1 : 0;
}

GX_SRV_API int32_t gx_srv_reset(gx_srv_engine* h) {
    return (h && h->engine.reset_session()) ? 0 : -1;
}

GX_SRV_API void gx_srv_inject_director(gx_srv_engine* h, const char* instruction) {
    if (h && instruction) h->engine.inject_director(instruction);
}

GX_SRV_API int32_t gx_srv_set_session(
    gx_srv_engine* h,
    const char* system_prompt,
    int32_t reasoning_mode) {
    if (!h) return -1;
    std::string next_prompt = system_prompt ? std::string(system_prompt) : std::string();
    const bool changed = (next_prompt != h->session_prompt) || (reasoning_mode != h->session_reasoning_mode);
    h->session_prompt = std::move(next_prompt);
    h->session_reasoning_mode = reasoning_mode;
    if (changed) {
        h->engine.reset_session();
    }
    return 0;
}

GX_SRV_API int32_t gx_srv_infer_jpeg_ex(
    gx_srv_engine* h,
    const char* system_prompt,
    const uint8_t* jpeg_bytes,
    int32_t jpeg_len,
    int32_t max_tokens,
    int32_t reasoning_mode,
    char* json_out,
    size_t json_cap) {
    if (!h || !jpeg_bytes || jpeg_len <= 0 || !json_out || json_cap < 32) {
        copy_str(json_out, json_cap, "{\"ok\":false,\"error\":\"invalid arguments\"}");
        return -1;
    }

    using Clock = std::chrono::steady_clock;
    using Milliseconds = std::chrono::duration<double, std::milli>;
    const auto jpeg_start = Clock::now();
    int w = 0, ht = 0, comp = 0;
    unsigned char* decoded = stbi_load_from_memory(jpeg_bytes, jpeg_len, &w, &ht, &comp, 3);
    const auto jpeg_decode_ms = Milliseconds(Clock::now() - jpeg_start).count();
    if (!decoded || w <= 0 || ht <= 0) {
        copy_str(json_out, json_cap, "{\"ok\":false,\"error\":\"failed to decode JPEG image\"}");
        return -1;
    }

    // Only downscale images larger than 1280x720; NEVER upscale lower-resolution frames.
    constexpr int kMaxW = 1280;
    constexpr int kMaxH = 720;
    int infer_w = w;
    int infer_h = ht;
    std::vector<uint8_t> resized;
    const uint8_t* rgb_ptr = decoded;
    double image_resize_ms = 0.0;
    if (w > kMaxW || ht > kMaxH) {
        const float scale = std::min(static_cast<float>(kMaxW) / static_cast<float>(w),
                                     static_cast<float>(kMaxH) / static_cast<float>(ht));
        infer_w = std::max(2, (static_cast<int>(w * scale) / 2) * 2);
        infer_h = std::max(2, (static_cast<int>(ht * scale) / 2) * 2);
        const auto resize_start = Clock::now();
        resized = resize_rgb_bilinear(decoded, w, ht, infer_w, infer_h);
        image_resize_ms = Milliseconds(Clock::now() - resize_start).count();
        rgb_ptr = resized.data();
    }

    const std::string effective_prompt = (system_prompt && system_prompt[0] != '\0')
        ? std::string(system_prompt)
        : h->session_prompt;
    const int32_t effective_mode = (reasoning_mode >= 0)
        ? reasoning_mode
        : h->session_reasoning_mode;

    auto res = h->engine.infer_rgb720(
        effective_prompt,
        rgb_ptr,
        static_cast<uint32_t>(infer_w),
        static_cast<uint32_t>(infer_h),
        max_tokens > 0 ? max_tokens : 512,
        effective_mode);

    stbi_image_free(decoded);

    std::ostringstream oss;
    oss.imbue(std::locale::classic());
    oss << "{\"ok\":" << (res.ok ? "true" : "false")
        << ",\"inferenceMs\":" << res.inference_ms
        << ",\"timing\":{\"jpegDecodeMs\":" << jpeg_decode_ms
        << ",\"imageResizeMs\":" << image_resize_ms
        << ",\"lockWaitMs\":" << res.timing.lock_wait_ms
        << ",\"imagePrepareMs\":" << res.timing.image_prepare_ms
        << ",\"visionEncodeMs\":" << res.timing.vision_encode_ms
        << ",\"prefillMs\":" << res.timing.prefill_ms
        << ",\"decodeMs\":" << res.timing.decode_ms
        << ",\"sashMaintenanceMs\":" << res.timing.sash_maintenance_ms
        << ",\"mtpProposals\":" << res.timing.mtp_proposals
        << ",\"mtpAccepted\":" << res.timing.mtp_accepted << '}';
    if (res.chunk.thought.has_value() && !res.chunk.thought->empty()) {
        oss << ",\"thought\":\"" << json_escape(*res.chunk.thought) << "\"";
    }
    if (!res.raw_reply.empty()) {
        oss << ",\"rawReply\":\"" << json_escape(res.raw_reply) << "\"";
    }
    if (!res.error.empty()) {
        oss << ",\"error\":\"" << json_escape(res.error) << "\"";
    }
    oss << ",\"slices\":[";
    if (res.ok) {
        for (size_t i = 0; i < res.chunk.slices.size(); ++i) {
            if (i > 0) oss << ",";
            const auto& sl = res.chunk.slices[i];
            oss << "{\"dx\":" << sl.dx
                << ",\"dy\":" << sl.dy
                << ",\"wheel\":" << sl.wheel
                << ",\"keys\":[";
            bool first_k = true;
            for (uint16_t kid : sl.key_ids) {
                auto kb = gamerx::protocol::lookup_key_by_id(kid);
                if (!kb.has_value()) continue;
                if (!first_k) oss << ",";
                first_k = false;
                oss << "\"" << json_escape(std::string(kb->canonical_name)) << "\"";
            }
            oss << "]}";
        }
    }
    oss << "]}";

    copy_str(json_out, json_cap, oss.str());
    return res.ok ? 0 : -1;
}

GX_SRV_API int32_t gx_srv_infer_jpeg(
    gx_srv_engine* h,
    const char* system_prompt,
    const uint8_t* jpeg_bytes,
    int32_t jpeg_len,
    int32_t max_tokens,
    char* json_out,
    size_t json_cap) {
    return gx_srv_infer_jpeg_ex(h, system_prompt, jpeg_bytes, jpeg_len, max_tokens, -1, json_out, json_cap);
}

}  // extern "C"
