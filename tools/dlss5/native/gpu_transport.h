#pragma once
#include <stdint.h>
#ifdef _WIN32
#define DLSS5_GPU_API extern "C" __declspec(dllexport)
#else
#define DLSS5_GPU_API extern "C"
#endif
// ABI 2. create/submit/poll/destroy require the same thread and current WGL context.
// RGBA8 2D textures use Ren'Py's premultiplied alpha. No transfer reads CPU pixels.
// submit/poll: 1 accepted/completed, 0 pending/busy, -1 failure. poll(dst=0) discards.
// submit flags: bit 0 clears residual history, bit 1 enables dynamic stabilization.
// Vendor NR always receives reset=1 until real engine motion guides are available.
DLSS5_GPU_API uint32_t dlss5_gpu_abi_version();
DLSS5_GPU_API void* dlss5_gpu_create(const wchar_t* pipe_name,uint32_t worker_pid,uint32_t width,uint32_t height,uint32_t timeout_ms,char* error,uint32_t capacity);
DLSS5_GPU_API int dlss5_gpu_submit(void* session,uint32_t source_texture,uint64_t sequence,uint32_t reset);
DLSS5_GPU_API int dlss5_gpu_poll(void* session,uint32_t destination_texture,uint64_t* sequence);
DLSS5_GPU_API int dlss5_gpu_status(void* session,char* json,uint32_t capacity);
DLSS5_GPU_API int dlss5_gpu_destroy(void* session);
// No GL context required. Only pass the authenticated, expected bridge PID.
DLSS5_GPU_API void* dlss5_gpu_verifier_create(uint32_t client_pid,uint64_t fence_handle,uint64_t adapter_luid,char* error,uint32_t capacity);
DLSS5_GPU_API uint64_t dlss5_gpu_verifier_completed(void* verifier);
DLSS5_GPU_API void dlss5_gpu_verifier_destroy(void* verifier);
