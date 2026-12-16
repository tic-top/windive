#ifndef SKYDIVE_CORE_H
#define SKYDIVE_CORE_H

#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32) && defined(SKYDIVE_SESSION_IMPLEMENTATION)
#define SKYDIVE_EXPORT __declspec(dllexport)
#else
#define SKYDIVE_EXPORT
#endif

SKYDIVE_EXPORT int skydive_batch(int initialized, uint64_t previous, uint64_t current);
SKYDIVE_EXPORT int skydive_fresh(int64_t latest, int64_t interrupted, int64_t stamp, int64_t now);
SKYDIVE_EXPORT int skydive_frame_prefix(uint8_t *output, int capacity, uint64_t capture,
                                       int64_t submitted_us, int64_t display_us, const uint8_t *view, int view_size);

#undef SKYDIVE_EXPORT

typedef struct {
    double interval;
    double early_allowance;
    double next_time;
    bool has_next_time;
} SkydiveVideoCadence;

#if defined(SKYDIVE_CADENCE_HEADER_ONLY)
#define SKYDIVE_CADENCE_API static inline
#else
#define SKYDIVE_CADENCE_API
#endif

SKYDIVE_CADENCE_API SkydiveVideoCadence skydive_video_cadence_init(double fps, double display_fps);
SKYDIVE_CADENCE_API double skydive_video_cadence_delay(SkydiveVideoCadence *state, double time, bool allow_early);
SKYDIVE_CADENCE_API void skydive_video_cadence_reset(SkydiveVideoCadence *state);

#if defined(SKYDIVE_CADENCE_HEADER_ONLY) || defined(SKYDIVE_CADENCE_IMPLEMENTATION)

static inline double skydive_cadence_max(double first, double second) {
    return first < second ? second : first;
}

SKYDIVE_CADENCE_API SkydiveVideoCadence skydive_video_cadence_init(double fps, double display_fps) {
    SkydiveVideoCadence state = {1.0 / skydive_cadence_max(1.0, fps),
                                 0.5 / skydive_cadence_max(1.0, display_fps), 0.0, false};
    return state;
}

SKYDIVE_CADENCE_API double skydive_video_cadence_delay(SkydiveVideoCadence *state, double time, bool allow_early) {
    if (state->has_next_time) {
        double due = state->next_time - (allow_early ? state->early_allowance : 0.0);
        if (time < due) {
            return state->next_time - time;
        }
    }
    double previous = state->has_next_time ? state->next_time : time;
    state->next_time = skydive_cadence_max(previous, time - state->early_allowance) + state->interval;
    state->has_next_time = true;
    return 0.0;
}

SKYDIVE_CADENCE_API void skydive_video_cadence_reset(SkydiveVideoCadence *state) {
    state->next_time = 0.0;
    state->has_next_time = false;
}

#endif

#undef SKYDIVE_CADENCE_API

#ifdef __cplusplus
}
#endif

#endif
