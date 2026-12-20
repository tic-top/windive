#include "SkydiveCore.h"
#include "tr_capture_internal.h"
#include "tr_encoder.h"
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <poll.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
#include <unistd.h>

enum { default_fps = 60, max_bytes = 8 * 1024 * 1024 };

typedef struct {
    tr_capture_t *capture;
    tr_encoder_t *encoder;
    SkydiveVideoCadence cadence;
    int fps;
    double scale;
    uint32_t width;
    uint32_t height;
    int64_t last_pts;
    int64_t last_capture;
    bool waiting_for_idr;
    atomic_bool keyframe;
    atomic_bool delivered;
    atomic_bool failed;
    atomic_bool stopping;
} Stream;

static bool write_bytes(Stream *stream, const uint8_t *data, size_t length) {
    while (length && !atomic_load(&stream->stopping)) {
        ssize_t written = write(STDOUT_FILENO, data, length);
        if (written > 0) {
            data += written;
            length -= written;
        } else if (written < 0 && errno == EAGAIN) {
            struct pollfd output = {.fd = STDOUT_FILENO, .events = POLLOUT};
            if (poll(&output, 1, 100) < 0 && errno != EINTR) return false;
        } else if (!written || errno != EINTR) {
            return false;
        }
    }
    return true;
}

static void encoded(const tr_encoded_pkt_t *packet, void *context) {
    Stream *stream = context;
    if (!packet->data || !packet->size || packet->size > max_bytes || packet->pts_us <= stream->last_pts) {
        atomic_store(&stream->failed, true);
        return;
    }
    if (stream->waiting_for_idr && !packet->is_keyframe) {
        atomic_store(&stream->keyframe, true);
        return;
    }
    uint8_t header[12];
    for (unsigned index = 0; index < 4; ++index) header[index] = packet->size >> (index * 8);
    for (unsigned index = 0; index < 8; ++index) header[index + 4] = packet->pts_us >> (index * 8);
    if (!write_bytes(stream, header, sizeof(header)) || !write_bytes(stream, packet->data, packet->size)) {
        atomic_store(&stream->failed, true);
        return;
    }
    stream->last_pts = packet->pts_us;
    stream->waiting_for_idr = false;
    atomic_store(&stream->delivered, true);
}

static bool admit(Stream *stream, int64_t pts_us) {
    if (pts_us <= stream->last_capture) return false;
    stream->last_capture = pts_us;
    tr_capture_t *capture = stream->capture;
    bool fresh = true;
    while (!atomic_load(&stream->stopping)) {
        struct timespec now;
        if (clock_gettime(CLOCK_MONOTONIC, &now)) break;
        double delay = skydive_video_cadence_delay(&stream->cadence, now.tv_sec + now.tv_nsec * 1e-9, fresh);
        if (delay == 0) return true;
        long nanos = now.tv_nsec + (long)ceil(delay * 1e9);
        struct timespec deadline = {now.tv_sec + nanos / 1000000000, nanos % 1000000000};
        pthread_mutex_lock(&capture->mb_mu);
        int status = 0;
        bool discard;
        for (;;) {
            discard = capture->mb_stop || (capture->mb_has_new && !capture->mb_is_settle && capture->mb_pts_us > pts_us);
            if (discard || status) break;
            status = pthread_cond_clockwait(&capture->mb_cv, &capture->mb_mu, CLOCK_MONOTONIC, &deadline);
        }
        pthread_mutex_unlock(&capture->mb_mu);
        if (discard) return false;
        if (status != ETIMEDOUT) break;
        fresh = false;
    }
    if (!atomic_load(&stream->stopping)) {
        fputs("Capture cadence clock or wait failed\n", stderr);
        atomic_store(&stream->failed, true);
    }
    return false;
}

static tr_encoder_cfg_t encoder_config(const Stream *stream, uint32_t width, uint32_t height) {
    SkydiveSize native = {width, height};
    SkydiveSize points = {native.width / stream->scale, native.height / stream->scale};
    SkydiveSize size = skydive_video_size(points, native, 0);
    return (tr_encoder_cfg_t){
        .codec = TR_CODEC_H264, .width = (uint32_t)size.width, .height = (uint32_t)size.height,
        .fps = stream->fps, .bitrate_bps = 4000000, .h264_profile_idc = 66, .h264_profile_iop = 0xe0
    };
}

static void captured(const tr_frame_t *frame, void *context) {
    Stream *stream = context;
    if (frame->is_settle || atomic_load(&stream->failed) || !admit(stream, frame->pts_us)) return;
    if (!stream->encoder || frame->width != stream->width || frame->height != stream->height) {
        tr_encoder_destroy(stream->encoder);
        tr_encoder_cfg_t config = encoder_config(stream, frame->width, frame->height);
        stream->encoder = tr_encoder_create(&config, encoded, stream);
        if (!stream->encoder) {
            fputs("TailRemote H.264 encoder unavailable\n", stderr);
            atomic_store(&stream->failed, true);
            return;
        }
        stream->width = frame->width;
        stream->height = frame->height;
        atomic_store(&stream->keyframe, true);
        stream->waiting_for_idr = true;
    }
    bool keyframe = atomic_exchange(&stream->keyframe, false);
    if (tr_encoder_encode(stream->encoder, frame, keyframe) != 0) {
        if (frame->is_dmabuf) {
            atomic_store(&stream->keyframe, true);
            tr_capture_disable_dmabuf(stream->capture);
        } else {
            atomic_store(&stream->failed, true);
        }
    }
}

typedef struct {
    int64_t pts_us;
    bool force_idr;
    int packets;
    bool valid;
} EncoderCheck;

static void check_packet(const tr_encoded_pkt_t *packet, void *context) {
    EncoderCheck *check = context;
    ++check->packets;
    const uint8_t *data = packet->data;
    if (!data || packet->size < 5 || packet->size > max_bytes || packet->pts_us != check->pts_us) return;
    if (data[0] || data[1] || !(data[2] == 1 || (!data[2] && data[3] == 1))) return;
    bool baseline = false, parameters = false;
    for (size_t index = 0; index + 4 < packet->size; ++index) {
        if (data[index] || data[index + 1] || data[index + 2] != 1) continue;
        uint8_t type = data[index + 3] & 31;
        if (type == 7) baseline = data[index + 4] == 66;
        if (type == 8) parameters = true;
        if (type == 5 || type == 1) {
            check->valid = type == 5 ? packet->is_keyframe && baseline && parameters : !check->force_idr;
            return;
        }
    }
}

static int check_hardware(Stream *stream, const tr_display_t *display) {
    if (!tr_capture_open_wayland(stream->capture)) return 1;
    uint32_t version = stream->capture->screencopy_ver;
    tr_capture_close_wayland(stream->capture);
    tr_encoder_cfg_t config = encoder_config(stream, display->width, display->height);
    if (!config.width || !config.height) return 1;
    EncoderCheck check = {0};
    tr_encoder_t *encoder = tr_encoder_create(&config, check_packet, &check);
    if (!encoder) {
        fputs("Need a working VA-API or NVENC H.264 Baseline encoder\n", stderr);
        return 1;
    }
    size_t size = (size_t)config.width * config.height * 4;
    uint8_t *pixels = malloc(size);
    tr_frame_t frame = {
        .width = config.width, .height = config.height, .stride = config.width * 4,
        .drm_format = 0x34325258, .dmabuf_fd = -1, .shm_data = pixels, .shm_size = size
    };
    bool success = pixels != NULL;
    for (int index = 0; success && index < 3; ++index) {
        memset(pixels, index * 80, size);
        frame.pts_us = 1000000 + index * 1000000 / stream->fps;
        check = (EncoderCheck){.pts_us = frame.pts_us, .force_idr = index != 1};
        success = !tr_encoder_encode(encoder, &frame, check.force_idr) && check.packets == 1 && check.valid;
    }
    if (success) {
        printf("PASS wlr-screencopy v%u, %s, target %ux%u @ %u fps, synthetic Annex B / PTS / IDR (no screen capture)\n",
               version, tr_encoder_backend_name(encoder), config.width, config.height, config.fps);
    } else {
        fputs("Synthetic H.264 Baseline encode, Annex B, PTS or IDR check failed\n", stderr);
    }
    free(pixels);
    tr_encoder_destroy(encoder);
    return success ? 0 : 1;
}

static int run(Stream *stream) {
    int flags = fcntl(STDOUT_FILENO, F_GETFL);
    if (flags < 0 || fcntl(STDOUT_FILENO, F_SETFL, flags | O_NONBLOCK) < 0) return 1;
    tr_capture_set_show_cursor(stream->capture, true);
    struct pollfd input = {.fd = STDIN_FILENO, .events = POLLIN};
    struct timespec start, now;
    if (clock_gettime(CLOCK_MONOTONIC, &start) || tr_capture_start(stream->capture)) return 1;
    while (atomic_load(&stream->capture->active) && !atomic_load(&stream->failed)) {
        if (!atomic_load(&stream->delivered)) {
            if (clock_gettime(CLOCK_MONOTONIC, &now) || now.tv_sec - start.tv_sec > 10) break;
        }
        int ready = poll(&input, 1, 100);
        if (ready < 0 && errno != EINTR) break;
        if (ready <= 0) continue;
        char command;
        ssize_t length = read(STDIN_FILENO, &command, 1);
        if (length == 0) return 0;
        if (length < 0 && errno == EINTR) continue;
        if (length != 1 || command != 'K') return 2;
        atomic_store(&stream->keyframe, true);
        atomic_store(&stream->capture->cursor_dirty, true);
        tr_capture_request_settle(stream->capture);
    }
    fputs("TailRemote capture or encoding stopped\n", stderr);
    return 1;
}

int main(int argc, char **argv) {
    bool list = argc == 2 && !strcmp(argv[1], "--list");
    bool check = argc == 3 && !strcmp(argv[1], "--check");
    if (!list && (argc != 3 || (!check && strcmp(argv[1], "--display")) || !argv[2][0])) {
        fputs("Usage: windive-capture --list | --check ID | --display ID\n", stderr);
        return 2;
    }
    tr_display_t displays[TR_MAX_OUTPUTS];
    int count = tr_capture_list_displays(displays, TR_MAX_OUTPUTS);
    if (count <= 0) {
        fputs("No active Hyprland outputs; check hyprctl -j monitors\n", stderr);
        return 1;
    }
    const tr_display_t *selected = NULL;
    for (int index = 0; index < count; ++index) {
        const tr_display_t *display = &displays[index];
        if (list) printf("%s\t%d\t%d\n", display->id, display->width, display->height);
        else if (!strcmp(display->id, argv[2])) selected = display;
    }
    if (list) return 0;
    if (!selected || !isfinite(selected->scale) || selected->scale <= 0) {
        fputs("Selected output unavailable\n", stderr);
        return 1;
    }
    int refresh = selected->refresh_hz > 0 ? selected->refresh_hz : default_fps;
    int fps = refresh < default_fps ? refresh : default_fps;
    Stream stream = {.scale = selected->scale, .fps = fps, .cadence = skydive_video_cadence_init(fps, refresh)};
    stream.capture = tr_capture_create(selected->id, refresh, captured, &stream);
    if (!stream.capture) return 1;
    int status = check ? check_hardware(&stream, selected) : run(&stream);
    atomic_store(&stream.stopping, true);
    tr_capture_destroy(stream.capture);
    tr_encoder_destroy(stream.encoder);
    return status;
}
