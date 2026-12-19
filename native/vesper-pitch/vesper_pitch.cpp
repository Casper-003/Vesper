#define VESPER_PITCH_EXPORTS
#include "vesper_pitch.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <vector>

#if defined(_MSC_VER)
#  pragma warning(push, 0)
#  pragma warning(disable: 4100 4127 4244 4267 4305 4389 4458 4702)
#endif
#include "signalsmith-stretch/signalsmith-stretch.h"
#if defined(_MSC_VER)
#  pragma warning(pop)
#endif

namespace {

constexpr int32_t kInitialScratchFrames = 4096;
constexpr float kMinSemitones = -6.0f;
constexpr float kMaxSemitones = 6.0f;

inline float SanitizeSample(float value) noexcept {
    return std::isfinite(value) ? value : 0.0f;
}

struct VesperPitchContext {
    signalsmith::stretch::SignalsmithStretch<float> stretch;
    int32_t channels = 2;
    int32_t sampleRate = 48000;
    std::array<std::vector<float>, 2> inPlanar;
    std::array<std::vector<float>, 2> outPlanar;

    VesperPitchContext(int32_t requestedChannels, int32_t requestedSampleRate)
        : channels(std::clamp(requestedChannels, 1, 2)),
          sampleRate(std::max(8000, requestedSampleRate)) {
        stretch.presetDefault(channels, static_cast<float>(sampleRate), false);
        EnsureCapacity(kInitialScratchFrames);
    }

    void EnsureCapacity(int32_t frames) {
        if (frames <= 0) {
            return;
        }
        const auto required = static_cast<size_t>(frames);
        for (int32_t c = 0; c < channels; ++c) {
            if (inPlanar[c].size() < required) {
                inPlanar[c].resize(required, 0.0f);
            }
            if (outPlanar[c].size() < required) {
                outPlanar[c].resize(required, 0.0f);
            }
        }
    }
};

} // namespace

extern "C" {

VESPER_PITCH_API void* VESPER_PITCH_CALL vesper_pitch_create(int32_t channels, int32_t sample_rate) {
    try {
        return new VesperPitchContext(channels, sample_rate);
    } catch (...) {
        return nullptr;
    }
}

VESPER_PITCH_API void VESPER_PITCH_CALL vesper_pitch_destroy(void* handle) {
    if (handle == nullptr) {
        return;
    }
    try {
        delete static_cast<VesperPitchContext*>(handle);
    } catch (...) {
    }
}

VESPER_PITCH_API void VESPER_PITCH_CALL vesper_pitch_reset(void* handle) {
    if (handle == nullptr) {
        return;
    }
    try {
        auto* ctx = static_cast<VesperPitchContext*>(handle);
        ctx->stretch.reset();
    } catch (...) {
    }
}

VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_get_input_latency(void* handle) {
    if (handle == nullptr) {
        return 0;
    }
    try {
        const auto* ctx = static_cast<const VesperPitchContext*>(handle);
        return std::max(0, ctx->stretch.inputLatency());
    } catch (...) {
        return 0;
    }
}

VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_get_output_latency(void* handle) {
    if (handle == nullptr) {
        return 0;
    }
    try {
        const auto* ctx = static_cast<const VesperPitchContext*>(handle);
        return std::max(0, ctx->stretch.outputLatency());
    } catch (...) {
        return 0;
    }
}

VESPER_PITCH_API void VESPER_PITCH_CALL vesper_pitch_set_params(
    void* handle,
    float semitones,
    float tonality_limit_hz,
    float formant_compensation_strength,
    float formant_base_hz) {
    if (handle == nullptr) {
        return;
    }
    try {
        auto* ctx = static_cast<VesperPitchContext*>(handle);
        const float clampedSemi = std::isfinite(semitones)
            ? std::clamp(semitones, kMinSemitones, kMaxSemitones)
            : 0.0f;
        const float clampedStrength = std::isfinite(formant_compensation_strength)
            ? std::clamp(formant_compensation_strength, 0.0f, 1.0f)
            : 0.0f;
        const float sr = static_cast<float>(ctx->sampleRate);
        const float tonalityLimit = (std::isfinite(tonality_limit_hz) && tonality_limit_hz > 0.0f)
            ? std::clamp(tonality_limit_hz / sr, 0.0f, 0.45f)
            : 0.0f;

        ctx->stretch.setTransposeSemitones(clampedSemi, tonalityLimit);

        if (clampedStrength <= 0.001f || std::fabs(clampedSemi) < 1e-4f) {
            ctx->stretch.setFormantSemitones(0.0f, false);
        } else {
            const float baseNorm = (std::isfinite(formant_base_hz) && formant_base_hz > 0.0f)
                ? std::clamp(formant_base_hz / sr, 0.0f, 0.1f)
                : 0.0f;
            ctx->stretch.setFormantBase(baseNorm);
            ctx->stretch.setFormantSemitones(clampedSemi * (1.0f - clampedStrength), true);
        }
    } catch (...) {
    }
}

VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_process_interleaved(
    void* handle,
    const float* interleaved_in,
    float* interleaved_out,
    int32_t frames) {
    if (handle == nullptr || interleaved_in == nullptr || interleaved_out == nullptr || frames <= 0) {
        return 0;
    }
    try {
        auto* ctx = static_cast<VesperPitchContext*>(handle);
        ctx->EnsureCapacity(frames);

        const int32_t ch = ctx->channels;
        for (int32_t i = 0; i < frames; ++i) {
            const size_t base = static_cast<size_t>(i) * static_cast<size_t>(ch);
            for (int32_t c = 0; c < ch; ++c) {
                ctx->inPlanar[c][static_cast<size_t>(i)] = SanitizeSample(interleaved_in[base + static_cast<size_t>(c)]);
            }
        }

        float* inPtrs[2] = { ctx->inPlanar[0].data(), ch > 1 ? ctx->inPlanar[1].data() : ctx->inPlanar[0].data() };
        float* outPtrs[2] = { ctx->outPlanar[0].data(), ch > 1 ? ctx->outPlanar[1].data() : ctx->outPlanar[0].data() };
        ctx->stretch.process(inPtrs, frames, outPtrs, frames);

        for (int32_t i = 0; i < frames; ++i) {
            const size_t base = static_cast<size_t>(i) * static_cast<size_t>(ch);
            for (int32_t c = 0; c < ch; ++c) {
                interleaved_out[base + static_cast<size_t>(c)] = SanitizeSample(ctx->outPlanar[c][static_cast<size_t>(i)]);
            }
        }
        return frames;
    } catch (...) {
        return 0;
    }
}

VESPER_PITCH_API int32_t VESPER_PITCH_CALL vesper_pitch_flush_interleaved(
    void* handle,
    float* interleaved_out,
    int32_t frames) {
    if (handle == nullptr || interleaved_out == nullptr || frames <= 0) {
        return 0;
    }
    try {
        auto* ctx = static_cast<VesperPitchContext*>(handle);
        ctx->EnsureCapacity(frames);

        const int32_t ch = ctx->channels;
        float* outPtrs[2] = { ctx->outPlanar[0].data(), ch > 1 ? ctx->outPlanar[1].data() : ctx->outPlanar[0].data() };
        ctx->stretch.flush(outPtrs, frames, 1.0f);

        for (int32_t i = 0; i < frames; ++i) {
            const size_t base = static_cast<size_t>(i) * static_cast<size_t>(ch);
            for (int32_t c = 0; c < ch; ++c) {
                interleaved_out[base + static_cast<size_t>(c)] = SanitizeSample(ctx->outPlanar[c][static_cast<size_t>(i)]);
            }
        }
        return frames;
    } catch (...) {
        return 0;
    }
}

} // extern "C"
