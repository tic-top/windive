/* C ABI of the Rust core (core/src/ffi.rs). Keep in sync with ffi.rs;
 * `cargo test --features c-reference` compiles tests/abi/abi_check.c against
 * this header and links it to the Rust exports. */
#ifndef SKYDIVE_CORE_H
#define SKYDIVE_CORE_H

#include <stdbool.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* 1 = apply (first or next batch), 0 = duplicate/stale, -1 = gap. */
int skydive_batch(int initialized, uint64_t previous, uint64_t current);
/* 1 when a frame stamp is fresh enough to act on, else 0. */
int skydive_fresh(int64_t latest, int64_t interrupted, int64_t stamp, int64_t now);
/* Writes the H.264 SEI timing (and optional 10-byte view) prefix; needs
 * capacity >= 104, returns bytes written or 0. */
int skydive_frame_prefix(uint8_t *output, int capacity, uint64_t capture,
                         int64_t submitted_us, int64_t display_us, const uint8_t *view, int view_size);

/* ---- H.264 access unit layout (core/src/frame.rs, core/src/ffi_frame.rs) ----
 * Per frame, no allocation. Byte offset in one Annex B access unit where the
 * skydive_frame_prefix SEIs go: 0 unless the unit starts with an access unit
 * delimiter (NAL type 9), else the start code of the NAL unit after it (H.264
 * puts the delimiter before any SEI). -1 when that delimiter has no NAL unit
 * after it, for size < 0, or for unit == NULL with size > 0. Fixture:
 * core/tests/fixtures/frame. */
int skydive_frame_prefix_offset(const uint8_t *unit, int size);
/* ---- end H.264 access unit layout ---- */

typedef struct {
    double interval;
    double early_allowance;
    double next_time;
    bool has_next_time;
} SkydiveVideoCadence;

SkydiveVideoCadence skydive_video_cadence_init(double fps, double display_fps);
/* 0 = let the frame through, otherwise seconds to wait. Capture callbacks pass
 * allow_early = true, timer retries false. */
double skydive_video_cadence_delay(SkydiveVideoCadence *state, double time, bool allow_early);
void skydive_video_cadence_reset(SkydiveVideoCadence *state);

/* Session history (core/src/history/api.rs). One JSON request per call:
 * {"op": ..., ...}; the response is {"ok": ...} or {"error": name}, plus
 * "state" when called on a handle. `handle` may be NULL for stateless ops.
 * `now` is wall-clock Unix seconds. Free responses with skydive_string_free.
 * A handle must be used by one thread at a time. */
typedef struct SkydiveHistory SkydiveHistory;
SkydiveHistory *skydive_history_new(void);
void skydive_history_free(SkydiveHistory *handle);
char *skydive_history_call(SkydiveHistory *handle, const char *request, double now);
void skydive_string_free(char *text);

typedef struct SkydiveReservation SkydiveReservation;
SkydiveReservation *skydive_reservation_new(void);
char *skydive_reservation_call(const SkydiveReservation *handle, const char *request);
void skydive_reservation_free(SkydiveReservation *handle);

/* ---- SD application lifecycle and ordered effects (core/APPLICATION.md) ----
 * One versioned JSON request per call. Free replies with skydive_string_free.
 * Use one handle per session, on one thread at a time; free it once after
 * the last call. NULL is allowed only for stateless operations. */
typedef struct SkydiveApplication SkydiveApplication;
SkydiveApplication *skydive_application_new(void);
void skydive_application_free(SkydiveApplication *handle);
char *skydive_application_call(SkydiveApplication *handle, const char *request);

#define SKYDIVE_CONTROL_ABI_VERSION 1

typedef struct {
    uint64_t device;
    double quiet_ms;
    uint32_t kind, code;
    int64_t now_ntp;
} SkydiveControlEvent;

typedef struct {
    uint64_t revision, quiet_until_ns;
    uint32_t allowed, submit, microphone, takeover, record, focused, switching, pointer_return_ms;
    uint64_t buttons_down;
} SkydiveControl;

bool skydive_application_control(SkydiveApplication *handle, uint64_t generation, uint64_t now_ns,
                                 const SkydiveControlEvent *events, uint32_t count, SkydiveControl *out);
bool skydive_control_permits(const SkydiveControl *control, uint64_t revision, uint64_t now_ns);
bool skydive_control_frame(const SkydiveControl *control, int64_t captured, int64_t resume);
uint32_t skydive_control_panel(uint32_t intent, bool setup_complete, bool working, bool voice_on,
                               bool voice_starting, bool blocked, bool expanded_visible);
uint32_t skydive_control_handback(bool has_cursor, bool same_screen, bool inside, double dx, double dy);
uint64_t skydive_control_quiet(double ms);
typedef struct SkydiveNack SkydiveNack;
bool skydive_nack_active(SkydiveNack *handle);
void skydive_nack_record(SkydiveNack *handle, uint32_t activity, int64_t at, int64_t quiet);

/* ---- Session info, offer and NACK (core/src/session_api.rs) ----
 * Same conventions as the history calls: one JSON request {"op": ...} per
 * call, reply {"ok": ...} or {"error": name}, freed with skydive_string_free.
 * NACK times are integer nanoseconds relative to the capture origin. */
typedef struct SkydiveSession SkydiveSession;
SkydiveSession *skydive_session_new(void);
void skydive_session_free(SkydiveSession *handle);
char *skydive_session_call(SkydiveSession *handle, const char *request);
SkydiveNack *skydive_nack_new(void);
void skydive_nack_free(SkydiveNack *handle);
char *skydive_nack_call(SkydiveNack *handle, const char *request);
/* ---- end session info, offer and NACK ---- */
/* ---- Realtime commands (core/src/commands/api.rs, core/src/ffi_commands.rs) ----
 * The command queue, drafts, safety checks, input receipts, freshness,
 * confirmation rules and platform-neutral actions of one session. Same JSON
 * envelope as the history calls; clocks travel inside the request ("nowNtp",
 * "now"). `handle` may be NULL for stateless ops. Free responses with
 * skydive_string_free. A handle must be used by one thread at a time. */
typedef struct SkydiveCommands SkydiveCommands;
SkydiveCommands *skydive_commands_new(void);
void skydive_commands_free(SkydiveCommands *handle);
char *skydive_commands_call(SkydiveCommands *handle, const char *request);
/* ---- end realtime commands ---- */

/* ---- Pointer motion (core/src/motion.rs, ffi_motion.rs) ----
 * A computer.move travels from the model cursor to the target over a planned
 * duration: plan once, then loop { sleep until wake(elapsed); step(elapsed);
 * post the event } until step reports done. Times are nanoseconds since the
 * move started. Presets: 0 deliberate, 1 balanced (default), 2 fast. */
typedef struct {
    double start_x, start_y, target_x, target_y;
    uint64_t duration_ns; /* 0 = one event at the target */
    double sent_x, sent_y;
    uint8_t easing;       /* 0 exponential, 1 smoothstep */
    bool done;
} SkydiveMotion;
typedef struct {
    double x, y;
    int64_t delta_x, delta_y; /* integer event deltas, sum to the rounded offset */
    bool done;
} SkydiveMotionStep;
#define SKYDIVE_MOTION_STEP_NS 8000000
#define SKYDIVE_MOTION_EXACT_SLEEP_NS 2500000
int skydive_motion_preset(const char *name);
/* 0 ok, 1 invalid speed, 2 invalid geometry or preset. */
int skydive_motion_plan(double start_x, double start_y, double target_x, double target_y,
                        double points_per_unit, int preset, bool has_speed, double speed,
                        bool holding, bool local, SkydiveMotion *out);
void skydive_motion_step(SkydiveMotion *motion, uint64_t elapsed_ns, SkydiveMotionStep *out);
uint64_t skydive_motion_wake(const SkydiveMotion *motion, uint64_t elapsed_ns);
uint64_t skydive_motion_duration_ns(double distance, double rate, bool ordinary, bool local);
double skydive_motion_ease(double progress, int easing);
/* ---- end pointer motion ---- */
/* ---- Inspection sizes, mapping and state (core/src/inspection, core/src/ffi_inspection.rs) ----
 * Plain functions for sizes and coordinate mapping (zero size = invalid
 * input), and a JSON handle for the inspection state of one session: which
 * encoded pictures exist, the pending computer.inspect request and its 3 s
 * acknowledgement deadline. Protocol in core/src/inspection/api.rs; "now" is
 * the host's monotonic clock in seconds. `handle` may be NULL for stateless
 * ops. Free responses with skydive_string_free. */
typedef struct {
    double width;
    double height;
} SkydiveSize;
SkydiveSize skydive_video_size(SkydiveSize points, SkydiveSize native, double strip);
SkydiveSize skydive_detail_size(SkydiveSize points, SkydiveSize native, SkydiveSize active, SkydiveSize composite);
SkydiveSize skydive_fit_size(SkydiveSize native, int64_t budget, SkydiveSize extra);
SkydiveSize skydive_edge_size(SkydiveSize native);
SkydiveSize skydive_strip_size(SkydiveSize base, double strip);
SkydiveSize skydive_stream_size(SkydiveSize base, SkydiveSize points, SkydiveSize native, SkydiveSize extra);
int64_t skydive_size_blocks(SkydiveSize size, SkydiveSize extra);
int64_t skydive_target_bitrate(int64_t pixels, double fps, double scale);
int64_t skydive_capture_time(uint64_t ntp_ns, uint64_t *fixed);
int64_t skydive_encoder_ntp(uint32_t rtp, int64_t capture_ntp);
double skydive_map_pixel(double value, double source, double destination);
bool skydive_frame_to_screen(int64_t x, int64_t y, int64_t width, int64_t height, const double *bounds, double *out);
bool skydive_screen_to_frame(double px, double py, int64_t width, int64_t height, const double *bounds, bool clamped,
                             int64_t *out);
typedef struct SkydiveInspection SkydiveInspection;
SkydiveInspection *skydive_inspection_new(void);
void skydive_inspection_free(SkydiveInspection *handle);
char *skydive_inspection_call(SkydiveInspection *handle, const char *request);
/* ---- end inspection ---- */

/* ---- Multi-display layout, SVIEW and cursor (core/src/display/) ----
 * Plain values in, caller-owned arrays, no allocation. Frame sizes come from
 * skydive_video_size / skydive_detail_size above. Rects are doubles with Swift
 * rounding (half away from zero). Display bounds are in desktop coordinates,
 * tiles in composed-frame pixels from the top left. */
#define SKYDIVE_DISPLAY_STRIP 112
typedef struct { double x, y, width, height; } SkydiveRect;

typedef struct {
    int64_t width, height;               /* composed frame */
    int64_t active_width, active_height; /* active display, top left */
    int64_t strip;
    int32_t bottom;                      /* 1: strip below (portrait), 0: right */
    int32_t count;                       /* displays = tiles */
} SkydiveDisplayLayout;

/* 0, or 1 cannot arrange / 2 no room / 3 invalid display. tiles holds count rects. */
int32_t skydive_display_layout(int64_t active_width, int64_t active_height, SkydiveRect active_bounds,
                               const SkydiveRect *displays, int32_t count, int64_t strip,
                               SkydiveDisplayLayout *layout, SkydiveRect *tiles);
/* -2 outside, -1 active area, otherwise the tile index. */
int32_t skydive_display_hit(const SkydiveDisplayLayout *layout, const SkydiveRect *tiles, int64_t x, int64_t y);
/* Inspect-frame tile point to the same display's tile in the ordinary frame. */
bool skydive_display_remap(const SkydiveDisplayLayout *detail, const SkydiveRect *detail_tiles,
                           const SkydiveDisplayLayout *video, const SkydiveRect *video_tiles,
                           int64_t x, int64_t y, int64_t *out_x, int64_t *out_y);

/* One-based display numbers in list order; cursor 0 = pointer unknown (x, y 0). */
typedef struct { int32_t view, cursor, x, y; } SkydiveDisplayView;
bool skydive_display_view(const SkydiveRect *displays, int32_t count, int64_t active_index,
                          bool has_pointer, double x, double y, SkydiveDisplayView *output);
/* 10-byte SVIEW v1 payload, returns 1; 0 when view is not 1...255. */
int32_t skydive_display_view_payload(int64_t view, bool has_cursor, int64_t cursor, bool has_x, int64_t x,
                                     bool has_y, int64_t y, uint8_t *output);

/* Thumbnail preview state (Swift DisplayPointer). */
typedef struct { int32_t active, tile; int64_t x, y; } SkydiveDisplayPreview;
#define SKYDIVE_COMMAND_OTHER 0
#define SKYDIVE_COMMAND_MOVE 1       /* x, y resolved in the ordinary frame */
#define SKYDIVE_COMMAND_LEFT_CLICK 2
#define SKYDIVE_COMMAND_PASS 3       /* sleep, wait, release */
/* -1 unsupported, 0 input, 1 preview, 2 select (selected = tile). layout NULL for one display. */
int32_t skydive_display_route(const SkydiveDisplayLayout *layout, const SkydiveRect *tiles,
                              SkydiveDisplayPreview *preview, int32_t command, int64_t x, int64_t y,
                              bool absolute, bool holding, int32_t *selected);

/* Arrow overlay in video pixels for a global pointer on the display at bounds;
 * arrow and hotspot in desktop units. Bottom-left origin unless top_left. */
bool skydive_cursor_rect(double pointer_x, double pointer_y, SkydiveRect bounds, SkydiveSize frame,
                         SkydiveSize arrow, double hotspot_x, double hotspot_y, bool top_left, SkydiveRect *output);
/* JSON per call (ops in core/src/display/api.rs; fixtures in core/tests/fixtures/display).
 * The handle holds the thumbnail preview for "route"; stateless ops accept NULL.
 * The reply is freed with skydive_string_free. */
typedef struct SkydiveDisplay SkydiveDisplay;
SkydiveDisplay *skydive_display_new(void);
void skydive_display_free(SkydiveDisplay *handle);
char *skydive_display_call(SkydiveDisplay *handle, const char *request);
/* ---- end multi-display layout and cursor ---- */

/* ---- Annotations (core/src/annotations, core/src/ffi_annotations.rs) ----
 * Shapes, labels and computer.ink (pens, playback timing, marker, eraser,
 * selection copy/cut/paste) plus the canvas registry of one session. The core
 * returns neutral marks and ordered effects; hosts draw, rasterise copies and
 * run the timers. Protocol in core/src/annotations/api.rs. A null handle is
 * allowed for the stateless ops. Free replies with skydive_string_free. */
typedef struct SkydiveAnnotations SkydiveAnnotations;
SkydiveAnnotations *skydive_annotations_new(void);
void skydive_annotations_free(SkydiveAnnotations *handle);
char *skydive_annotations_call(SkydiveAnnotations *handle, const char *request);
/* ---- end annotations ---- */

/* ---- User-facing flow and copy (core/src/ui, core/src/ffi_ui.rs) ----
 * The string catalog, first-run setup steps, composer controls per session
 * state, composer menu, settings with launch defaults, the Esc-twice stop
 * rule, and the notices for session ends and command failures. One JSON request per
 * call, ops in core/src/ui/mod.rs. The handle holds the setup of one app run;
 * NULL is allowed for the stateless ops. Free replies with skydive_string_free. */
typedef struct SkydiveUI SkydiveUI;
SkydiveUI *skydive_ui_new(void);
void skydive_ui_free(SkydiveUI *handle);
char *skydive_ui_call(SkydiveUI *handle, const char *request);
/* ---- end user-facing flow and copy ---- */

typedef struct SkydiveDiagnostics SkydiveDiagnostics;
SkydiveDiagnostics *skydive_diagnostics_new(void);
void skydive_diagnostics_free(SkydiveDiagnostics *handle);
char *skydive_diagnostics_call(SkydiveDiagnostics *handle, const char *request);

typedef struct {
    double press_scale, pill_scale, pill_shift;
    bool settled;
} SkydiveComposerSubmit;
typedef struct { double response, damping_fraction, blend_duration; } SkydiveComposerFoldSpring;
typedef struct { double from, to, velocity; } SkydiveComposerFold;
typedef struct {
    double progress, velocity;
    bool settled;
} SkydiveComposerFoldSample;
typedef struct { double from, to, duration; } SkydiveComposerHighlight;
typedef struct {
    double angle;
    bool settled;
} SkydiveComposerOrbTurn;
typedef struct { double start, end, opacity; } SkydiveComposerShimmer;
double skydive_composer_submit_duration(void);
SkydiveComposerSubmit skydive_composer_submit(double elapsed);
SkydiveComposerFoldSpring skydive_composer_fold_spring(double to);
SkydiveComposerFoldSample skydive_composer_fold(SkydiveComposerFold fold, double elapsed);
double skydive_composer_fold_width(double progress, double field_width, double diameter);
double skydive_composer_fold_drop(double progress, double diameter, double orb);
SkydiveComposerHighlight skydive_composer_highlight_target(bool enabled, bool hovered, bool pressed, bool reduce_motion);
double skydive_composer_highlight_opacity(SkydiveComposerHighlight highlight, double elapsed);
SkydiveComposerOrbTurn skydive_composer_orb_turn(double from, bool turning, double elapsed);
SkydiveComposerShimmer skydive_composer_shimmer(double time);

#ifdef __cplusplus
}
#endif

#endif
