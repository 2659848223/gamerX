#!/usr/bin/env bash
set -euo pipefail

cd /opt/Lumine2/server
export CUDA_HOME=/usr/local/cuda
export DEBIAN_FRONTEND=noninteractive
export UV_PYTHON_INSTALL_DIR="$PWD/.install-cache/python"
export UV_CACHE_DIR="$PWD/.install-cache/uv-cache"
export HF_HOME="$PWD/.install-cache/huggingface"
mkdir -p "$UV_PYTHON_INSTALL_DIR" "$UV_CACHE_DIR" "$HF_HOME"

if [[ -n "${LUMINE_HOST_MODEL_DIR:-}" || -f /models/config.json ]]; then
    export MODEL_PATH=/models
else
    # Installation and startup use the same complete checkpoint.
    export MODEL_PATH=/models/$(printf '%s\n%s\n' "$MODEL_REPO" "${MODEL_REVISION:-}" | sha256sum | cut -c1-16)
    if [[ ! -f "$MODEL_PATH/.download-complete" ]]; then
        revision_args=()
        [[ -z "${MODEL_REVISION:-}" ]] || revision_args=(--revision "$MODEL_REVISION")
        uvx --python 3.13 --from huggingface-hub hf download "$MODEL_REPO" \
            --local-dir "$MODEL_PATH" "${revision_args[@]}"
        test -f "$MODEL_PATH/config.json"
        touch "$MODEL_PATH/.download-complete"
    fi
fi
if [[ ! -f "$MODEL_PATH/config.json" ]]; then
    echo 'LUMINE_MODEL_DIR must point to a complete Lumine 2 checkpoint containing config.json.' >&2
    exit 1
fi

revision=$(git rev-parse HEAD)
gpu_arch=$(nvidia-smi --query-gpu=compute_cap --format=csv,noheader,nounits | tr -d ' .\r\n')
case "$gpu_arch" in
    90|120) ;;
    *) echo "Lumine 2 needs one SM90 or SM120 GPU, found $gpu_arch" >&2; exit 1 ;;
esac
venv="$PWD/.install-cache/venv-${revision:0:12}-sm${gpu_arch}"
if [[ ! -x "$venv/bin/python" ]]; then
    uv venv --python 3.13 --seed "$venv"
fi
ln -sfn "$venv" .venv
if [[ ! -f "$venv/.lumine2-ready" ]]; then
    bash install.sh --model-path "$MODEL_PATH"
    touch "$venv/.lumine2-ready"
fi
exec bash start.sh --idle-reset-secs 3600
