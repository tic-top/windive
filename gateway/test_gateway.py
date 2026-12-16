import asyncio
import json
import time
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, Mock, patch

from aiortc import RTCConfiguration, RTCPeerConnection, RTCSessionDescription
from av import CodecContext, Packet, VideoFrame
from PIL import Image

import terra
from server import Frame, Session, ignore_empty_h264_packets, H264Decoder, capture_stamp, offer, HTTP, PEERS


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

    async def test_core_offers_and_created(self):
        created = next(step["request"]["event"] for step in fixture("application/dispatch.json")
                       if step["request"].get("event", {}).get("type") == "session.created")
        offers = {}
        for step in fixture("session/offer.json")["steps"]:
            if "ok" in step["response"]:
                offers.setdefault(step["request"]["platform"], step["response"]["ok"])
        self.assertEqual(set(offers), {"macos", "windows"})
        for platform, body in offers.items():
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
                self.assertEqual(transport, dict(body["transport"], sdp=transport["sdp"]))
                self.assertEqual(answer["session"]["type"], body["session"]["type"])
                await client.setRemoteDescription(RTCSessionDescription(transport["sdp"], "answer"))
                event = json.loads(await asyncio.wait_for(message, 5))
                self.assertTrue(event.pop("event_id"))
                self.assertTrue(answer["session"]["id"])
                self.assertEqual(event, dict(created, session=dict(created["session"], id=answer["session"]["id"])))


def screen(color, stamp):
    image = Image.new("RGB", (640, 480), color)
    return Frame(VideoFrame.from_image(image), time.monotonic(), stamp)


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
                       {"type": "move", "x": True, "y": 2}, {"type": "press", "key": ""}]:
            with self.assertRaises(ValueError):
                terra.commands(action, (640, 480))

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
