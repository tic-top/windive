import asyncio
import base64
import ctypes
import io
import json
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, Mock, patch

from aiortc import RTCConfiguration, RTCPeerConnection, RTCSessionDescription
import av
from av import AudioFrame, CodecContext, Packet, VideoFrame
from PIL import Image

import harness
import sglang_session
import tasks
import terra
from receipts import ReceiptLedger
from server import Frame, ServerState, Session, difference, ignore_empty_h264_packets, H264Decoder, capture_stamp, offer, remote_audio_sendrecv, HTTP, PEERS, rtc_addresses


ROOT = Path(__file__).resolve().parents[1]


CORE = ROOT / "core/target/debug" / ("libSkydiveCore.dylib" if sys.platform == "darwin" else "libSkydiveCore.so")


def core_reply(command):
    core = ctypes.CDLL(str(CORE))
    kind = command["type"]
    if kind in ("computer.inspect", "computer.confirm", "computer.annotations.clear"):
        return {"ok": None}
    if kind == "computer.ink":
        return {"ok": core_ink(command)}
    drawing = kind in ("computer.label", "computer.box", "computer.circle", "computer.line", "computer.polyline")
    call = core.skydive_annotations_call if drawing else core.skydive_commands_call
    call.argtypes, call.restype = [ctypes.c_void_p, ctypes.c_char_p], ctypes.c_void_p
    core.skydive_string_free.argtypes = [ctypes.c_void_p]
    request = {
        "op": "mark" if drawing else "action",
        "command": {"id": "a", "type": kind, "fields": command, "captureNTP": None, "invalidCapture": False},
        "frame": {"width": 1000, "height": 1000, "bounds": [0, 0, 1000, 1000]},
        "pointer": [1, 1], "now": 0, "platform": "macos",
    }
    reply = call(None, json.dumps(request).encode())
    try:
        return json.loads(ctypes.string_at(reply))
    finally:
        core.skydive_string_free(reply)


def core_ink(command):
    core = ctypes.CDLL(str(CORE))
    core.skydive_annotations_new.restype = ctypes.c_void_p
    core.skydive_annotations_call.argtypes, core.skydive_annotations_call.restype = [ctypes.c_void_p, ctypes.c_char_p], ctypes.c_void_p
    core.skydive_annotations_free.argtypes = core.skydive_string_free.argtypes = [ctypes.c_void_p]
    handle = core.skydive_annotations_new()
    request = {"op": "perform", "command": {"id": "a", "type": command["type"], "fields": command}, "frame": {"width": 1000, "height": 1000, "bounds": [0, 0, 1000, 1000]}}
    reply = core.skydive_annotations_call(handle, json.dumps(request).encode())
    try:
        effect, = json.loads(ctypes.string_at(reply))["ok"]["effects"]
        return effect["add"]["label"] if command["tool"] == "text1" else effect["add"]
    finally:
        core.skydive_string_free(reply)
        core.skydive_annotations_free(handle)


def core_previews(updates):
    return core_calls(updates, lambda call: call(op="previews"))


def core_confirm_request(command, size):
    update = {"op": "ready", "command_id": "c", "command": command, "input_video_capture_ntp_ms": 1}
    return core_calls([update], lambda call: call(
        op="confirmRequest", command=call(op="startNext"), holding=False, frame={"width": size[0], "height": size[1]}))


def core_calls(updates, read):
    core = ctypes.CDLL(str(CORE))
    core.skydive_commands_new.restype = ctypes.c_void_p
    core.skydive_commands_call.argtypes, core.skydive_commands_call.restype = [ctypes.c_void_p, ctypes.c_char_p], ctypes.c_void_p
    core.skydive_commands_free.argtypes = core.skydive_string_free.argtypes = [ctypes.c_void_p]
    handle = core.skydive_commands_new()

    def call(**request):
        reply = core.skydive_commands_call(handle, json.dumps(request).encode())
        try:
            return json.loads(ctypes.string_at(reply))["ok"]
        finally:
            core.skydive_string_free(reply)

    try:
        call(op="apply", updates=updates, nowNtp=1, gate={"input": True, "frame": True, "stale": []})
        return read(call)
    finally:
        core.skydive_commands_free(handle)


def core_segments(updates):
    core = ctypes.CDLL(str(CORE))
    core.skydive_annotations_new.restype = ctypes.c_void_p
    core.skydive_annotations_call.argtypes, core.skydive_annotations_call.restype = [ctypes.c_void_p, ctypes.c_char_p], ctypes.c_void_p
    core.skydive_annotations_free.argtypes = core.skydive_string_free.argtypes = [ctypes.c_void_p]
    board = core.skydive_annotations_new()
    segments, removed = [], []

    def draw(**request):
        reply = core.skydive_annotations_call(board, json.dumps(request | {"frame": {"width": 1920, "height": 1080, "bounds": [0, 0, 1920, 1080]}}).encode())
        try:
            effects = json.loads(ctypes.string_at(reply))["ok"]["effects"]
        finally:
            core.skydive_string_free(reply)
        for effect in effects:
            segments.extend(zip(effect["add"]["points"], effect["add"]["points"][1:]) if "points" in (effect.get("add") or {}) else [])
            removed.extend(effect.get("remove", []))

    try:
        for end, update in enumerate(updates, 1):
            if draft := core_calls(updates[:end], lambda call: call(op="draft")):
                draw(op="preview", draft=draft)
            if update["op"] == "ready":
                draw(op="perform", command={"id": update["command_id"], "type": update["command"]["type"], "fields": update["command"]})
        return segments, removed
    finally:
        core.skydive_annotations_free(board)


def fixture(name):
    return json.loads((ROOT / "core/tests/fixtures" / name).read_text())


class ProtocolTests(unittest.IsolatedAsyncioTestCase):
    @unittest.skipUnless((ROOT / "tests/replay/fixtures/official-pattern-1").is_dir(), "Optional reference recording not distributed")
    def test_replay_capture_times(self):
        folder = ROOT / "tests/replay/fixtures/official-pattern-1"
        video = (folder / "video.h264").read_bytes()
        codec = CodecContext.create("h264", "r")
        expected, actual = [], []
        for line in (folder / "events.jsonl").read_text().splitlines():
            row = json.loads(line)
            if row["kind"] != "frame":
                continue
            start = row["offset"]
            packet = Packet(video[start:start + row["bytes"]])
            expected.append(row["capture_ntp_ms"])
            actual.extend(capture_stamp(frame) for frame in codec.decode(packet))
        actual.extend(capture_stamp(frame) for frame in codec.decode(None))
        self.assertTrue(expected)
        self.assertEqual(actual, expected)

    @patch.dict("os.environ", SD_RTC_BIND="100.73.42.17")
    def test_rtc_bind_only_offers_selected_interface(self):
        self.assertEqual(rtc_addresses(True, True), ["100.73.42.17"])
        self.assertEqual(rtc_addresses(False, True), [])
        with patch.dict("os.environ", SD_RTC_BIND="0.0.0.0"):
            with self.assertRaises(ValueError):
                rtc_addresses(True, False)

    @patch("aioice.ice.get_host_addresses", rtc_addresses)
    async def test_core_offers_and_created(self):
        created = next(step["request"]["event"] for step in fixture("application/dispatch.json")
                       if step["request"].get("event", {}).get("type") == "session.created")
        offers = {}
        for step in fixture("session/offer.json")["steps"]:
            if "ok" in step["response"]:
                offers.setdefault(step["request"]["platform"], step["response"]["ok"])
        for platform in ("macos", "windows"):
            body = offers[platform]
            with self.subTest(platform=platform):
                client = RTCPeerConnection(RTCConfiguration(iceServers=[]))
                self.addAsyncCleanup(client.close)
                channel = client.createDataChannel("", negotiated=True, id=body["transport"]["dcid"])
                message = asyncio.get_running_loop().create_future()
                channel.on("message", message.set_result)
                await client.setLocalDescription(await client.createOffer())
                body["transport"]["sdp"] = client.localDescription.sdp
                peers = set()
                request = Mock(headers={}, content_type="application/json", host="127.0.0.1:8790",
                               app={HTTP: None, PEERS: peers}, json=AsyncMock(return_value=body))
                response = await offer(request)
                session, = peers
                self.addAsyncCleanup(session.close)
                self.assertEqual(session.platform, platform)
                extensions = body["session"]["computer"]["command_extensions"]
                self.assertEqual(session.supports_hangup, "hangup" in extensions)
                answer = json.loads(response.body)
                transport = answer["transport"]
                candidates = [line.split()[4] for line in transport["sdp"].splitlines() if line.startswith("a=candidate:")]
                self.assertEqual(set(candidates), {"127.0.0.1"})
                self.assertEqual(transport, dict(body["transport"], sdp=transport["sdp"]))
                self.assertEqual(answer["session"]["type"], body["session"]["type"])
                await client.setRemoteDescription(RTCSessionDescription(transport["sdp"], "answer"))
                event = json.loads(await asyncio.wait_for(message, 5))
                self.assertTrue(event.pop("event_id"))
                self.assertTrue(answer["session"]["id"])
                self.assertEqual(event, dict(created, session=dict(created["session"], id=answer["session"]["id"])))

    @unittest.skipUnless((ROOT / "traces/official-pattern-1").is_dir(), "Optional local official traces not present")
    @patch("terra.decide", new_callable=AsyncMock)
    async def test_replay_official_traces_through_state_machine(self, decide):
        trace_dirs = sorted(p for p in (ROOT / "traces").glob("official-pattern-*") if (p / "events.jsonl").is_file())
        self.assertTrue(trace_dirs)
        for folder in trace_dirs:
            with self.subTest(trace=folder.name):
                video_bytes = (folder / "video.h264").read_bytes()
                rows = [json.loads(line) for line in (folder / "events.jsonl").read_text().splitlines()]
                codec = CodecContext.create("h264", "r")
                decoded = []
                for row in rows:
                    if row["kind"] == "frame":
                        packet = Packet(video_bytes[row["offset"]:row["offset"] + row["bytes"]])
                        for frame in codec.decode(packet):
                            stamp = capture_stamp(frame)
                            decoded.append((row["t"], frame, stamp))

                text_row = next(r for r in rows if r["kind"] == "out" and r["event"].get("type") == "input.text.append")
                receipt_row = next(r for r in rows if r["kind"] == "out" and r["event"].get("type") == "computer.command.results")
                close_row = next(r for r in rows if r["kind"] == "out" and r["event"].get("type") == "session.close")
                official_cmds = [r["event"] for r in rows if r["kind"] == "in" and r["event"].get("type") == "computer.commands"]
                official_stamps = [c["updates"][0]["input_video_capture_ntp_ms"] for c in official_cmds]

                pre_receipt_frames = [item for item in decoded if item[0] <= receipt_row["t"]]
                post_receipt_frames = [item for item in decoded if item[0] > receipt_row["t"]]
                self.assertTrue(pre_receipt_frames)
                self.assertTrue(post_receipt_frames)
                last_pre_stamp = pre_receipt_frames[-1][2]

                decide.reset_mock()
                decide.side_effect = [
                    {"type": "click", "x": 160, "y": 140},
                    {"type": "click", "x": 480, "y": 340},
                    {"type": "finish"},
                ]
                session = Session(None, "macos")
                self.addAsyncCleanup(session.close)
                session.channel = Mock(readyState="open")

                def sent():
                    return [json.loads(call.args[0]) for call in session.channel.send.call_args_list]

                for _, vframe, stamp in pre_receipt_frames:
                    if stamp:
                        session.latest = Frame(vframe, time.monotonic(), stamp)

                session.receive(json.dumps(text_row["event"]))
                await asyncio.sleep(0.06)
                accepted = next(e for e in sent() if e["type"] == "input.accepted")
                self.assertEqual(accepted["client_event_id"], text_row["event"]["event_id"])
                batches = [e for e in sent() if e["type"] == "computer.commands"]
                self.assertEqual(len(batches), 1)
                batch1_stamp = batches[0]["updates"][0]["input_video_capture_ntp_ms"]
                self.assertLessEqual(batch1_stamp, last_pre_stamp)
                self.assertEqual(session.state, ServerState.ACTING)

                session.receive(json.dumps({
                    "type": "computer.command.results",
                    "results": [{"command_id": u["command_id"], "status": "succeeded"} for u in batches[0]["updates"]],
                }))
                await asyncio.sleep(0.04)
                self.assertEqual(decide.await_count, 1)

                for idx, (_, vframe, stamp) in enumerate(post_receipt_frames):
                    if stamp:
                        session.latest = Frame(vframe, time.monotonic(), stamp)
                    if idx in (0, 3, 6):
                        await asyncio.sleep(0.04)
                await asyncio.sleep(0.12)

                batches = [e for e in sent() if e["type"] == "computer.commands"]
                self.assertGreaterEqual(len(batches), 2)
                batch2_stamp = batches[1]["updates"][0]["input_video_capture_ntp_ms"]
                self.assertGreater(batch2_stamp, last_pre_stamp)
                self.assertGreater(official_stamps[1], last_pre_stamp)

                session.receive(json.dumps(close_row["event"]))
                self.assertEqual(session.state, ServerState.IDLE)
                self.assertEqual(sent()[-1]["type"], "session.closed")


def screen(color, stamp, size=(640, 480), received=None):
    image = Image.new("RGB", size, color)
    return Frame(VideoFrame.from_image(image), time.monotonic() if received is None else received, stamp)


class GatewayTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.latest = screen("green", 1)

    def event(self, kind, **values):
        self.session.receive(json.dumps(dict(type=kind, **values)))

    def events(self):
        return [json.loads(call.args[0]) for call in self.session.channel.send.call_args_list]

    def test_core_receipts(self):
        statuses = set()
        for step in fixture("application/protocol.json"):
            if step["request"]["op"] != "result":
                continue
            request = step["request"]
            statuses.add(request["status"])
            self.session.pending.add(request["id"])
            self.session.receipts.issue("click", [(request["id"], "computer.click")], 1, time.monotonic())
            self.session.acked.clear()
            with patch.object(self.session, "interrupt") as interrupt:
                self.session.receive(json.dumps(step["expect"]))
                self.assertTrue(self.session.acked.is_set())
                self.assertEqual(interrupt.called, request["status"] != "succeeded")
        self.assertEqual(statuses, {"succeeded", "skipped", "interrupted", "failed"})

    @patch.dict("os.environ", clear=True)
    @patch("voice.transcribe", new_callable=AsyncMock)
    async def test_default_audio_stays_local(self, transcribe):
        track = Mock(kind="audio")
        await self.session.consume(track)
        transcribe.assert_awaited_once_with(track, self.session.transcript, "sensevoice")

    def test_padding_does_not_flush_decoder(self):
        with patch.object(H264Decoder, "decode", return_value=["ok"]):
            ignore_empty_h264_packets()
            decoder = H264Decoder()
            self.assertEqual(decoder.decode(Mock(data=b"")), [])
            self.assertEqual(decoder.decode(Mock(data=b"video")), ["ok"])

    def test_reject_unknown_and_invalid_actions(self):
        for action in [{"type": "computer.click"}, {"type": "click", "x": 640, "y": 2},
                       {"type": "move", "x": True, "y": 2}, {"type": "press", "key": ""},
                       {"type": "drag", "x": 10, "y": 10, "to_x": 700, "to_y": 20},
                       {"type": "confirm", "x": 10, "y": 10, "duration_ms": 20000}]:
            with self.assertRaises(ValueError):
                terra.commands(action, (640, 480))

    def test_extended_actions_and_rgb_difference(self):
        drag_cmds = terra.commands({"type": "drag", "x": 10, "y": 20, "to_x": 100, "to_y": 200}, (640, 480))
        self.assertEqual([c["type"] for c in drag_cmds], [
            "computer.move", "computer.drag", "computer.move", "computer.release"
        ])
        self.assertEqual(terra.commands({"type": "hold", "key": "shift"}, (640, 480)), [
            {"type": "computer.hold", "key": "shift"}
        ])
        self.assertEqual(terra.commands({"type": "release"}, (640, 480)), [{"type": "computer.release"}])
        self.assertEqual(terra.commands({"type": "release", "key": "shift"}, (640, 480)), [
            {"type": "computer.release"}
        ])
        self.assertEqual(
            terra.commands({"type": "confirm", "x": 50, "y": 60, "duration_ms": 3000}, (640, 480)),
            [{"type": "computer.confirm", "at": [50, 60], "ms": 3000, "action": "Click"}],
        )
        self.assertGreater(difference(screen("green", 1), screen("red", 2)), 0.5)

    async def test_native_audio_excludes_resampler_padding(self):
        frame = AudioFrame(format="s16", layout="stereo", samples=960)
        frame.sample_rate = 48000
        frame.planes[0].update(bytes(frame.planes[0].buffer_size))
        track = Mock(recv=AsyncMock(side_effect=[frame, frame, EOFError]))
        with self.assertRaises(EOFError):
            self.session.stream = Mock(close=AsyncMock())
            await self.session.consume_native_audio(track)
        self.assertEqual(self.session.audio_buffer, bytes((304 + 320) * 2))

    async def test_native_audio_wakes_single_model_and_clears_on_audio_clear(self):
        calls = []

        def post(url, json=None, allow_redirects=False):
            calls.append((url, json))
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": "sg_audio", "success": True})
            return FakeResponse({"text": '{"type":"finish"}', "meta_info": {"id": "ra1"}})

        self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        loud_pcm = (b"\x00\x20" * 1600)
        self.session.push_audio_pcm(loud_pcm)
        await asyncio.wait_for(self.session.worker, 2)
        gen_payload = calls[1][1]
        self.assertIn("[AUDIO]\n<audio>", gen_payload["text"])
        self.assertEqual(len(gen_payload["audio_data"]), 1)
        self.assertTrue(gen_payload["audio_data"][0].startswith("data:audio/wav;base64,"))
        self.assertEqual(self.session.state, ServerState.IDLE)

        self.session.audio_buffer.extend(loud_pcm)
        self.event("audio_clear")
        self.assertEqual(len(self.session.audio_buffer), 0)

    def listen(self, *actions, delay=0.0):
        replies = iter(actions)
        turns = []

        async def step(turn, task, reply):
            turns.append(turn)
            await asyncio.sleep(delay)
            return next(replies, {"type": "wait"}), delay

        self.session.stream = Mock(close=AsyncMock(), step=step, profile_name="qwen3_omni")
        return turns

    async def test_every_pull_takes_all_audio_since_the_last_one(self):
        turns = self.listen(delay=0.1)
        packets = [bytes([index, 0]) * 320 for index in range(40)]
        for packet in packets:
            self.session.push_audio_pcm(packet)
            await asyncio.sleep(0.01)
        await asyncio.sleep(0.25)
        self.session.interrupt()
        heard = b"".join(turn.audio_pcm for turn in turns) + bytes(self.session.audio_buffer)
        self.assertEqual(heard, b"".join(packets))
        self.assertTrue(3 <= len(turns) <= 7)

    async def test_listening_never_exhausts_the_action_budget(self):
        self.session.max_steps = 1
        turns = self.listen()
        for _ in range(5):
            self.session.push_audio_pcm(bytes(2560))
            await asyncio.sleep(0.03)
        self.assertGreaterEqual(len(turns), 4)
        self.assertFalse(self.session.finished)
        self.session.interrupt()

    async def test_audio_does_not_reach_a_backend_that_cannot_hear(self):
        self.session.push_audio_pcm(bytes(32000))
        self.assertIsNone(self.session.worker)
        self.assertEqual(len(self.session.audio_buffer), 0)

    async def test_takeover_blocks_old_frames_until_a_new_one_arrives(self):
        turns = self.listen()
        self.event("computer.input.nack")
        self.session.push_audio_pcm(bytes(3200))
        self.assertIsNone(self.session.worker)
        self.session.latest = screen("blue", 2)
        self.session.push_audio_pcm(bytes(640))
        await asyncio.sleep(0.03)
        self.session.interrupt()
        self.assertEqual((turns[0].capture_ntp_ms, len(turns[0].audio_pcm)), (2, 3840))

    async def test_same_click_is_allowed_after_the_model_chose_silence(self):
        click = {"type": "click", "x": 51, "y": 42}
        self.listen(click, {"type": "wait"}, click)
        self.session.push_audio_pcm(bytes(2560))
        await asyncio.sleep(0.03)
        self.event("computer.command.results", results=[
            {"command_id": update["command_id"], "status": "succeeded"} for update in self.events()[0]["updates"]])
        await asyncio.sleep(0.03)
        self.session.latest = screen("green", 2)
        await asyncio.sleep(0.05)
        self.session.push_audio_pcm(bytes(2560))
        await asyncio.sleep(0.05)
        self.session.interrupt()
        self.assertEqual([event["type"] for event in self.events()], ["computer.commands"] * 2)

    async def listen_until_stuck(self, *actions, limit=5, turns=12):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        settings = patch.dict("os.environ", SD_STUCK_DIR=directory.name)
        settings.start()
        self.addCleanup(settings.stop)
        self.session.stuck_limit = limit
        pulled = self.listen(*actions)
        for index in range(turns):
            self.session.push_audio_pcm(bytes(2560))
            await asyncio.sleep(0.02)
            for update in self.updates():
                if update["op"] == "ready" and update["command_id"] in self.session.pending:
                    self.event("computer.command.results",
                               results=[{"command_id": update["command_id"], "status": "succeeded"}])
            self.session.latest = screen("green", index + 2)
            await asyncio.sleep(0.02)
        errors = [event["error"] for event in self.events() if event["type"] == "error"]
        return pulled, errors, sorted(Path(directory.name).glob("*"))

    async def test_repeating_a_blocked_action_ends_the_session_and_keeps_evidence(self):
        click = {"type": "click", "x": 51, "y": 42}
        pulled, errors, saved = await self.listen_until_stuck(*[click] * 12)
        self.assertEqual(len(pulled), 6)
        self.assertEqual([(error["code"], error["type"]) for error in errors], [("gateway_error", "model_stuck")])
        self.assertIn("same action", errors[0]["message"])
        self.assertTrue(self.session.finished)
        self.assertEqual(len(saved), 1)
        report = json.loads((saved[0] / "report.json").read_text())
        self.assertEqual((report["reason"], report["count"], report["action"]), ("repeated", 5, click))
        self.assertIn("gateway_commit", report)
        with Image.open(saved[0] / "screen.png") as picture:
            self.assertEqual(picture.size, self.session.latest.size)
        self.assertEqual(saved[0].stat().st_mode & 0o777, 0o700)

    async def test_a_stuck_session_still_ends_when_evidence_cannot_be_saved(self):
        with patch("server.evidence.save", side_effect=OSError("disk full")):
            _, errors, _ = await self.listen_until_stuck(*[{"type": "click", "x": 51, "y": 42}] * 12)
        self.assertEqual([error["type"] for error in errors], ["model_stuck"])

    async def test_waiting_between_repeats_is_not_stuck(self):
        click, wait = {"type": "click", "x": 51, "y": 42}, {"type": "wait"}
        pulled, errors, saved = await self.listen_until_stuck(*[click, click, click, wait] * 3)
        self.assertEqual((errors, saved), ([], []))
        self.assertGreater(len(pulled), 9)
        self.session.interrupt()

    async def test_stuck_detection_can_be_turned_off(self):
        pulled, errors, saved = await self.listen_until_stuck(*[{"type": "click", "x": 51, "y": 42}] * 12, limit=0)
        self.assertEqual((errors, saved), ([], []))
        self.assertGreater(len(pulled), 9)
        self.session.interrupt()

    async def answer_a_client(self, judge, *replies):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        settings = patch.dict("os.environ", SD_STUCK_DIR=directory.name)
        settings.start()
        self.addCleanup(settings.stop)

        def respond(results):
            self.event("computer.command.results", results=results)
            self.session.latest = screen("green", self.session.latest.stamp + 1)

        def receive(data):
            event = json.loads(data)
            ready = [update for update in event.get("updates", []) if update["op"] == "ready"]
            for update in ready:
                asyncio.get_running_loop().call_soon(respond, [{"command_id": update["command_id"], **judge(update["command"])}])

        self.session.channel.send.side_effect = receive
        requests, _ = self.converse([replies[0]], *replies[1:])
        for _ in range(200):
            await asyncio.sleep(0.01)
            self.session.latest = screen("green", self.session.latest.stamp + 1)
            if self.session.finished or len(requests) > len(replies):
                break
        errors = [event["error"] for event in self.events() if event["type"] == "error"]
        saved = [json.loads(path.read_text()) for path in Path(directory.name).glob("*/report.json")]
        self.session.interrupt()
        return requests, errors, saved

    REFUSED = {"status": "failed", "code": "execution_failed"}
    DONE = {"status": "succeeded"}

    async def test_commands_the_client_keeps_refusing_end_the_session(self):
        requests, errors, saved = await self.answer_a_client(lambda command: self.REFUSED, *["label 100 100 Hi"] * 20)
        self.assertEqual(len(requests), 5)
        self.assertEqual([error["type"] for error in errors], ["model_stuck"])
        self.assertIn("computer.ink", errors[0]["message"])
        self.assertIn("execution_failed", errors[0]["message"])
        report, = saved
        self.assertEqual((report["reason"], report["count"]), ("refused", 5))
        self.assertEqual((report["action"]["command"]["text"], report["action"]["code"]), ("Hi", "execution_failed"))

    async def test_a_refusal_counts_even_when_the_same_reply_also_did_something(self):
        judge = lambda command: self.REFUSED if command["type"] == "computer.ink" else self.DONE
        requests, errors, _ = await self.answer_a_client(judge, *["press A\nlabel 100 100 Hi"] * 20)
        self.assertEqual((len(requests), [error["type"] for error in errors]), (5, ["model_stuck"]))

    async def test_one_reply_with_many_refused_commands_counts_once(self):
        strokes = "\n".join(f"stroke {n} 10 {n} 900" for n in range(10, 100, 10))
        requests, errors, _ = await self.answer_a_client(lambda command: self.REFUSED, strokes, "wait")
        self.assertEqual((len(requests), errors), (3, []))

    async def test_other_replies_between_refusals_start_the_count_again(self):
        judge = lambda command: self.REFUSED if command["type"] == "computer.ink" else self.DONE
        self.session.stuck_limit, self.session.quiet_wake_s = 3, 0.02
        refused = ["label 100 100 Hi"] * 2
        for between in (["wait"] * 3, ["press A", "press B", "press C"]):
            with self.subTest(between=between):
                replies = [reply for other in between for reply in [*refused, other]]
                requests, errors, _ = await self.answer_a_client(judge, *replies)
                self.assertEqual((len(requests), errors), (10, []))

    async def test_a_new_message_starts_the_count_again(self):
        self.session.stuck_limit = 3
        for _ in range(3):
            requests, errors, _ = await self.answer_a_client(lambda command: self.REFUSED, *["label 100 100 Hi"] * 2)
            self.assertEqual((len(requests), errors), (3, []))

    async def test_commands_the_user_or_a_stale_picture_stopped_are_not_refusals(self):
        for stopped in ({"status": "interrupted", "code": "user_input"}, {"status": "skipped", "code": "stale_context"}):
            with self.subTest(stopped=stopped):
                requests, errors, _ = await self.answer_a_client(lambda command: stopped, *["label 100 100 Hi"] * 8)
                self.assertEqual((len(requests), errors), (9, []))

    async def test_unreadable_replies_end_the_session(self):
        def post(url, json, allow_redirects):
            if url.endswith("/generate"):
                return FakeResponse({"text": "click", "meta_info": {"id": "r"}})
            return FakeResponse({"session_id": "s"})

        with tempfile.TemporaryDirectory() as directory, patch.dict("os.environ", SD_STUCK_DIR=directory):
            self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
            for index in range(8):
                self.session.push_audio_pcm(bytes(2560))
                await asyncio.sleep(0.05)
            errors = [event["error"] for event in self.events() if event["type"] == "error"]
            report = json.loads(next(Path(directory).glob("*/report.json")).read_text())
        self.assertEqual([error["type"] for error in errors], ["model_stuck"])
        self.assertIn("unreadable", errors[0]["message"])
        self.assertEqual((report["reason"], len(report["turns"])), ("unreadable", 5))
        self.assertTrue(report["turns"][-1].endswith("-> click"))

    def stream(self, *parts, prompt_mode="extended"):
        gate = asyncio.Event()
        self.addCleanup(gate.set)

        async def lines():
            text = ""
            for part in parts:
                if part is None:
                    await gate.wait()
                    continue
                text += part
                yield b"data: " + json.dumps({"text": text, "meta_info": {"id": "r"}}).encode() + b"\n"
                yield b"\n"
            yield b"data: [DONE]\n"

        def post(url, json, allow_redirects):
            response = FakeResponse({"session_id": "s"})
            if url.endswith("/generate"):
                self.assertTrue(json["stream"])
                response.content_type, response.content = "text/event-stream", lines()
            return response

        with patch.dict("os.environ", SD_PROMPT_MODE=prompt_mode):
            self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos", coord_mode="norm1000", book=self.session.book)
        self.session.submit("write")
        return gate

    def updates(self):
        return [update for event in self.events() if event["type"] == "computer.commands" for update in event["updates"]]

    async def test_long_text_is_sent_while_it_is_generated(self):
        gate = self.stream("text Every eve", "ning Mara\npress ENTER\n", "text One", " night", None, " fog came\nfinish")
        await asyncio.sleep(0.05)
        self.assertFalse(self.session.worker.done())
        early = self.updates()
        self.assertEqual([update["op"] for update in early],
                         ["begin", "delta", "delta", "ready", "ready", "begin", "delta", "delta"])
        self.assertEqual("".join(update["append"] for update in early[1:3]), "Every evening Mara")
        self.assertEqual(early[3]["command"], {"type": "computer.text", "text": "Every evening Mara"})
        self.assertEqual({update["command_id"] for update in early[:4]}, {early[0]["command_id"]})
        gate.set()
        await asyncio.wait_for(self.session.worker, 1)
        ready = [update["command"] for update in self.updates() if update["op"] == "ready"]
        self.assertEqual([command["type"] for command in ready],
                         ["computer.text", "computer.press", "computer.text", "computer.stop"])
        self.assertEqual(ready[2]["text"], "One night fog came")
        together = next(event["updates"] for event in self.events() if event["updates"][0]["op"] == "ready")
        self.assertEqual([update["op"] for update in together], ["ready", "ready", "begin", "delta"])
        batches = [event["batch_seq"] for event in self.events() if event["type"] == "computer.commands"]
        self.assertEqual(batches, list(range(1, len(batches) + 1)))

    async def test_server_commands_never_reach_the_client(self):
        self.stream("write /notes/a.md x\nclick 500 500\npatch *** Begin Patch\n*** Add File: /b.md\n+y\n", "*** End Patch\nfinish",
                    prompt_mode="harness")
        await asyncio.wait_for(self.session.worker, 1)
        ready = [update["command"]["type"] for update in self.updates() if update["op"] == "ready"]
        self.assertNotIn("begin", [update["op"] for update in self.updates()])
        self.assertEqual(ready, ["computer.move", "computer.click", "computer.stop"])
        self.assertEqual(sorted(self.session.stream.harness.files), ["/b.md", "/notes/a.md"])

    async def test_harness_task_changes_use_the_session_task_book(self):
        self.stream("request v1 Rename the report\nclick 500 500\nstop v1 success\nfinish", prompt_mode="harness")
        self.assertIs(self.session.stream.harness.book, self.session.book)
        self.session.transcript("Rename the report", True)
        await asyncio.wait_for(self.session.worker, 1)
        book = self.session.book
        self.assertEqual([(task.id, task.source, task.voice, task.state, task.success) for task in book.tasks.values()],
                         [(1, "typed", "", "active", False), (2, "spoken_summary", "v1", "done", True)])
        ready = [update["command"]["type"] for update in self.updates() if update["op"] == "ready"]
        self.assertEqual(ready, ["computer.move", "computer.click", "computer.stop"])
        told = self.session.stream.harness.drain()
        self.assertIn("> request v1 Rename the report\nv1 is task2 (active): Rename the report", told)
        self.assertIn("> stop v1 success\ntask2 done success (voice v1 in window1): Rename the report\ntask1 active: write", told)

    async def test_text_that_may_repeat_the_last_action_is_held_back(self):
        self.session.history = [{"type": "text", "text": "Every evening"}]
        self.session.last_action_frame = self.session.latest
        self.stream("text Every", " evening")
        await asyncio.sleep(0.05)
        self.assertEqual(self.updates(), [])
        self.session.interrupt()

    @unittest.skipUnless(CORE.exists(), "client core not built")
    def test_client_core_accepts_a_confirmation(self):
        action = sglang_session.parse_compact_action("confirm 500 300 8000 Place order")
        command, = terra.commands(action, (1000, 1000))
        self.assertEqual(core_confirm_request(command, (1000, 1000)), {"id": "c", "action": "Place order", "at": [500, 300], "ms": 8000.0})


    async def test_streamed_updates_are_accepted_by_the_client_core(self):
        self.stream("say Look", "ing now\nlabel 500 500 He", "re\ntext a", "b\nfinish")
        await asyncio.wait_for(self.session.worker, 1)
        updates = self.updates()
        previews = []
        for end in range(1, len(updates) + 1):
            previews.append(core_previews(updates[:end]))
        self.assertEqual(max(previews, key=lambda items: len(items[0]["text"]) if items else 0)[0]["text"], "Looking now")
        self.assertTrue(all(len(items) <= 1 for items in previews))
        self.assertEqual(previews[-1], [])
        placed = [update["preview"]["points"] for update in updates if update.get("preview")]
        ready = [update["command"]["points"] for update in updates if update["op"] == "ready" and "points" in update["command"]]
        self.assertEqual(len(ready), 2)
        self.assertEqual(placed, ready)

    async def test_a_stroke_grows_while_it_is_generated(self):
        gate = self.stream("stroke 100 200 30", "0 40", None, "0 500 60", "0\nstroke 1 2 3 4\nfinish")
        await asyncio.sleep(0.05)
        early = self.updates()
        self.assertEqual([update["op"] for update in early], ["begin"])
        width, height = self.session.latest.size
        pixels = lambda points: [f"{round(x * width / 1000)},{round(y * height / 1000)}" for x, y in points]
        self.assertEqual(early[0]["preview"], {"tool": "pen", "color": "red", "size": 3, "points": pixels([(100, 200)])})
        gate.set()
        await asyncio.wait_for(self.session.worker, 1)
        updates = self.updates()
        first = [update for update in updates if update["command_id"] == early[0]["command_id"]]
        self.assertEqual([update["op"] for update in first], ["begin", "delta", "ready"])
        self.assertEqual(first[-1]["command"]["points"], pixels([(100, 200), (300, 400), (500, 600)]))
        self.assertEqual(first[1]["append"], pixels([(300, 400)]))
        self.assertIsNone(self.session.draft)
        if CORE.exists():
            path = [[float(value) for value in point.split(",")] for point in first[-1]["command"]["points"]]
            self.assertEqual(core_segments(first), (list(zip(path, path[1:])), []))

    async def test_a_stroke_that_may_repeat_the_last_action_is_held_back(self):
        width, height = self.session.latest.size
        points = [[round(x * width / 1000), round(y * height / 1000)] for x, y in ((100, 200), (300, 400))]
        self.session.history = [{"type": "stroke", "points": points}]
        self.session.last_action_frame = self.session.latest
        self.stream("stroke 100 200 300", " 400 ")
        await asyncio.sleep(0.05)
        self.assertNotIn("begin", [update["op"] for update in self.updates()])
        self.session.interrupt()

    async def test_takeover_withdraws_a_half_drawn_stroke(self):
        gate = self.stream("stroke 100 200 300 400 5", None, "00 600")
        await asyncio.sleep(0.05)
        self.event("computer.input.nack")
        gate.set()
        await asyncio.sleep(0.05)
        self.assertEqual([update["op"] for update in self.updates()], ["begin", "cancelled"])
        self.assertIsNone(self.session.draft)

    async def test_takeover_withdraws_a_half_written_text(self):
        gate = self.stream("text Every eve", None, "ning")
        await asyncio.sleep(0.05)
        self.event("computer.input.nack")
        gate.set()
        await asyncio.sleep(0.05)
        self.assertEqual([update["op"] for update in self.updates()], ["begin", "delta", "cancelled"])
        self.assertIsNone(self.session.draft)

    def converse(self, first, *later):
        gate = asyncio.Event()
        self.addCleanup(gate.set)
        replies = iter(later)
        requests = []

        async def lines(parts):
            text = ""
            for part in parts:
                if part is None:
                    await gate.wait()
                    continue
                text += part
                yield b"data: " + json.dumps({"text": text, "meta_info": {"id": "r"}}).encode() + b"\n"

        def post(url, json, allow_redirects):
            response = FakeResponse({"session_id": json.get("session_id")})
            if url.endswith("/generate"):
                requests.append((json["session_params"]["id"], json["text"]))
                response.content_type = "text/event-stream"
                response.content = lines(first if len(requests) == 1 else [next(replies, "wait")])
            return response

        with patch.dict("os.environ", SD_PROMPT_MODE="extended"):
            self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos", coord_mode="norm1000", book=self.session.book)
        self.session.submit("write")
        return requests, gate

    async def test_typed_message_interrupts_the_reply_and_keeps_the_memory(self):
        requests, gate = self.converse(["press TAB\ntext Every eve", None, "ning Mara\nclick 1 1"], "click 500 500")
        await asyncio.sleep(0.05)
        self.event("input.text.append", event_id="e", text="stop, click the middle")
        self.assertEqual([update["op"] for update in self.updates()], ["ready", "begin", "delta", "cancelled"])
        self.event("computer.command.results", results=[
            {"command_id": self.updates()[0]["command_id"], "status": "succeeded"}])
        await asyncio.sleep(0.05)
        self.assertEqual(len(requests), 1)
        gate.set()
        await asyncio.sleep(0.4)
        self.assertEqual(len({session for session, _ in requests}), 1)
        self.assertIn("stop, click the middle", requests[1][1])
        self.assertIn("Commands sent: 1.", requests[1][1])
        self.assertIn('stopped after "Every ev"', requests[1][1])
        self.assertEqual([update["command"]["type"] for update in self.updates()[4:]], ["computer.move", "computer.click"])

    def ready_types(self):
        return [update["command"]["type"] for update in self.updates() if update["op"] == "ready"]

    async def test_nothing_after_a_confirm_is_sent_or_replayed(self):
        tail = "click 100 100\nconfirm 500 500 3000 Send\nclick 600 600\ntext hi\nfinish"
        requests, errors, _ = await self.answer_a_client(lambda command: self.DONE, tail, "press TAB")
        self.assertEqual(errors, [])
        self.assertEqual(self.ready_types()[:4], ["computer.move", "computer.click", "computer.confirm", "computer.press"])
        self.assertNotIn("computer.text", self.ready_types())
        self.assertNotIn("computer.stop", self.ready_types())
        self.assertIn("Every command after confirm was not run", requests[1][1])
        self.assertNotIn("Every command after confirm was not run", requests[2][1])

    async def test_a_denied_confirm_is_not_remembered_as_done(self):
        denied = {"status": "interrupted", "code": "review_cancelled"}
        judge = lambda command: denied if command["type"] == "computer.confirm" else self.DONE
        await self.answer_a_client(judge, "click 100 100\nconfirm 500 500 3000 Send\nclick 600 600", "press TAB")
        self.assertIn("Done: click 100 100", self.session.stream.facts)
        self.assertEqual([fact for fact in self.session.stream.facts if "confirm" in fact or "600" in fact], [])
        self.assertEqual(self.ready_types()[:3], ["computer.move", "computer.click", "computer.confirm"])

    async def reviewed(self, status, interruptible):
        await self.session.close()
        self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.latest = screen("green", 1)
        self.session.interruptible = interruptible
        requests, gate = self.converse(["confirm 500 500 3000 Send"], "press TAB")
        await asyncio.sleep(0.05)
        confirm = self.updates()[0]["command_id"]
        self.session.latest = screen("green", 2)
        refreshes = []

        async def refresh():
            refreshes.append(1)
            self.session.latest = screen("green", 3)

        self.session.request_video_refresh = refresh
        result = {"command_id": confirm, "status": status} | ({} if status == "succeeded" else {"code": "review_cancelled"})
        self.event("computer.command.results", results=[result])
        await asyncio.sleep(0.7)
        press = [update for update in self.updates() if update["command"]["type"] == "computer.press"]
        return refreshes, [update["input_video_capture_ntp_ms"] for update in press], requests

    async def test_the_next_decision_after_a_confirm_never_uses_a_picture_from_the_review(self):
        for interruptible in (True, False):
            for status in ("succeeded", "interrupted", "failed", "skipped"):
                with self.subTest(interruptible=interruptible, status=status):
                    refreshes, stamps, requests = await self.reviewed(status, interruptible)
                    self.assertEqual((len(refreshes), stamps), (1, [3]))
                    self.assertEqual(len(requests), 2)

    async def test_a_picture_from_before_the_receipt_is_only_adopted_when_nothing_was_reviewed(self):
        previous = screen("green", 1)
        self.session.latest = screen("green", 2)
        refreshes = []

        async def refresh():
            refreshes.append(1)

        self.session.request_video_refresh = refresh
        self.assertEqual((await self.session.select(previous, time.monotonic())).stamp, 2)
        self.assertEqual(len(refreshes), 0)
        self.session.nack_watermark = time.monotonic()
        later = asyncio.create_task(self.session.select(previous, time.monotonic()))
        await asyncio.sleep(0.4)
        self.assertFalse(later.done())
        self.assertEqual(len(refreshes), 1)
        self.session.latest = screen("green", 3)
        self.assertEqual((await asyncio.wait_for(later, 1)).stamp, 3)

    async def test_every_confirm_receipt_raises_the_picture_watermark(self):
        for status, issued in (("interrupted", "computer.confirm"), ("skipped", "computer.confirm"),
                               ("failed", "computer.confirm"), ("succeeded", "computer.confirm"),
                               ("succeeded", "computer.click"), ("interrupted", "computer.click")):
            with self.subTest(status=status, issued=issued):
                self.session.nack_watermark = 0.0
                self.session.issued = {"c": {"type": issued}}
                self.session.pending = {"c"}
                self.session.receipts = ReceiptLedger(0.0)
                self.session.receipts.issue("confirm", [("c", issued)], 1, 1.0)
                with patch.object(self.session, "interrupt"):
                    self.event("computer.command.results", results=[{"command_id": "c", "status": status}])
                self.assertEqual(self.session.nack_watermark > 0, issued == "computer.confirm")

    async def test_a_confirm_receipt_after_a_takeover_still_raises_the_watermark(self):
        self.session.issued = {"c": {"type": "computer.confirm"}}
        self.session.receipts.issue("confirm", [("c", "computer.confirm")], 1, time.monotonic())
        self.event("computer.input.nack")
        self.session.nack_watermark = 0.0
        self.event("computer.command.results", results=[{"command_id": "c", "status": "succeeded"}])
        self.assertGreater(self.session.nack_watermark, 0)

    async def test_a_message_typed_right_after_a_confirm_still_waits_for_a_new_picture(self):
        for status in ("succeeded", "interrupted"):
            with self.subTest(status=status):
                await self.session.close()
                self.session = Session(None, "macos")
                self.addAsyncCleanup(self.session.close)
                self.session.channel = Mock(readyState="open")
                self.session.latest = screen("green", 1)
                requests, gate = self.converse(["confirm 500 500 3000 Send"], "press TAB")
                await asyncio.sleep(0.05)
                confirm = self.updates()[0]["command_id"]
                self.session.latest = screen("green", 2)
                refreshes = []

                async def refresh():
                    refreshes.append(1)
                    self.session.latest = screen("green", 3)

                self.session.request_video_refresh = refresh
                result = {"command_id": confirm, "status": status} | ({} if status == "succeeded" else {"code": "review_cancelled"})
                self.event("computer.command.results", results=[result])
                await asyncio.sleep(0.05)
                self.event("input.text.append", event_id="e", text="check again")
                await asyncio.sleep(0.38)
                self.assertEqual(self.session.latest.stamp, 3 if refreshes else 2)
                await asyncio.sleep(0.4)
                press = [u for u in self.updates() if u["command"]["type"] == "computer.press"]
                self.assertEqual(len(refreshes), 1)
                self.assertEqual([u["input_video_capture_ntp_ms"] for u in press], [3])
                self.assertIn("check again", requests[1][1])

    async def test_inspect_is_never_sent_with_other_commands(self):
        requests, errors, _ = await self.answer_a_client(lambda command: self.DONE, "click 100 100\ninspect", "press TAB")
        self.assertEqual(errors, [])
        self.assertEqual(self.ready_types()[:3], ["computer.move", "computer.click", "computer.press"])
        self.assertIn("Send inspect alone", requests[1][1])

    async def test_nothing_after_an_inspect_is_sent(self):
        await self.answer_a_client(lambda command: self.DONE, "inspect\nclick 100 100", "press TAB")
        self.assertEqual(self.ready_types(), ["computer.inspect"])

    async def test_text_after_a_confirm_is_never_previewed(self):
        gate = self.stream("confirm 500 500 3000 Send\ntext hel", None, "lo there\n")
        await asyncio.sleep(0.05)
        gate.set()
        await asyncio.sleep(0.05)
        self.assertEqual([update["op"] for update in self.updates()], ["ready"])
        self.assertEqual(self.ready_types(), ["computer.confirm"])
        self.assertIsNone(self.session.draft)

    async def test_disconnecting_closes_every_model_session(self):
        requests, gate = self.converse([None, "click 1 1"])
        opened = []
        post = self.session.stream.http.post

        def record(url, json, allow_redirects):
            if url.endswith("/open_session"):
                opened.append(json["session_id"])
            if url.endswith("/close_session"):
                opened.remove(json["session_id"])
            return post(url, json, allow_redirects)

        self.session.stream.http.post = record
        await asyncio.sleep(0.02)
        self.event("input.text.append", event_id="e", text="again")
        await asyncio.sleep(0.4)
        closing = asyncio.create_task(self.session.close())
        await asyncio.sleep(0.02)
        gate.set()
        await asyncio.wait_for(closing, 1)
        self.assertEqual(opened, [])
        self.assertEqual(self.updates(), [])

    async def test_withdrawn_label_is_not_reported_as_written(self):
        requests, gate = self.converse(["say Hello the", None, "re"])
        await asyncio.sleep(0.05)
        self.event("input.text.append", event_id="e", text="stop")
        gate.set()
        await asyncio.sleep(0.4)
        self.assertEqual([update["op"] for update in self.updates()], ["begin", "delta", "cancelled"])
        self.assertIn("Commands sent: 0.\n", requests[1][1])

    async def test_unsent_reply_is_reported_as_not_carried_out(self):
        requests, gate = self.converse([None, "click 1 1"])
        await asyncio.sleep(0.02)
        self.event("input.text.append", event_id="e", text="wait")
        gate.set()
        await asyncio.sleep(0.4)
        self.assertIn("Commands sent: 0.", requests[1][1])
        self.assertEqual(self.updates(), [])

    async def test_takeover_resumes_from_a_new_picture_without_a_microphone(self):
        requests, gate = self.converse([None, "click 1 1"], "click 500 500")
        await asyncio.sleep(0.02)
        self.event("computer.input.nack", nack="NACK user-input")
        gate.set()
        await asyncio.sleep(0.1)
        self.assertEqual(len(requests), 1)
        self.session.latest = screen("blue", 2)
        await asyncio.sleep(0.2)
        self.assertEqual(len({session for session, _ in requests}), 1)
        self.assertIn("NACK user-input", requests[1][1])
        self.assertEqual([update["input_video_capture_ntp_ms"] for update in self.updates()], [2, 2])

    async def test_takeover_after_the_task_ended_does_not_restart_it(self):
        requests, _ = self.converse(["finish"])
        await asyncio.sleep(0.05)
        self.event("computer.input.nack")
        self.session.latest = screen("blue", 2)
        await asyncio.sleep(0.1)
        self.assertEqual(len(requests), 1)

    @patch.dict("os.environ", SD_INTERRUPT="0")
    async def test_official_replies_are_never_interrupted(self):
        self.session.interruptible = Session(None, "macos").interruptible
        requests, gate = self.converse(["text Every eve", None, "ning"], "click 500 500")
        await asyncio.sleep(0.05)
        self.event("input.text.append", event_id="e", text="first")
        self.event("input.text.append", event_id="e", text="second")
        gate.set()
        await asyncio.sleep(0.05)
        self.assertEqual([update["op"] for update in self.updates()], ["begin", "delta", "delta", "ready"])
        self.event("computer.input.nack", nack="NACK user-input")
        self.event("computer.command.results", results=[
            {"command_id": self.updates()[0]["command_id"], "status": "skipped", "code": "user_input"}])
        self.session.latest = screen("blue", 2)
        await asyncio.sleep(0.2)
        self.assertEqual(len({session for session, _ in requests}), 1)
        self.assertIn("first\nsecond", requests[1][1])
        self.assertIn("NACK user-input", requests[1][1])
        self.assertNotIn("Commands sent", requests[1][1])

    @patch.dict("os.environ", SD_INTERRUPT="0")
    async def test_official_message_wakes_a_waiting_model(self):
        self.session.interruptible = Session(None, "macos").interruptible
        requests, _ = self.converse(["wait"])
        await asyncio.sleep(0.05)
        self.event("input.text.append", event_id="e", text="now")
        await asyncio.sleep(0.1)
        self.assertEqual(len(requests), 2)
        self.assertIn("now", requests[1][1])

    async def test_extended_finish_ends_listening(self):
        self.session.supports_hangup = True
        self.stream("fin", "ish")
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual([update["command"] for update in self.updates()], [{"type": "computer.hangup"}])
        self.session.push_audio_pcm(bytes(3200))
        self.assertFalse(self.session.busy())
        self.assertFalse(self.session.audio_buffer)

    async def test_finish_without_hangup_extension_still_stops_the_task(self):
        self.stream("finish")
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual([update["command"] for update in self.updates()], [{"type": "computer.stop"}])
        self.assertFalse(self.session.finished)

    async def test_queued_request_prevents_an_outdated_hangup(self):
        self.session.supports_hangup = True
        self.session.interruptible = False
        requests, gate = self.converse(["fin", None, "ish"], "wait")
        await asyncio.sleep(0.05)
        self.event("input.text.append", event_id="e", text="actually keep listening")
        gate.set()
        await asyncio.sleep(0.05)
        self.assertFalse(self.session.finished)
        self.assertEqual(self.updates(), [])
        self.assertEqual(len(requests), 2)
        self.assertIn("actually keep listening", requests[1][1])
        self.session.interrupt()

    async def test_compact_replies_still_run_one_command(self):
        self.session.supports_hangup = True
        self.stream("finish\nclick 1", "0 10", prompt_mode="compact")
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual([update["command"]["type"] for update in self.updates()], ["computer.stop"])

    async def test_every_receipt_of_a_reply_reaches_the_next_turn(self):
        self.session.pending = {"aaaaaaaa1", "bbbbbbbb1"}
        self.session.receipts.issue("click", [(name, "computer.click") for name in sorted(self.session.pending)], 1, time.monotonic())
        for command_id in ("aaaaaaaa1", "bbbbbbbb1"):
            self.event("computer.command.results", results=[{"command_id": command_id, "status": "succeeded"}])
        self.assertEqual(self.session.pending_receipt, "aaaaaaaa:succeeded, bbbbbbbb:succeeded")

    async def test_only_commands_the_client_carried_out_count_as_done(self):
        turns = self.listen({"type": "click", "x": 5, "y": 6})
        self.session.confirmed.set()
        for statuses in (["succeeded", "succeeded"], ["succeeded", "failed"], ["succeeded"]):
            self.session.dispatch({"type": "click", "x": 1, "y": 2}, self.session.latest)
            sent = list(self.session.unreported[-1])
            self.event("computer.command.results", results=[{"command_id": name, "status": status} for name, status in zip(sent, statuses)])
        self.session.pending.clear()
        self.session.acked.set()
        self.session.interrupt()
        self.session.worker = self.session.spawn(self.session.run())
        await asyncio.sleep(0.2)
        self.session.interrupt()
        self.assertEqual(turns[0].succeeded, (True, False, False))

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_ack_and_next_frame(self, decide):
        decide.side_effect = [{"type": "click", "x": 51, "y": 42}, {"type": "finish"}]
        self.event("input.text.append", text="click", event_id="test")
        await asyncio.sleep(0.05)
        accepted, batch = self.events()
        self.assertEqual(accepted["client_event_id"], "test")
        move, click = batch["updates"]
        self.assertEqual(move["command"]["x"], {"absolute": 51})
        self.assertEqual(click["input_video_capture_ntp_ms"], 1)
        for update in [click, click, move]:
            self.assertFalse(self.session.acked.is_set())
            self.event("computer.command.results", results=[
                {"command_id": update["command_id"], "status": "succeeded"}])
        await asyncio.sleep(0.05)
        self.assertEqual(decide.await_count, 1)
        self.session.latest = screen("blue", 2)
        await asyncio.wait_for(self.session.worker, 2)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 2)
        self.assertEqual(decide.await_args.args[2]["previous_actions"][0]["type"], "click")

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_duplicate_click_waits_for_change_without_disconnect(self, decide):
        click = {"type": "click", "x": 51, "y": 42}
        decide.side_effect = [click, click, {"type": "finish"}]
        self.session.watch_heartbeat_s = 0.05
        self.session.submit("click")
        await asyncio.sleep(0.05)
        self.event("computer.command.results", results=[
            {"command_id": update["command_id"], "status": "succeeded"}
            for update in self.events()[0]["updates"]])
        await asyncio.sleep(0.05)
        self.session.latest = screen("green", 2)
        await asyncio.sleep(1)
        self.assertFalse(self.session.finished)
        self.assertEqual(self.session.state, ServerState.WATCHING)
        self.session.push_audio_pcm(bytes(3200))
        await asyncio.sleep(0.12)
        self.assertEqual(decide.await_count, 2)
        self.assertEqual(len(self.events()), 1)
        self.session.latest = screen("blue", 3)
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 3)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_frame_arriving_with_the_receipt_is_newer_than_the_watermark(self, decide):
        decide.side_effect = [{"type": "click", "x": 51, "y": 42}, {"type": "finish"}]
        self.session.submit("click")
        await asyncio.sleep(0.03)
        self.event("computer.command.results", results=[
            {"command_id": update["command_id"], "status": "succeeded"} for update in self.events()[0]["updates"]])
        self.session.latest = screen("blue", 2)
        await asyncio.wait_for(self.session.worker, 0.2)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 2)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_action_frame_sent_before_the_receipt_is_used_when_the_screen_stays_still(self, decide):
        decide.side_effect = [{"type": "click", "x": 51, "y": 42}, {"type": "finish"}]
        self.session.submit("click")
        await asyncio.sleep(0.03)
        self.session.latest = screen("blue", 2)
        self.event("computer.command.results", results=[
            {"command_id": update["command_id"], "status": "succeeded"} for update in self.events()[0]["updates"]])
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 2)

    async def test_unchanged_after_receipt_requests_one_video_refresh(self):
        previous = self.session.latest
        video = Mock(track=Mock(kind="video"), _send_rtcp_pli=AsyncMock())
        video.getSynchronizationSources.return_value = [Mock(source=27)]
        audio = Mock(track=Mock(kind="audio"))
        with patch.object(self.session.peer, "getReceivers", return_value=[audio, video]):
            pending = self.session.spawn(self.session.select(previous, previous.received))
            await asyncio.sleep(0.35)
            video._send_rtcp_pli.assert_awaited_once_with(27)
            audio.getSynchronizationSources.assert_not_called()
            self.session.latest = screen("green", 2)
            self.assertEqual((await asyncio.wait_for(pending, 1)).stamp, 2)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_takeover_cancels_unconfirmed_speech(self, decide):
        decide.return_value = {"type": "click", "x": 10, "y": 20}
        self.session.transcript("click", False)
        await asyncio.sleep(0.55)
        decide.assert_awaited_once()
        self.assertEqual(self.events(), [])
        self.event("computer.input.nack")
        self.session.transcript("click here", True)
        await asyncio.sleep(0)
        self.assertIsNone(self.session.worker)
        self.assertEqual(self.events(), [])

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_replaced_screen_discards_click(self, decide):
        async def change(*args):
            self.session.latest = screen("white", 2)
            return {"type": "click", "x": 20, "y": 50}

        decide.side_effect = change
        self.session.submit("click")
        await asyncio.sleep(0.1)
        self.assertEqual({update["input_video_capture_ntp_ms"] for update in self.events()[0]["updates"]}, {2})
        self.session.interrupt()

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_text_after_focus_prefers_fresh_capture(self, decide):
        decide.return_value = {"type": "finish"}
        self.session.peer.addTransceiver("video", direction="recvonly")
        self.event("input.text.append", text="resume", event_id="focus")
        await asyncio.sleep(0.05)
        self.session.latest = screen("blue", 2)
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 2)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_static_screen_reuses_old_frame(self, decide):
        self.session.latest = screen("green", 10, received=time.monotonic() - 10.0)
        decide.return_value = {"type": "finish"}
        self.event("input.text.append", text="describe", event_id="static-1")
        await asyncio.wait_for(self.session.worker, 2)
        self.assertEqual(self.session.state, ServerState.IDLE)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 10)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_watching_state_wakes_on_visual_change(self, decide):
        self.session.watch_heartbeat_s = 10.0
        decide.side_effect = [{"type": "wait"}, {"type": "finish"}]
        self.event("input.text.append", text="play this game", event_id="game-1")
        await asyncio.sleep(0.08)
        self.assertEqual(self.session.state, ServerState.WATCHING)
        self.assertEqual(decide.await_count, 1)
        self.session.latest = screen("white", 2)
        await asyncio.wait_for(self.session.worker, 2)
        self.assertEqual(decide.await_count, 2)
        self.assertEqual(self.session.state, ServerState.IDLE)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 2)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_inspect_state_emits_started_and_passes_hd_frame(self, decide):
        decide.side_effect = [{"type": "inspect"}, {"type": "finish"}]
        self.event("input.text.append", text="read small text", event_id="insp-1")
        await asyncio.sleep(0.06)
        inspect_cmd = self.events()[-1]["updates"][0]
        self.assertEqual(inspect_cmd["command"], {"type": "computer.inspect"})
        self.event("computer.command.results", results=[
            {"command_id": inspect_cmd["command_id"], "status": "succeeded"}
        ])
        await asyncio.sleep(0.06)
        self.assertEqual(self.session.state, ServerState.INSPECTING)
        self.session.latest = screen("blue", 99, size=(1280, 960))
        await asyncio.wait_for(self.session.worker, 2)
        kinds = [e["type"] for e in self.events()]
        self.assertIn("computer.inspect.started", kinds)
        started = next(e for e in self.events() if e["type"] == "computer.inspect.started")
        self.assertEqual(started["input_video_capture_ntp_ms"], 99)
        self.assertEqual(self.session.state, ServerState.IDLE)

    async def settle(self, limit=4.0):
        deadline = time.monotonic() + limit
        while self.session.busy() and time.monotonic() < deadline:
            await asyncio.sleep(0.005)
        self.assertFalse(self.session.busy())

    def inspect_client(self, hd_stamp=99, hd_size=(1280, 960), submit=True):
        session = self.session
        outcome = {}

        async def run():
            while not any(e["type"] == "computer.commands" for e in self.events()):
                await asyncio.sleep(0.005)
            command = next(e for e in self.events() if e["type"] == "computer.commands")["updates"][0]
            outcome["command_id"] = command["command_id"]
            if submit:
                session.latest = screen("blue", hd_stamp, size=hd_size)
            deadline = time.monotonic() + 2.0
            while time.monotonic() < deadline:
                started = [e for e in self.events() if e["type"] == "computer.inspect.started"]
                if started and started[-1]["input_video_capture_ntp_ms"] == hd_stamp:
                    outcome["status"] = "succeeded"
                    break
                await asyncio.sleep(0.005)
            else:
                outcome["status"] = "failed"
            self.event("computer.command.results", results=[
                {"command_id": command["command_id"], "status": outcome["status"]}
            ])

        return outcome, asyncio.create_task(run())

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_inspect_started_comes_before_result_for_strict_client(self, decide):
        images = []

        async def decision(http, image, context):
            images.append(image.size)
            return {"type": "inspect"} if len(images) == 1 else {"type": "finish"}

        decide.side_effect = decision
        outcome, client = self.inspect_client()
        self.event("input.text.append", text="read small text", event_id="insp-strict")
        await asyncio.wait_for(self.session.worker, 4)
        await client
        self.assertEqual(outcome["status"], "succeeded")
        started = [e for e in self.events() if e["type"] == "computer.inspect.started"]
        self.assertEqual([e["input_video_capture_ntp_ms"] for e in started], [99])
        self.assertEqual(images, [(640, 480), (1280, 960)])
        self.assertEqual(self.session.state, ServerState.IDLE)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_inspect_frame_survives_newer_ordinary_frame(self, decide):
        images = []

        async def decision(http, image, context):
            images.append(image.size)
            return {"type": "inspect"} if len(images) == 1 else {"type": "finish"}

        decide.side_effect = decision
        outcome, client = self.inspect_client()
        original = self.session.send

        def send(kind, **fields):
            original(kind, **fields)
            if kind == "computer.inspect.started":
                self.session.latest = screen("green", 120)

        self.session.send = send
        self.event("input.text.append", text="read small text", event_id="insp-overwrite")
        await asyncio.wait_for(self.session.worker, 4)
        await client
        self.assertEqual(outcome["status"], "succeeded")
        self.assertEqual(images, [(640, 480), (1280, 960)])

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_inspect_started_is_sent_once_per_frame(self, decide):
        decide.side_effect = [{"type": "inspect"}, {"type": "finish"}]
        outcome, client = self.inspect_client()
        self.event("input.text.append", text="read small text", event_id="insp-once")
        await asyncio.wait_for(self.session.worker, 4)
        await client
        await asyncio.sleep(0.1)
        started = [e for e in self.events() if e["type"] == "computer.inspect.started"]
        self.assertEqual(len(started), 1)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_inspect_without_detail_frame_times_out_and_continues(self, decide):
        decide.side_effect = [{"type": "inspect"}, {"type": "finish"}]
        outcome, client = self.inspect_client(submit=False)
        self.session.inspect_timeout_s = 0.3
        self.event("input.text.append", text="read small text", event_id="insp-timeout")
        await client
        await self.settle()
        self.assertEqual(outcome["status"], "failed")
        self.assertFalse([e for e in self.events() if e["type"] == "computer.inspect.started"])
        self.assertEqual(decide.await_count, 1)
        self.assertIsNone(self.session.inspect_base_size)
        self.assertEqual(self.session.state, ServerState.IDLE)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_inspect_ignores_detail_frame_older_than_request(self, decide):
        decide.side_effect = [{"type": "inspect"}, {"type": "finish"}]
        self.session.latest = screen("green", 50)
        outcome, client = self.inspect_client(hd_stamp=20)
        self.session.inspect_timeout_s = 0.3
        self.event("input.text.append", text="read small text", event_id="insp-old")
        await client
        await self.settle()
        self.assertEqual(outcome["status"], "failed")
        self.assertFalse([e for e in self.events() if e["type"] == "computer.inspect.started"])

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_nack_during_inspect_drops_pending_detail_frame(self, decide):
        decide.side_effect = [{"type": "inspect"}, {"type": "finish"}]
        self.event("input.text.append", text="read small text", event_id="insp-nack")
        while not any(e["type"] == "computer.commands" for e in self.events()):
            await asyncio.sleep(0.005)
        while self.session.state != ServerState.INSPECTING:
            await asyncio.sleep(0.005)
        self.assertIsNotNone(self.session.inspect_base_size)
        self.session.receive(json.dumps({"type": "computer.input.nack", "kind": "all"}))
        self.assertIsNone(self.session.inspect_base_size)
        self.session.latest = screen("blue", 99, size=(1280, 960))
        await asyncio.sleep(0.1)
        self.assertFalse([e for e in self.events() if e["type"] == "computer.inspect.started"])
        self.assertIsNone(self.session.inspect_frame)

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_failed_inspect_result_stops_waiting_for_detail_frame(self, decide):
        decide.side_effect = [{"type": "inspect"}, {"type": "finish"}]
        self.event("input.text.append", text="read small text", event_id="insp-failed")
        while not any(e["type"] == "computer.commands" for e in self.events()):
            await asyncio.sleep(0.005)
        command = next(e for e in self.events() if e["type"] == "computer.commands")["updates"][0]
        self.event("computer.command.results", results=[
            {"command_id": command["command_id"], "status": "failed", "code": "inspection_timeout"}
        ])
        await self.settle(1.0)
        self.assertEqual(decide.await_count, 1)
        self.assertIsNone(self.session.inspect_command_id)
        self.assertIsNone(self.session.inspect_base_size)
        self.assertFalse([e for e in self.events() if e["type"] == "computer.inspect.started"])

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_inspect_started_follows_frames_received_from_the_track(self, decide):
        from aiortc.mediastreams import MediaStreamError

        decide.side_effect = [{"type": "inspect"}, {"type": "finish"}]
        stamps = {}
        queue = asyncio.Queue()

        class Track:
            kind = "video"

            async def recv(self):
                video = await queue.get()
                if video is None:
                    raise MediaStreamError()
                return video

        def feed(color, stamp, size):
            video = VideoFrame.from_image(Image.new("RGB", size, color))
            stamps[id(video)] = stamp
            queue.put_nowait(video)

        with patch("server.capture_stamp", side_effect=lambda video: stamps[id(video)]), \
                patch("sglang_session.parse_view_sei", return_value=None):
            reader = asyncio.create_task(self.session.consume(Track()))
            feed("green", 5, (640, 480))
            await asyncio.sleep(0.02)
            self.event("input.text.append", text="read small text", event_id="insp-track")
            while not any(e["type"] == "computer.commands" for e in self.events()):
                await asyncio.sleep(0.005)
            command = next(e for e in self.events() if e["type"] == "computer.commands")["updates"][0]
            feed("green", 6, (640, 480))
            feed("green", 7, (1280, 960))
            feed("green", 8, (640, 480))
            feed("green", 9, (1280, 960))
            while not any(e["type"] == "computer.inspect.started" for e in self.events()):
                await asyncio.sleep(0.005)
            self.event("computer.command.results", results=[
                {"command_id": command["command_id"], "status": "succeeded"}
            ])
            await self.settle()
            queue.put_nowait(None)
            await reader
        started = [e["input_video_capture_ntp_ms"] for e in self.events() if e["type"] == "computer.inspect.started"]
        self.assertEqual(started, [7])
        self.assertEqual(decide.await_count, 2)

    async def test_interrupt_drops_pending_inspect(self):
        self.session.begin_inspect("c", self.session.latest)
        self.session.interrupt()
        self.assertIsNone(self.session.inspect_base_size)
        self.assertIsNone(self.session.inspect_command_id)

    def test_confirmed_detail_frame_is_compared_with_its_ordinary_size_only(self):
        base = screen("green", 1)
        detail = screen("green", 9, size=(1280, 960))
        self.session.inspect_detail = (detail, base)
        self.session.latest = detail
        self.assertFalse(self.session.screen_changed(detail))
        self.session.latest = screen("green", 10)
        self.assertFalse(self.session.screen_changed(detail))
        self.session.latest = screen("white", 10)
        self.assertTrue(self.session.screen_changed(detail))
        self.session.latest = screen("green", 10, size=(800, 600))
        self.assertTrue(self.session.screen_changed(detail))
        self.session.latest = screen("green", 10, size=(2560, 480))
        self.assertTrue(self.session.screen_changed(detail))

    def test_unconfirmed_larger_frame_is_changed_when_latest_is_another_size(self):
        frame = screen("green", 9, size=(1280, 960))
        self.session.latest = screen("green", 10)
        self.assertTrue(self.session.screen_changed(frame))

    async def test_nack_enters_interrupted_and_audio_clear_is_accepted(self):
        self.session.speech = "partial"
        self.session.pending_speech_text = "partial"
        self.event("audio_clear")
        self.assertIsNone(self.session.speech)
        self.assertEqual(self.session.pending_speech_text, "")
        self.assertEqual(self.events(), [])
        before = self.session.nack_watermark
        self.session.held_modifiers = ["shift"]
        self.session.receive(json.dumps({
            "type": "computer.input.nack",
            "nack": "NACK user-input scope=all since=19.733800 latest=19.733800",
            "held_modifiers": [],
        }))
        self.assertEqual(self.session.state, ServerState.INTERRUPTED)
        self.assertGreater(self.session.nack_watermark, before)
        self.assertEqual(self.session.held_modifiers, [])
        self.assertEqual(self.session.pending_nack, "NACK user-input scope=all since=19.733800 latest=19.733800")


class FakeResponse:
    def __init__(self, payload):
        self.payload = payload

    async def __aenter__(self):
        return self

    async def __aexit__(self, *args):
        return False

    def raise_for_status(self):
        return None

    async def json(self):
        return self.payload

    async def read(self):
        return b""


class SglangSessionTests(unittest.IsolatedAsyncioTestCase):
    async def test_changed_click_target_is_rechecked_on_new_instruction(self):
        replies = iter(["click 20 20", "click 20 20", "click 50 50"])
        sessions = []

        def post(url, json, allow_redirects):
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": json["session_id"]})
            if url.endswith("/generate"):
                sessions.append(json["session_params"]["id"])
                return FakeResponse({"text": next(replies)})
            return FakeResponse({})

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos", profile="qwen3_omni")
        self.addAsyncCleanup(stream.close)
        image = Image.new("RGB", (80, 80), "green")
        turn = sglang_session.TurnInput(0, 0, 0, [], [], image=image, image_size=image.size, user_text="click green")
        await stream.step(turn, "click green")
        turn.confirmed_commands = ["click"]
        turn.image = Image.new("RGB", image.size, "white")
        turn.image.paste("green", (40, 40, 60, 60))
        action, _ = await stream.step(turn, "click green")
        self.assertEqual(action["x"], 50)
        self.assertEqual(sessions[0], sessions[1])
        self.assertNotEqual(sessions[1], sessions[2])

    async def test_an_unchanged_frame_is_sent_once_per_context(self):
        payloads = []

        def post(url, json, allow_redirects):
            if url.endswith("/generate"):
                payloads.append(json)
                return FakeResponse({"text": "click 500 500"})
            return FakeResponse({})

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos", profile="qwen3_omni", coord_mode="norm1000")
        self.addAsyncCleanup(stream.close)
        image = Image.new("RGB", (80, 60), "green")
        turn = sglang_session.TurnInput(0, 0, 0, [], [], image=image, image_size=image.size, capture_ntp_ms=7,
                                        audio_pcm=bytes(2560))
        for _ in range(2):
            action, _ = await stream.step(turn, "task")
            self.assertEqual((action["x"], action["y"]), (40, 30))
        await stream.close()
        await stream.step(turn, "task")
        self.assertEqual(["image_data" in payload for payload in payloads], [True, False, True])
        self.assertNotIn("Image:", payloads[1]["text"])

    @patch.dict("os.environ", SD_MEDIA_COMPRESSION="1")
    async def test_compressed_media_roundtrip_and_prefill(self):
        sent = []

        def post(url, json, allow_redirects):
            if url.endswith("/generate"):
                sent.append(json)
            return FakeResponse({"session_id": "compressed", "text": "wait"})

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        self.addAsyncCleanup(stream.close)
        image = Image.new("RGB", (1024, 576), "green")
        pcm = b"\x00\x20\x00\x10" * 8000
        turn = sglang_session.TurnInput(0, 0, 0, [], [], image=image, image_size=image.size, audio_pcm=pcm)
        await stream.step(turn, "")
        await stream._prefill_session("other", None, "test", turn)
        self.assertEqual(len(sent), 2)
        for payload in sent:
            encoded = payload["audio_data"][0]
            self.assertLess(len(encoded), len(pcm) // 2)
            with av.open(io.BytesIO(base64.b64decode(encoded.split(",")[1]))) as container:
                self.assertEqual(container.streams.audio[0].codec_context.name, "opus")
                self.assertEqual(sum(frame.samples for frame in container.decode(audio=0)), 48000)
            raw = base64.b64decode(payload["image_data"][0].split(",")[1])
            with Image.open(io.BytesIO(raw)) as decoded:
                self.assertEqual(decoded.size, image.size)
                self.assertEqual(decoded.format, "WEBP")

    async def test_interrupted_turn_finishes_before_the_next_one_starts(self):
        started, finish = asyncio.Event(), asyncio.Event()
        requests = []

        async def reply():
            started.set()
            await finish.wait()
            return {"text": "wait", "meta_info": {"id": "first"}}

        def post(url, json, allow_redirects):
            response = FakeResponse({"session_id": json.get("session_id"), "text": "wait"})
            if url.endswith("/generate"):
                requests.append(json["session_params"])
                if len(requests) == 1:
                    response.json = reply
            return response

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        self.addAsyncCleanup(stream.close)
        turn = sglang_session.TurnInput(0, 0, 0, [], [])
        pending = asyncio.create_task(stream.step(turn, "first"))
        await asyncio.wait_for(started.wait(), 1)
        pending.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await pending
        following = asyncio.create_task(stream.step(turn, "second"))
        await asyncio.sleep(0.01)
        self.assertEqual(len(requests), 1)
        finish.set()
        await following
        self.assertEqual(requests[1], {"id": requests[0]["id"], "rid": "first"})

    async def test_interruption_aborts_the_reply_once_it_has_begun(self):
        requests, events, begin, aborted = [], [], asyncio.Event(), asyncio.Event()

        async def lines():
            meta = {"id": requests[-1]["rid"]}
            await begin.wait()
            yield b"data: " + json.dumps({"text": "text Every", "meta_info": meta}).encode()
            await aborted.wait()
            yield b"data: " + json.dumps({"text": "text Every eve", "meta_info": meta | {"finish_reason": {"type": "abort"}}}).encode()

        def post(url, json, allow_redirects):
            events.append(url.rpartition("/")[2])
            if url.endswith("/abort_request"):
                self.assertEqual(json["rid"], requests[-1]["rid"])
                aborted.set()
            response = FakeResponse({"session_id": json.get("session_id"), "text": "wait"})
            if url.endswith("/generate"):
                requests.append(json)
                if len(requests) == 1:
                    response.content_type, response.content = "text/event-stream", lines()
            return response

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        self.addAsyncCleanup(stream.close)
        turn = lambda text: sglang_session.TurnInput(0, 0, 0, [], [], user_text=text)
        pending = asyncio.create_task(stream.step(turn("mango"), "task", Mock()))
        await asyncio.sleep(0.02)
        pending.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await pending
        await asyncio.sleep(0.05)
        self.assertNotIn("abort_request", events)
        skipped = asyncio.create_task(stream.step(turn("violin"), "task", Mock()))
        await asyncio.sleep(0)
        skipped.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await skipped
        begin.set()
        await stream.step(turn("copper"), "task", Mock())
        self.assertIn("abort_request", events)
        self.assertEqual([word for request in requests for word in ("mango", "violin", "copper") if word in request["text"]],
                         ["mango", "violin", "copper"])
        self.assertEqual(requests[1]["sampling_params"]["max_new_tokens"], 1)
        self.assertEqual(requests[1]["session_params"], {"id": requests[0]["session_params"]["id"], "rid": requests[0]["rid"]})

    async def test_failure_after_an_interruption_opens_a_new_session(self):
        started, finish = asyncio.Event(), asyncio.Event()
        requests = []

        async def fail():
            started.set()
            await finish.wait()
            raise RuntimeError("lost")

        def post(url, json, allow_redirects):
            response = FakeResponse({"session_id": json.get("session_id"), "text": "wait"})
            if url.endswith("/generate"):
                requests.append(json["session_params"]["id"])
                if len(requests) == 1:
                    response.json = fail
            return response

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        self.addAsyncCleanup(stream.close)
        turn = sglang_session.TurnInput(0, 0, 0, [], [])
        pending = asyncio.create_task(stream.step(turn, "first"))
        await asyncio.wait_for(started.wait(), 1)
        pending.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await pending
        finish.set()
        await stream.step(turn, "second")
        self.assertNotEqual(requests[0], requests[1])

    async def test_interrupted_reply_finishes_before_its_session_closes(self):
        started, finish = asyncio.Event(), asyncio.Event()
        closed = []

        async def reply():
            started.set()
            await finish.wait()
            return {"text": "text too late"}

        def post(url, json, allow_redirects):
            if url.endswith("/generate"):
                response = FakeResponse({})
                response.json = reply
                return response
            if url.endswith("/close_session"):
                closed.append(json["session_id"])
            return FakeResponse({"session_id": json.get("session_id")})

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        pending = asyncio.create_task(stream.step(sglang_session.TurnInput(0, 0, 0, [], []), "first"))
        await asyncio.wait_for(started.wait(), 1)
        session = stream.session_id
        pending.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await pending
        await stream.close()
        self.assertEqual(closed, [])
        finish.set()
        await asyncio.wait_for(asyncio.gather(*stream.closing), 1)
        self.assertEqual(closed, [session])

    async def test_unparsed_reply_waits_and_logs_the_reply(self):
        replies = iter(["I will click the button now", "click 500 500"])

        def post(url, json, allow_redirects):
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": json["session_id"]})
            if url.endswith("/generate"):
                return FakeResponse({"text": next(replies)})
            return FakeResponse({})

        stream = sglang_session.SglangStreamSession(Mock(post=post), "windows", coord_mode="norm1000")
        self.addAsyncCleanup(stream.close)
        image = Image.new("RGB", (200, 100), "green")
        turn = sglang_session.TurnInput(0, 0, 0, [], [], image=image, image_size=image.size, user_text="go")
        with self.assertRaises(ValueError):
            sglang_session.parse_model_reply("I will click the button now")
        with self.assertLogs(level="WARNING") as logs:
            action, _ = await stream.step(turn, "go")
        self.assertEqual(action, {"type": "wait"})
        self.assertIn("I will click the button now", logs.output[0])
        action, _ = await stream.step(turn, "go")
        self.assertEqual((action["type"], action["x"], action["y"]), ("click", 100, 50))

    def test_visual_blocks_and_reply_parsing(self):
        self.assertEqual(sglang_session.visual_blocks((1024, 664)), 672)
        self.assertEqual(sglang_session.visual_blocks((1280, 960)), 1200)
        self.assertEqual(sglang_session.parse_model_reply("<SILENT>"), {"type": "wait"})
        self.assertEqual(sglang_session.parse_model_reply(""), {"type": "wait"})
        self.assertEqual(
            sglang_session.parse_model_reply('```json\n{"type":"inspect"}\n```'),
            {"type": "inspect"},
        )
        self.assertEqual(terra.commands({"type": "inspect"}, (640, 480)), [{"type": "computer.inspect"}])

    def test_parse_view_sei(self):
        payload = b"\x76\x8b\xb5\x8b\x6d\x65\x47\x3f\xa6\x8dSVIEW\x01\x02\x01" + (-1).to_bytes(4, "big", signed=True) + (42).to_bytes(4, "big", signed=True)

        class FakeSideData:
            type = Mock()

            def __bytes__(self):
                return payload

        FakeSideData.type.name = "SEI_UNREGISTERED"
        video = Mock(side_data=[FakeSideData()])
        info = sglang_session.parse_view_sei(video)
        self.assertEqual(info, sglang_session.ViewInfo(view=2, cursor=1, x=-1, y=42))

    async def test_streaming_session_incremental_and_rollover(self):
        calls = []

        def post(url, json=None, allow_redirects=False):
            calls.append((url, json))
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": f"sg_{len(calls)}", "success": True})
            if url.endswith("/generate"):
                if len(calls) == 2:
                    return FakeResponse({"text": '{"type":"click","x":10,"y":20}', "meta_info": {"id": "rid_1", "prompt_tokens": 900, "completion_tokens": 12}})
                return FakeResponse({"text": "<SILENT>", "meta_info": {"id": "rid_2", "prompt_tokens": 400, "completion_tokens": 2}})
            return FakeResponse({"success": True})

        http = Mock(post=post)
        stream = sglang_session.SglangStreamSession(
            http,
            "macos",
            base_url="http://127.0.0.1:30000",
            context_limit=1200,
            reset_percent=0.8,
        )
        img = Image.new("RGB", (640, 480), "green")
        turn1 = sglang_session.TurnInput(
            monotonic_s=1.0,
            frame_time_s=0.95,
            rtt_s=0.0,
            held_modifiers=[],
            confirmed_commands=[],
            image=img,
            image_size=(640, 480),
            capture_ntp_ms=100,
            user_text="click green",
        )
        action1, _ = await stream.step(turn1, "click green")
        self.assertEqual(action1, {"type": "click", "x": 10, "y": 20})
        self.assertEqual(calls[0][0], "http://127.0.0.1:30000/open_session")
        self.assertTrue(calls[0][1]["streaming"])
        self.assertIn("[SYSTEM]", calls[1][1]["text"])
        self.assertEqual(calls[1][1]["session_params"]["id"], "sg_1")
        self.assertIsNone(calls[1][1]["session_params"]["rid"])

        turn2 = sglang_session.TurnInput(
            monotonic_s=1.8,
            frame_time_s=1.75,
            rtt_s=0.12,
            held_modifiers=["shift"],
            confirmed_commands=["click"],
            image=img,
            image_size=(640, 480),
            capture_ntp_ms=200,
            receipt_summary="abc:succeeded",
        )
        action2, _ = await stream.step(turn2, "click green")
        self.assertEqual(action2, {"type": "wait"})
        self.assertEqual(stream.rollovers, 1)
        self.assertEqual(calls[2][0], "http://127.0.0.1:30000/close_session")
        self.assertEqual(calls[3][0], "http://127.0.0.1:30000/open_session")
        self.assertIn("User: click green", calls[4][1]["text"])
        self.assertIn("[RECEIPT]", calls[5][1]["text"])
        await stream.close()
        self.assertEqual(calls[-1][0], "http://127.0.0.1:30000/close_session")

    async def test_streaming_session_delta_skips_system_on_turn_two(self):
        calls = []

        def post(url, json=None, allow_redirects=False):
            calls.append((url, json))
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": "sg_keep", "success": True})
            return FakeResponse({"text": '{"type":"wait"}', "meta_info": {"id": f"r{len(calls)}"}})

        http = Mock(post=post)
        stream = sglang_session.SglangStreamSession(http, "macos", context_limit=131072)
        img = Image.new("RGB", (640, 480), "blue")
        base_turn = sglang_session.TurnInput(
            monotonic_s=1.0, frame_time_s=0.95, rtt_s=0.05,
            held_modifiers=[], confirmed_commands=[],
            image=img, image_size=(640, 480), capture_ntp_ms=10,
        )
        await stream.step(base_turn, "watch")
        await stream.step(base_turn, "watch")
        self.assertEqual(stream.rollovers, 0)
        self.assertIn("[SYSTEM]", calls[1][1]["text"])
        self.assertNotIn("[SYSTEM]", calls[2][1]["text"])
        self.assertEqual(calls[2][1]["session_params"]["rid"], "r2")
        fork_reply = await stream.fork("summarize", offset=-1)
        self.assertEqual(fork_reply, '{"type":"wait"}')
        self.assertEqual(calls[3][1]["session_params"]["offset"], -1)
        await stream.close()

    def test_summary_lists_only_what_was_carried_out(self):
        actions = [{"type": kind} for kind in ("click", "wait", "text", "press", "finish")]
        lines = ["click 1 2", "wait", "text " + "a" * 300, "press ENTER", "finish"]
        facts = sglang_session.performed(actions, lines, (True, True, False, True))
        self.assertEqual(facts, ["Done: click 1 2", f"Done: text {'a' * 195}... (305 characters)"])
        self.assertEqual(sglang_session.performed(actions, lines, ()), [])
        turn = sglang_session.TurnInput(0, 0, 0, [], [], user_text="Open A", nack_summary="scope=all")
        self.assertEqual(sglang_session.told(turn), ["User took over the mouse or keyboard.", "User: Open A"])
        self.assertIn("Nothing has happened yet.", sglang_session.compacted_body("", []))

    def compacting(self, slow=None):
        prompts, opened = [], []

        class Slow(FakeResponse):
            async def json(self):
                await slow.wait()
                return self.payload

        def post(url, json=None, allow_redirects=False):
            if url.endswith("/open_session"):
                opened.append(f"sg_{len(opened) + 1}")
                return FakeResponse({"session_id": opened[-1], "success": True})
            if url.endswith("/generate"):
                text = json["text"]
                prompts.append((json["session_params"]["id"], text))
                asked = "[USER_TEXT]" in text and json["sampling_params"]["max_new_tokens"] != 1
                payload = {"text": "click 5 6" if asked else "wait", "meta_info": {"id": f"r{len(prompts)}", "prompt_tokens": 1250, "completion_tokens": 10}}
                return (Slow if slow and asked and "Open B" in text else FakeResponse)(payload)
            return FakeResponse({"success": True})

        return sglang_session.SglangStreamSession(Mock(post=post), "macos", context_limit=2000, reset_percent=0.75), prompts

    def compacting_turn(self, stamp, **fields):
        return sglang_session.TurnInput(stamp, stamp, 0.1, [], [], image=Image.new("RGB", (640, 480), "green"), image_size=(640, 480), capture_ntp_ms=stamp, **fields)

    @patch.dict("os.environ", SD_PROMPT_MODE="compact")
    async def test_a_turn_still_running_when_compaction_ends_reaches_the_new_session(self):
        slow = asyncio.Event()
        stream, prompts = self.compacting(slow)
        await stream.step(self.compacting_turn(1, user_text="Open A"), "Open A")
        running = asyncio.create_task(stream.step(self.compacting_turn(2, user_text="Open B", succeeded=(True,)), "Open B"))
        while not stream.ready_session:
            await asyncio.sleep(0.01)
        slow.set()
        await running
        await stream.step(self.compacting_turn(3, succeeded=(True,)), "Open B")
        moved = [text for sid, text in prompts if sid == "sg_2"]
        self.assertIn("User: Open A\nDone: click 5 6", moved[0])
        self.assertNotIn("User: Open B", moved[0])
        self.assertEqual(sum("[USER_TEXT]\nOpen B" in text and text.endswith("click 5 6") for text in moved), 1)
        self.assertEqual(stream.facts, ["User: Open A", "Done: click 5 6", "User: Open B", "Done: click 5 6"])
        await stream.close()

    @patch.dict("os.environ", SD_PROMPT_MODE="compact")
    async def test_a_failed_or_abandoned_compaction_closes_its_session_and_is_retried(self):
        for abandoned in (True, False):
            stream, _ = self.compacting()
            closed, close_id, prefill, blocked = [], stream._close_id, stream._prefill_session, asyncio.Event()

            async def recorded(sid):
                closed.append(sid)
                await close_id(sid)

            async def broken(*arguments):
                if abandoned:
                    await blocked.wait()
                raise RuntimeError("prefill")

            stream._close_id, stream._prefill_session = recorded, broken
            await stream.step(self.compacting_turn(1, user_text="Open A"), "Open A")
            await stream.step(self.compacting_turn(2, succeeded=(True,)), "Open A")
            await asyncio.sleep(0.01)
            if abandoned:
                await stream.close()
                self.assertEqual(sorted(closed), ["sg_1", "sg_2"])
                continue
            self.assertEqual(closed, ["sg_2"])
            stream._prefill_session = prefill
            stream.estimated_tokens = 1000
            await stream.step(self.compacting_turn(3), "Open A")
            self.assertIsNone(stream.compaction_task)
            self.assertEqual(stream.catchup_queue, [])
            await stream.step(self.compacting_turn(4), "Open A")
            await stream.compaction_task
            self.assertIsNotNone(stream.ready_session)
            await stream.close()

    @patch.dict("os.environ", SD_PROMPT_MODE="compact", SD_ASYNC_COMPACT="0")
    async def test_a_restarted_session_begins_with_what_has_happened(self):
        stream, prompts = self.compacting()
        await stream.step(self.compacting_turn(1, user_text="Open A"), "Open A")
        await stream.step(self.compacting_turn(2, succeeded=(True,)), "Open A")
        self.assertEqual(prompts[1][0], "sg_2")
        self.assertIn("User: Open A\nDone: click 5 6", prompts[1][1])
        self.assertNotIn("click X Y", prompts[2][1])
        self.assertEqual(stream.rollovers, 1)
        await stream.close()

    @patch.dict("os.environ", SD_PROMPT_MODE="compact")
    async def test_async_catchup_compaction_hot_swap(self):
        calls = []
        open_count = 0

        def post(url, json=None, allow_redirects=False):
            nonlocal open_count
            calls.append((url, json))
            if url.endswith("/open_session"):
                open_count += 1
                return FakeResponse({"session_id": f"sg_{open_count}", "success": True})
            if url.endswith("/generate"):
                if "[COMPACTED_SUMMARY]" in json["text"]:
                    return FakeResponse({"text": "", "meta_info": {"id": "rseed", "prompt_tokens": 120, "completion_tokens": 1}})
                if json["sampling_params"].get("max_new_tokens") == 1:
                    return FakeResponse({"text": "", "meta_info": {"id": "rcatch", "prompt_tokens": 220, "completion_tokens": 1}})
                reply = "click 5 6" if "[USER_TEXT]" in json["text"] else "wait"
                return FakeResponse({"text": reply, "meta_info": {"id": f"r{len(calls)}", "prompt_tokens": 1250, "completion_tokens": 10}})
            return FakeResponse({"success": True})

        stream = sglang_session.SglangStreamSession(
            Mock(post=post),
            "macos",
            context_limit=2000,
            reset_percent=0.75,
        )
        img = Image.new("RGB", (640, 480), "green")
        t1 = sglang_session.TurnInput(
            monotonic_s=1.0, frame_time_s=0.95, rtt_s=0.05,
            held_modifiers=[], confirmed_commands=[],
            image=img, image_size=(640, 480), capture_ntp_ms=10, user_text="beat level 1",
        )
        await stream.step(t1, "beat level 1")
        self.assertEqual(stream.session_id, "sg_1")

        t2 = sglang_session.TurnInput(
            monotonic_s=2.0, frame_time_s=1.95, rtt_s=0.05,
            held_modifiers=[], confirmed_commands=[],
            image=img, image_size=(640, 480), capture_ntp_ms=20, succeeded=(True,),
        )
        await stream.step(t2, "beat level 1")
        self.assertEqual(stream.session_id, "sg_1")
        self.assertIsNotNone(stream.compaction_task)
        await stream.compaction_task
        self.assertIsNotNone(stream.ready_session)

        t3 = sglang_session.TurnInput(
            monotonic_s=3.0, frame_time_s=2.95, rtt_s=0.05,
            held_modifiers=[], confirmed_commands=[],
            image=img, image_size=(640, 480), capture_ntp_ms=30,
        )
        await stream.step(t3, "beat level 1")
        self.assertEqual(stream.session_id, "sg_2")
        self.assertEqual(stream.async_swaps, 1)
        self.assertEqual(stream.rollovers, 1)
        gen_texts = [c[1]["text"] for c in calls if c[0].endswith("/generate")]
        for prompt in (gen_texts[0], next(txt for txt in gen_texts if "[COMPACTED_SUMMARY]" in txt)):
            self.assertIn("click X Y", prompt)
        summary = next(txt for txt in gen_texts if "[COMPACTED_SUMMARY]" in txt).partition("[COMPACTED_SUMMARY]\n")[2].partition("<|im_end|>")[0].strip()
        self.assertEqual(summary.split("\n\n")[0], "\n".join([sglang_session.SUMMARY_NOTICE, "User: beat level 1", "Done: click 5 6"]))
        close_ids = [c[1]["session_id"] for c in calls if c[0].endswith("/close_session")]
        self.assertIn("sg_1", close_ids)
        await stream.close()

    async def test_model_profiles_autodetect_and_norm1000_scaling(self):
        calls = []

        def get(url, allow_redirects=False):
            return FakeResponse({"model_path": "openbmb/MiniCPM-o-4_5"})

        def post(url, json=None, allow_redirects=False):
            calls.append((url, json))
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": "sg_auto", "success": True})
            return FakeResponse({"text": '{"type":"click","x":500,"y":250}', "meta_info": {"id": f"ra{len(calls)}"}})

        stream = sglang_session.SglangStreamSession(
            Mock(get=get, post=post),
            "macos",
            profile="auto",
            coord_mode="norm1000",
        )
        img = Image.new("RGB", (1000, 600), "green")
        turn = sglang_session.TurnInput(
            monotonic_s=1.0, frame_time_s=0.95, rtt_s=0.05,
            held_modifiers=[], confirmed_commands=[],
            image=img, image_size=(1000, 600), capture_ntp_ms=10,
            audio_pcm=b"\x00\x10" * 160,
        )
        action, _ = await stream.step(turn, "click center")
        self.assertEqual(stream.profile_name, "minicpm_o")
        self.assertEqual(action, {"type": "click", "x": 500, "y": 150})
        first_payload = calls[1][1]
        self.assertIn("<|im_start|>system", first_payload["text"])
        self.assertIn("(<image>./</image>)", first_payload["text"])
        self.assertIn("(<audio>./</audio>)", first_payload["text"])
        self.assertEqual(first_payload["sampling_params"]["stop"], ["<|im_end|>"])

        await stream.step(turn, "click center")
        second_payload = calls[2][1]
        self.assertNotIn("<|im_start|>system", second_payload["text"])
        self.assertTrue(second_payload["text"].startswith("<|im_end|>\n<|im_start|>user\n"))
        self.assertEqual(sglang_session.detect_profile_name("Qwen/Qwen3-Omni-30B-A3B-Instruct"), "qwen3_omni")
        self.assertEqual(sglang_session.detect_profile_name("Qwen/Qwen2.5-VL-7B-Instruct"), "qwen_vl")
        self.assertEqual(sglang_session.detect_profile_name("google/gemma-4-12b-it"), "gemma4")
        self.assertEqual(sglang_session.detect_profile_name("microsoft/Phi-4-multimodal-instruct"), "phi4mm")
        await stream.close()

    async def test_offer_answers_bidirectional_opus_when_client_offers_sendrecv(self):
        client = RTCPeerConnection(RTCConfiguration(iceServers=[]))
        self.addAsyncCleanup(client.close)
        client.createDataChannel("", negotiated=True, id=0)
        client.addTransceiver("video", direction="sendonly")
        client.addTransceiver("audio", direction="sendrecv")
        await client.setLocalDescription(await client.createOffer())

        body = {
            "session": {"type": "skydive", "computer": {"platform": "windows"}},
            "transport": {"type": "webrtc", "dcid": 0, "sdp": client.localDescription.sdp},
        }
        peers = set()
        request = Mock(
            headers={},
            content_type="application/json",
            host="127.0.0.1:8790",
            app={HTTP: None, PEERS: peers},
            json=AsyncMock(return_value=body),
        )
        response = await offer(request)
        session, = peers
        self.addAsyncCleanup(session.close)
        sdp = json.loads(response.body)["transport"]["sdp"]

        audio_lines = []
        in_audio = False
        for raw in sdp.splitlines():
            line = raw.strip()
            if line.startswith("m="):
                in_audio = line.startswith("m=audio ")
            if in_audio:
                audio_lines.append(line)

        self.assertIn("a=sendrecv", audio_lines)
        self.assertTrue(any("opus/48000/2" in line.lower() for line in audio_lines))
        self.assertFalse(remote_audio_sendrecv("v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=sendonly\r\n"))

    def test_compact_dsl_covers_all_official_computer_commands(self):
        cases = [
            ("click 500 250", [{"type": "computer.move", "x": {"absolute": 500}, "y": {"absolute": 250}}, {"type": "computer.click", "button": "left"}]),
            ("rclick 100 200", [{"type": "computer.move", "x": {"absolute": 100}, "y": {"absolute": 200}}, {"type": "computer.click", "button": "right"}]),
            ("mclick 100 200", [{"type": "computer.move", "x": {"absolute": 100}, "y": {"absolute": 200}}, {"type": "computer.click", "button": "middle"}]),
            ("move 300 400", [{"type": "computer.move", "x": {"absolute": 300}, "y": {"absolute": 400}}]),
            ("drag 10 20 300 400", [
                {"type": "computer.move", "x": {"absolute": 10}, "y": {"absolute": 20}},
                {"type": "computer.drag", "button": "left"},
                {"type": "computer.move", "x": {"absolute": 300}, "y": {"absolute": 400}},
                {"type": "computer.release"},
            ]),
            ("scroll 400 300 -120", [{"type": "computer.move", "x": {"absolute": 400}, "y": {"absolute": 300}}, {"type": "computer.scroll", "dy": -120}]),
            ("scroll 400 300 40 -120", [{"type": "computer.move", "x": {"absolute": 400}, "y": {"absolute": 300}}, {"type": "computer.scroll", "dy": -120, "dx": 40}]),
            ("press CTRL+L", [{"type": "computer.press", "key": "CTRL+L"}]),
            ("hotkey spotlight", [{"type": "computer.hotkey", "name": "spotlight"}]),
            ("hold shift", [{"type": "computer.hold", "key": "shift"}]),
            ("release shift", [{"type": "computer.release"}]),
            ("release", [{"type": "computer.release"}]),
            ("text hello world", [{"type": "computer.text", "text": "hello world"}]),
            ("confirm 500 500 3000 Place order", [{"type": "computer.confirm", "at": [500, 500], "ms": 3000, "action": "Place order"}]),
            ("sleep 500", [{"type": "computer.sleep", "ms": 500}]),
            ("inspect", [{"type": "computer.inspect"}]),
            ("dclick 500 250", [
                {"type": "computer.move", "x": {"absolute": 500}, "y": {"absolute": 250}},
                {"type": "computer.click", "button": "left"},
                {"type": "computer.click", "button": "left"},
            ]),
            ("say 好的，马上", [{"type": "computer.ink", "tool": "text1", "points": ["50,83"], "text": "好的，马上"}]),
            ("label 10 20 Click here", [{"type": "computer.ink", "tool": "text1", "points": ["10,20"], "text": "Click here"}]),
            ("box 300 400 100 200", [{"type": "computer.box", "from": [100, 200], "to": [300, 400]}]),
            ("circle 100 200 300 320", [{"type": "computer.circle", "center": [200, 260], "radius": 60}]),
            ("line 300 400 100 200", [{"type": "computer.line", "from": [300, 400], "to": [100, 200]}]),
            ("stroke 1 2 3 4 5 6", [{"type": "computer.ink", "tool": "pen", "color": "red", "size": 3, "points": ["1,2", "3,4", "5,6"]}]),
            ("clear", [{"type": "computer.annotations.clear"}]),
            ("wait", []),
            ("<SILENT>", []),
            ("finish", [{"type": "computer.stop"}]),
        ]
        for dsl, expected in cases:
            with self.subTest(dsl=dsl):
                action = sglang_session.parse_model_reply(dsl)
                self.assertEqual(terra.commands(action, (1000, 1000)), expected)
        if CORE.exists():
            for command in (command for _, expected in cases for command in expected):
                with self.subTest(command=command):
                    self.assertIn("ok", core_reply(command))

    @unittest.skipUnless(CORE.exists(), "core library not built")
    def test_a_stroke_looks_like_a_red_line(self):
        command, = terra.commands(sglang_session.parse_model_reply("stroke 1 2 300 4 5 600"), (1000, 1000))
        line = core_reply({"type": "computer.polyline", "points": [[1, 2], [300, 4], [5, 600]]})["ok"]
        ink = core_ink(command)
        self.assertEqual({key: ink[key] for key in ("shape", "points", "stroke", "fill")},
                         {key: line[key] for key in ("shape", "points", "stroke", "fill")})

    @unittest.skipUnless(CORE.exists(), "core library not built")
    def test_a_long_reply_wraps_on_the_client(self):
        command, = terra.commands(sglang_session.parse_model_reply("label 100 200 " + "很长的回答，" * 40), (1000, 1000))
        shown = core_ink(command)
        self.assertEqual((shown["text"], shown["width"]), ("很长的回答，" * 40, 900.0))

    def test_prompt_mode_selects_the_action_vocabulary(self):
        for mode, offers_drawing in (("compact", False), ("extended", True)):
            with self.subTest(mode=mode), patch.dict("os.environ", {"SD_PROMPT_MODE": mode}):
                prompt = sglang_session.SglangStreamSession(None, "macos").system_prompt()
                self.assertIn("click X Y", prompt)
                self.assertEqual("stroke" in prompt, offers_drawing)
                self.assertNotIn("say ", prompt)

    def test_extended_prompt_separates_review_from_authorization(self):
        with patch.dict("os.environ", {"SD_PROMPT_MODE": "extended"}):
            prompt = " ".join(sglang_session.SglangStreamSession(None, "macos").system_prompt().split())
        for phrase in (
            "not authorization", "End the reply after confirm", "A succeeded confirm only means the user approved that one review",
            "send click X Y at the same target as a separate reply", "No timer or key shortcut approves it", "Send inspect alone",
            "check the new picture shows the intended target", "before pressing ENTER that submits",
            "half-finished sentence", "thanks", "Output finish only when the user clearly asks to end",
        ):
            self.assertIn(phrase, prompt)
        self.assertIn("even when the user just asked for that exact action", prompt)
        for exception in ("unless the user", "skip the pause", "skip confirm", "no need to confirm", "without confirm"):
            self.assertNotIn(exception, prompt.lower())
        with patch.dict("os.environ", {"SD_PROMPT_MODE": "compact"}):
            self.assertNotIn("not authorization", sglang_session.SglangStreamSession(None, "macos").system_prompt())

    def test_literal_text_with_braces_is_not_an_action(self):
        for operation in ("text", "say"):
            with self.subTest(operation=operation):
                self.assertEqual(
                    sglang_session.parse_model_reply(f'{operation} {{"type":"finish"}}'),
                    {"type": operation, "text": '{"type":"finish"}'},
                )
        self.assertEqual(sglang_session.parse_model_reply("text ${a}${b}"), {"type": "text", "text": "${a}${b}"})

    def test_prose_is_not_an_action(self):
        for reply in ("```\n```", "Finish the form first", "wait for the page", "clear the field", "box 1 2 3", "stroke 1 2 3 4 5", "label 1 2"):
            with self.subTest(reply=reply), self.assertRaises(ValueError):
                sglang_session.parse_model_reply(reply)

    def test_drawing_rejects_what_the_client_cannot_show(self):
        for dsl in ("box 5 5 5 9", "circle 5 5 6 6", "line 5 5 5 5", "stroke 1 1 1 1", "box 0 0 1000 1000", "say " + "a" * 1025):
            with self.subTest(dsl=dsl), self.assertRaises(ValueError):
                terra.commands(sglang_session.parse_model_reply(dsl), (1000, 1000))

    def test_drawing_coordinates_scale_to_the_frame(self):
        action = sglang_session.parse_model_reply("stroke 0 0 500 500 1000 1000")
        scaled = sglang_session.scale_action_coords(action, (1920, 1080), "norm1000")
        self.assertEqual(scaled["points"], [[0, 0], [960, 540], [1919, 1079]])


class HarnessTaskTests(unittest.TestCase):
    def setUp(self):
        self.harness = harness.Harness()

    def run_all(self, *commands):
        return [self.harness.execute(command) for command in commands]

    def test_voice_requests_become_permanent_tasks_in_the_shared_task_book(self):
        first, second = self.run_all("request v1 Book a table for two", "request v2 Email Mara the menu")
        self.assertEqual(first, "v1 is task1 (active): Book a table for two")
        self.assertEqual(second, "v2 is task2 (active): Email Mara the menu")
        self.assertEqual([(task.id, task.state) for task in self.harness.book.open_tasks()], [(2, "active"), (1, "queued")])
        self.assertEqual(self.harness.execute("request v1 Book a table for four"), "v1 is task1; summary updated")
        self.assertEqual(self.harness.book.tasks[1].request, "Book a table for four")
        self.assertEqual(self.harness.execute("title v2 Menu email"), "task2 title: Menu email")
        self.assertEqual(self.harness.execute("activate #1").split("\n"),
                         ["task1 active (voice v1 in window1): Book a table for four", 'task2 queued (voice v2 in window1) "Menu email": Email Mara the menu'])
        self.assertEqual(self.harness.execute("stop task1 success").split("\n")[0], "task1 done success (voice v1 in window1): Book a table for four")
        self.assertEqual(self.harness.book.active_id, 2)
        self.assertEqual(self.harness.execute("stop 2"), 'task2 done (voice v2 in window1) "Menu email": Email Mara the menu')
        self.assertIn("task1 done success", self.harness.execute("tasks done"))
        self.assertEqual(self.harness.execute("stop task2"), "error: task2 not open")
        self.assertEqual(self.harness.execute("request task1 Again"), "error: usage: request vNUMBER SUMMARY")

    def test_voice_aliases_end_with_their_window(self):
        self.run_all("request v1 Rename the report")
        self.harness.new_window()
        self.assertEqual(self.harness.book.window, 2)
        self.assertIn("v1 is not a voice request in window2", self.harness.execute("stop v1 success"))
        self.assertEqual(self.harness.execute("stop task1 success"), "task1 done success (voice v1 in window1): Rename the report")
        self.assertEqual(self.harness.execute("request v1 Print it"), "v1 is task2 (active): Print it")

    def test_tasks_filters_and_pages(self):
        self.run_all(*(f"request v{index} Errand number {index}" for index in range(1, 6)))
        self.run_all("stop task5 success")
        page = self.harness.execute("tasks queued limit 2")
        self.assertEqual(page.split("\n")[-1], "more: cursor task3")
        self.assertNotIn("task5", page)
        rest = self.harness.execute("tasks queued limit 2 cursor task3")
        self.assertEqual(rest.split("\n"), ["task4 queued (voice v4 in window1): Errand number 4"])
        self.assertEqual(self.harness.execute("tasks active"), "task1 active (voice v1 in window1): Errand number 1")
        self.assertEqual(self.harness.execute("tasks after task4 before task6"), "task5 done success (voice v5 in window1): Errand number 5")
        self.assertIn("task4", self.harness.execute("tasks number 4"))
        self.assertEqual(self.harness.execute("tasks -- limit"), "no tasks")
        self.assertTrue(self.harness.execute("tasks limit x").startswith("error: limit needs a whole number"))

    def test_task_shows_its_notes_and_files(self):
        self.run_all("request v1 Plan the trip", "title task1 Trip", "write /notes/task1.md Flights first", "request v2 Call mum", "activate task1")
        shown = self.harness.execute("task task1 2").split("\n")
        self.assertEqual(shown[0], 'task1 active (voice v1 in window1) "Trip": Plan the trip')
        self.assertIn("notes (2 of 3):", shown)
        self.assertEqual(shown[-1], "files: /notes/task1.md")
        self.assertTrue(self.harness.execute("task task9").startswith("error: no task9"))
        self.assertTrue(self.harness.execute("task bogus").startswith("error: expected taskN or vN"))

    def test_harness_lines_do_not_change_extended_parsing(self):
        self.assertEqual(tasks.parse_line("request v1 Book it"), {"type": "task", "op": "request", "text": "v1 Book it"})
        self.assertIsNone(tasks.parse_line("title task1 Trip"))
        self.assertEqual(tasks.parse_line("request v1 Book it", harness=True), {"type": "task", "op": "request", "text": "Book it", "voice": "v1"})
        self.assertEqual(tasks.parse_line("stop task3 success", harness=True), {"type": "task", "op": "finish", "success": True, "task_id": 3})
        self.assertIsNone(tasks.parse_line("stop", harness=True))
        self.assertIsNone(tasks.parse_line("stop task1 maybe", harness=True))


class HarnessFileTests(unittest.TestCase):
    def setUp(self):
        self.harness = harness.Harness()

    def test_write_read_and_append(self):
        self.assertEqual(self.harness.execute("write notes/a.md first line"), "wrote /notes/a.md (11 bytes)")
        self.harness.execute("append /notes/a.md second line")
        self.harness.execute("append /notes/./b/../a.md third line")
        self.assertEqual(self.harness.files["/notes/a.md"], "first line\nsecond line\nthird line\n")
        self.assertEqual(self.harness.execute("read /notes/a.md offset -2"), "2: second line\n3: third line\n(lines 2-3 of 3)")
        self.assertEqual(self.harness.execute("read /notes/a.md offset 1 limit 1"), "2: second line\n(lines 2-2 of 3)")
        self.assertEqual(self.harness.execute("write /empty.md"), "wrote /empty.md (0 bytes)")
        self.assertEqual(self.harness.execute("read /empty.md"), "/empty.md is empty")
        self.assertTrue(self.harness.execute("read /missing.md").startswith("error: no file"))

    def test_paths_stay_under_root(self):
        for path in ("/../etc/passwd", "a/../../b", "..", "bad\x00name"):
            with self.subTest(path=path):
                self.assertTrue(self.harness.execute(f"write {path} x").startswith("error:"))
        self.assertEqual(harness.normalize("a//b/./c/../d"), "/a/b/d")
        self.assertEqual(self.harness.files, {})

    def test_files_and_directories_do_not_overlap(self):
        self.harness.execute("write /a/b.md x")
        self.assertIn("is a directory", self.harness.execute("write /a y"))
        self.assertIn("is a file", self.harness.execute("write /a/b.md/c y"))

    def test_byte_caps(self):
        self.assertIn("would exceed", self.harness.execute("write /big.md " + "x" * harness.FILE_BYTES))
        with patch.object(harness, "TOTAL_BYTES", 30):
            self.harness.execute("write /one.md " + "x" * 20)
            self.assertIn("in total", self.harness.execute("write /two.md " + "x" * 20))
        with patch.object(harness, "MOST_FILES", 1):
            self.assertIn("more than 1 files", self.harness.execute("write /three.md x"))
        self.assertEqual(sorted(self.harness.files), ["/one.md"])

    def test_list_and_search(self):
        for command in ("write /notes/task1.md limit reached at step 4", "write /notes/deep/task2.md Mara wants limit 3",
                        "write /todo.md nothing"):
            self.harness.execute(command)
        self.assertEqual(self.harness.execute("list"), "/notes/\n/todo.md (8 bytes)")
        self.assertEqual(self.harness.execute("list /notes"), "/notes/deep/\n/notes/task1.md (24 bytes)")
        self.assertEqual(self.harness.execute("list /notes recursive"), "/notes/deep/task2.md (19 bytes)\n/notes/task1.md (24 bytes)")
        self.assertTrue(self.harness.execute("list /nothing").startswith("error: no directory"))
        self.assertEqual(self.harness.execute("search /notes -- limit"),
                         "/notes/deep/task2.md:1: Mara wants limit 3\n/notes/task1.md:1: limit reached at step 4")
        self.assertEqual(self.harness.execute("search / limit 1 chars 10 limit"), "/notes/deep/task2.md:1: ...ts limit 3\n(1 more matches)")
        self.assertEqual(self.harness.execute("search /notes MARA"), "/notes/deep/task2.md:1: Mara wants limit 3")
        self.assertEqual(self.harness.execute("search / nobody"), "no matches")

    def test_patch_adds_updates_moves_and_deletes(self):
        self.harness.execute("write /notes/plan.md # Plan")
        self.harness.execute("append /notes/plan.md - [ ] book flights")
        self.harness.execute("append /notes/plan.md - [ ] book hotel")
        self.harness.execute("write /old.md stale")
        patch_text = "\n".join([
            "patch *** Begin Patch",
            "*** Add File: /notes/log.md",
            "+window1: searched flights",
            "*** Update File: /notes/plan.md",
            "*** Move to: /notes/trip.md",
            "@@ # Plan",
            "-- [ ] book flights",
            "+- [x] book flights",
            " - [ ] book hotel",
            "+- [ ] rent a car",
            "*** Delete File: /old.md",
            "*** End Patch",
        ])
        self.assertEqual(self.harness.execute(patch_text), "A /notes/log.md\nM /notes/plan.md -> /notes/trip.md\nD /old.md")
        self.assertEqual(self.harness.files["/notes/trip.md"], "# Plan\n- [x] book flights\n- [ ] book hotel\n- [ ] rent a car\n")
        self.assertEqual(self.harness.files["/notes/log.md"], "window1: searched flights\n")
        self.assertNotIn("/old.md", self.harness.files)
        self.assertEqual(self.harness.pending[-1].split("\n")[0], "> patch *** Begin Patch (12 lines)")

    def test_failed_patch_changes_nothing(self):
        self.harness.execute("write /a.md one")
        before = dict(self.harness.files)
        broken = "patch\n*** Begin Patch\n*** Add File: /b.md\n+new\n*** Update File: /a.md\n@@\n-two\n+three\n*** End Patch"
        self.assertIn("did not match /a.md", self.harness.execute(broken))
        self.assertEqual(self.harness.files, before)
        for text in ("patch *** Begin Patch\n*** Add File: /a.md\n+x\n*** End Patch", "patch *** Begin Patch\n*** Frob File: /a.md\n*** End Patch",
                     "patch *** Begin Patch\n*** Add File: /c.md\n+x", "patch *** Begin Patch\n*** Add File: /c.md\nx\n*** End Patch"):
            with self.subTest(text=text):
                self.assertTrue(self.harness.execute(text).startswith("error:"))
        self.assertEqual(self.harness.files, before)

    def test_units_keep_a_patch_together(self):
        reply = "write /a.md x\npatch *** Begin Patch\n*** Add File: /b.md\n+y\n*** End Patch\nclick 1 2"
        self.assertEqual(harness.units(reply), ["write /a.md x", "patch *** Begin Patch\n*** Add File: /b.md\n+y\n*** End Patch", "click 1 2"])
        self.assertEqual(len(harness.units("Patch\n*** Begin Patch\n*** Add File: /b.md\n+y\n*** End Patch")), 1)
        self.assertEqual(self.harness.execute("Patch\n*** Begin Patch\n*** Add File: /c.md\n+y\n*** End Patch"), "A /c.md")
        self.assertTrue(harness.is_local("history items"))
        self.assertFalse(harness.is_local("click 1 2"))


class HarnessHistoryTests(unittest.TestCase):
    def setUp(self):
        self.harness = harness.Harness()
        self.harness.record("user", "speech", "Remind me to water the plants")
        self.harness.execute("request v1 Water the plants")
        self.harness.record("assistant", "reply", "click 1 2\nwait")
        self.harness.new_window()
        self.harness.record("user", "text", "What did I ask before?\nSecond line")

    def test_items_have_stable_references(self):
        self.assertEqual([item.ref for item in self.harness.items[:2]], ["session1/window1/item000001", "session1/window1/item000002"])
        self.assertEqual(self.harness.items[-1].ref, "session1/window2/item000006")
        self.assertEqual(self.harness.items[-1].task, "task1")
        self.assertEqual(self.harness.execute("history windows"),
                         "session1/window2 items 000005-000006 (current)\nsession1/window1 items 000001-000004")
        self.assertEqual(self.harness.execute("history windows ascending limit 1"), "session1/window1 items 000001-000004\n(1 more windows)")

    def test_items_filter_and_page(self):
        listed = self.harness.execute("history items window1 role user,assistant type speech,reply")
        self.assertEqual(listed.split("\n"), ["session1/window1/item000004 assistant/reply task1: click 1 2 (+1 lines)",
                                              "session1/window1/item000001 user/speech: Remind me to water the plants"])
        self.assertNotIn("(+", self.harness.execute("history items session1/window2 type text lines 2"))
        self.assertEqual(self.harness.execute("history items window2 type text lines 2").split("\n")[1], "  Second line")
        page = self.harness.execute("history items ascending limit 2")
        self.assertEqual(page.split("\n")[-1], "more: cursor session1/window1/item000002")
        after = self.harness.execute("history items ascending limit 1 cursor session1/window1/item000002")
        self.assertTrue(after.startswith("session1/window1/item000003 tool/result task1: v1 is task1"))
        self.assertEqual(self.harness.execute("history items task1 type speech"), "no items")
        self.assertIn("water the plants", self.harness.execute("history items session1 PLANTS").lower())
        self.assertEqual(self.harness.execute("history items session2"), "no items")

    def test_item_text_shows_everything(self):
        self.assertEqual(self.harness.execute("history item session1/window1/item000004 text"),
                         "session1/window1/item000004 assistant/reply task1\nclick 1 2\nwait")
        self.assertIn("it is session1/window1/item000001", self.harness.execute("history item session1/window2/item000001 text"))
        self.assertTrue(self.harness.execute("history item item000099 text").startswith("error: no item"))
        self.assertTrue(self.harness.execute("history item item000001").startswith("error: history item REF text"))

    def test_window_reset_body_lists_tasks_and_notes(self):
        self.harness.execute("write /notes/task1.md water twice a week")
        body = self.harness.window_reset_body("Help me", ["User: Help me", "Done: click 1 2"], 3)
        self.assertIn("This is session1/window3. Window2 ended at session1/window2/item", body)
        self.assertIn("[TASKS]\ntask1 active (voice v1 in window1): Water the plants", body)
        self.assertIn("[NOTES]\n/notes/task1.md (19 bytes)", body)
        self.assertIn("[RECENT]\nEverything listed here has already happened. Do not repeat it.\nUser: Help me\nDone: click 1 2", body)
        self.assertIn("vN", harness.RESET_NOTICE.replace("v1", "vN"))


class HarnessStreamTests(unittest.IsolatedAsyncioTestCase):
    def harness_stream(self, replies, context_limit=100000, **settings):
        prompts, opened = [], []
        replies = iter(replies)

        def post(url, json=None, allow_redirects=False):
            if url.endswith("/open_session"):
                opened.append(f"sg_{len(opened) + 1}")
                return FakeResponse({"session_id": opened[-1], "success": True})
            if url.endswith("/generate"):
                prompts.append((json["session_params"]["id"], json["text"], "image_data" in json, "audio_data" in json))
                if json["sampling_params"]["max_new_tokens"] == 1:
                    return FakeResponse({"text": "", "meta_info": {"id": "seed", "prompt_tokens": 100, "completion_tokens": 1}})
                return FakeResponse({"text": next(replies), "meta_info": {"id": f"r{len(prompts)}", "prompt_tokens": 1250, "completion_tokens": 10}})
            return FakeResponse({"success": True})

        with patch.dict("os.environ", SD_PROMPT_MODE="harness", **settings):
            stream = sglang_session.SglangStreamSession(Mock(post=post), "macos", context_limit=context_limit, reset_percent=0.75)
        self.addAsyncCleanup(stream.close)
        return stream, prompts

    def turn(self, stamp, **fields):
        return sglang_session.TurnInput(stamp, stamp, 0.1, [], [], image=Image.new("RGB", (640, 480), "green"),
                                        image_size=(640, 480), capture_ntp_ms=stamp, **fields)

    def test_prompt_modes_keep_their_vocabulary(self):
        for mode, offered in (("compact", False), ("extended", False), ("json", False), ("harness", True)):
            with self.subTest(mode=mode), patch.dict("os.environ", SD_PROMPT_MODE=mode):
                stream = sglang_session.SglangStreamSession(None, "macos")
                prompt = stream.system_prompt()
                self.assertEqual("*** Begin Patch" in prompt, offered)
                self.assertEqual(stream.harness is not None, offered)
        prompt = sglang_session.HARNESS_ACTION_PROMPT
        self.assertTrue(prompt.startswith(sglang_session.EXTENDED_ACTION_PROMPT))
        for phrase in ("request vNUMBER SUMMARY", "stop TASK [success]", "history item REF text", "session<S>/window<W>/item<NNNNNN>",
                       "[WINDOW_RESET]", "vN aliases end with their window", "*** Move to: PATH", "negative offset counts from the end"):
            self.assertIn(phrase, prompt)

    async def test_server_commands_run_locally_and_the_model_sees_their_results(self):
        stream, prompts = self.harness_stream([
            "write /notes/task1.md started\nread /notes/task1.md",
            "click 500 500",
        ])
        action, _ = await stream.step(self.turn(1, speech_text="Rename the report"), "Rename the report")
        self.assertEqual(action["type"], "click")
        self.assertEqual(len(prompts), 2)
        followup = prompts[1][1]
        self.assertIn("[HARNESS]\n> write /notes/task1.md started\nwrote /notes/task1.md (8 bytes)", followup)
        self.assertIn("> read /notes/task1.md\n1: started\n(lines 1-1 of 1)", followup)
        self.assertNotIn("[VISION]", followup)
        self.assertFalse(prompts[1][2])
        kinds = [(item.role, item.kind) for item in stream.harness.items]
        self.assertEqual(kinds[:2], [("user", "speech"), ("user", "screen")])
        self.assertIn(("assistant", "reply"), kinds)
        self.assertEqual(stream.harness.pending, [])

    async def test_task_changes_go_to_the_server_in_order(self):
        stream, prompts = self.harness_stream(["request v1 Rename the report\nwrite /notes/task1.md started", "wait"])
        listener = Mock()
        action, _ = await stream.step(self.turn(1, speech_text="Rename the report"), "Rename the report", listener)
        self.assertEqual(action, {"type": "task", "op": "request", "text": "Rename the report", "voice": "v1"})
        self.assertEqual(len(prompts), 1)
        self.assertEqual(stream.harness.book.tasks, {})
        stream.harness.apply(action)
        await stream.step(self.turn(2), "Rename the report")
        self.assertIn("> write /notes/task1.md started\nwrote /notes/task1.md (8 bytes)\n\n> request v1 Rename the report\n"
                      "v1 is task1 (active): Rename the report", prompts[1][1])

    async def test_results_after_desktop_commands_wait_for_the_next_turn(self):
        stream, prompts = self.harness_stream(["click 1 2\nappend /log.md clicked", "wait"])
        action, _ = await stream.step(self.turn(1, user_text="go"), "go")
        self.assertEqual(action["type"], "click")
        self.assertEqual(len(prompts), 1)
        await stream.step(self.turn(2, succeeded=(True,)), "go")
        self.assertIn("[HARNESS]\n> append /log.md clicked\nappended to /log.md (8 bytes)", prompts[1][1])

    async def test_a_patch_block_is_one_server_command(self):
        stream, prompts = self.harness_stream([
            "write /notes/a.md one\npatch *** Begin Patch\n*** Update File: /notes/a.md\n@@\n-one\n+two\n*** End Patch\ntext typed",
        ])
        listener = Mock()
        action, _ = await stream.step(self.turn(1, user_text="go"), "go", listener)
        self.assertEqual(action, {"type": "text", "text": "typed"})
        self.assertEqual(stream.harness.files["/notes/a.md"], "two\n")
        self.assertEqual([call.args[0]["type"] for call in listener.add.call_args_list], ["text"])

    async def test_a_follow_up_reaches_the_listener_without_a_wait_in_front(self):
        stream, prompts = self.harness_stream(["write /a.md x", "click 1 2\nfinish"])
        listener = Mock()
        action, _ = await stream.step(self.turn(1, user_text="go"), "go", listener)
        self.assertEqual(action["type"], "click")
        self.assertEqual([call.args[0]["type"] for call in listener.add.call_args_list], ["click", "finish"])

    async def test_server_commands_after_a_boundary_still_run(self):
        for reply in ("finish\nappend /log.md done", "confirm 1 2 5000 Send\nappend /log.md done", "wait\nappend /log.md done"):
            with self.subTest(reply=reply):
                stream, _ = self.harness_stream([reply])
                await stream.step(self.turn(1, user_text="go"), "go")
                self.assertEqual(stream.harness.files, {"/log.md": "done\n"})
                self.assertEqual(stream.reader.cut, "")

    async def test_results_survive_a_failed_turn(self):
        stream, _ = self.harness_stream(["click 1 2\nwrite /a.md x"])
        await stream.step(self.turn(1, user_text="go"), "go")
        with self.assertRaises(RuntimeError):
            await stream.step(self.turn(2, succeeded=(True,)), "go")
        self.assertEqual(stream.harness.pending, ["> write /a.md x\nwrote /a.md (2 bytes)"])

    async def test_local_follow_ups_are_limited(self):
        stream, prompts = self.harness_stream(["tasks"] * 10, SD_HARNESS_LOCAL_TURNS="2")
        action, _ = await stream.step(self.turn(1, user_text="go"), "go")
        self.assertEqual(action, {"type": "wait"})
        self.assertEqual(len(prompts), 3)
        self.assertEqual(len(stream.harness.pending), 1)

    async def test_window_reset_keeps_tasks_and_notes(self):
        stream, prompts = self.harness_stream([
            "write /notes/task1.md filled name",
            "click 5 6",
            "read /notes/task1.md",
            "wait",
        ], SD_ASYNC_COMPACT="0")
        await stream.step(self.turn(1, speech_text="Fill in the form"), "Fill in the form")
        stream.harness.execute("request v1 Fill in the form")
        self.assertEqual(stream.harness.book.voices, {"v1": 1})
        stream.estimated_tokens = 90000
        await stream.step(self.turn(2, succeeded=(True,)), "Fill in the form")
        self.assertEqual((stream.rollovers, stream.harness.window, stream.harness.book.window, stream.harness.book.voices), (1, 2, 2, {}))
        seed = next(text for sid, text, *_ in prompts if sid == "sg_2")
        self.assertIn("[WINDOW_RESET]\nThis is session1/window2. Window1 ended at session1/window1/item", seed)
        self.assertIn("task1 active (voice v1 in window1): Fill in the form", seed)
        self.assertIn("/notes/task1.md (12 bytes)", seed)
        self.assertNotIn("[COMPACTED_SUMMARY]", seed)
        self.assertIn("v1 is not a voice request in window2", stream.harness.execute("stop v1 success"))
        self.assertIn("1: filled name", prompts[-1][1])
        self.assertEqual(stream.harness.items[-1].window, 2)

    async def test_catch_up_drops_old_pictures_and_sound(self):
        stream, prompts = self.harness_stream(["click 5 6", "write /b.md Open B\nclick 1 2", "wait", "wait"])
        await stream.step(self.turn(1, user_text="Open A", audio_pcm=bytes(3200)), "Open A")
        stream.estimated_tokens = 80000
        await stream.step(self.turn(2, succeeded=(True,), audio_pcm=bytes(3200)), "Open A")
        self.assertIsNotNone(stream.compaction_task)
        await stream.compaction_task
        await stream.step(self.turn(3), "Open A")
        replays = [entry for entry in prompts if entry[0] == "sg_2"]
        self.assertIn("[WINDOW_RESET]", replays[0][1])
        self.assertTrue(all(not image and not audio for _, _, image, audio in replays[:-1]))
        self.assertTrue(replays[-1][2])
        self.assertEqual((stream.async_swaps, stream.harness.window), (1, 2))
        self.assertIn("No files.", replays[0][1])
        self.assertIn("[HARNESS]\n> tasks and files after the window reset\nNo active or queued tasks.\n/b.md (7 bytes)", replays[-1][1])

    async def test_a_reopened_session_starts_a_new_window(self):
        stream, prompts = self.harness_stream(["write /sort.md photos\nwait", "wait", "wait"])
        await stream.step(self.turn(1, user_text="Sort photos"), "Sort photos")
        await stream.close()
        await stream.step(self.turn(2), "Sort photos")
        self.assertEqual(stream.harness.window, 2)
        self.assertIn("[WINDOW_RESET]\nThis is session1/window2.", prompts[-1][1])
        self.assertNotIn("[TASK]\nSort photos\n\n[CLOCK]", prompts[-1][1])

    async def test_other_modes_do_not_run_server_commands(self):
        for mode in ("compact", "extended"):
            with self.subTest(mode=mode), patch.dict("os.environ", SD_PROMPT_MODE=mode):
                stream = sglang_session.SglangStreamSession(
                    Mock(post=lambda url, json=None, allow_redirects=False: FakeResponse({"session_id": "s", "text": "write /a.md x"})), "macos")
                action, _ = await stream.step(self.turn(1, user_text="go"), "go")
                self.assertEqual(action, {"type": "wait"})
                self.assertIsNone(stream.harness)
                await stream.close()
