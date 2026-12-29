/* C ABI of the Rust core (core/src/ffi.rs). Keep in sync with ffi.rs;
 * `cargo test --features c-reference` compiles tests/abi/abi_check.c against
 * this header and links it to the Rust exports. */
#ifndef SKYDIVE_CORE_H
#define SKYDIVE_CORE_H

#include <stdbool.h>
#include <stddef.h>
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
SkydiveReservation *skydive_reservation_new(bool enabled);
char *skydive_reservation_call(const SkydiveReservation *handle, const char *request);
void skydive_reservation_free(SkydiveReservation *handle);

typedef struct SkydiveMicrophone SkydiveMicrophone;
SkydiveMicrophone *skydive_microphone_new(void);
char *skydive_microphone_call(const SkydiveMicrophone *handle, const char *request);
void skydive_microphone_free(SkydiveMicrophone *handle);

typedef struct SkydiveDisplayFollow SkydiveDisplayFollow;
SkydiveDisplayFollow *skydive_display_follow_new(void);
char *skydive_display_follow_call(const SkydiveDisplayFollow *handle, const char *request);
void skydive_display_follow_free(SkydiveDisplayFollow *handle);

typedef struct {
    int64_t average;
    int64_t burst_bytes;
    double burst_seconds;
    int64_t window_bytes;
    double window_seconds;
    int32_t key_frame_frames;
    int32_t key_frame_seconds;
    int32_t max_qp;
    int32_t reserved;
} SkydiveEncoderRate;
bool skydive_encoder_rate(int64_t ceiling, int64_t estimate, SkydiveEncoderRate *output);

bool skydive_microphone_admits(uint32_t waiting, uint32_t frames);
double skydive_microphone_volume(double requested);
void skydive_microphone_amplify(int16_t *samples, size_t count, double volume);

/* ---- Recording plan (core/RECORDING.md) ---- */
char *skydive_recording_call(const char *request);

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
                               bool voice_starting, bool expanded_visible, bool focused, bool has_draft,
                               bool keep_session);
uint32_t skydive_control_clearance(uint32_t contact, bool visible, bool focused, bool over);
bool skydive_control_clearance_ended(bool held, double idle_ms);
uint32_t skydive_control_handback(bool has_cursor, bool same_screen, bool inside);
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

typedef struct {
    uint64_t wait_ns;
    uint32_t key;
    bool down;
} SkydiveStrokeStep;

bool skydive_stroke_step(uint32_t kind, uint32_t keys, uint32_t index, double textMs, SkydiveStrokeStep *out);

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

SkydiveSize skydive_scaled_video_size(SkydiveSize points, SkydiveSize native, double strip, const char *scale);

/* ---- Multi-display layout, SVIEW and cursor (core/src/display/) ----
 * Plain values in, caller-owned arrays, no allocation. Frame sizes come from
 * skydive_video_size / skydive_detail_size above. Rects are doubles with Swift
 * rounding (half away from zero). Display bounds are in desktop coordinates,
 * tiles in composed-frame pixels from the top left. */
#define SKYDIVE_DISPLAY_STRIP 112
#define SKYDIVE_DISPLAY_MISSING 0.45
#define SKYDIVE_THUMBNAIL_REFRESH 0.5
#define SKYDIVE_THUMBNAIL_LIFETIME 1.0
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
double skydive_display_outline(SkydiveRect tile);
SkydiveRect skydive_display_fit(SkydiveRect tile, double width, double height);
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

typedef struct SkydiveInkProgress {
    uint64_t key;
    double drawn;
    double length;
} SkydiveInkProgress;
uint32_t skydive_ink_frame(SkydiveAnnotations *handle, uint64_t surface, double now,
                           SkydiveInkProgress *out, uint32_t capacity, bool *playing);
typedef struct SkydiveInkStep {
    uint32_t from;
    uint32_t until;
    bool rebuild;
} SkydiveInkStep;
typedef struct SkydiveInkPlan {
    SkydiveInkStep shapes;
    SkydiveInkStep ink;
    SkydiveRect dirty;
    bool live;
} SkydiveInkPlan;
bool skydive_ink_plan(SkydiveAnnotations *handle, uint64_t surface, bool fresh, SkydiveInkPlan *out);
uint32_t skydive_ink_path(SkydiveAnnotations *handle, uint64_t surface, uint64_t key,
                          double *points, uint32_t capacity);

typedef struct SkydiveInkWindow {
    uint64_t id;
    SkydiveRect rect;
    bool normal;
    bool covers;
} SkydiveInkWindow;
typedef struct SkydiveInkHit {
    uint32_t window;
    double x;
    double y;
} SkydiveInkHit;
typedef struct SkydiveInkFollow {
    bool redraw;
    bool regrouped;
    double wait;
} SkydiveInkFollow;
typedef struct SkydiveInkRegion {
    uint64_t id;
    double dx;
    double dy;
    bool hidden;
} SkydiveInkRegion;
double skydive_ink_watch(SkydiveAnnotations *handle, double now, bool starting);
void skydive_ink_extent(SkydiveAnnotations *handle, uint64_t key, SkydiveRect rect);
uint32_t skydive_ink_windows(SkydiveAnnotations *handle, const SkydiveInkWindow *windows, uint32_t count,
                             double now, double frame, SkydiveInkHit *hits, uint32_t capacity);
SkydiveInkFollow skydive_ink_follow(SkydiveAnnotations *handle, const bool *hits, uint32_t count, double now);
uint32_t skydive_ink_region(SkydiveAnnotations *handle, uint32_t index, SkydiveInkRegion *out,
                            SkydiveRect *covers, uint32_t capacity);

typedef struct SkydiveInkStroke SkydiveInkStroke;
typedef struct SkydiveInkPatch {
    int32_t x;
    int32_t y;
    uint32_t width;
    uint32_t height;
    uint32_t cell;
    double scale;
    double tint[4];
    uint64_t brush[25];
} SkydiveInkPatch;
typedef struct SkydiveInkPixels {
    uint8_t *pixels;
    size_t stride;
    int32_t x;
    int32_t y;
    uint32_t width;
    uint32_t height;
} SkydiveInkPixels;
const SkydiveInkStroke *skydive_ink_stroke(SkydiveAnnotations *handle, uint64_t surface, uint64_t key);
void skydive_ink_stroke_free(const SkydiveInkStroke *stroke);
bool skydive_ink_patch(const SkydiveInkStroke *stroke, SkydiveRect area, double scale, SkydiveInkPatch *out);
bool skydive_ink_brush(const SkydiveInkStroke *stroke, bool whole, SkydiveInkPatch *patch, uint8_t *cells, size_t bytes);
void skydive_ink_lay(const SkydiveInkPatch *patch, const uint8_t *cells, size_t bytes, SkydiveInkPixels into, bool erase);
typedef struct SkydiveInkPointer {
    double x;
    double y;
    double scale;
    double now;
    SkydiveRect visible;
    bool pressed;
    bool modified;
    bool concealed;
} SkydiveInkPointer;
typedef struct SkydiveInkCloser {
    uint64_t probe;
    SkydiveRect panel;
    SkydiveRect button;
    double wait;
    uint32_t columns;
    uint32_t rows;
    uint32_t kind;
    bool visible;
    bool accepts;
    bool animated;
    bool grabs;
} SkydiveInkCloser;
typedef struct SkydiveInkAnts {
    double width;
    double dash;
    double shift;
    double seconds;
} SkydiveInkAnts;
SkydiveInkAnts skydive_ink_ants(void);
SkydiveInkCloser skydive_ink_hover(SkydiveAnnotations *handle, SkydiveInkPointer pointer,
                                   const SkydiveRect *obstacles, uint32_t count);
SkydiveInkCloser skydive_ink_probed(SkydiveAnnotations *handle, const uint8_t *alpha, uint32_t count);
typedef struct SkydiveInkFade {
    double opacity;
    double scale;
    bool settled;
} SkydiveInkFade;
SkydiveInkFade skydive_ink_button_fade(double from, bool shown, bool still, double elapsed);
typedef struct SkydivePlatterSpring {
    double start;
    double initial_x;
    double initial_y;
    double velocity_x;
    double velocity_y;
} SkydivePlatterSpring;
typedef struct SkydivePlatterOffset {
    double x;
    double y;
    bool settled;
} SkydivePlatterOffset;
SkydivePlatterOffset skydive_ink_platter_spring(SkydivePlatterSpring spring, double now);
typedef struct SkydiveInkRow {
    double x;
    double baseline;
    double width;
    double trailing;
    bool rtl;
} SkydiveInkRow;
typedef struct SkydiveInkText {
    double size;
    double ascent;
    double descent;
    double line;
    double x;
    double y;
    double width;
    double height;
    bool platter;
} SkydiveInkText;
typedef struct SkydiveInkLayout {
    SkydiveRect body;
    double corner;
    double x;
    double y;
    bool multiline;
    bool rtl;
    bool emerging;
    bool widened;
} SkydiveInkLayout;
typedef struct SkydiveInkColor {
    double red;
    double green;
    double blue;
    double alpha;
} SkydiveInkColor;
typedef struct SkydiveInkNote {
    uint64_t key;
    SkydiveInkText text;
    SkydiveInkLayout layout;
    SkydiveRect whole;
    SkydiveInkColor ink;
    SkydiveInkColor fill;
} SkydiveInkNote;
typedef struct SkydiveInkCursor {
    uint64_t mark;
    SkydiveRect extent;
    SkydiveRect body;
    double corner;
    bool multiline;
    bool platter;
    bool flying;
    bool bridged;
    SkydiveInkColor fill;
    SkydiveInkColor ink;
    double size;
    double x;
    double y;
    double radius;
    double opacity;
    double softness;
    double reveal;
    double feather;
    double strength;
    double reach;
} SkydiveInkCursor;
typedef struct SkydiveInkShadow {
    double offset;
    double blur;
    double opacity;
    double margin;
} SkydiveInkShadow;
bool skydive_ink_rtl(const uint16_t *units, uint32_t count);
SkydiveInkShadow skydive_ink_shadow(double size);
double skydive_ink_wrap(const SkydiveInkText *text);
uint32_t skydive_ink_rows(const SkydiveInkText *text, SkydiveInkRow *rows, uint32_t count);
bool skydive_ink_layout(const SkydiveInkText *text, const SkydiveInkRow *rows, uint32_t count,
                        uint32_t row, double written, double previous, SkydiveInkLayout *out);
void skydive_ink_stillness(SkydiveAnnotations *handle, bool reduced);
uint64_t skydive_ink_writing(SkydiveAnnotations *handle, uint64_t surface, uint32_t index);
void skydive_ink_note(SkydiveAnnotations *handle, uint64_t surface, const SkydiveInkNote *note, double now);
bool skydive_ink_cursor(SkydiveAnnotations *handle, uint64_t surface, uint32_t index, double now,
                        SkydiveInkCursor *out);
void skydive_ink_bridge(const SkydiveInkCursor *cursor, double x, double y, double pixel,
                        uint8_t *out, uint32_t width, uint32_t height, uint32_t stride);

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

char *skydive_settings_call(const char *request);

typedef struct SkydiveDiagnostics SkydiveDiagnostics;
SkydiveDiagnostics *skydive_diagnostics_new(void);
void skydive_diagnostics_free(SkydiveDiagnostics *handle);
char *skydive_diagnostics_call(SkydiveDiagnostics *handle, const char *request);

typedef struct SkydiveUsage SkydiveUsage;
SkydiveUsage *skydive_usage_new(void);
void skydive_usage_free(SkydiveUsage *handle);
char *skydive_usage_call(SkydiveUsage *handle, const char *request);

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
typedef struct {
    double scale;
    bool settled;
} SkydiveComposerCloseHint;
SkydiveComposerFoldSpring skydive_composer_fold_spring(double to);
SkydiveComposerFoldSample skydive_composer_fold(SkydiveComposerFold fold, double elapsed);
double skydive_composer_fold_width(double progress, double field_width, double diameter);
SkydiveComposerHighlight skydive_composer_highlight_target(bool enabled, bool hovered, bool pressed, bool reduce_motion);
double skydive_composer_highlight_opacity(SkydiveComposerHighlight highlight, double elapsed);
SkydiveComposerOrbTurn skydive_composer_orb_turn(double from, bool turning, double elapsed);
SkydiveComposerShimmer skydive_composer_shimmer(double time);
SkydiveComposerCloseHint skydive_composer_close_hint(double elapsed);

typedef struct { double x, y, width, height; } SkydivePermissionRect;
typedef struct { SkydivePermissionRect frame; double corner_radius; bool has_image; } SkydivePermissionCapture;
typedef struct { double progress, velocity, force, time; } SkydivePermissionSpring;
typedef struct {
    SkydivePermissionRect rect;
    double corner_radius, source_opacity, source_blur, target_opacity, target_blur;
    double destination_shadow, stroke_opacity, stroke_radius;
} SkydivePermissionFrame;
typedef struct { SkydivePermissionRect panel, arrow; } SkydivePermissionPlacement;
typedef struct { bool stretched; double wait; } SkydivePermissionPulse;
typedef struct { uint8_t phase, action; } SkydivePermissionMove;
enum {
    SKYDIVE_PERMISSION_PENDING, SKYDIVE_PERMISSION_ARRIVING, SKYDIVE_PERMISSION_PRESENTED,
    SKYDIVE_PERMISSION_RETURNING, SKYDIVE_PERMISSION_ENDED
};
enum {
    SKYDIVE_PERMISSION_SETTINGS_SHOWN, SKYDIVE_PERMISSION_SETTINGS_HIDDEN, SKYDIVE_PERMISSION_LANDED,
    SKYDIVE_PERMISSION_BACK
};
enum {
    SKYDIVE_PERMISSION_DO_NOTHING, SKYDIVE_PERMISSION_FLY_OUT, SKYDIVE_PERMISSION_RETARGET, SKYDIVE_PERMISSION_PRESENT,
    SKYDIVE_PERMISSION_HIDE, SKYDIVE_PERMISSION_FLY_BACK, SKYDIVE_PERMISSION_FINISH
};
bool skydive_permission_flight_advance(SkydivePermissionSpring *spring, double now);
SkydivePermissionRect skydive_permission_flight_arc(double progress, SkydivePermissionRect source,
                                                    SkydivePermissionRect destination);
bool skydive_permission_flight_frame(double progress, const SkydivePermissionCapture *source,
                                     const SkydivePermissionCapture *destination, SkydivePermissionFrame *frame);
SkydivePermissionRect skydive_permission_flight_on_screen(SkydivePermissionRect rect, SkydivePermissionRect screen);
SkydivePermissionPlacement skydive_permission_panel_place(SkydivePermissionRect settings, const SkydivePermissionRect *heading,
                                                          double primary_height, double width, double height);
SkydivePermissionPulse skydive_permission_arrow_pulse(double visible, bool hovering, double hovered);
bool skydive_permission_stops_waiting(double requested, bool opened, double launched);
SkydivePermissionMove skydive_permission_flight_next(uint8_t phase, uint8_t event, bool flies);

typedef struct { double x, y, width, height; } SkydiveComposerRect;
typedef struct {
    SkydiveComposerRect frame, visible;
    double safe_top, top_offset;
} SkydiveComposerScreen;
typedef struct { double offset_x, y, width, height, drag_min, drag_max, left, center, right; } SkydiveComposerPlacement;
typedef struct { double translation, velocity, time; } SkydiveComposerDrag;
typedef struct {
    double offset;
    bool settled;
} SkydiveComposerGlide;
SkydiveComposerPlacement skydive_composer_place(SkydiveComposerScreen screen, double content_width, double height);
int32_t skydive_composer_snap(int32_t from, SkydiveComposerPlacement placement, double start, SkydiveComposerDrag drag);
SkydiveComposerDrag skydive_composer_drag(SkydiveComposerDrag last, double translation, double time);
SkydiveComposerGlide skydive_composer_glide(double offset, double velocity, double elapsed, double scale);

typedef struct { double x, y; } SkydiveGlassPoint;
typedef struct {
    SkydiveComposerRect frame;
    double radius;
    const SkydiveGlassPoint *contour;
    size_t contour_count;
    double contour_width, contour_height;
    bool drags;
} SkydiveGlassRegion;
typedef struct {
    int32_t region;
    bool drags, close;
} SkydiveGlassHit;
typedef struct { bool pressed, drags; } SkydivePanelPress;
SkydiveGlassHit skydive_glass_hit(const SkydiveGlassRegion *regions, size_t count, double x, double y, bool shows_close);
bool skydive_glass_hovers(const SkydiveGlassRegion *header, double x, double y, bool shown);
SkydivePanelPress skydive_panel_press(double dx, double dy, bool compact);

typedef struct { double collapsed_width, expanded_width, collapsed_text, text_height; } SkydiveInputLimits;
typedef struct {
    double height, text_x, text_y, text_width, text_height, buttons_right, buttons_center;
} SkydiveInputLayout;
typedef struct { double from, to, velocity; } SkydiveInputGrowth;
typedef struct {
    double value, velocity;
    bool settled;
} SkydiveInputGrowthSample;
SkydiveInputLimits skydive_input_limits(double panel_width, double visible_height);
SkydiveInputLayout skydive_input_layout(double width, double buttons, double text_height, double expansion);
double skydive_input_spring_response(bool submitting);
SkydiveInputGrowthSample skydive_input_grow(SkydiveInputGrowth growth, bool submitting, double elapsed);

typedef struct SkydiveSpeechMeter SkydiveSpeechMeter;
SkydiveSpeechMeter *skydive_speech_meter_new(void);
void skydive_speech_meter_free(SkydiveSpeechMeter *meter);
bool skydive_speech_meter_feed(SkydiveSpeechMeter *meter, const int16_t *samples, size_t count, double start, double now);
double skydive_speech_meter_level(const SkydiveSpeechMeter *meter, double now);

typedef struct { double x, y; } SkydiveVisualPoint;

typedef struct {
    double press_scale, activity_scale, activity_shift, ink_time, ink_blur, ink_opacity;
    bool shows_ink, shows_editor, settled;
} SkydiveSubmitMotion;
typedef struct {
    double top, radius, petals, turn, lift, gap;
    bool visible, attached, settled;
} SkydiveSubmitDroplet;
typedef struct {
    double scale, text_right, text_height, header_height, width_scale, left, top, line_height;
    uint32_t pixel_width, pixel_height;
} SkydiveSubmitInkLayout;
double skydive_submit_duration(uint8_t animation);
SkydiveSubmitMotion skydive_submit_motion(uint8_t animation, double elapsed);
SkydiveSubmitDroplet skydive_submit_droplet(double elapsed);
#define SKYDIVE_SUBMIT_POINTS 256
size_t skydive_submit_header_edge(const SkydiveSubmitDroplet *droplet, double inset, SkydiveVisualPoint *points, size_t capacity);
size_t skydive_submit_contour(const SkydiveSubmitDroplet *droplet, double inset, SkydiveVisualPoint *points, size_t capacity);
double skydive_submit_ink_duration(uint8_t animation);
SkydiveSubmitInkLayout skydive_submit_ink_layout(double header_width, double header_height, double left, double text_right,
    double text_height, double line_height, double scale);
bool skydive_submit_ink(const SkydiveSubmitInkLayout *layout, double time, const uint8_t *source, uint8_t *target);
bool skydive_submit_ink_blur(uint32_t width, uint32_t height, double deviation, uint8_t *pixels, uint8_t *spare);

typedef struct { double location, red, green, blue; } SkydiveSkyStop;
typedef struct { double red, green, blue, opacity, x, y, width, height, shear; } SkydiveSkyGlow;
typedef struct {
    SkydiveSkyStop stops[6];
    SkydiveSkyGlow glows[4];
} SkydiveSky;
typedef struct {
    double sky_response, entrance_response, entrance_lead, entrance_fade, entrance_distance;
    double entrance_detail, entrance_line, entrance_actions;
    double checkmark_response, checkmark_delay, checkmark_stroke, button_in, button_in_delay, button_out;
    double arrow_duration, arrow_bounce;
} SkydiveVisualTimings;
typedef struct { double scale, blur, opacity, offset; } SkydiveVisualContent;
typedef struct { double response, delay; } SkydiveVisualSpring;
typedef struct { double fill, label, opacity, shadow; bool filled; } SkydiveVisualCapsule;
typedef struct {
    uint16_t code;
    double x, y, width, height;
} SkydiveVisualKey;
typedef struct { double fill, outline, spread, response; } SkydiveVisualKeyLook;
typedef struct {
    double stop_x, stop_y, stop_diameter;
    double esc_x, esc_y, esc_width, esc_height;
    double pointer_x, pointer_y, pointer_opacity;
    bool stop_pressed, esc_pressed, esc_hinted;
} SkydiveVisualStopping;
typedef struct {
    double position[48], velocity[48], target[48];
    double x, y;
    bool touching, entering, moving;
} SkydiveBlossomWall;
void skydive_visual_sky(double progress, SkydiveSky *sky);
double skydive_visual_glow(double distance);
SkydiveVisualTimings skydive_visual_timings(void);
SkydiveVisualContent skydive_visual_content(uint8_t phase, bool returning, double height, bool reduce_motion);
SkydiveVisualSpring skydive_visual_content_spring(uint8_t phase, bool returning, bool reduce_motion);
double skydive_visual_settle(double response, double elapsed);
SkydiveVisualPoint skydive_visual_checkmark(uint32_t index);
bool skydive_visual_arrow_aim(double right, double up, double *rotation);
double skydive_visual_arrow_turned(double elapsed);
SkydiveVisualCapsule skydive_visual_capsule(bool prominent, bool enabled, bool pressed);
uint32_t skydive_visual_key_count(void);
bool skydive_visual_key(uint32_t index, SkydiveVisualKey *key);
int8_t skydive_visual_modifier_down(uint16_t code, uint64_t flags);
SkydiveVisualKeyLook skydive_visual_key_look(bool hinted, bool pressed);
int32_t skydive_visual_key_of_scan(uint32_t scan, bool extended);
double skydive_visual_key_moved(double response, double elapsed);
bool skydive_visual_hint_shown(double seconds, bool reduce_motion);
SkydiveVisualStopping skydive_visual_stopping(double seconds, bool reduce_motion);
void skydive_blossom_reset(SkydiveBlossomWall *wall);
void skydive_blossom_touch(SkydiveBlossomWall *wall, bool touching, double x, double y, bool entering);
void skydive_blossom_advance(SkydiveBlossomWall *wall, double seconds, bool reduce_motion);
uint32_t skydive_blossom_contour(const SkydiveBlossomWall *wall, double width, double height, double rotation,
                                 SkydiveVisualPoint *points, uint32_t capacity);

#define SKYDIVE_SCENE_DOCK_TILES 7
#define SKYDIVE_SCENE_DOCK_APP 5
#define SKYDIVE_SCENE_CANOPY_CELLS 7
#define SKYDIVE_SCENE_CANOPY_STEPS 9
typedef struct { double x, y, width, height; } SkydiveSceneRect;
typedef struct {
    double scale, smallest, largest;
    SkydiveSceneRect bounds;
    SkydiveSceneRect tiles[SKYDIVE_SCENE_DOCK_TILES];
    double separator;
    SkydiveSceneRect tracking;
    int32_t hovered;
    bool magnified;
} SkydiveSceneDock;
typedef struct {
    double icon_offset, wind, bank, descent, dock_offset, approach, landed, seconds, lines, canopy;
} SkydiveSceneFlight;
typedef struct {
    double icon_x, icon_y, icon_scale, icon_turn, sky_opacity, sky_anchor, lift, inflation, canopy_opacity;
    bool message, settled;
} SkydiveSceneStage;
typedef struct {
    SkydiveVisualPoint ribs[SKYDIVE_SCENE_CANOPY_CELLS + 1][SKYDIVE_SCENE_CANOPY_STEPS];
    SkydiveVisualPoint hems[SKYDIVE_SCENE_CANOPY_CELLS];
    SkydiveVisualPoint harness;
    bool visible;
} SkydiveSceneCanopy;
typedef struct { double height, top, remaining; } SkydiveSceneReceipt;
typedef struct { double from, to, top, height, shade; } SkydiveScenePleat;
typedef struct { double opacity, offset; } SkydiveSceneEntrance;
typedef struct { double response, rise; } SkydiveSceneMessage;
void skydive_scene_dock(double approach, double tile, double large, bool magnify, const SkydiveVisualPoint *pointer,
                        SkydiveSceneDock *dock);
double skydive_scene_dock_bounce(double elapsed, double tile, bool reduce_motion);
double skydive_scene_dock_magnify_seconds(const SkydiveSceneDock *dock);
double skydive_scene_dock_label_offset(const SkydiveSceneDock *dock, uint32_t tile);
double skydive_scene_dock_label_tail(SkydiveSceneRect area, SkydiveVisualPoint *points);
SkydiveSceneFlight skydive_scene_flight(double elapsed, bool reduce_motion);
SkydiveSceneStage skydive_scene_stage(const SkydiveSceneFlight *flight, double tile);
void skydive_scene_canopy(double seconds, double wind, double lift, double inflation, SkydiveSceneCanopy *canopy);
double skydive_scene_receipt_longest(uint32_t items);
SkydiveSceneReceipt skydive_scene_receipt_layout(double content, double offset, double visible);
double skydive_scene_receipt_folded(double remaining, double longest, double before);
double skydive_scene_receipt_seconds(double moved);
bool skydive_scene_receipt_pleat(uint32_t index, double length, double folded, double remaining, SkydiveScenePleat *pleat);
SkydiveSceneEntrance skydive_scene_entrance(double elapsed, double delay, bool reduce_motion);
double skydive_scene_buttons(double elapsed, bool appearing, bool reduce_motion);
double skydive_scene_movie_seconds(void);
double skydive_scene_area_height(uint8_t area);
double skydive_scene_words_fade(void);
double skydive_scene_words_shown(double down);
SkydiveSceneMessage skydive_scene_message(void);

typedef struct {
    double width, opacity;
    bool settled;
} SkydiveGlassHalo;
typedef struct {
    double width, height, radius, petals, face_opacity, face_blur, content_opacity, content_blur;
} SkydiveGlassHeader;
typedef struct { double opacity, scale, blur; } SkydiveGlassContent;
typedef struct {
    double width, height, radius;
    SkydiveGlassContent outgoing, incoming;
} SkydiveGlassFrame;
typedef struct { double width, height, radius; } SkydiveGlassSize;
typedef struct { double duration, response, bounce; } SkydiveGlassReplacementTiming;
typedef struct { double width, petals, title; } SkydiveGlassLanding;
typedef struct { double stiffness, damping; } SkydiveGlassWidthSpring;
typedef struct { double opacity, blur, drop; } SkydiveGlassShadow;
typedef struct { float face[4], rim[4], glint[4], rates[4]; } SkydiveGlassMaterial;
typedef struct { double speaking_threshold, idle_threshold, fade_in, fade_out; } SkydiveGlassBlossomTiming;
typedef struct {
    double now, level, petals;
    bool working, reduce_motion;
} SkydiveGlassBlossomInput;
typedef struct {
    SkydiveGlassMaterial source, target;
    double started, duration, last, swirl, pulse, breath;
    bool ticking, speaking;
} SkydiveGlassBlossomLife;
typedef struct { double x, y, radius, opacity; } SkydiveGlassGlow;
typedef struct {
    SkydiveGlassMaterial material;
    float pulse[4], swirl[4], scale;
    double level, frame;
    SkydiveGlassGlow glows[4];
} SkydiveGlassBlossomLook;
SkydiveGlassHalo skydive_glass_halo(double elapsed);
double skydive_glass_halo_duration(void);
SkydiveGlassHeader skydive_glass_header(double progress, double bar_width, double rest_height, double diameter,
                                        bool reduce_motion);
uint32_t skydive_glass_contour(const SkydiveBlossomWall *wall, double width, double height, double radius, double petals,
                               double rotation, SkydiveVisualPoint *points, uint32_t capacity);
SkydiveGlassFrame skydive_glass_resting(SkydiveGlassSize size);
SkydiveGlassFrame skydive_glass_departing(SkydiveGlassFrame frame);
SkydiveGlassFrame skydive_glass_replacement(SkydiveGlassFrame from, SkydiveGlassSize to, double progress);
SkydiveGlassReplacementTiming skydive_glass_replacement_timing(SkydiveGlassFrame from, SkydiveGlassSize to);
double skydive_glass_replacement_progress(SkydiveGlassReplacementTiming timing, double elapsed);
double skydive_glass_materialized(double progress, double height);
double skydive_glass_landed(double elapsed);
SkydiveGlassLanding skydive_glass_landing(double progress, double width);
SkydiveGlassWidthSpring skydive_glass_width_spring(void);
double skydive_glass_widened(double elapsed);
SkydiveGlassShadow skydive_glass_shadow(double petals);
double skydive_glass_shadow_reach(SkydiveGlassShadow shadow);
double skydive_glass_shadow_strength(SkydiveGlassShadow shadow, double width, double height, double x, double y);
SkydiveGlassBlossomTiming skydive_glass_blossom_timing(void);
void skydive_glass_blossom_reset(SkydiveGlassBlossomLife *life);
void skydive_glass_blossom_tick(SkydiveGlassBlossomLife *life, SkydiveGlassBlossomInput input,
                                SkydiveGlassBlossomTiming timing, SkydiveGlassBlossomLook *look);

typedef struct SkydiveCursor SkydiveCursor;
typedef struct SkydiveCursorSample {
    double x, y;
    uint64_t timestamp;
    double duration;
    uint8_t kind;
    bool timed;
} SkydiveCursorSample;
typedef struct SkydiveCursorFrame {
    double x, y, opacity, morph, press, scale, stretch, axis_x, axis_y, tucked;
    uint32_t trail, ripples;
    bool animating;
} SkydiveCursorFrame;
typedef struct SkydiveCursorDot {
    double x, y, value;
} SkydiveCursorDot;
typedef struct SkydiveCursorElement {
    uint32_t kind;
    double points[6];
} SkydiveCursorElement;
typedef struct SkydiveCursorRing {
    double radius, line, opacity;
} SkydiveCursorRing;
typedef struct SkydiveCursorSquash {
    double a, b, c, d;
} SkydiveCursorSquash;
typedef struct SkydiveCursorLook {
    double border, shadow_drop, shadow_radius, shadow_opacity, reveal;
} SkydiveCursorLook;
SkydiveCursor *skydive_cursor_create(double x, double y, double now);
void skydive_cursor_destroy(SkydiveCursor *handle);
void skydive_cursor_width(SkydiveCursor *handle, double width);
void skydive_cursor_reduce(SkydiveCursor *handle, bool reduced, double now);
bool skydive_cursor_update(SkydiveCursor *handle, double x, double y, double now, bool held, bool reduced,
                           const SkydiveCursorSample *samples, uint32_t count, const double *from);
bool skydive_cursor_event(SkydiveCursor *handle, uint8_t kind, double x, double y, double now, bool reduced);
bool skydive_cursor_travel(SkydiveCursor *handle, double from_x, double from_y, double to_x, double to_y,
                           double duration, double now, bool reduced);
bool skydive_cursor_frame(SkydiveCursor *handle, double now, SkydiveCursorFrame *out, SkydiveCursorDot *trail,
                          uint32_t trail_capacity, SkydiveCursorDot *ripples, uint32_t ripple_capacity);
uint32_t skydive_cursor_arrow(const SkydiveCursorFrame *frame, double degrees, double inset,
                              SkydiveCursorElement *out, uint32_t capacity);
uint32_t skydive_cursor_trail(const SkydiveCursorFrame *frame, const SkydiveCursorDot *trail, double inset,
                              SkydiveCursorElement *out, uint32_t capacity);
SkydiveCursorRing skydive_cursor_ring(double progress);
SkydiveCursorLook skydive_cursor_look(void);
SkydiveCursorSquash skydive_cursor_squash(double press, double stretch, double x, double y);

typedef struct SkydiveCursorNest {
    double shown, turn, shadow, contact_x, contact_y;
    bool touching, entering, arrived;
} SkydiveCursorNest;
typedef struct SkydiveCursorVeil {
    double start, middle, end, ghost;
} SkydiveCursorVeil;
SkydiveCursorVeil skydive_cursor_veil(double shown, bool solid);
SkydiveCursor *skydive_cursor_leave_dock(double center_x, double center_y, double now);
bool skydive_cursor_enter_dock(SkydiveCursor *handle, double center_x, double center_y, double now);
bool skydive_cursor_docked_frame(SkydiveCursor *handle, double now, bool blossom, const double *center,
                                 SkydiveCursorFrame *out, SkydiveCursorDot *trail, uint32_t trail_capacity,
                                 SkydiveCursorDot *ripples, uint32_t ripple_capacity, SkydiveCursorNest *nest);
double skydive_cursor_rest_seconds(uint8_t mode);
bool skydive_cursor_yields(uint8_t mode, double x, double y, double before_x, double before_y, double user_x, double user_y);

typedef struct SkydiveCursorEffects SkydiveCursorEffects;
typedef struct SkydiveCursorMark {
    double from_x, from_y, to_x, to_y, width, radius, opacity, tint;
} SkydiveCursorMark;
uint32_t skydive_cursor_treatment(const char *name);
uint32_t skydive_cursor_dart(double *out, uint32_t capacity);
SkydiveCursorEffects *skydive_cursor_effects_create(double x, double y);
void skydive_cursor_effects_destroy(SkydiveCursorEffects *handle);
bool skydive_cursor_effects_event(SkydiveCursorEffects *handle, bool pressed, double x, double y, double now, bool reduced);
uint32_t skydive_cursor_effects_marks(SkydiveCursorEffects *handle, double now, double scale, SkydiveCursorMark *out,
                                      uint32_t capacity);

typedef struct SkydiveFlight SkydiveFlight;
typedef struct SkydiveFlightAnchor {
    double x, y, width, height, artwork;
    uint8_t kind, edge;
} SkydiveFlightAnchor;
typedef struct SkydiveFlightPlan {
    SkydiveRect resting, screen;
    SkydiveFlightAnchor anchor;
    bool opening, focused, shows_pill;
} SkydiveFlightPlan;
typedef struct SkydiveFlightThrow {
    double time, offset_x, offset_y, velocity_x, velocity_y;
} SkydiveFlightThrow;
typedef struct SkydiveFlightFrame {
    double x, y, width, height, roundness, content, progress, tile, velocity_x, velocity_y, opacity, landing, glass;
    double stretch_x, stretch_y, shown, focus, tile_opacity;
    double surface_scale_x, surface_scale_y, surface_opacity;
    uint8_t tile_state, outcome;
    bool button, pill;
} SkydiveFlightFrame;
SkydiveFlight *skydive_flight_create(const SkydiveFlightPlan *plan, const SkydiveFlightThrow *thrown);
void skydive_flight_destroy(SkydiveFlight *handle);
bool skydive_flight_begin(SkydiveFlight *handle, double now, double seconds, bool shapes_tile, SkydiveFlightFrame *out);
bool skydive_flight_advance(SkydiveFlight *handle, double now, double seconds, bool shapes_tile,
                            const SkydiveFlightAnchor *dock, SkydiveFlightFrame *out);
void skydive_flight_toggle(SkydiveFlight *handle, bool opening, int8_t focus, double now);
bool skydive_flight_opens(SkydiveFlight *handle);
void skydive_flight_drag(SkydiveFlight *handle, double x, double y, double now);
void skydive_flight_swipe(SkydiveFlight *handle, double x, double y, double limit, double now);
void skydive_flight_pull_out(SkydiveFlight *handle, double x, double y, double time, double now);
bool skydive_flight_release(SkydiveFlight *handle, double x, double y, double now, bool cancelled);
void skydive_flight_fly(SkydiveFlight *handle, double now, bool opening, const SkydiveFlightThrow *velocity);
bool skydive_flight_retarget(SkydiveFlight *handle, const SkydiveFlightAnchor *anchor, double now, double seconds,
                             bool shapes_tile, SkydiveFlightFrame *out);
bool skydive_flight_follows_dock(SkydiveFlight *handle);
SkydiveRect skydive_flight_anchor_rect(const SkydiveFlightAnchor *anchor);
bool skydive_dock_tile_found(const SkydiveRect *screens, size_t count, const SkydiveRect *tile, const SkydiveRect *list,
                             bool horizontal, SkydiveFlightAnchor *out);
bool skydive_dock_tile_followed(const SkydiveRect *screens, size_t count, const SkydiveFlightAnchor *last,
                                const SkydiveRect *tile, SkydiveFlightAnchor *out);

typedef struct SkydiveSwipe SkydiveSwipe;
typedef struct SkydiveScroll {
    double x, y, time;
    uint32_t phase, momentum;
    bool inverted;
} SkydiveScroll;
typedef struct SkydiveSwipeRoom {
    SkydiveComposerPlacement placement;
    int32_t anchor;
    double x, y, lowest, floor;
} SkydiveSwipeRoom;
typedef struct SkydiveSwipeStep {
    double x, y, velocity_x, velocity_y;
    int32_t anchor;
    uint8_t axis, end;
    bool handled, began, follows;
} SkydiveSwipeStep;
typedef struct SkydiveDockRoom {
    bool plain, on_tile, opens, pulls, may_pull;
} SkydiveDockRoom;
typedef struct SkydiveDockSwipeStep {
    double x, y, velocity_x, velocity_y;
    uint8_t kind;
    bool released, abandons;
} SkydiveDockSwipeStep;
SkydiveSwipe *skydive_swipe_create(void);
void skydive_swipe_destroy(SkydiveSwipe *handle);
SkydiveSwipeStep skydive_swipe_composer(SkydiveSwipe *handle, const SkydiveScroll *event, uint8_t source,
                                        const SkydiveSwipeRoom *room);
SkydiveSwipeStep skydive_swipe_abandon(SkydiveSwipe *handle);
SkydiveDockSwipeStep skydive_swipe_dock(SkydiveSwipe *handle, const SkydiveScroll *event, SkydiveDockRoom room);
bool skydive_swipe_from_dock(SkydiveSwipe *handle);
bool skydive_swipe_docks(double offset, double limit, double velocity);
double skydive_swipe_lateral(const SkydiveSwipeRoom *room, double offset);

typedef struct SkydiveTasks SkydiveTasks;
SkydiveTasks *skydive_tasks_new(void);
void skydive_tasks_free(SkydiveTasks *handle);
char *skydive_tasks_call(SkydiveTasks *handle, const char *request, double now);

#ifdef __cplusplus
}
#endif

#endif
