// Synthetic SD session for scripts/sd-probe.mjs, played by the replay gateway
// (node replay/gateway.mjs --script replay/sd-probe-scenario.mjs). It needs no account and no desktop:
// the client runs its synthetic test card (macOS `--realtime-probe --test-pattern`, Windows
// `--realtime --pattern`), a 640x480 frame with a green target and, after the first click, a blue one.
//
// The scenario acknowledges the task, sends one batch that moves to the green target and clicks it,
// then, once the client has sent results for it, a second batch for the blue target. The client ends
// the session itself after the second click. Coordinates are frame pixels of the 640x480 test card.

let ids = 0;
const batch = (seq, [x, y]) => ({
  type: "computer.commands", batch_seq: seq,
  updates: [
    { type: "computer.move", x: { absolute: x }, y: { absolute: y } },
    { type: "computer.click", button: "left" },
  ].map((command) => ({ command, command_id: `cmd_sd_probe_${seq}_${++ids}`, input_video_capture_ntp_ms: 0, op: "ready" })),
});

/** Centres of the test card's targets: green before the first click, blue after it. */
export const targets = { green: [480, 337], blue: [207, 175] };

export const steps = [
  { delay: 0.2, build: () => ({ type: "input.accepted", client_event_id: "", delivery: "inference_transport" }) },
  { delay: 0.3, build: () => batch(1, targets.green) },
  { delay: 0.5, build: () => batch(2, targets.blue) },
  { delay: 3, close: true },
];
