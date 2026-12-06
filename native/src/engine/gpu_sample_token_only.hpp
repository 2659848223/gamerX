#pragma once

#include "llama.h"

namespace gamerx::engine {

// Append after the sampler that selects a token. An incomplete backend chain
// never reaches this stage and keeps its intermediate data for CPU sampling.
inline llama_sampler* make_gpu_sample_token_only_sampler() {
    static llama_sampler_i iface = {
        .name = [](const llama_sampler*) { return "gamerx-token-only"; },
        .accept = nullptr,
        .apply = [](llama_sampler*, llama_token_data_array*) {},
        .reset = nullptr,
        .clone = nullptr,
        .free = nullptr,
        .backend_init = [](llama_sampler*, ggml_backend_buffer_type_t, uint32_t) { return true; },
        .backend_accept = nullptr,
        .backend_apply = [](llama_sampler*, ggml_context*, ggml_cgraph*, llama_sampler_data* data) {
            if (data->sampled) {
                data->logits = nullptr;
                data->probs = nullptr;
                data->candidates = nullptr;
            }
        },
        .backend_set_input = nullptr,
        .backend_reset = nullptr,
        .copy_state = nullptr,
    };
    return llama_sampler_init(&iface, nullptr);
}

}  // namespace gamerx::engine
