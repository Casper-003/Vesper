#pragma once

#include <stdint.h>

#if defined(_WIN32)
#  if defined(VESPER_PITCH_EXPORTS)
#    define VESPER_PITCH_API __declspec(dllexport)
#  else
#    define VESPER_PITCH_API __declspec(dllimport)
#  endif
#  define VESPER_PITCH_CALL __cdecl
#else
#  define VESPER_PITCH_API __attribute__((visibility("default")))
#  define VESPER_PITCH_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

VESPER_PITCH_API void* VESPER_PITCH_CALL vesper_pitch_create(int32_t channels, int32_t sample_rate);
VESPER_PITCH_API void VESPER_PITCH_CALL vesper_pitch_destroy(void* handle);
VESPER_PITCH_API void VESPER_PITCH_CALL vesper_pitch_reset(void* handle);
VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_get_input_latency(void* handle);
VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_get_output_latency(void* handle);
VESPER_PITCH_API void VESPER_PITCH_CALL vesper_pitch_set_params(
    void* handle,
    float semitones,
    float tonality_limit_hz,
    float formant_compensation_strength,
    float formant_base_hz);
VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_process_interleaved(
    void* handle,
    const float* interleaved_in,
    float* interleaved_out,
    int32_t frames);
VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_flush_interleaved(
    void* handle,
    float* interleaved_out,
    int32_t frames);

#ifdef __cplusplus
}
#endif
