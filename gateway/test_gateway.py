import asyncio
import base64
import io
import json
import time
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, Mock, patch

from aiortc import RTCConfiguration, RTCPeerConnection, RTCSessionDescription
import av
from av import AudioFrame, CodecContext, Packet, VideoFrame
from PIL import Image

import sglang_session
import terra
from server import Frame, ServerState, Session, difference, ignore_empty_h264_packets, H264Decoder, capture_stamp, offer, remote_audio_sendrecv, HTTP, PEERS, rtc_addresses


ROOT = Path(__file__).resolve().parents[1]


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
            "computer.move", "computer.mouse_button_hold", "computer.move", "computer.mouse_button_release"
        ])
        self.assertEqual(terra.commands({"type": "hold", "key": "shift"}, (640, 480)), [
            {"type": "computer.key_hold", "key": "shift"}
        ])
        self.assertEqual(terra.commands({"type": "release"}, (640, 480)), [{"type": "computer.release"}])
        self.assertEqual(terra.commands({"type": "release", "key": "shift"}, (640, 480)), [
            {"type": "computer.key_release", "key": "shift"}
        ])
        self.assertEqual(
            terra.commands({"type": "confirm", "x": 50, "y": 60, "duration_ms": 3000}, (640, 480)),
            [{"type": "computer.confirm", "x": {"absolute": 50}, "y": {"absolute": 60}, "duration_ms": 3000}],
        )
        self.assertGreater(difference(screen("green", 1), screen("red", 2)), 0.5)

    async def test_native_audio_excludes_resampler_padding(self):
        frame = AudioFrame(format="s16", layout="stereo", samples=960)
        frame.sample_rate = 48000
        frame.planes[0].update(bytes(frame.planes[0].buffer_size))
        track = Mock(recv=AsyncMock(side_effect=[frame, frame, EOFError]))
        with self.assertRaises(EOFError):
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

    async def test_silence_before_speech_keeps_only_preroll(self):
        self.session.push_audio_pcm(bytes(32000 * 6))
        self.assertIsNone(self.session.worker)
        self.assertEqual(len(self.session.audio_buffer), 9600)
        self.session.push_audio_pcm(b"\x00\x20" * 320)
        self.assertEqual(len(self.session.drain_audio_pcm()), 10240)
        self.session.interrupt()

    async def test_wait_collects_audible_phrase_before_next_inference(self):
        self.session.transition(ServerState.WATCHING)
        pending = self.session.spawn(self.session.watch_for_change(self.session.latest))
        half_second = b"\x00\x20" * 8000
        self.session.push_audio_pcm(half_second)
        await asyncio.sleep(0.06)
        self.assertFalse(pending.done())
        self.session.push_audio_pcm(half_second)
        await asyncio.wait_for(pending, 0.2)
        self.assertEqual(self.session.drain_audio_pcm(), half_second * 2)

    async def test_native_followup_uses_fresh_context_and_keeps_duplicate_guard(self):
        session = self.session
        session.voice_turns = True
        session.max_steps = 1
        session.history = [{"type": "click", "x": 30, "y": 20}]
        session.last_action_frame = session.latest
        session.stream = Mock(prepare_voice=AsyncMock(), close=AsyncMock(), profile_name="qwen3_omni")
        session.stream.step = AsyncMock(return_value=(session.history[0], 0.1))
        session.push_audio_pcm(b"\x00\x20" * 2000)
        await asyncio.sleep(0.05)
        session.stream.step.assert_not_awaited()
        session.push_audio_pcm(b"\x00\x20" * 2000)
        await asyncio.wait_for(session.worker, 1)
        session.stream.prepare_voice.assert_awaited_once_with(fresh=True)
        turn, task = session.stream.step.await_args.args
        self.assertEqual(len(turn.audio_pcm), 8000)
        self.assertEqual(turn.confirmed_commands, [])
        self.assertIn("spoken instruction", task)
        self.assertEqual(self.events(), [])
        self.assertFalse(session.finished)

    async def test_native_clear_drops_unfinished_phrase(self):
        self.session.voice_turns = True
        self.session.stream = Mock(prepare_voice=AsyncMock(), close=AsyncMock(), step=AsyncMock())
        self.session.push_audio_pcm(b"\x00\x20" * 2400)
        await asyncio.sleep(0.05)
        self.event("audio_clear")
        await asyncio.sleep(0.35)
        self.session.stream.step.assert_not_awaited()
        self.assertFalse(self.session.voice_pending)
        self.assertFalse(self.session.finished)

    async def test_voice_includes_speech_arriving_during_open(self):
        opening = asyncio.Event()
        proceed = asyncio.Event()
        payloads = []

        async def open_session():
            opening.set()
            await proceed.wait()
            return {"session_id": "voice"}

        def post(url, json, allow_redirects):
            if url.endswith("/open_session"):
                response = FakeResponse({})
                response.json = open_session
                return response
            payloads.append(json)
            return FakeResponse({"text": "finish"})

        self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        speech = b"\x00\x20" * 320
        self.session.push_audio_pcm(speech)
        await asyncio.wait_for(opening.wait(), 1)
        self.session.push_audio_pcm(speech)
        proceed.set()
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual(payloads[0]["audio_data"], [sglang_session.encode_wav_data_url(speech * 2)])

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
        await asyncio.sleep(0.1)
        self.session.latest = screen("blue", 3)
        await asyncio.wait_for(self.session.worker, 2)
        self.assertEqual(self.events()[-1]["updates"][0]["input_video_capture_ntp_ms"], 3)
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
    async def test_native_voice_resumes_after_wait_budget(self, decide):
        self.session.max_steps = 1
        decide.side_effect = [{"type": "wait"}, {"type": "finish"}]
        speech = b"\x00\x20" * 1600
        self.session.push_audio_pcm(speech)
        await asyncio.sleep(0.1)
        self.assertFalse(self.session.finished)
        self.assertEqual(self.session.state, ServerState.IDLE)
        self.session.push_audio_pcm(speech)
        await asyncio.wait_for(self.session.worker, 1)
        self.assertEqual(decide.await_count, 2)
        self.assertEqual(len(self.events()), 1)

    async def test_unchanged_after_receipt_requests_one_video_refresh(self):
        previous = self.session.latest
        self.session.latest = screen("green", 2)
        video = Mock(track=Mock(kind="video"), _send_rtcp_pli=AsyncMock())
        video.getSynchronizationSources.return_value = [Mock(source=27)]
        audio = Mock(track=Mock(kind="audio"))
        with patch.object(self.session.peer, "getReceivers", return_value=[audio, video]):
            pending = self.session.spawn(self.session.select(previous, previous.received))
            await asyncio.sleep(0.35)
            video._send_rtcp_pli.assert_awaited_once_with(27)
            audio.getSynchronizationSources.assert_not_called()
            self.session.latest = screen("blue", 3)
            await asyncio.sleep(0.1)
            self.session.latest = screen("blue", 4)
            self.assertEqual((await asyncio.wait_for(pending, 1)).stamp, 4)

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
        self.assertEqual(self.events(), [])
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

    async def test_interrupt_during_generation_reopens_stream(self):
        started = asyncio.Event()
        requests = []

        def post(url, json, allow_redirects):
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": json["session_id"]})
            if url.endswith("/generate"):
                requests.append(json["session_params"]["id"])
                if len(requests) == 1:
                    started.set()
                    response = FakeResponse({})
                    response.json = asyncio.Event().wait
                    return response
            return FakeResponse({"text": "wait"})

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        self.addAsyncCleanup(stream.close)
        turn = sglang_session.TurnInput(0, 0, 0, [], [])
        pending = asyncio.create_task(stream.step(turn, "first"))
        await asyncio.wait_for(started.wait(), 1)
        pending.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await pending
        await stream.step(turn, "second")
        self.assertNotEqual(requests[0], requests[1])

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
        self.assertIn("[RECEIPT]", calls[4][1]["text"])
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
                if "[COMPACT_REQUEST]" in json["text"]:
                    return FakeResponse({"text": "1. Goal: beat level 1\n2. Completed: clicked start", "meta_info": {"id": "rfork"}})
                if "[COMPACTED_SUMMARY]" in json["text"]:
                    return FakeResponse({"text": "", "meta_info": {"id": "rseed", "prompt_tokens": 120, "completion_tokens": 1}})
                if json["sampling_params"].get("max_new_tokens") == 1:
                    return FakeResponse({"text": "", "meta_info": {"id": "rcatch", "prompt_tokens": 220, "completion_tokens": 1}})
                return FakeResponse({"text": '{"type":"wait"}', "meta_info": {"id": f"r{len(calls)}", "prompt_tokens": 1250, "completion_tokens": 10}})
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
            image=img, image_size=(640, 480), capture_ntp_ms=20,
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
            self.assertNotIn("[COMPACT_REQUEST]", prompt)
        self.assertTrue(any("[COMPACTED_SUMMARY]" in txt and "beat level 1" in txt for txt in gen_texts))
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
                {"type": "computer.mouse_button_hold", "button": "left"},
                {"type": "computer.move", "x": {"absolute": 300}, "y": {"absolute": 400}},
                {"type": "computer.mouse_button_release", "button": "left"},
            ]),
            ("scroll 400 300 -120", [{"type": "computer.move", "x": {"absolute": 400}, "y": {"absolute": 300}}, {"type": "computer.scroll", "dy": -120}]),
            ("scroll 400 300 40 -120", [{"type": "computer.move", "x": {"absolute": 400}, "y": {"absolute": 300}}, {"type": "computer.scroll", "dy": -120, "dx": 40}]),
            ("press CTRL+L", [{"type": "computer.press", "key": "CTRL+L"}]),
            ("hotkey spotlight", [{"type": "computer.hotkey", "name": "spotlight"}]),
            ("hold shift", [{"type": "computer.key_hold", "key": "shift"}]),
            ("release shift", [{"type": "computer.key_release", "key": "shift"}]),
            ("release", [{"type": "computer.release"}]),
            ("text hello world", [{"type": "computer.text", "text": "hello world"}]),
            ("confirm 500 500 3000", [{"type": "computer.confirm", "x": {"absolute": 500}, "y": {"absolute": 500}, "duration_ms": 3000}]),
            ("sleep 500", [{"type": "computer.sleep", "ms": 500}]),
            ("inspect", [{"type": "computer.inspect"}]),
            ("wait", []),
            ("<SILENT>", []),
            ("finish", [{"type": "computer.stop"}]),
        ]
        for dsl, expected in cases:
            with self.subTest(dsl=dsl):
                action = sglang_session.parse_model_reply(dsl)
                self.assertEqual(terra.commands(action, (1000, 1000)), expected)
