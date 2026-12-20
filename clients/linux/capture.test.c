#include <assert.h>
#include <errno.h>
#include <pthread.h>
#include <time.h>
#include <unistd.h>
#include "tr_capture_internal.h"

static tr_capture_t source;
static int64_t now_ns, replacement_us;
static int waits, refresh, encoded_count;

static int sample_clock(clockid_t clock, struct timespec *time) {
    assert(clock == CLOCK_MONOTONIC);
    time->tv_sec = now_ns / 1000000000;
    time->tv_nsec = now_ns % 1000000000;
    return 0;
}

int wait_for_frame(pthread_cond_t *condition, pthread_mutex_t *mutex, clockid_t clock, const struct timespec *end) {
    assert(clock == CLOCK_MONOTONIC && condition == &source.mb_cv && mutex == &source.mb_mu);
    ++waits;
    const int64_t deadline = end->tv_sec * 1000000000LL + end->tv_nsec;
    assert(deadline > now_ns && end->tv_nsec >= 0 && end->tv_nsec < 1000000000);
    if (replacement_us) {
        source.mb_has_new = true;
        source.mb_pts_us = replacement_us;
        now_ns = replacement_us * 1000;
        replacement_us = 0;
        return 0;
    }
    now_ns = refresh == 60 && waits == 1 ? deadline - 100000 : deadline;
    return ETIMEDOUT;
}

#define clock_gettime sample_clock
#define pthread_cond_clockwait wait_for_frame
#define main capture_main
#include "capture.c"
#undef main

static tr_packet_cb emit;
static void *receiver;
static const uint8_t annex[] = {0, 0, 0, 1, 0x65};
static int64_t stamps[8];
static bool keys[8];
static enum { normal, no_wayland, no_encoder, bad_clock, bad_profile, missing_callback, missing_idr, working } probe;
static bool wayland_open;

int tr_capture_list_displays(tr_display_t *out, int capacity) {
    assert(capacity > 0);
    *out = (tr_display_t){.id = "test", .width = 640, .height = 480, .refresh_hz = refresh, .scale = 1};
    return 1;
}

tr_capture_t *tr_capture_create(const char *id, int fps, tr_frame_cb callback, void *context) {
    assert(!strcmp(id, "test") && fps == (refresh > 0 ? refresh : 60));
    source = (tr_capture_t){.on_frame = callback, .userdata = context};
    assert(!pthread_mutex_init(&source.mb_mu, NULL));
    return &source;
}

void tr_capture_destroy(tr_capture_t *capture) { assert(!pthread_mutex_destroy(&capture->mb_mu)); }
void tr_capture_set_show_cursor(tr_capture_t *capture, bool show) { assert(!probe && capture == &source && show); }
void tr_capture_disable_dmabuf(tr_capture_t *capture) { assert(!capture); }

bool tr_capture_open_wayland(tr_capture_t *capture) {
    assert(probe && capture == &source && !wayland_open);
    capture->screencopy_ver = 3;
    wayland_open = probe != no_wayland;
    return wayland_open;
}

void tr_capture_close_wayland(tr_capture_t *capture) {
    assert(capture == &source && wayland_open);
    wayland_open = false;
}

tr_encoder_t *tr_encoder_create(const tr_encoder_cfg_t *config, tr_packet_cb callback, void *context) {
    assert(config->fps == (refresh > 0 && refresh < 60 ? (unsigned)refresh : 60));
    assert(!wayland_open && probe != no_wayland);
    assert(config->codec == TR_CODEC_H264 && config->h264_profile_idc == 66);
    assert(config->width == 640 && config->height == 480);
    if (probe == no_encoder) return NULL;
    emit = callback;
    receiver = context;
    return (tr_encoder_t *)&source;
}

void tr_encoder_destroy(tr_encoder_t *encoder) { assert(!encoder || encoder == (tr_encoder_t *)&source); }

const char *tr_encoder_backend_name(const tr_encoder_t *encoder) {
    assert(encoder == (tr_encoder_t *)&source);
    return "mock_h264";
}

int tr_encoder_encode(tr_encoder_t *encoder, const tr_frame_t *frame, bool keyframe) {
    assert(encoder == (tr_encoder_t *)&source && !frame->is_settle && encoded_count < 8);
    if (probe) {
        const uint8_t idr[] = {0, 0, 0, 1, 0x67, probe == bad_profile ? 100 : 66, 0, 0, 1, 0x68, 1, 0, 0, 1, 0x65, 1};
        const uint8_t delta[] = {0, 0, 1, 0x41, 1};
        assert(!frame->is_dmabuf && frame->shm_size == 640 * 480 * 4 && frame->shm_data);
        assert(frame->shm_data[0] == encoded_count * 80 && keyframe == (encoded_count != 1));
        bool emit_idr = keyframe && !(probe == missing_idr && encoded_count == 2);
        ++encoded_count;
        tr_encoded_pkt_t packet = {.data = emit_idr ? idr : delta, .size = emit_idr ? sizeof(idr) : sizeof(delta),
                                   .pts_us = frame->pts_us + (probe == bad_clock), .is_keyframe = keyframe};
        if (probe != missing_callback) emit(&packet, receiver);
        return 0;
    }
    stamps[encoded_count] = frame->pts_us;
    keys[encoded_count++] = keyframe;
    tr_encoded_pkt_t packet = {.data = annex, .size = sizeof(annex), .pts_us = frame->pts_us, .is_keyframe = keyframe};
    emit(&packet, receiver);
    return 0;
}

static void picture(int64_t pts, bool cached) {
    const tr_frame_t frame = {.width = 640, .height = 480, .pts_us = pts, .is_settle = cached};
    source.on_frame(&frame, source.userdata);
}

int tr_capture_start(tr_capture_t *capture) {
    assert(!probe);
    atomic_store(&capture->active, true);
    picture(990000, false);
    assert(encoded_count == 1 && keys[0]);
    return 0;
}

void tr_capture_request_settle(tr_capture_t *capture) {
    assert(capture == &source);
    now_ns = 991000000;
    picture(991000, true);
    picture(990000, false);
    picture(989999, false);
    assert(encoded_count == 1 && !waits);
    if (refresh == 120) {
        replacement_us = 1003000;
        picture(991000, false);
        assert(encoded_count == 1 && waits == 1);
        source.mb_has_new = false;
        picture(1003000, false);
        assert(encoded_count == 2 && keys[1] && waits == 1);
        now_ns = 1004000000;
        picture(1004000, false);
        assert(encoded_count == 3 && !keys[2] && waits == 2 && now_ns >= 1023333333);
    } else {
        picture(991000, false);
        assert(encoded_count == 2 && keys[1] && waits == (refresh == 60 ? 2 : 1));
        assert(now_ns == (refresh == 30 ? 1023333334 : 1006666667));
    }
    capture->mb_stop = true;
    picture(now_ns / 1000, false);
    assert(encoded_count == (refresh == 120 ? 3 : 2));
}

int main(void) {
    char *check[] = {"capture", "--check", "test", NULL};
    refresh = 120;
    for (probe = no_wayland; probe <= working; ++probe) {
        encoded_count = 0;
        assert(capture_main(3, check) == (probe == working ? 0 : 1));
        assert(!wayland_open && !source.active);
        assert(encoded_count == (probe <= no_encoder ? 0 : probe >= missing_idr ? 3 : 1));
    }
    fflush(stdout);
    probe = normal;
    const int rates[] = {120, 60, 30, 0};
    for (unsigned index = 0; index < sizeof(rates) / sizeof(*rates); ++index) {
        refresh = rates[index];
        now_ns = 990000000;
        encoded_count = waits = 0;
        int input[2], output[2];
        assert(!pipe(input) && !pipe(output));
        assert(write(input[1], "K", 1) == 1);
        close(input[1]);
        assert(dup2(input[0], STDIN_FILENO) == STDIN_FILENO);
        assert(dup2(output[1], STDOUT_FILENO) == STDOUT_FILENO);
        close(input[0]);
        close(output[1]);
        char *args[] = {"capture", "--display", "test", NULL};
        assert(!capture_main(3, args));
        uint8_t bytes[12 + sizeof(annex)];
        for (int packet = 0; packet < encoded_count; ++packet) {
            assert(read(output[0], bytes, sizeof(bytes)) == sizeof(bytes));
            assert(bytes[0] == sizeof(annex) && !bytes[1] && !bytes[2] && !bytes[3]);
            const int64_t expected = packet == 0 ? 990000 : refresh != 120 ? 991000 : packet == 1 ? 1003000 : 1004000;
            assert(stamps[packet] == expected);
            for (unsigned byte = 0; byte < 8; ++byte) assert(bytes[4 + byte] == (uint8_t)(expected >> (byte * 8)));
            assert(!memcmp(bytes + 12, annex, sizeof(annex)));
        }
        close(output[0]);
    }
    fputs("PASS Linux capture: Rust cadence, latest frame, original PTS, keyframe, EOF and Annex B\n", stderr);
}
