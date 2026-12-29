/* Calls the Rust exports through the shipped header. Returns 0 when the
 * header's declarations and struct layout agree with the Rust side. */
#include <math.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>
#include "SkydiveCore.h"

int skydive_abi_check(void) {
    if (sizeof(SkydiveVideoCadence) != 32) return 1;
    if (offsetof(SkydiveVideoCadence, has_next_time) != 24) return 2;
    SkydiveVideoCadence state = skydive_video_cadence_init(2.0, 10.0);
    if (state.interval != 0.5 || state.early_allowance != 0.05 || state.has_next_time) return 3;
    if (skydive_video_cadence_delay(&state, 100.0, false) != 0.0) return 4;
    if (!state.has_next_time || state.next_time != 100.5) return 5;
    if (skydive_video_cadence_delay(&state, 100.25, true) != 0.25) return 6;
    skydive_video_cadence_reset(&state);
    if (state.has_next_time) return 7;
    if (skydive_batch(0, 0, 9) != 1 || skydive_batch(1, 4, 6) != -1) return 8;
    if (skydive_fresh(5, 3, 5, 10) != 1 || skydive_fresh(5, 5, 5, 10) != 0) return 9;
    uint8_t out[104];
    const uint8_t view[10] = {1, 2, 3, 4, 5, 6, 7, 8, 9, 10};
    int n = skydive_frame_prefix(out, (int)sizeof out, 1, 2, 3, view, 10);
    if (n <= 0 || n > 104 || out[4] != 6 || out[n - 1] != 0x80) return 10;
    if (skydive_frame_prefix(out, 103, 1, 2, 3, NULL, 0) != 0) return 11;
    const uint8_t delimited[] = {0, 0, 0, 1, 9, 0xf0, 0, 0, 1, 0x65, 0x88};
    if (skydive_frame_prefix_offset(delimited, (int)sizeof delimited) != 6 ||
        skydive_frame_prefix_offset(delimited + 6, 5) != 0 || skydive_frame_prefix_offset(delimited, 6) != -1 ||
        skydive_frame_prefix_offset(NULL, 0) != 0 || skydive_frame_prefix_offset(NULL, 1) != -1) return 18;
    SkydiveHistory *history = skydive_history_new();
    if (!history) return 12;
    char *reply = skydive_history_call(history, "{\"op\":\"state\"}", 0.0);
    int ok = reply && strncmp(reply, "{\"ok\":null,\"state\":", 19) == 0;
    skydive_string_free(reply);
    reply = skydive_history_call(NULL, "not json", 0.0);
    ok = ok && reply && strstr(reply, "badRequest") != NULL;
    skydive_string_free(reply);
    reply = skydive_history_call(NULL, "{\"op\":\"encodeReply\",\"eventId\":\"e1\",\"reply\":{\"type\":\"memory.attachment.unavailable\"}}", 0.0);
    ok = ok && reply && strstr(reply, "{\"ok\":") && strstr(reply, "e1");
    skydive_string_free(reply);
    skydive_history_free(history);
    if (!ok) return 13;
    SkydiveTasks *tasks = skydive_tasks_new();
    if (!tasks) return 120;
    reply = skydive_tasks_call(tasks, "{\"op\":\"state\"}", 0.0);
    ok = reply && strstr(reply, "\"revision\":0") && strstr(reply, "\"open\":false");
    skydive_string_free(reply);
    reply = skydive_tasks_call(tasks, NULL, 0.0);
    ok = ok && reply && strstr(reply, "badRequest");
    skydive_string_free(reply);
    reply = skydive_tasks_call(NULL, "{}", 0.0);
    ok = ok && reply && strstr(reply, "badRequest");
    skydive_string_free(reply);
    skydive_tasks_free(tasks);
    if (!ok) return 121;
    SkydiveReservation *reservation = skydive_reservation_new(true);
    if (!reservation) return 106;
    reply = skydive_reservation_call(reservation,
        "{\"version\":1,\"now\":0,\"event\":{\"type\":\"refresh\",\"composerVisible\":true,\"busy\":false}}");
    ok = reply && strcmp(reply, "{\"action\":{\"generation\":1,\"type\":\"prepare\"},\"refreshAt\":null,\"release\":[],\"version\":1}") == 0;
    skydive_string_free(reply);
    skydive_reservation_free(reservation);
    if (!ok) return 107;
    SkydiveMicrophone *microphone = skydive_microphone_new();
    if (!microphone) return 110;
    reply = skydive_microphone_call(microphone,
        "{\"version\":1,\"now\":0,\"event\":{\"type\":\"enable\",\"device\":\"built-in\"}}");
    ok = reply && strstr(reply, "\"phase\":\"starting\"") && strstr(reply, "\"device\":\"built-in\"");
    skydive_string_free(reply);
    skydive_microphone_free(microphone);
    if (!ok) return 111;
    SkydiveDisplayFollow *follow = skydive_display_follow_new();
    if (!follow) return 112;
    reply = skydive_display_follow_call(follow,
        "{\"version\":1,\"now\":0,\"event\":{\"type\":\"begin\",\"displays\":[1,2],\"shown\":1,\"pointer\":2}}");
    ok = reply && strstr(reply, "\"type\":\"switch\"") && strstr(reply, "\"pollMs\":60");
    skydive_string_free(reply);
    skydive_display_follow_free(follow);
    if (!ok) return 113;
    SkydiveEncoderRate rate;
    if (sizeof(rate) != 56 || !skydive_encoder_rate(8000000, 2000000, &rate) || rate.average != 2000000 ||
        rate.burst_bytes != 2500000 || rate.window_bytes != 1250000 || rate.max_qp != 39 ||
        skydive_encoder_rate(0, 1, &rate) || skydive_encoder_rate(1, 1, NULL)) return 114;
    SkydiveApplication *app = skydive_application_new();
    if (!app) return 80;
    reply = skydive_application_call(app, "{\"version\":1,\"op\":\"start\",\"voice\":true}");
    ok = reply && strstr(reply, "\"voiceStarting\":true");
    skydive_string_free(reply);
    reply = skydive_application_call(NULL, "{\"version\":1,\"op\":\"endpoint\",\"signal\":\"\"}");
    ok = ok && reply && strstr(reply, "\"official\":true");
    skydive_string_free(reply);
    SkydiveControl control;
    SkydiveControlEvent focus = {0, 0, 8, 0, 0};
    if (sizeof(control) != 56 || sizeof(focus) != 32 || skydive_control_quiet(0.00199) != 1000) return 91;
    if (!skydive_application_control(app, 1, 10, NULL, 0, &control) || control.allowed ||
        !skydive_control_frame(&control, 10, 10) || skydive_control_frame(&control, 9, 10)) return 92;
    if (!skydive_application_control(app, 1, 11, &focus, 1, &control) || !control.focused ||
        control.submit || skydive_control_permits(&control, control.revision, 11)) return 93;
    if (skydive_application_control(app, 2, 12, NULL, 0, &control) || control.submit) return 94;
    if (skydive_control_handback(true, true, true) || skydive_control_handback(false, true, true) != 1 ||
        skydive_control_handback(true, false, true) != 2 || skydive_control_handback(true, true, false) != 3 ||
        skydive_control_panel(1, true, true, true, false, true, false, false, false) != 4 ||
        skydive_control_panel(2, true, true, true, false, true, false, false, false) != 1 ||
        skydive_control_panel(3, true, false, true, false, true, false, false, false) != 2 ||
        skydive_control_panel(3, true, true, false, false, true, false, false, false) != 0 ||
        skydive_control_panel(4, true, true, false, false, true, true, false, false) != 5 ||
        skydive_control_panel(5, true, true, true, false, true, true, true, false) != 4 ||
        skydive_control_panel(5, true, true, true, false, true, true, true, true) != 3 ||
        skydive_control_panel(6, true, true, false, false, true, true, true, false) != 6 ||
        skydive_control_clearance(1, true, false, true) != 1 || skydive_control_clearance(1, true, true, true) != 2 ||
        skydive_control_clearance(2, true, false, false) != 1 || skydive_control_clearance(1, true, false, false) ||
        skydive_control_clearance_ended(true, 1000) || !skydive_control_clearance_ended(false, 250)) return 95;
    skydive_application_free(app);
    if (!ok) return 81;
    SkydiveStrokeStep stroke;
    if (sizeof(stroke) != 16 || offsetof(SkydiveStrokeStep, key) != 8 || offsetof(SkydiveStrokeStep, down) != 12 ||
        !skydive_stroke_step(1, 1, 0, 0.25, &stroke) || !stroke.down || stroke.wait_ns != 32000000 ||
        !skydive_stroke_step(2, 2, 3, 0.25, &stroke) || stroke.down || stroke.key != 0 || stroke.wait_ns != 250000 ||
        skydive_stroke_step(1, 1, 2, 0.25, &stroke) || skydive_stroke_step(1, 1, 0, 0.25, NULL)) return 108;
    /* Session info, offer and NACK (ffi_session.rs). */
    SkydiveSession *session = skydive_session_new();
    SkydiveNack *nack = skydive_nack_new();
    if (!session || !nack) return 14;
    reply = skydive_session_call(session, "{\"op\":\"observe\",\"event\":{\"type\":\"tool.call\",\"call_id\":\"x\"}}");
    ok = reply && strstr(reply, "tool.result.submit") != NULL;
    skydive_string_free(reply);
    reply = skydive_session_call(NULL, "{\"op\":\"offer\",\"platform\":\"windows\",\"sdp\":\"v=0\"}");
    ok = ok && reply && strstr(reply, "\"platform\":\"windows\"") != NULL;
    skydive_string_free(reply);
    if (skydive_nack_active(nack)) return 96;
    skydive_nack_record(nack, 2, 1000, 0);
    if (!skydive_nack_active(nack)) return 97;
    reply = skydive_nack_call(nack, "{\"op\":\"beforeFrame\",\"capturedAt\":2000}");
    ok = ok && reply && strstr(reply, "scope=keyboard since=0.000001 latest=0.000001") != NULL;
    skydive_string_free(reply);
    reply = skydive_nack_call(NULL, "{\"op\":\"reset\"}");
    ok = ok && reply && strstr(reply, "badRequest") != NULL;
    skydive_string_free(reply);
    skydive_session_free(session);
    skydive_nack_free(nack);
    if (!ok) return 15;
    SkydiveCommands *commands = skydive_commands_new();
    if (!commands) return 16;
    reply = skydive_commands_call(commands, "{\"op\":\"startNext\"}");
    ok = reply && strncmp(reply, "{\"ok\":null,\"state\":", 19) == 0;
    skydive_string_free(reply);
    reply = skydive_commands_call(NULL, "{\"op\":\"startNext\"}");
    ok = ok && reply && strstr(reply, "badRequest") != NULL;
    skydive_string_free(reply);
    skydive_commands_free(commands);
    if (!ok) return 17;
    /* Multi-display layout, SVIEW and cursor (ffi_display.rs). */
    if (sizeof(SkydiveDisplayLayout) != 48 || offsetof(SkydiveDisplayLayout, count) != 44) return 50;
    if (sizeof(SkydiveDisplayPreview) != 24 || sizeof(SkydiveDisplayView) != 16) return 51;
    SkydiveRect screens[2] = {{-1440, -150, 1440, 900}, {0, 0, 900, 1600}}, tiles[2];
    SkydiveDisplayLayout layout;
    if (skydive_display_layout(720, 1280, screens[1], screens, 2, SKYDIVE_DISPLAY_STRIP, &layout, tiles) != 0) return 54;
    if (layout.height != 1392 || !layout.bottom || tiles[0].x != 6 || tiles[1].y != 1286) return 55;
    if (skydive_display_hit(&layout, tiles, 6, 1305) != 0 || skydive_display_hit(&layout, tiles, 0, 1280) != -2) return 56;
    if (skydive_display_outline(tiles[0]) != 3 || skydive_display_outline((SkydiveRect){0, 0, 100, 17}) != 2) return 160;
    if (skydive_display_fit(tiles[0], 2880, 1800).width != 100 || SKYDIVE_DISPLAY_MISSING != 0.45) return 161;
    if (SKYDIVE_THUMBNAIL_REFRESH != 0.5 || SKYDIVE_THUMBNAIL_LIFETIME != 1.0) return 162;
    SkydiveDisplayView snapshot;
    uint8_t payload[10];
    if (!skydive_display_view(screens, 2, 1, true, -0.2, 0, &snapshot) || snapshot.view != 2 || snapshot.x != -1) return 57;
    if (!skydive_display_view_payload(2, true, 1, true, -1, true, 0, payload) || payload[2] != 0xff) return 58;
    SkydiveDisplayPreview preview = {0};
    int32_t selected = -1;
    if (skydive_display_route(&layout, tiles, &preview, SKYDIVE_COMMAND_MOVE, 7, 1306, true, false, &selected) != 1) return 59;
    if (skydive_display_route(&layout, tiles, &preview, SKYDIVE_COMMAND_LEFT_CLICK, 0, 0, false, false, &selected) != 2 ||
        selected != 0) return 60;
    SkydiveRect arrow;
    if (!skydive_cursor_rect(10, 60, (SkydiveRect){-100, 50, 200, 100}, (SkydiveSize){400, 300}, (SkydiveSize){17, 23},
                             4, 4, true, &arrow) || arrow.x != 212 || arrow.y != 18) return 61;
    /* Pointer motion (ffi_motion.rs). */
    if (sizeof(SkydiveMotion) != 64 || offsetof(SkydiveMotion, easing) != 56 ||
        offsetof(SkydiveMotion, done) != 57) return 20;
    if (sizeof(SkydiveMotionStep) != 40 || offsetof(SkydiveMotionStep, done) != 32) return 21;
    if (skydive_motion_preset(NULL) != 1 || skydive_motion_preset("fast") != 2 ||
        skydive_motion_preset("slow") != -1) return 22;
    SkydiveMotion motion;
    if (skydive_motion_plan(100, 100, 700, 100, 1, 1, false, 0, false, true, &motion) != 0 ||
        motion.duration_ns != 115384616 || motion.easing != 0) return 23;
    if (skydive_motion_plan(0, 0, 1, 1, 1, 1, true, 0.5, false, true, &motion) != 1) return 24;
    if (skydive_motion_plan(100, 100, 700, 100, 1, 1, false, 0, false, true, &motion) != 0) return 25;
    if (skydive_motion_wake(&motion, 0) != SKYDIVE_MOTION_STEP_NS ||
        skydive_motion_wake(&motion, 115000000) != 115384616) return 26;
    SkydiveMotionStep step;
    skydive_motion_step(&motion, 8000000, &step);
    if (step.done || step.x <= 100 || step.x >= 700 || step.delta_x <= 0 || step.delta_y != 0) return 27;
    int64_t moved = step.delta_x;
    skydive_motion_step(&motion, 115384616, &step);
    if (!step.done || step.x != 700 || step.y != 100 || moved + step.delta_x != 600) return 28;
    if (skydive_motion_duration_ns(600, 2600, true, true) != 230769231 ||
        skydive_motion_ease(1, 0) != 1 || skydive_motion_ease(0.5, 1) != 0.5) return 29;
    {
        SkydiveSize video = skydive_video_size((SkydiveSize){1512, 982}, (SkydiveSize){3024, 1964}, 0);
        SkydiveSize detail = skydive_detail_size((SkydiveSize){1512, 982}, (SkydiveSize){3024, 1964},
                                                 (SkydiveSize){0, 0}, (SkydiveSize){0, 0});
        if (video.width != 1024 || video.height != 664 || detail.width != 1182 || detail.height != 768) return 30;
        SkydiveSize scaled = skydive_scaled_video_size((SkydiveSize){1512, 982}, (SkydiveSize){3024, 1964}, 0, "division:4");
        SkydiveSize ordinary = skydive_scaled_video_size((SkydiveSize){1512, 982}, (SkydiveSize){3024, 1964}, 0, 0);
        if (scaled.width != 756 || scaled.height != 490 || ordinary.width != 1024 || ordinary.height != 664) return 30;
        if (skydive_size_blocks(detail, (SkydiveSize){0, 0}) != 888) return 30;
        if (skydive_target_bitrate(640 * 480, 60.0, 1.0) != 1228800 ||
            skydive_target_bitrate(100, 30.0, 1.0) != 500000 ||
            skydive_target_bitrate(640 * 480, 120.0, 0.75) != 1843200 ||
            skydive_target_bitrate(1600 * 900, 60.0, 1.0) != 5760000) return 30;
        uint64_t fixed = 0;
        if (skydive_capture_time(2208988800500000000ULL, &fixed) != 2208988800500LL || fixed != 0x83aa7e8080000000ULL)
            return 30;
        const double bounds[4] = {100, 50, 200, 100};
        double point[2];
        int64_t pixel[2];
        if (!skydive_frame_to_screen(0, 0, 100, 50, bounds, point) || point[0] != 100 || point[1] != 50) return 30;
        if (!skydive_screen_to_frame(400, 0, 100, 50, bounds, true, pixel) || pixel[0] != 99 || pixel[1] != 0) return 30;
        SkydiveInspection *inspection = skydive_inspection_new();
        if (!inspection) return 31;
        reply = skydive_inspection_call(inspection, "{\"op\":\"recordVideo\",\"capture\":5}");
        ok = reply && strstr(reply, "\"latestCapture\":5") != NULL;
        skydive_string_free(reply);
        reply = skydive_inspection_call(NULL, "{\"op\":\"blocks\",\"size\":[64,64]}");
        ok = ok && reply && strcmp(reply, "{\"ok\":4}") == 0;
        skydive_string_free(reply);
        skydive_inspection_free(inspection);
        if (!ok) return 32;
        SkydiveDisplay *display = skydive_display_new();
        if (!display) return 62;
        reply = skydive_display_call(NULL, "{\"op\":\"viewPayload\",\"view\":2}");
        ok = reply && strcmp(reply, "{\"ok\":[2,0,0,0,0,0,0,0,0,0]}") == 0;
        skydive_string_free(reply);
        reply = skydive_display_call(display, "{\"op\":\"state\"}");
        ok = ok && reply && strstr(reply, "\"preview\":null") != NULL;
        skydive_string_free(reply);
        skydive_display_free(display);
        if (!ok) return 63;
        SkydiveAnnotations *annotations = skydive_annotations_new();
        if (!annotations) return 33;
        reply = skydive_annotations_call(annotations,
            "{\"op\":\"perform\",\"frame\":{\"width\":640,\"height\":480,\"bounds\":[0,0,1280,720]},"
            "\"command\":{\"type\":\"computer.ink\",\"fields\":{\"tool\":\"pen\",\"points\":[\"1,2\",\"481,2\"]}}}");
        ok = reply && strstr(reply, "\"handled\":true") != NULL && strstr(reply, "\"length\":960.0") != NULL;
        skydive_string_free(reply);
        SkydiveInkProgress progress[2];
        bool playing = false;
        ok = ok && skydive_ink_frame(annotations, 0, 10.0, progress, 2, &playing) == 0 && playing;
        ok = ok && skydive_ink_frame(annotations, 0, 10.0 + 1.0 / 60.0, progress, 2, &playing) == 1 && playing;
        ok = ok && progress[0].key != 0 && progress[0].length == 960.0;
        ok = ok && progress[0].drawn > 63.9 && progress[0].drawn < 64.1;
        ok = ok && skydive_ink_frame(annotations, 99, 11.0, progress, 2, &playing) == 0 && !playing;
        ok = ok && skydive_ink_frame(NULL, 0, 11.0, progress, 2, &playing) == 0 && !playing;
        ok = ok && sizeof(SkydiveInkProgress) == 24 && sizeof(SkydiveInkStep) == 12 && sizeof(SkydiveInkPlan) == 64;
        SkydiveInkPlan plan;
        ok = ok && skydive_ink_plan(annotations, 0, true, &plan) && plan.ink.rebuild && plan.dirty.width == 1280.0;
        ok = ok && plan.ink.from == 0 && plan.ink.until == 0;
        ok = ok && skydive_ink_plan(annotations, 0, false, &plan) && !plan.ink.rebuild && plan.dirty.width == 0.0;
        ok = ok && !skydive_ink_plan(annotations, 99, false, &plan) && !skydive_ink_plan(NULL, 0, false, &plan);
        double points[4] = {0.0, 0.0, 0.0, 0.0};
        ok = ok && skydive_ink_path(annotations, 0, progress[0].key, points, 2) == 2;
        ok = ok && points[0] == 2.0 && points[2] > 65.9 && points[2] < 66.1;
        ok = ok && skydive_ink_path(annotations, 0, progress[0].key, points, 1) == 1;
        ok = ok && skydive_ink_path(NULL, 0, 1, points, 2) == 0;
        ok = ok && sizeof(SkydiveInkAnts) == 32 && skydive_ink_ants().shift == -8.0;
        ok = ok && sizeof(SkydiveInkWindow) == 48 && sizeof(SkydiveInkHit) == 24;
        ok = ok && sizeof(SkydiveInkFollow) == 16 && sizeof(SkydiveInkRegion) == 32;
        ok = ok && skydive_ink_watch(annotations, 11.0, false) == -1.0 && skydive_ink_watch(NULL, 11.0, true) == -1.0;
        skydive_string_free(skydive_annotations_call(annotations, "{\"op\":\"pause\"}"));
        skydive_ink_extent(annotations, progress[0].key, (SkydiveRect){0.0, 0.0, 60.0, 20.0});
        ok = ok && skydive_ink_watch(annotations, 11.0, false) == 0.0;
        SkydiveInkWindow windows[2] = {{9, {20.0, 0.0, 30.0, 30.0}, true, true}, {7, {0.0, 0.0, 400.0, 300.0}, true, true}};
        SkydiveInkHit hits[2];
        bool answers[2] = {false, true};
        ok = ok && skydive_ink_windows(annotations, windows, 2, 11.0, 1.0 / 60.0, hits, 2) == 2;
        ok = ok && hits[0].window == 0 && hits[1].window == 1 && hits[1].x == 30.0 && hits[1].y == 10.0;
        SkydiveInkFollow follow = skydive_ink_follow(annotations, answers, 2, 11.0);
        ok = ok && follow.redraw && follow.regrouped && follow.wait == 0.0;
        reply = skydive_annotations_call(annotations, "{\"op\":\"regions\"}");
        ok = ok && reply && strstr(reply, "\"op\":\"regions\"") != NULL;
        skydive_string_free(reply);
        windows[1].rect.x = 5.0;
        ok = ok && skydive_ink_windows(annotations, windows, 2, 12.0, 1.0 / 60.0, hits, 2) == 1;
        follow = skydive_ink_follow(annotations, NULL, 0, 12.0);
        SkydiveInkRegion region;
        SkydiveRect covers[2];
        ok = ok && follow.redraw && !follow.regrouped && follow.wait > 0.01 && follow.wait < 0.02;
        ok = ok && skydive_ink_region(annotations, 0, &region, covers, 2) == 1 && region.dx == 5.0 && !region.hidden;
        ok = ok && covers[0].x == 20.0 && covers[0].width == 30.0;
        ok = ok && skydive_ink_region(annotations, 1, &region, covers, 2) == 0;
        ok = ok && skydive_ink_windows(NULL, windows, 2, 12.0, 1.0 / 60.0, hits, 2) == 0;
        ok = ok && skydive_ink_follow(NULL, NULL, 0, 12.0).wait == -1.0;
        const SkydiveInkStroke *stroke = skydive_ink_stroke(annotations, 0, progress[0].key);
        SkydiveInkPatch patch;
        uint8_t *cells = NULL, *pixels = calloc(64 * 32, 4);
        SkydiveInkPixels into = {pixels, 64 * 4, 0, 0, 64, 32};
        ok = ok && sizeof(SkydiveInkPatch) == 264 && sizeof(SkydiveInkPixels) == 32 && stroke && pixels;
        ok = ok && skydive_ink_patch(stroke, (SkydiveRect){0.0, 0.0, 64.0, 32.0}, 1.0, &patch) && patch.cell == 1;
        ok = ok && !skydive_ink_patch(stroke, (SkydiveRect){0.0, 0.0, 64.0, 32.0}, 0.0, &patch);
        ok = ok && !skydive_ink_patch(NULL, (SkydiveRect){0.0, 0.0, 64.0, 32.0}, 1.0, &patch);
        if (ok) {
            size_t bytes = (size_t)patch.width * patch.height * patch.cell;
            cells = calloc(bytes, 1);
            ok = cells && !skydive_ink_brush(NULL, true, &patch, cells, bytes) && !skydive_ink_brush(stroke, true, &patch, NULL, bytes);
            if (ok) skydive_ink_brush(stroke, true, &patch, cells, bytes);
            skydive_ink_lay(&patch, cells, bytes, into, false);
            ok = ok && pixels[(2 * 64 + 30) * 4 + 3] > 200 && pixels[(30 * 64 + 30) * 4 + 3] == 0;
            skydive_ink_lay(&patch, cells, bytes, into, true);
            ok = ok && pixels[(2 * 64 + 30) * 4 + 3] < 60;
            into.pixels = NULL;
            skydive_ink_lay(&patch, cells, bytes, into, false);
            skydive_ink_lay(NULL, cells, bytes, into, false);
        }
        free(cells);
        free(pixels);
        ok = ok && !skydive_ink_stroke(NULL, 0, progress[0].key) && !skydive_ink_stroke(annotations, 0, 9999);
        ok = ok && sizeof(SkydiveInkPointer) == 72 && sizeof(SkydiveInkCloser) == 96;
        SkydiveInkPointer pointer = {.x = 60.0, .y = 10.0, .scale = 1.0, .now = 12.0, .visible = {0.0, 0.0, 1280.0, 720.0}};
        SkydiveInkCloser closer = skydive_ink_hover(annotations, pointer, NULL, 0);
        ok = ok && closer.probe == region.id && closer.columns == 48 && closer.rows > 0 && !closer.visible;
        uint8_t alpha[48 * 48];
        memset(alpha, 255, sizeof(alpha));
        closer = skydive_ink_probed(annotations, alpha, closer.columns * closer.rows);
        ok = ok && closer.visible && closer.accepts && closer.kind == 2 && closer.button.width == 20.0;
        ok = ok && closer.panel.width == 22.0 && closer.button.x == 12.0 && closer.button.y == 12.0;
        SkydiveInkFade fade = skydive_ink_button_fade(0.0, true, false, 0.05);
        ok = ok && fade.opacity > 0.5 && fade.opacity < 0.5001 && fade.scale == 1.0 && !fade.settled;
        fade = skydive_ink_button_fade(1.0, false, false, 0.14);
        ok = ok && fade.opacity == 0.0 && fade.scale == 0.8 && fade.settled && skydive_ink_button_fade(NAN, true, false, 0.0).settled;
        ok = ok && !skydive_ink_hover(NULL, pointer, NULL, 0).visible && skydive_ink_probed(NULL, alpha, 1).wait == -1.0;
        SkydivePlatterSpring spring = {.start = 2.0, .initial_x = 0.0, .initial_y = -100.0};
        SkydivePlatterOffset shifted = skydive_ink_platter_spring(spring, 2.05);
        ok = ok && sizeof(SkydivePlatterSpring) == 40 && sizeof(SkydivePlatterOffset) == 24;
        ok = ok && !shifted.settled && shifted.x == 0.0 && shifted.y > -73.37 && shifted.y < -73.36;
        ok = ok && skydive_ink_platter_spring(spring, 2.71).settled && skydive_ink_platter_spring(spring, NAN).settled;
        {
        SkydiveInkText line = {20.0, 19.0, 5.0, 21.6, 100.0, 50.0, 1280.0, 720.0, true};
        SkydiveInkRow rows[2] = {{0.0, 69.0, 100.0, 0.0, true}, {0.0, 90.0, 40.0, 0.0, true}};
        ok = ok && skydive_ink_rows(&line, rows, 2) == 2 && skydive_ink_rows(NULL, rows, 2) == 0;
        ok = ok && skydive_ink_wrap(&line) == 1280.0 - 100.0 - 9.0 && skydive_ink_shadow(20.0).blur == 13.5;
        const uint16_t hebrew[2] = {0x20, 0x5D0};
        ok = ok && skydive_ink_rtl(hebrew, 2) && !skydive_ink_rtl(hebrew, 1) && !skydive_ink_rtl(NULL, 1);
        ok = ok && rows[0].x == 100.0 && rows[1].x == 160.0;
        SkydiveInkLayout laid;
        ok = ok && skydive_ink_layout(&line, rows, 2, 2, 0.0, 0.0, &laid) && laid.rtl && laid.multiline;
        ok = ok && laid.x < 160.0 && !skydive_ink_layout(NULL, rows, 2, 2, 0.0, 0.0, &laid);
        reply = skydive_annotations_call(annotations,
            "{\"op\":\"perform\",\"frame\":{\"width\":1280,\"height\":720,\"bounds\":[0,0,1280,720]},\"command\":"
            "{\"type\":\"computer.ink\",\"fields\":{\"tool\":\"text1\",\"points\":[\"100,50\"],\"text\":\"note\"}}}");
        ok = ok && reply && strstr(reply, "\"handled\":true") != NULL;
        skydive_string_free(reply);
        ok = ok && skydive_ink_frame(annotations, 0, 20.0, progress, 2, &playing) <= 1 && playing;
        SkydiveInkNote note = {skydive_ink_writing(annotations, 0, 0), line, laid, laid.body,
                               {1.0, 1.0, 1.0, 1.0}, {0.0, 0.0, 0.0, 1.0}};
        skydive_ink_note(annotations, 0, &note, 20.0);
        SkydiveInkCursor cursor;
        ok = ok && note.key != 0 && skydive_ink_cursor(annotations, 0, 0, 20.2, &cursor);
        ok = ok && cursor.flying && cursor.platter && cursor.body.width > 0.0 && cursor.fill.alpha == 1.0;
        ok = ok && !skydive_ink_cursor(annotations, 0, 1, 20.2, &cursor) && cursor.mark == 0;
        ok = ok && !skydive_ink_cursor(NULL, 0, 0, 20.2, &cursor);
        cursor = (SkydiveInkCursor){.body = {0.0, 0.0, 60.0, 40.0}, .size = 20.0, .x = 66.0, .y = 20.0,
                                    .bridged = true, .strength = 1.0};
        uint8_t pixels[4] = {0, 0, 0, 0};
        skydive_ink_bridge(&cursor, 58.0, 20.0, 4.0, pixels, 2, 1, 4);
        ok = ok && pixels[1] == 255 && pixels[2] == 0;
        skydive_ink_stillness(annotations, true);
        skydive_ink_stillness(NULL, true);
        }
        reply = skydive_annotations_call(NULL, "{\"op\":\"color\",\"value\":\"black\"}");
        ok = ok && reply && strcmp(reply, "{\"ok\":[0.0,0.0,0.0,1.0]}") == 0;
        skydive_string_free(reply);
        reply = skydive_annotations_call(NULL, "{\"op\":\"items\"}");
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        skydive_annotations_free(annotations);
        skydive_ink_stroke_free(stroke);
        skydive_ink_stroke_free(NULL);
        if (!ok) return 34;
    }
    {
        SkydiveCursor *cursor = skydive_cursor_create(10.0, 20.0, 1.0);
        if (!cursor || skydive_cursor_create(0.0 / 0.0, 0.0, 1.0)) return 64;
        SkydiveCursorSample sample = {400.0, 300.0, 1010000000, 0.0, 0, false};
        SkydiveCursorFrame frame;
        SkydiveCursorDot trail[2], ripples[2];
        SkydiveCursorElement elements[32];
        skydive_cursor_width(cursor, 1800.0);
        int ok = skydive_cursor_update(cursor, 400.0, 300.0, 1.01, false, false, &sample, 1, NULL);
        ok = ok && !skydive_cursor_update(cursor, 400.0, 300.0, 1.01, false, false, NULL, 0, NULL);
        ok = ok && skydive_cursor_frame(cursor, 1.04, &frame, trail, 2, ripples, 2) && frame.animating;
        ok = ok && frame.x > 10.0 && frame.x < 400.0 && frame.trail <= 2 && frame.ripples == 0;
        ok = ok && skydive_cursor_arrow(&frame, 0.0, 0.0, elements, 32) > 8 && elements[0].kind == 0;
        ok = ok && skydive_cursor_arrow(&frame, 0.0, 0.0, elements, 3) == 3 && !skydive_cursor_arrow(NULL, 0.0, 0.0, elements, 3);
        frame.trail = 1;
        trail[0] = (SkydiveCursorDot){200.0, 160.0, 3.0};
        ok = ok && skydive_cursor_trail(&frame, trail, 0.0, elements, 32) >= 1;
        ok = ok && skydive_cursor_travel(cursor, 400.0, 300.0, 500.0, 300.0, 0.2, 1.041, false);
        ok = ok && !skydive_cursor_event(cursor, 0, 420.0, 300.0, 1.042, false);
        ok = ok && !skydive_cursor_event(cursor, 9, 420.0, 300.0, 1.043, false);
        ok = ok && !skydive_cursor_event(cursor, 0, 500.0, 300.0, 1.044, false);
        ok = ok && skydive_cursor_event(cursor, 0, 400.0, 300.0, 1.045, false);
        ok = ok && !skydive_cursor_event(NULL, 0, 420.0, 300.0, 1.042, false);
        ok = ok && !skydive_cursor_travel(NULL, 0.0, 0.0, 1.0, 1.0, 0.2, 1.042, false);
        skydive_cursor_reduce(cursor, true, 1.05);
        ok = ok && skydive_cursor_frame(cursor, 1.05, &frame, trail, 2, ripples, 2) && !frame.animating && frame.x == 400.0;
        ok = ok && !skydive_cursor_frame(NULL, 1.05, &frame, trail, 2, ripples, 2);
        ok = ok && skydive_cursor_ring(1.0).radius == 14.375 && skydive_cursor_ring(1.0).opacity == 0.0;
        ok = ok && skydive_cursor_look().border == 1.25 && skydive_cursor_look().reveal == 0.22;
        ok = ok && skydive_cursor_squash(0.0, 0.0, 1.0, 0.0).a == 1.0;
        ok = ok && sizeof(SkydiveCursorSample) == 40 && sizeof(SkydiveCursorFrame) == 96 && sizeof(SkydiveCursorElement) == 56;
        skydive_cursor_destroy(cursor);
        skydive_cursor_destroy(NULL);
        if (!ok) return 65;
    }
    {
        SkydiveCursorMark marks[2];
        double dart[8];
        SkydiveCursorEffects *effects = skydive_cursor_effects_create(10.0, 20.0);
        int ok = sizeof(SkydiveCursorMark) == 64 && skydive_cursor_treatment("system") == 0 &&
                 skydive_cursor_treatment("clickEffects") == 3 && skydive_cursor_treatment("other") == 4 &&
                 skydive_cursor_treatment(NULL) == 4;
        ok = ok && skydive_cursor_dart(dart, 8) == 4 && dart[0] == 0.0 && !skydive_cursor_dart(dart, 7);
        ok = ok && skydive_cursor_effects_event(effects, true, 40.0, 60.0, 1.0, false);
        ok = ok && skydive_cursor_effects_marks(effects, 1.0, 1.0, marks, 2) == 2 && marks[0].radius == 0.0 &&
             marks[0].from_x == 10.0 && marks[0].to_y == 60.0 && marks[1].radius == 2.0;
        ok = ok && skydive_cursor_effects_marks(effects, 1.0, 1.0, marks, 1) == 1;
        ok = ok && !skydive_cursor_effects_marks(effects, 1.0, 0.0, marks, 2) && !skydive_cursor_effects_marks(effects, 1.8, 1.0, marks, 2);
        ok = ok && !skydive_cursor_effects_event(NULL, true, 1.0, 1.0, 1.0, false);
        skydive_cursor_effects_destroy(effects);
        skydive_cursor_effects_destroy(NULL);
        if (!ok) return 66;
    }
    {
        SkydiveFlightPlan plan = {{400, 900, 480, 56}, {0, 0, 1440, 1000}, {700, 940, 60, 60, 4, 0, 0}, false, true, true};
        SkydiveFlight *flight = skydive_flight_create(&plan, NULL);
        if (!flight || skydive_flight_create(NULL, NULL)) return 188;
        SkydiveFlightFrame frame;
        int ok = skydive_flight_begin(flight, 1.0, 0.0, true, &frame) && frame.progress == 1.0 && frame.outcome == 0;
        ok = ok && !skydive_flight_opens(flight) && frame.width == 480.0 && frame.x > 639.0;
        ok = ok && skydive_flight_advance(flight, 1.0, 0.016, true, &plan.anchor, &frame) && !skydive_flight_follows_dock(flight);
        skydive_flight_drag(flight, 10.0, -20.0, 1.01);
        ok = ok && skydive_flight_opens(flight);
        skydive_flight_swipe(flight, 0.0, 12.0, 80.0, 1.02);
        skydive_flight_release(flight, 0.0, 0.0, 1.03, true);
        ok = ok && !skydive_flight_opens(flight);
        skydive_flight_pull_out(flight, 0.0, 40.0, 1.04, 1.05);
        skydive_flight_fly(flight, 1.06, false, NULL);
        skydive_flight_retarget(flight, NULL, 1.07, 0.016, true, &frame);
        skydive_flight_toggle(flight, true, -1, 1.08);
        ok = ok && skydive_flight_opens(flight) && !skydive_flight_opens(NULL);
        ok = ok && !skydive_flight_advance(flight, 1.09, 0.016, true, NULL, NULL);
        ok = ok && skydive_flight_anchor_rect(NULL).width == 0.0 && skydive_flight_anchor_rect(&plan.anchor).width > 30.0;
        ok = ok && sizeof(SkydiveFlightAnchor) == 48 && sizeof(SkydiveFlightPlan) == 120 && sizeof(SkydiveFlightFrame) == 176;
        skydive_flight_destroy(flight);
        skydive_flight_destroy(NULL);
        if (!ok) return 189;
    }
    {
        /* User-facing flow and copy (ffi_ui.rs). */
        SkydiveUI *ui = skydive_ui_new();
        if (!ui) return 35;
        char *reply = skydive_ui_call(ui, "{\"op\":\"open\",\"platform\":\"windows\",\"step\":\"permissions\"}");
        int ok = reply && strstr(reply, "\"step\":\"shortcut\"") != NULL;
        skydive_string_free(reply);
        reply = skydive_ui_call(ui, "{\"op\":\"event\",\"name\":\"shortcut\"}");
        ok = ok && reply && strstr(reply, "\"step\":\"account\"") != NULL;
        skydive_string_free(reply);
        reply = skydive_session_call(NULL, "{\"op\":\"login\",\"authMethod\":\"chatgpt\",\"authToken\":\"opaque\"}");
        ok = ok && reply && strcmp(reply, "{\"ok\":null}") == 0;
        skydive_string_free(reply);
        reply = skydive_ui_call(ui, "{\"op\":\"event\",\"name\":\"accountReady\"}");
        ok = ok && reply && strstr(reply, "\"changed\":true") != NULL && strstr(reply, "\"step\":\"microphone\"") != NULL;
        skydive_string_free(reply);
        reply = skydive_ui_call(ui, "{\"op\":\"open\",\"platform\":\"windows\",\"step\":\"account\",\"requiresAccount\":false}");
        ok = ok && reply && strstr(reply, "\"step\":\"microphone\"") != NULL;
        skydive_string_free(reply);
        reply = skydive_ui_call(NULL, "{\"op\":\"text\",\"id\":\"composer.send\"}");
        ok = ok && reply && strcmp(reply, "{\"ok\":\"Send\"}") == 0;
        skydive_string_free(reply);
        reply = skydive_ui_call(NULL, "{\"op\":\"escape\",\"active\":true,\"at\":2.5,\"previous\":2}");
        ok = ok && reply && strstr(reply, "\"stop\":true") != NULL;
        skydive_string_free(reply);
        reply = skydive_ui_call(NULL, "{\"op\":\"view\"}");
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        skydive_ui_free(ui);
        if (!ok) return 36;
    }
    {
        char *reply = skydive_settings_call("{\"op\":\"shortcutFailure\",\"platform\":\"macos\",\"label\":\"X\",\"status\":-9878}");
        int ok = reply && strcmp(reply, "{\"ok\":\"X is already in use. Choose another shortcut.\"}") == 0;
        skydive_string_free(reply);
        reply = skydive_settings_call(NULL);
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        if (!ok) return 101;
    }
    {
        SkydiveDiagnostics *diagnostics = skydive_diagnostics_new();
        if (!diagnostics) return 37;
        char *reply = skydive_diagnostics_call(diagnostics, "{\"op\":\"record\",\"line\":\"{\\\"kind\\\":\\\"stop\\\",\\\"data\\\":{\\\"source\\\":\\\"PeerFailure\\\",\\\"success\\\":false}}\"}");
        int ok = reply && strcmp(reply, "{\"ok\":null}") == 0;
        skydive_string_free(reply);
        reply = skydive_diagnostics_call(diagnostics, "{\"op\":\"outcome\",\"message\":null}");
        ok = ok && reply && strstr(reply, "\"abnormal\":true") != NULL;
        skydive_string_free(reply);
        reply = skydive_diagnostics_call(diagnostics, "{\"op\":\"report\",\"createdMs\":1}");
        ok = ok && reply && strstr(reply, "\\\"schema\\\":1") != NULL;
        skydive_string_free(reply);
        reply = skydive_diagnostics_call(NULL, "{\"op\":\"endpoint\"}");
        ok = ok && reply && strstr(reply, "/v1/reports") != NULL;
        skydive_string_free(reply);
        reply = skydive_diagnostics_call(NULL, "{\"op\":\"outcome\"}");
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        skydive_diagnostics_free(diagnostics);
        if (!ok) return 38;
    }
    {
        SkydiveUsage *usage = skydive_usage_new();
        if (!usage) return 122;
        char *reply = skydive_usage_call(usage, "{\"op\":\"check\",\"now\":1}");
        int ok = reply && strstr(reply, "\"awaiting\":false") != NULL;
        skydive_string_free(reply);
        reply = skydive_usage_call(NULL, "{\"op\":\"check\",\"now\":1}");
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        skydive_usage_free(usage);
        if (!ok) return 123;
    }
    {
        SkydiveSubmitMotion submit = skydive_submit_motion(0, 0.225);
        if (submit.settled || submit.press_scale < 0.9599 || submit.press_scale > 0.9601 || submit.shows_ink) return 39;
        submit = skydive_submit_motion(2, 0.0);
        if (submit.ink_opacity != 1.0 || !submit.shows_ink || submit.shows_editor || submit.settled) return 40;
        SkydiveSubmitDroplet droplet = skydive_submit_droplet(NAN);
        if (droplet.top != 6.0 || droplet.radius != 14.0 || droplet.gap != 6.0 || !droplet.visible || droplet.attached || !droplet.settled) return 180;
        droplet = skydive_submit_droplet(0.42);
        SkydiveVisualPoint neck[SKYDIVE_SUBMIT_POINTS];
        size_t traced = skydive_submit_header_edge(&droplet, 0.0, neck, SKYDIVE_SUBMIT_POINTS);
        if (traced < 3 || neck[0].x != -40.0 || neck[traced - 1].x != 40.0 || skydive_submit_header_edge(&droplet, 0.0, neck, 2) != 2) return 181;
        if (skydive_submit_contour(&droplet, 0.0, neck, SKYDIVE_SUBMIT_POINTS) != 168 || neck[0].y <= 6.0) return 185;
        if (skydive_submit_duration(1) != 0.8 || skydive_submit_ink_duration(0) != 0.0 || skydive_submit_ink_duration(2) != 0.2725) return 186;
        SkydiveSubmitInkLayout layout = skydive_submit_ink_layout(240.0, 36.0, 14.0, 200.0, 16.0, 17.0, 1.5);
        if (layout.pixel_width != 360 || layout.pixel_height != 90 || layout.top != 9.5 || layout.left != 14.0 || layout.text_right != 200.0) return 187;
        layout = (SkydiveSubmitInkLayout){1.0, 4.0, 1.0, 2.0, 1.0, 0.0, 0.0, 1.0, 4, 2};
        uint8_t source[32], target[32], spare[32];
        for (int index = 0; index < 32; index++) source[index] = 200;
        if (!skydive_submit_ink(&layout, 0.0, source, target) || target[0] != 200 || target[31] != 200) return 182;
        if (!skydive_submit_ink_blur(4, 2, 0.0, target, spare) || target[0] != 200) return 183;
        layout.scale = 0.0;
        if (skydive_submit_ink(&layout, 0.0, source, target)) return 184;
        SkydiveComposerFoldSpring spring = skydive_composer_fold_spring(1.0);
        if (spring.response != 0.48 || spring.damping_fraction != 0.72011 || spring.blend_duration != 0.25) return 41;
        SkydiveComposerFold fold = {0.25, 1.0, 3.0};
        SkydiveComposerFoldSample sample = skydive_composer_fold(fold, 0.0);
        if (sample.settled || sample.progress != 0.25 || sample.velocity < 2.999 || sample.velocity > 3.001) return 42;
        sample = skydive_composer_fold(fold, 5.0);
        if (!sample.settled || sample.progress != 1.0 || sample.velocity != 0.0) return 43;
        if (skydive_composer_fold_width(0.5, 240.0, 36.0) != 138.0) return 44;
        SkydiveComposerHighlight highlight = skydive_composer_highlight_target(true, true, false, false);
        if (highlight.to != 0.12 || highlight.duration != 0.2) return 45;
        highlight.from = 0.36;
        if (skydive_composer_highlight_opacity(highlight, 0.2) != 0.12) return 46;
        if (skydive_composer_highlight_target(false, true, true, false).to != 0.0) return 47;
        SkydiveComposerOrbTurn turn = skydive_composer_orb_turn(0.25, true, 0.0);
        if (turn.settled || turn.angle != 0.25) return 90;
        turn = skydive_composer_orb_turn(0.25, false, 2.0);
        if (!turn.settled || turn.angle != 0.0) return 98;
        SkydiveComposerShimmer shimmer = skydive_composer_shimmer(0.0);
        if (shimmer.start != -0.8 || shimmer.end != 0.0 || shimmer.opacity != 0.42) return 99;
        SkydiveComposerCloseHint hint = skydive_composer_close_hint(1.2);
        if (hint.scale != 1.0 || !hint.settled || skydive_composer_close_hint(0.0).settled) return 99;
    }
    {
        int16_t samples[2] = {-20000, 100};
        skydive_microphone_amplify(samples, 2, 5.0);
        if (samples[0] != -32768 || samples[1] != 200 || skydive_microphone_volume(-1.0) != 0.0) return 188;
        if (!skydive_microphone_admits(1439040, 960) || skydive_microphone_admits(1440000, 960)) return 189;
    }
    {
        SkydiveComposerScreen screen = {{0.0, 0.0, 1440.0, 900.0}, {0.0, 0.0, 1440.0, 875.0}, 0.0, 12.0};
        SkydiveComposerPlacement place = skydive_composer_place(screen, 240.0, 0.0);
        if (place.width != 509.0 || place.height != 116.0 || place.y != 787.0 || place.offset_x != -254.5) return 120;
        if (place.left != 140.0 || place.center != 720.0 || place.right != 1300.0) return 121;
        if (place.drag_min != -108.0 || place.drag_max != 1548.0) return 122;
        SkydiveComposerDrag start = {0.0, 0.0, 10.0};
        SkydiveComposerDrag moved = skydive_composer_drag(start, 100.0, 10.05);
        if (moved.translation != 100.0 || moved.time != 10.05 || moved.velocity < 1264.0 || moved.velocity > 1265.0) return 123;
        if (skydive_composer_snap(1, place, place.center, moved) != 2) return 124;
        if (skydive_composer_snap(1, place, place.center, start) != 1) return 125;
        SkydiveComposerGlide glide = skydive_composer_glide(80.0, 0.0, 0.0, 2.0);
        if (glide.settled || glide.offset != 80.0 || !skydive_composer_glide(80.0, 0.0, 2.0, 2.0).settled) return 126;
    }
    {
        SkydiveGlassPoint corner[3] = {{0.0, 0.0}, {10.0, 0.0}, {0.0, 10.0}};
        SkydiveGlassRegion glass[2] = {
            {{40.0, 12.0, 240.0, 36.0}, 18.0, NULL, 0, 0.0, 0.0, true},
            {{100.0, 54.0, 20.0, 20.0}, 0.0, corner, 3, 10.0, 10.0, false},
        };
        SkydiveGlassHit header = skydive_glass_hit(glass, 2, 160.0, 30.0, false);
        if (header.region != 0 || !header.drags || header.close) return 247;
        SkydiveGlassHit row = skydive_glass_hit(glass, 2, 104.0, 58.0, false);
        if (row.region != 1 || row.drags || skydive_glass_hit(glass, 2, 118.0, 72.0, false).region != -1) return 248;
        SkydiveGlassHit close = skydive_glass_hit(glass, 2, 41.0, 13.0, true);
        if (close.region != -1 || !close.close || skydive_glass_hit(NULL, 0, 41.0, 13.0, true).close) return 235;
        if (skydive_glass_hovers(glass, 160.0, 60.0, false) || !skydive_glass_hovers(glass, 160.0, 60.0, true)) return 236;
        if (skydive_glass_hovers(NULL, 160.0, 30.0, true)) return 237;
        SkydivePanelPress near = skydive_panel_press(2.0, 2.0, false), far = skydive_panel_press(-3.0, 0.0, false);
        if (!near.pressed || near.drags || far.pressed || !far.drags) return 238;
        SkydivePanelPress pulled = skydive_panel_press(0.0, 9.0, false), orb = skydive_panel_press(0.0, 9.0, true);
        if (pulled.pressed || pulled.drags || !orb.pressed || orb.drags) return 239;
    }
    {
        SkydiveInputLimits limits = skydive_input_limits(509.0, 875.0);
        if (limits.collapsed_width != 240.0 || limits.expanded_width != 429.0 || limits.text_height != 160.0) return 245;
        if (limits.collapsed_text < 118.3 || limits.collapsed_text > 118.5) return 246;
        SkydiveInputLayout line = skydive_input_layout(240.0, 24.0, 20.0, 0.0);
        if (line.height != 36.0 || line.text_x != 14.0 || line.text_y != 8.0 || line.text_width != 184.0) return 240;
        if (line.text_height != 20.0 || line.buttons_right != 234.0 || line.buttons_center != 18.0) return 241;
        SkydiveInputLayout open = skydive_input_layout(429.0, 24.0, 60.0, 1.0);
        if (open.height != 102.0 || open.text_width != 397.0 || open.text_height != 64.0 || open.buttons_center != 84.0) return 242;
        SkydiveInputGrowth growth = {0.0, 1.0, 0.0};
        SkydiveInputGrowthSample sample = skydive_input_grow(growth, false, 0.0);
        if (sample.value != 0.0 || sample.settled || !skydive_input_grow(growth, false, 2.0).settled) return 243;
        if (skydive_input_spring_response(false) != 0.22 || skydive_input_spring_response(true) != 0.275) return 244;
    }
    {
        SkydiveSpeechMeter *meter = skydive_speech_meter_new();
        int16_t quiet[960] = {0};
        if (!meter || skydive_speech_meter_level(meter, 1.0) != 0.0) return 127;
        if (skydive_speech_meter_feed(meter, quiet, 960, 0.0, 0.02) || skydive_speech_meter_level(meter, 0.02) != 0.0) return 128;
        if (skydive_speech_meter_feed(NULL, quiet, 960, 0.0, 0.0) || skydive_speech_meter_feed(meter, NULL, 960, 0.0, 0.0)) return 129;
        skydive_speech_meter_free(meter);
        skydive_speech_meter_free(NULL);
    }
    {
        char *reply = skydive_recording_call("{\"version\":1,\"op\":\"plan\",\"saveVideo\":false}");
        int ok = reply && strcmp(reply, "{\"plan\":null}") == 0;
        skydive_string_free(reply);
        reply = skydive_recording_call(NULL);
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        if (!ok) return 170;
    }
    {
        SkydiveSky sky;
        skydive_visual_sky(0.0, &sky);
        if (sizeof sky != 60 * sizeof(double) || sky.stops[5].location != 1.0 || sky.glows[3].width != 588.0) return 100;
        if (skydive_visual_glow(0.0) != 1.0 || skydive_visual_glow(1.0) != 0.0) return 101;
        SkydiveVisualTimings timings = skydive_visual_timings();
        if (timings.sky_response != 2.5 || timings.button_out != 0.12) return 102;
        SkydiveVisualContent content = skydive_visual_content(0, false, 395.0, false);
        if (content.offset != 395.0 || content.opacity != 1.0) return 103;
        if (skydive_visual_settle(0.48, 0.0) != 0.0 || skydive_visual_checkmark(0).y <= 0.0) return 104;
        SkydiveVisualCapsule capsule = skydive_visual_capsule(true, false, true);
        if (capsule.opacity != 0.8 || capsule.filled || !skydive_visual_capsule(true, true, false).filled) return 105;
        SkydiveVisualSpring spring = skydive_visual_content_spring(0, false, false);
        if (spring.response != 0.66 || spring.delay != 0.3 || skydive_visual_content_spring(2, false, false).delay != 0.0) return 117;
        SkydiveVisualKey key;
        if (skydive_visual_key_count() != 50 || skydive_visual_key(50, &key) || !skydive_visual_key(7, &key)) return 106;
        if (key.code != 32 || key.width != 29.0) return 107;
        if (skydive_visual_modifier_down(59, 1) != 1 || skydive_visual_modifier_down(49, 1) != -1) return 108;
        if (skydive_visual_key_look(true, false).fill != 0.16 || !skydive_visual_hint_shown(2.0, false)) return 109;
        SkydiveVisualStopping stopping = skydive_visual_stopping(1.6, false);
        if (sizeof stopping != 11 * sizeof(double) || stopping.pointer_x != -64.0 || !stopping.stop_pressed || stopping.esc_pressed) return 118;
        if (!skydive_visual_stopping(0.0, true).esc_hinted || skydive_visual_stopping(3.25, false).esc_pressed != true) return 119;
        SkydiveBlossomWall wall;
        skydive_blossom_reset(&wall);
        skydive_blossom_touch(&wall, true, 23.0, 0.0, false);
        if (!wall.moving || !wall.touching || wall.target[0] != 0.17) return 110;
        skydive_blossom_advance(&wall, 0.0, true);
        if (wall.moving || wall.position[0] != 0.17) return 111;
        SkydiveVisualPoint points[168];
        if (skydive_blossom_contour(&wall, 54.0, 54.0, 0.0, points, 168) != 168 || points[0].x <= 27.0) return 112;
        double rotation = 9.0;
        if (skydive_visual_arrow_aim(0.0, 0.0, &rotation) || rotation != 9.0) return 113;
        if (!skydive_visual_arrow_aim(0.0, 2.0, &rotation) || rotation != 0.0 || skydive_visual_arrow_turned(0.0) != 0.0) return 114;
        if (skydive_visual_key_of_scan(0x1d, true) != 61 || skydive_visual_key_of_scan(0x5b, false) != -1) return 115;
        if (skydive_visual_key_moved(0.3, 0.0) != 0.0) return 116;
    }
    {
        double center[2] = {104.437333333333334, 54.766666666666667};
        SkydiveCursor *cursor = skydive_cursor_leave_dock(center[0], center[1], 1.0);
        if (!cursor || skydive_cursor_leave_dock(0.0 / 0.0, 0.0, 1.0)) return 190;
        SkydiveCursorFrame frame;
        SkydiveCursorNest nest;
        int ok = skydive_cursor_event(cursor, 0, 400.0, 300.0, 1.0, false);
        ok = ok && skydive_cursor_docked_frame(cursor, 1.0, true, center, &frame, NULL, 0, NULL, 0, &nest);
        ok = ok && nest.touching && !nest.entering && nest.shown < 1.0;
        ok = ok && skydive_cursor_docked_frame(cursor, 2.0, true, NULL, &frame, NULL, 0, NULL, 0, &nest);
        ok = ok && frame.x == 400.0 && !nest.touching && nest.shown == 1.0 && nest.shadow == 0.34;
        ok = ok && skydive_cursor_enter_dock(cursor, center[0], center[1], 2.0);
        ok = ok && skydive_cursor_docked_frame(cursor, 5.0, true, center, &frame, NULL, 0, NULL, 0, &nest);
        ok = ok && nest.arrived && nest.entering && nest.shown == 0.0 && frame.scale == 1.04;
        ok = ok && !skydive_cursor_docked_frame(cursor, 5.0, true, center, &frame, NULL, 0, NULL, 0, NULL);
        skydive_cursor_destroy(cursor);
        if (!ok || skydive_cursor_rest_seconds(3) != 5.0 || skydive_cursor_rest_seconds(0) != 60.0 || skydive_cursor_rest_seconds(2) != 0.0) return 191;
        SkydiveCursorVeil veil = skydive_cursor_veil(0.0, false), solid = skydive_cursor_veil(0.0, true);
        if (veil.start != 0.582 || veil.middle != 0.661 || veil.end != 0.623 || veil.ghost != 0.24 || solid.start != 1.0) return 233;
        if (!skydive_cursor_yields(3, 0, 0, 70, 0, 60, 0) || skydive_cursor_yields(3, 0, 0, 50, 0, 60, 0) || skydive_cursor_yields(1, 0, 0, 70, 0, 60, 0)) return 192;
    }
    {
        SkydiveSwipe *swipe = skydive_swipe_create();
        SkydiveSwipeRoom room = {{-120, 0, 240, 116, -100, 1540, 150, 720, 1290}, 1, 0, 0, -400, -400};
        SkydiveScroll event = {0, 0, 1.0, 1, 0, true};
        SkydiveSwipeStep step = skydive_swipe_composer(swipe, &event, 1, &room);
        int ok = step.axis == 2 && step.end == 0 && !skydive_swipe_from_dock(swipe);
        event = (SkydiveScroll){0, 40, 1.01, 4, 0, true};
        step = skydive_swipe_composer(swipe, &event, 1, &room);
        ok = ok && step.handled && step.began && step.follows && step.axis == 1 && step.y == -40.0;
        step = skydive_swipe_abandon(swipe);
        ok = ok && step.end == 1 && skydive_swipe_abandon(swipe).end == 0;
        event = (SkydiveScroll){0, 0, 2.0, 1, 0, true};
        SkydiveDockSwipeStep pulled = skydive_swipe_dock(swipe, &event, (SkydiveDockRoom){true, true, false, false, true});
        ok = ok && pulled.kind == 0;
        event = (SkydiveScroll){0, -30, 2.01, 4, 0, true};
        pulled = skydive_swipe_dock(swipe, &event, (SkydiveDockRoom){true, true, false, false, true});
        ok = ok && pulled.kind == 4 && pulled.y == 30.0 && !pulled.released;
        ok = ok && skydive_swipe_docks(-400, 400, 0) && !skydive_swipe_docks(-9, 400, -9000);
        ok = ok && skydive_swipe_lateral(&room, 10.0) == 10.0 && skydive_swipe_lateral(NULL, 10.0) == 0.0;
        ok = ok && skydive_swipe_composer(NULL, &event, 1, &room).axis == 0 && skydive_swipe_composer(swipe, NULL, 1, &room).axis == 0;
        ok = ok && sizeof(SkydiveScroll) == 40 && sizeof(SkydiveSwipeRoom) == 112 && sizeof(SkydiveSwipeStep) == 48;
        skydive_swipe_destroy(swipe);
        skydive_swipe_destroy(NULL);
        if (!ok) return 234;
    }
    {
        SkydiveRect screen = {0, 0, 1440, 900}, tile = {700, 830, 60, 60}, list = {200, 826, 1000, 68};
        SkydiveFlightAnchor found, hidden;
        int ok = skydive_dock_tile_found(&screen, 1, &tile, &list, true, &found);
        ok = ok && found.kind == 0 && found.edge == 0 && found.y == 10.0 && found.artwork == 7.0;
        ok = ok && skydive_dock_tile_followed(&screen, 1, &found, NULL, &hidden);
        ok = ok && hidden.kind == 1 && hidden.x == 730.0 && hidden.y == 0.0;
        ok = ok && !skydive_dock_tile_followed(&screen, 1, &hidden, NULL, &found);
        ok = ok && !skydive_dock_tile_found(&screen, 1, NULL, NULL, true, &found) && !skydive_dock_tile_found(NULL, 0, &tile, NULL, true, &found);
        if (!ok) return 194;
    }
    {
        SkydiveSceneDock dock;
        skydive_scene_dock(1.0, 62.0, 128.0, false, NULL, &dock);
        if (dock.bounds.x != 42.0 || dock.tiles[SKYDIVE_SCENE_DOCK_APP].x != 388.0 || dock.hovered != -1 || dock.magnified) return 220;
        SkydiveVisualPoint pointer = {300.0, 150.0};
        skydive_scene_dock(1.0, 64.0, 128.0, true, &pointer, &dock);
        if (dock.hovered != 3 || !dock.magnified || skydive_scene_dock_magnify_seconds(&dock) <= 0.1) return 221;
        if (skydive_scene_dock_bounce(0.35, 62.0, true) != -4.0 || skydive_scene_dock_label_offset(&dock, 3) != -35.0) return 222;
        SkydiveVisualPoint tail[7];
        if (skydive_scene_dock_label_tail((SkydiveSceneRect){0.0, 0.0, 80.0, 32.0}, tail) != 13.0 || tail[3].y != 32.0) return 223;
        SkydiveSceneFlight flight = skydive_scene_flight(0.0, true);
        SkydiveSceneStage stage = skydive_scene_stage(&flight, 62.0);
        if (flight.seconds != 6.2 || stage.icon_x != 119.0 || !stage.message || !stage.settled) return 224;
        SkydiveSceneCanopy canopy;
        skydive_scene_canopy(0.0, 0.0, 0.0, 0.0, &canopy);
        if (canopy.visible || canopy.harness.x != 160.0) return 225;
        SkydiveScenePleat pleat;
        double longest = skydive_scene_receipt_longest(3), folded = skydive_scene_receipt_folded(200.0, longest, longest);
        if (longest != 426.0 || folded <= 200.0 || skydive_scene_receipt_seconds(0.0) != 0.1) return 226;
        SkydiveSceneReceipt receipt = skydive_scene_receipt_layout(900.0, 120.0, 357.0);
        if (receipt.height != 832.0 || receipt.top != -76.0 || receipt.remaining != 423.0) return 230;
        if (!skydive_scene_receipt_pleat(0, 500.0, folded, 200.0, &pleat) || pleat.to != 500.0 - folded) return 227;
        if (skydive_scene_receipt_pleat(99, 500.0, folded, 200.0, &pleat)) return 228;
        if (skydive_scene_entrance(0.0, 0.9, false).offset != 30.0 || skydive_scene_buttons(0.0, false, false) != 1.0) return 229;
        if (skydive_scene_movie_seconds() != 0.4 || skydive_scene_words_fade() != 0.84 || skydive_scene_area_height(1) != 0.0 || skydive_scene_area_height(2) != 165.0 || skydive_scene_words_shown(1.0) != 0.0) return 231;
        if (skydive_scene_message().response != 0.48 || skydive_scene_message().rise != 12.0) return 232;
    }
    {
        SkydiveGlassHalo halo = skydive_glass_halo(0.0);
        if (halo.width != 27.0 || halo.opacity != 0.0 || halo.settled || !skydive_glass_halo(skydive_glass_halo_duration()).settled) return 130;
        SkydiveGlassHeader header = skydive_glass_header(1.0, 240.0, 36.0, 54.0, true);
        if (header.width != 54.0 || header.height != 54.0 || header.petals != 1.0 || header.content_blur != 0.0) return 131;
        SkydiveBlossomWall wall;
        skydive_blossom_reset(&wall);
        SkydiveVisualPoint points[168];
        if (skydive_glass_contour(&wall, 54.0, 54.0, 27.0, 0.5, 0.0, points, 168) != 168 || points[0].x <= 27.0) return 132;
        SkydiveGlassSize small = {88.0, 27.0, 13.5}, large = {240.0, 60.0, 20.0};
        SkydiveGlassFrame from = skydive_glass_departing(skydive_glass_resting(small));
        SkydiveGlassFrame end = skydive_glass_replacement(from, large, 1.0);
        if (end.width != 240.0 || end.radius != 20.0 || end.outgoing.opacity != 0.0 || end.incoming.scale != 1.0) return 133;
        SkydiveGlassReplacementTiming timing = skydive_glass_replacement_timing(from, large);
        if (timing.bounce != 0.2 || skydive_glass_replacement_progress(timing, timing.duration) != 1.0) return 134;
        if (skydive_glass_materialized(0.0, 0.5) != 1.2) return 135;
        if (skydive_glass_landed(0) != 0 || skydive_glass_landed(0.325) != 1.0) return 144;
        if (skydive_glass_landing(0.5, 128.0).petals != 0.125 || skydive_glass_landing(0.0, 128.0).width != 28.0) return 141;
        if (skydive_glass_width_spring().damping != 38.0 || skydive_glass_widened(1.0) != 1.0) return 142;
        SkydiveGlassShadow shadow = skydive_glass_shadow(0.0);
        if (shadow.opacity != 0.12 || shadow.blur != 10.0 || shadow.drop != 3.0) return 136;
        if (skydive_glass_shadow_reach(shadow) != 33.0) return 137;
        if (skydive_glass_shadow_strength(shadow, 240.0, 36.0, 120.0, 21.0) < 0.11) return 138;
        SkydiveGlassBlossomLife life;
        SkydiveGlassBlossomLook look;
        SkydiveGlassBlossomInput input = {1.0, 0.5, 1.0, true, false};
        skydive_glass_blossom_reset(&life);
        skydive_glass_blossom_tick(&life, input, skydive_glass_blossom_timing(), &look);
        if (!life.speaking || look.frame != 1.0 / 60.0 || look.material.face[0] != 1.0f || look.scale != 1.0f) return 139;
        if (look.glows[3].radius != 0.24 || look.level != 0.5 || life.last != 1.0) return 140;
    }
    {
        SkydivePermissionSpring spring = {0};
        if (skydive_permission_flight_advance(&spring, 0.1) || spring.progress <= 0.0 || spring.progress >= 1.0) return 190;
        if (!skydive_permission_flight_advance(NULL, 0.1)) return 191;
        SkydivePermissionCapture row = {{0.0, 0.0, 100.0, 50.0}, 24.0, true};
        SkydivePermissionCapture panel = {{300.0, 0.0, 200.0, 90.0}, 14.0, true};
        SkydivePermissionFrame frame;
        if (!skydive_permission_flight_frame(1.0, &row, &panel, &frame)) return 192;
        if (frame.rect.width != 200.0 || frame.corner_radius != 14.0 || frame.stroke_radius != 13.75) return 193;
        if (skydive_permission_flight_frame(1.0, NULL, &panel, &frame)) return 194;
        if (skydive_permission_flight_arc(0.0, row.frame, panel.frame).height != 50.0) return 195;
        if (skydive_permission_flight_on_screen(row.frame, row.frame).width != 160.0) return 196;
        SkydivePermissionPlacement place = skydive_permission_panel_place(panel.frame, NULL, 900.0, 100.0, 50.0);
        if (place.panel.x != 390.0 || place.panel.y != 820.0 || place.arrow.x != 421.0) return 197;
        SkydivePermissionPulse pulse = skydive_permission_arrow_pulse(0.5, false, 0.0);
        if (!pulse.stretched || pulse.wait != 0.25) return 198;
        if (skydive_permission_stops_waiting(59.0, false, 9.0) || !skydive_permission_stops_waiting(5.0, true, 5.0)) return 201;
        SkydivePermissionMove move = skydive_permission_flight_next(SKYDIVE_PERMISSION_PENDING, SKYDIVE_PERMISSION_SETTINGS_SHOWN, true);
        if (move.phase != SKYDIVE_PERMISSION_ARRIVING || move.action != SKYDIVE_PERMISSION_FLY_OUT) return 199;
        move = skydive_permission_flight_next(SKYDIVE_PERMISSION_RETURNING, SKYDIVE_PERMISSION_LANDED, true);
        if (move.phase != SKYDIVE_PERMISSION_ENDED || move.action != SKYDIVE_PERMISSION_FINISH) return 200;
    }
    return 0;
}
