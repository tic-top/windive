/* Calls the Rust exports through the shipped header. Returns 0 when the
 * header's declarations and struct layout agree with the Rust side. */
#include <stddef.h>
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
    reply = skydive_history_call(NULL, "{\"op\":\"ledgerQuery\",\"account\":\"a\",\"target\":\"t\",\"query\":{\"type\":\"list\"}}", 0.0);
    ok = ok && reply && strstr(reply, "\"revision\":0") && strstr(reply, "\"status\":\"ok\"");
    skydive_string_free(reply);
    skydive_history_free(history);
    if (!ok) return 13;
    SkydiveReservation *reservation = skydive_reservation_new();
    if (!reservation) return 106;
    reply = skydive_reservation_call(reservation,
        "{\"version\":1,\"generation\":0,\"now\":0,\"event\":{\"type\":\"tick\"}}");
    ok = reply && strcmp(reply, "{\"action\":null,\"generation\":0,\"phase\":\"empty\",\"version\":1}") == 0;
    skydive_string_free(reply);
    skydive_reservation_free(reservation);
    if (!ok) return 107;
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
    if (skydive_control_handback(true, true, true, 1, 1) || skydive_control_handback(true, true, true, 2, 0) != 4 ||
        skydive_control_panel(1, true, true, true, false, false, true) != 4 ||
        skydive_control_panel(2, true, true, true, false, false, true) != 1 ||
        skydive_control_panel(3, true, false, false, false, false, true) != 3 ||
        skydive_control_panel(3, true, false, false, false, true, true) != 0) return 95;
    skydive_application_free(app);
    if (!ok) return 81;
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
        if (!skydive_frame_to_screen(0, 0, 100, 50, bounds, point) || point[0] != 101 || point[1] != 51) return 30;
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
            "{\"op\":\"perform\",\"now\":0,\"frame\":{\"width\":640,\"height\":480,\"bounds\":[0,0,1280,720]},"
            "\"command\":{\"type\":\"computer.ink\",\"fields\":{\"tool\":\"pen\",\"points\":[\"1,2\",\"481,2\"]}}}");
        ok = reply && strstr(reply, "\"handled\":true") != NULL && strstr(reply, "\"end\":1.0") != NULL;
        skydive_string_free(reply);
        reply = skydive_annotations_call(NULL, "{\"op\":\"color\",\"value\":\"black\"}");
        ok = ok && reply && strcmp(reply, "{\"ok\":[0.0,0.0,0.0,1.0]}") == 0;
        skydive_string_free(reply);
        reply = skydive_annotations_call(NULL, "{\"op\":\"items\"}");
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        skydive_annotations_free(annotations);
        if (!ok) return 34;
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
        reply = skydive_ui_call(NULL, "{\"op\":\"escape\",\"at\":2.5,\"previous\":2}");
        ok = ok && reply && strstr(reply, "\"stop\":true") != NULL;
        skydive_string_free(reply);
        reply = skydive_ui_call(NULL, "{\"op\":\"view\"}");
        ok = ok && reply && strstr(reply, "badRequest") != NULL;
        skydive_string_free(reply);
        skydive_ui_free(ui);
        if (!ok) return 36;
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
        double duration = skydive_composer_submit_duration();
        SkydiveComposerSubmit submit = skydive_composer_submit(0.225);
        if (submit.settled || submit.press_scale < 0.9599 || submit.press_scale > 0.9601) return 39;
        submit = skydive_composer_submit(duration);
        if (!submit.settled || submit.press_scale != 1.0 || submit.pill_scale != 1.0 || submit.pill_shift != 0.0) return 40;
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
        if (skydive_composer_fold_drop(1.0, 36.0, 54.0) != 9.0) return 48;
        SkydiveComposerOrbTurn turn = skydive_composer_orb_turn(0.25, true, 0.0);
        if (turn.settled || turn.angle != 0.25) return 90;
        turn = skydive_composer_orb_turn(0.25, false, 2.0);
        if (!turn.settled || turn.angle != 0.0) return 98;
        SkydiveComposerShimmer shimmer = skydive_composer_shimmer(0.0);
        if (shimmer.start != -0.8 || shimmer.end != 0.0 || shimmer.opacity != 0.42) return 99;
    }
    return 0;
}
