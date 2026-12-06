cmake_minimum_required(VERSION 3.24)
project(gamerx_native LANGUAGES C CXX)

# Keep llama.cpp on its native C++17 standard (u8"..." literals);
# enable C++20 only on gamerX's own targets below.

option(GAMERX_ENABLE_CUDA "Build embedded llama.cpp with CUDA backend" ON)

# Configure embedded llama.cpp (static libs linked into gamerx_core.dll)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_EXAMPLES OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_SERVER OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_TOOLS OFF CACHE BOOL "" FORCE)
set(LLAMA_BUILD_MTMD ON CACHE BOOL "" FORCE)
set(MTMD_VIDEO OFF CACHE BOOL "" FORCE)
set(GGML_BACKEND_DL OFF CACHE BOOL "" FORCE)

if (GAMERX_ENABLE_CUDA)
    set(GGML_CUDA ON CACHE BOOL "" FORCE)
    if (NOT DEFINED CMAKE_CUDA_ARCHITECTURES)
        set(CMAKE_CUDA_ARCHITECTURES "75" CACHE STRING "Target RTX 2080 Ti (Turing SM75)" FORCE)
    endif()
else()
    set(GGML_CUDA OFF CACHE BOOL "" FORCE)
endif()

add_subdirectory("${CMAKE_CURRENT_SOURCE_DIR}/../third_party/llama.cpp" "${CMAKE_BINARY_DIR}/llama.cpp")

add_library(gamerx_protocol STATIC
    src/protocol/keymap.cpp
    src/protocol/action_parser.cpp
    src/engine/sash_memory.cpp
)
target_compile_features(gamerx_protocol PUBLIC cxx_std_20)
target_include_directories(gamerx_protocol PUBLIC
    "${CMAKE_CURRENT_SOURCE_DIR}/src"
)

add_library(gamerx_core SHARED
    src/capi.cpp
    src/capture/dxgi_capture.cpp
    src/control/control_loop.cpp
    src/engine/lumine_engine.cpp
    src/input/hotkey_hook.cpp
    src/input/preflight.cpp
    src/input/send_input.cpp
    src/overlay/hud_window.cpp
)
target_compile_features(gamerx_core PRIVATE cxx_std_20)
target_compile_definitions(gamerx_core PRIVATE GAMERX_CORE_EXPORTS)
target_include_directories(gamerx_core
    PUBLIC
        "${CMAKE_CURRENT_SOURCE_DIR}/include"
    PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/src"
        "${CMAKE_CURRENT_SOURCE_DIR}/../third_party/llama.cpp/tools/mtmd"
)
target_link_libraries(gamerx_core PRIVATE
    gamerx_protocol
    llama
    mtmd
)

if (WIN32)
    target_link_libraries(gamerx_core PRIVATE user32 gdi32 dxgi d3d11 winmm)
endif()

add_executable(gamerx_protocol_tests
    tests/protocol_tests.cpp
)
target_link_libraries(gamerx_protocol_tests PRIVATE gamerx_protocol)

if (MSVC)
    target_compile_options(gamerx_protocol PUBLIC /utf-8)
    target_compile_options(gamerx_core PRIVATE /utf-8)
    target_compile_options(gamerx_protocol_tests PRIVATE /utf-8)
endif()
