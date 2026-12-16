#!/usr/bin/env node
// Replay gateway: speaks /realtime/sd to an OpenSkydive client (macOS or Windows) and plays back the
// server side of a recorded trace, so different clients run the exact same command sequence.
//
//   node tests/replay/gateway.mjs --trace tests/replay/fixtures/official-pattern-1 --out traces/replay-mac-1 [--port 8790]
//
// Point a client at it with SKYDIVE_SIGNAL=http://127.0.0.1:8790/realtime/sd. Clients only accept plain
// http on a loopback address, so run the gateway on the same machine as the client.
//
// Each recorded inbound event is tied to the outbound event that preceded it in the recording (its
// cause: the task text, or the previous command results) and is sent the same delay after the client
// sends the matching event. Commands are rewritten to reference one of this client's frames, picked so
// the frame is as old as the one the official model used. The gateway writes the client's side of the
// session to --out in the same events.jsonl / video.h264 format as SKYDIVE_TRACE.
//
// --script <module> plays a scripted scenario instead of a recording (tests/replay/hand-check.mjs). Its steps
// run one after another: each waits for the task text, for results of every command sent so far and
// then its own delay. A step builds its event from the size of this client's latest frame (read from
// the H.264 SPS) and the page layout the scenario's page reports; the gateway serves that page on /.
//   node tests/replay/gateway.mjs --script tests/replay/hand-check.mjs --dry-run [--frame 1280x800]

import fs from "node:fs";
import assert from "node:assert/strict";
import http from "node:http";
import path from "node:path";
import { randomUUID } from "node:crypto";
import { pathToFileURL } from "node:url";
import { RTCPeerConnection, useH264, useOPUS, dePacketizeRtpPackets } from "werift";

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, value, index, all) => {
  if (value.startsWith("--")) pairs.push([value.slice(2), all[index + 1]?.startsWith("--") ? true : all[index + 1] ?? true]);
  return pairs;
}, []));
if (!(args.trace || args.script) || !(args.out || args["dry-run"])) {
  console.error("usage: node tests/replay/gateway.mjs --trace <recorded dir> | --script <module> --out <new dir> [--port 8790] [--once]\n" +
    "       node tests/replay/gateway.mjs --script <module> --dry-run [--frame 1280x800]");
  process.exit(2);
}
const port = Number(args.port ?? 8790);
const scenario = args.script ? await import(pathToFileURL(path.resolve(args.script))) : null;
if (scenario && args["dry-run"]) {
  // The events the scenario would send to a client whose frames are --frame, with a full-screen page.
  const [width, height] = String(args.frame === true ? "" : args.frame ?? "1280x800").split("x").map(Number);
  if (!(width > 0 && height > 0)) { console.error("--frame must be WIDTHxHEIGHT"); process.exit(2); }
  for (const step of scenario.steps) {
    const event = step.close ? { type: "session.closed", reason: "server_closed" } : step.build({ size: { width, height }, layout: null });
    console.log(JSON.stringify({ delay: step.delay ?? 0, phase: step.phase, event }));
  }
  process.exit(0);
}
const recorded = scenario ? [] :
  fs.readFileSync(path.join(args.trace, "events.jsonl"), "utf8").trim().split("\n").map((line) => JSON.parse(line));

// ---- build the replay script from the recording ----
const recordedStart = recorded.find((r) => r.kind === "meta" && r.ntp_ms_at_start)?.ntp_ms_at_start;
const frameT = (ntp) => (recordedStart ? (ntp - recordedStart) / 1000 : null);
const causeTypes = new Set(["input.text.append", "computer.command.results", "input.audio.commit", "computer.input.nack"]);
const outbound = recorded.filter((r) => r.kind === "out" && causeTypes.has(r.event?.type));
const script = [];
for (const record of recorded) {
  if (record.kind !== "in") continue;
  const type = record.event?.type;
  if (["session.created", "session.closed", "error"].includes(type)) continue;
  const cause = outbound.filter((o) => o.t <= record.t).at(-1);
  if (!cause) continue;
  const ordinal = outbound.filter((o) => o.event.type === cause.event.type && o.t <= cause.t).length;
  const ages = (record.event.updates ?? []).map((u) => u.input_video_capture_ntp_ms).filter(Boolean)
    .map((ntp) => record.t - frameT(ntp)).filter((v) => Number.isFinite(v));
  script.push({ event: record.event, causeType: cause.event.type, ordinal, delay: record.t - cause.t,
                frameAge: ages.length ? Math.min(...ages) : null, causeEventID: cause.event.event_id });
}
if (scenario) console.log(`scripted scenario: ${scenario.steps.length} steps from ${args.script}`);
else console.log(`replay script: ${script.length} events from ${args.trace}`);
for (const step of script) {
  console.log(`  after ${step.causeType} #${step.ordinal} +${(step.delay * 1000).toFixed(0)}ms → ${step.event.type}` +
    (step.frameAge != null ? ` (official frame age ${(step.frameAge * 1000).toFixed(0)}ms)` : ""));
}

// ---- trace writer (client's perspective: "out" = client → gateway) ----
fs.mkdirSync(args.out, { recursive: true });
const eventsFile = fs.openSync(path.join(args.out, "events.jsonl"), "w");
const videoFile = fs.openSync(path.join(args.out, "video.h264"), "w");
let videoOffset = 0;
const start = process.hrtime.bigint();
const now = () => Number(process.hrtime.bigint() - start) / 1e9;
const wallNTP = () => Date.now() + 2_208_988_800_000;
const write = (record) => fs.writeSync(eventsFile, JSON.stringify({ t: now(), ...record }) + "\n");
write({ kind: "meta", client: "replay-gateway", trace_version: 1, replayed_from: path.resolve(args.trace ?? args.script),
        ntp_ms_at_start: wallNTP(), wall_ms_at_start: Date.now(), note: "frame t is arrival at the gateway" });

// ---- H.264 helpers ----
function nalUnits(annexB) {
  const units = [];
  let i = 0, startAt = -1;
  while (i + 3 <= annexB.length) {
    const three = annexB[i] === 0 && annexB[i + 1] === 0 && annexB[i + 2] === 1;
    const four = i + 4 <= annexB.length && annexB[i] === 0 && annexB[i + 1] === 0 && annexB[i + 2] === 0 && annexB[i + 3] === 1;
    if (three || four) {
      if (startAt >= 0) units.push(annexB.subarray(startAt, i));
      i += four ? 4 : 3;
      startAt = i;
    } else i++;
  }
  if (startAt >= 0) units.push(annexB.subarray(startAt));
  return units;
}
function unescape(nal) {
  const out = [];
  for (let i = 0; i < nal.length; i++) {
    if (i >= 2 && nal[i] === 3 && nal[i - 1] === 0 && nal[i - 2] === 0) continue;
    out.push(nal[i]);
  }
  return Buffer.from(out);
}
// STIME v3: user_data_unregistered SEI whose UUID ends in "STIME" 3, then capture NTP 32.32 big-endian.
function stimeCapture(annexB) {
  for (const nal of nalUnits(annexB)) {
    if ((nal[0] & 31) !== 6) continue;
    const body = unescape(nal.subarray(1));
    let p = 0;
    while (p < body.length && body[p] !== 0x80) {
      let type = 0, size = 0;
      while (body[p] === 255) type += body[p++];
      type += body[p++];
      while (body[p] === 255) size += body[p++];
      size += body[p++];
      const payload = body.subarray(p, p + size);
      p += size;
      // The 16-byte UUID ends in "STIME" 3; the 24 bytes after it start with the capture time.
      if (type === 5 && payload.length === size && size >= 24 && payload.subarray(10, 16).equals(Buffer.from("STIME\x03", "latin1"))) {
        const fixed = payload.readBigUInt64BE(16);
        const seconds = fixed >> 32n, fraction = fixed & 0xffffffffn;
        return Number(seconds * 1000n + ((fraction * 1000n) >> 32n));
      }
    }
  }
  return null;
}
if (args["verify-stime"]) {
  const video = fs.readFileSync(path.join(args.trace, "video.h264"));
  const frames = recorded.filter(row => row.kind === "frame");
  assert.ok(frames.length > 0, "missing STIME fixture frames");
  for (const { offset, bytes, capture_ntp_ms } of frames) {
    assert.ok(Number.isSafeInteger(capture_ntp_ms));
    assert.equal(stimeCapture(video.subarray(offset, offset + bytes)), capture_ntp_ms, `STIME at offset ${offset}`);
  }
}
const isKey = (annexB) => nalUnits(annexB).some((nal) => (nal[0] & 31) === 5);
// Picture size from the SPS (ITU-T H.264 7.3.2.1.1), after cropping: the frame the client's commands refer to.
function spsSize(annexB) {
  const nal = nalUnits(annexB).find((unit) => (unit[0] & 31) === 7);
  if (!nal) return null;
  const body = unescape(nal.subarray(1));
  let bit = 0;
  const u = (n) => { let v = 0; for (let i = 0; i < n; i++, bit++) v = v * 2 + ((body[bit >> 3] >> (7 - (bit & 7))) & 1); return v; };
  const ue = () => { let zeros = 0; while (u(1) === 0 && zeros < 32) zeros++; return 2 ** zeros - 1 + u(zeros); };
  const se = () => { const k = ue(); return k % 2 ? (k + 1) / 2 : -k / 2; };
  const profile = u(8);
  u(16);
  ue();
  let chroma = 1;
  if ([100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135].includes(profile)) {
    chroma = ue();
    if (chroma === 3) u(1);
    ue(); ue(); u(1);
    if (u(1)) {
      for (let i = 0; i < (chroma === 3 ? 12 : 8); i++) {
        if (!u(1)) continue;
        for (let j = 0, last = 8, next = 8; j < (i < 6 ? 16 : 64); j++) {
          if (next) next = (last + se() + 256) % 256;
          last = next || last;
        }
      }
    }
  }
  ue();
  const order = ue();
  if (order === 0) ue();
  else if (order === 1) { u(1); se(); se(); for (let i = ue(); i > 0; i--) se(); }
  ue(); u(1);
  const widthMbs = ue() + 1, heightUnits = ue() + 1, frameMbsOnly = u(1);
  if (!frameMbsOnly) u(1);
  u(1);
  const crop = u(1) ? [ue(), ue(), ue(), ue()] : [0, 0, 0, 0];
  const cropX = chroma === 1 || chroma === 2 ? 2 : 1, cropY = (chroma === 1 ? 2 : 1) * (2 - frameMbsOnly);
  return { width: widthMbs * 16 - (crop[0] + crop[1]) * cropX,
           height: (2 - frameMbsOnly) * heightUnits * 16 - (crop[2] + crop[3]) * cropY };
}

// ---- one session at a time ----
let session = null;
// Scripted mode: what the scenario's page reads (GET /status) and reports (POST /layout, /log).
// `commands`: every command sent, with the wall-clock ms (Date.now(), the page's clock on the same
// machine) it was sent and its result arrived and the scenario's name for its target; `nackMs`: when each
// input NACK arrived. Kept in <out>/status.json at the end.
const scripted = { layout: null, phase: null, batches: {}, nacks: 0, nackMs: [], commands: [], verdict: null, batchOf: new Map() };

function startSession(offer) {
  const id = `replay_${randomUUID().replaceAll("-", "").slice(0, 24)}`;
  const pc = new RTCPeerConnection({ iceServers: [], codecs: {
    // Same profile the official service negotiates, so the client's encoder runs as it does there.
    video: [useH264({ parameters: "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e034" })],
    audio: [useOPUS()],
  } });
  const channel = pc.createDataChannel("", { negotiated: true, id: 0 });
  const state = { id, pc, channel, frames: [], sent: new Map(), counts: new Map(), pending: [], done: false };
  write({ kind: "meta", offer_session: offer.session ?? {}, endpoint_host: "replay-gateway" });
  write({ kind: "meta", answer_session_id: id });

  const send = (event) => {
    const wire = { event_id: `event_${randomUUID().replaceAll("-", "")}`, ...event };
    const data = JSON.stringify(wire);
    write({ kind: "in", event: wire, bytes: Buffer.byteLength(data) });
    channel.send(data);
  };

  channel.stateChanged.subscribe((s) => {
    if (s === "open") send({ type: "session.created", session: { id } });
  });
  channel.onMessage.subscribe((data) => {
    const text = data.toString();
    let event;
    try { event = JSON.parse(text); } catch { write({ kind: "out", raw: text.slice(0, 4096), bytes: data.length }); return; }
    write({ kind: "out", event, bytes: data.length });
    const type = event.type;
    if (type === "session.close") { finish("client_closed", event.event_id); return; }
    if (scenario) { observeScripted(event); return; }
    if (!causeTypes.has(type)) return;
    const ordinal = (state.counts.get(type) ?? 0) + 1;
    state.counts.set(type, ordinal);
    state.sent.set(`${type}#${ordinal}`, { event, t: now() });
    for (const step of script.filter((s) => s.causeType === type && s.ordinal === ordinal)) {
      const timer = setTimeout(() => deliver(step, event), Math.max(0, step.delay * 1000));
      state.pending.push(timer);
    }
  });

  function pickFrame(step, causeT) {
    const after = state.frames.filter((f) => f.t >= causeT);
    const pool = after.length ? after : state.frames;
    if (!pool.length) return null;
    if (step.frameAge == null) return pool.at(-1);
    const target = now() - step.frameAge;
    return pool.reduce((best, f) => (Math.abs(f.t - target) < Math.abs(best.t - target) ? f : best), pool[0]);
  }

  function deliver(step, causeEvent) {
    if (state.done) return;
    const event = structuredClone(step.event);
    delete event.event_id;
    if (event.type === "input.accepted" && event.client_event_id) event.client_event_id = causeEvent.event_id;
    if (event.updates) {
      const causeT = state.sent.get(`${step.causeType}#${step.ordinal}`)?.t ?? 0;
      const frame = pickFrame(step, causeT);
      for (const update of event.updates) {
        if (update.input_video_capture_ntp_ms != null && frame) update.input_video_capture_ntp_ms = frame.ntp;
      }
    }
    send(event);
    state.delivered = (state.delivered ?? 0) + 1;
    if (state.delivered === script.length) setTimeout(() => finish("server_closed"), 3000);
  }

  // ---- scripted mode: steps in order, each after the task, all results so far and its delay ----
  const run = { next: 0, task: null, pending: new Set(), timer: false };
  function observeScripted(event) {
    if (event.type === "input.text.append" && !run.task) run.task = event;
    if (event.type === "computer.input.nack") { scripted.nacks++; scripted.nackMs.push(Date.now()); }
    for (const result of event.type === "computer.command.results" ? event.results ?? [] : []) {
      if (!run.pending.delete(result.command_id)) continue;
      const sent = scripted.commands.find((c) => c.id === result.command_id);
      if (sent) Object.assign(sent, { resultMs: Date.now(), status: result.status, code: result.code ?? null });
      const counts = (scripted.batches[scripted.batchOf.get(result.command_id)] ??= {});
      const key = result.code ? `${result.status}:${result.code}` : result.status;
      counts[key] = (counts[key] ?? 0) + 1;
    }
    advance();
  }
  function advance() {
    const step = scenario.steps[run.next];
    if (state.done || !step || run.timer || !run.task || run.pending.size) return;
    run.timer = true;
    if (step.phase) scripted.phase = step.phase;
    state.pending.push(setTimeout(() => {
      run.timer = false;
      run.next++;
      if (step.close) { finish("server_closed"); return; }
      const frame = state.frames.at(-1);
      let event;
      try { event = step.build({ size: frame?.size, layout: scripted.layout }); }
      catch (error) { console.error(`step ${run.next}: ${error.message}`); finish("server_closed"); return; }
      if (event.type === "input.accepted") event.client_event_id = run.task.event_id;
      for (const update of event.updates ?? []) {
        update.input_video_capture_ntp_ms = frame.ntp;
        run.pending.add(update.command_id);
        scripted.batchOf.set(update.command_id, event.batch_seq);
        scripted.commands.push({ id: update.command_id, type: update.command.type, batch: event.batch_seq, sentMs: Date.now(),
                                 target: scenario.targetOf?.(update.command) ?? null });
      }
      send(event);
      advance();
    }, (step.delay ?? 0) * 1000));
  }

  pc.onTrack.subscribe((track) => {
    if (args.debug) console.log(`track ${track.kind}`);
    if (track.kind !== "video") return;
    let packets = [];
    track.onReceiveRtp.subscribe((rtp) => {
      state.rtp = (state.rtp ?? 0) + 1;
      packets.push(rtp);
      if (!rtp.header.marker) return;
      const group = packets.filter((p) => p.header.timestamp === rtp.header.timestamp);
      packets = [];
      let frame;
      try { frame = dePacketizeRtpPackets("MPEG4/ISO/AVC", group); } catch { return; }
      const bytes = frame.data;
      if (!bytes?.length) return;
      const t = now();
      const stime = stimeCapture(bytes);
      const key = isKey(bytes);
      if (key) state.size = spsSize(bytes) ?? state.size;
      const ntp = stime ?? wallNTP() - 30;
      const record = { kind: "frame", t, bytes: bytes.length, key, capture_ntp_ms: ntp, ...state.size,
                       ntp_source: stime != null ? "stime" : "arrival", rtp_timestamp: rtp.header.timestamp,
                       offset: videoOffset };
      fs.writeSync(videoFile, bytes);
      videoOffset += bytes.length;
      write(record);
      state.frames.push({ t, ntp, size: state.size });
      if (state.frames.length > 2000) state.frames.splice(0, 1000);
    });
  });

  function finish(reason, clientEventID) {
    if (state.done) return;
    state.done = true;
    state.pending.forEach(clearTimeout);
    try { send({ type: "session.closed", reason, ...(clientEventID ? { client_event_id: clientEventID } : {}) }); } catch {}
    setTimeout(() => {
      pc.close();
      fs.fsyncSync(eventsFile);
      const frames = state.frames.length;
      console.log(`session ${id} ${reason}: ${frames} frames (${state.rtp ?? 0} video RTP packets), trace in ${args.out}`);
      // What the page judged from, for `node tests/replay/hand-check.mjs --judge <out>` afterwards.
      if (scenario) fs.writeFileSync(path.join(args.out, "status.json"), JSON.stringify(
        { commands: scripted.commands, nackMs: scripted.nackMs, batches: scripted.batches, layout: scripted.layout }, null, 1) + "\n");
      if (scenario) console.log(`results by batch ${JSON.stringify(scripted.batches)}, ${scripted.nacks} input NACKs\n` +
        (scripted.verdict ? `page: ${scripted.verdict}` : "page: no verdict reported"));
      session = null;
      if (args.once) process.exit(0);
    }, 300);
  }
  return { state, pc };
}

const server = http.createServer(async (request, response) => {
  if (scenario && !request.url.startsWith("/realtime/sd")) { servePage(request, response); return; }
  if (request.method !== "POST" || !request.url.startsWith("/realtime/sd")) {
    response.writeHead(404).end();
    return;
  }
  let body = "";
  for await (const chunk of request) body += chunk;
  try {
    if (session) throw new Error("one session at a time");
    if (request.headers.authorization || request.headers.cookie || request.headers["chatgpt-account-id"]) {
      throw new Error("replay gateway must not receive account credentials");
    }
    const offer = JSON.parse(body);
    if (offer.transport?.type !== "webrtc" || !offer.transport.sdp) throw new Error("missing transport.sdp");
    const { state, pc } = startSession(offer);
    session = state;
    await pc.setRemoteDescription({ type: "offer", sdp: offer.transport.sdp });
    await pc.setLocalDescription(await pc.createAnswer());
    // Non-trickle: wait until host candidates are in the SDP.
    for (let i = 0; i < 50 && pc.iceGatheringState !== "complete"; i++) await new Promise((r) => setTimeout(r, 20));
    if (args.debug) {
      const pick = (sdp) => sdp.split("\r\n").filter((l) => /^m=|a=rtpmap:.*(H264|opus)|a=fmtp|a=(send|recv)/.test(l)).join("\n");
      console.log("--- offer\n" + pick(offer.transport.sdp) + "\n--- answer\n" + pick(pc.localDescription.sdp));
    }
    response.writeHead(200, { "content-type": "application/json" });
    response.end(JSON.stringify({ session: { id: state.id }, transport: { type: "webrtc", sdp: pc.localDescription.sdp } }));
    console.log(`session ${state.id} from ${offer.session?.computer?.platform ?? "?"}`);
  } catch (error) {
    response.writeHead(400, { "content-type": "application/json" });
    response.end(JSON.stringify({ error: { code: "replay_gateway", message: String(error.message ?? error) } }));
  }
});
// The scenario's page: GET / and /status; POST /layout (where the page is on screen) and /log (its events,
// kept in <out>/page.jsonl).
async function servePage(request, response) {
  const route = `${request.method} ${request.url.split("?")[0]}`;
  if (route === "GET /") {
    response.writeHead(200, { "content-type": "text/html; charset=utf-8", "cache-control": "no-store" }).end(scenario.page);
  } else if (route === "GET /status") {
    response.writeHead(200, { "content-type": "application/json", "cache-control": "no-store" })
      .end(JSON.stringify({ phase: scripted.phase, batches: scripted.batches, nacks: scripted.nacks, nackMs: scripted.nackMs,
                            commands: scripted.commands, session: !!session }));
  } else if (route === "POST /layout" || route === "POST /log") {
    let body = "";
    for await (const chunk of request) body += chunk;
    try {
      const record = JSON.parse(body);
      if (route === "POST /layout") scripted.layout = record;
      else {
        fs.appendFileSync(path.join(args.out, "page.jsonl"), JSON.stringify(record) + "\n");
        if (record.kind === "verdict") scripted.verdict = record.text;
      }
      response.writeHead(204).end();
    } catch { response.writeHead(400).end(); }
  } else response.writeHead(404).end();
}

server.listen(port, "127.0.0.1", () => {
  const endpoint = `http://127.0.0.1:${server.address().port}/realtime/sd`;
  console.log(`replay gateway on ${endpoint}`);
  process.send?.(endpoint);
});
