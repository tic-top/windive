import asyncio
from enum import Enum
import json
import logging
import os
import time
import uuid
from dataclasses import dataclass

import numpy as np
from aiohttp import ClientSession, ClientTimeout, web
from aiortc import RTCConfiguration, RTCPeerConnection, RTCSessionDescription
from aiortc.codecs.h264 import H264Decoder
from aiortc.mediastreams import AudioStreamTrack, MediaStreamError
from av import AudioResampler, VideoFrame

import sglang_session
import terra
import voice


def remote_audio_sendrecv(sdp):
    in_audio = False
    has_audio = False
    for raw in sdp.splitlines():
        line = raw.strip()
        if line.startswith("m="):
            in_audio = line.startswith("m=audio ")
            if in_audio:
                has_audio = True
        elif in_audio and line in ("a=sendonly", "a=recvonly", "a=inactive"):
            return False
    return has_audio


def ignore_empty_h264_packets():
    decode = H264Decoder.decode

    def decode_video(self, packet):
        return decode(self, packet) if packet.data else []

    H264Decoder.decode = decode_video


def capture_stamp(video):
    for entry in video.side_data[:]:
        if entry.type.name == "SEI_UNREGISTERED":
            payload = bytes(entry)
            if len(payload) >= 24 and payload[10:16] == b"STIME\x03":
                return int.from_bytes(payload[16:24], "big") * 1000 >> 32
    return None


@dataclass
class Frame:
    video: VideoFrame
    received: float
    stamp: int
    view_info: object = None

    @property
    def size(self):
        return self.video.width, self.video.height

    def thumbnail(self):
        return self.video.reformat(width=96, height=64, format="rgb24").to_ndarray().astype(np.int16)


def difference(before, after):
    if before.size != after.size:
        return 1.0
    return float(np.mean(np.abs(before.thumbnail() - after.thumbnail()) > 20))


class ServerState(str, Enum):
    IDLE = "idle"
    PERCEIVING = "perceiving"
    THINKING = "thinking"
    ACTING = "acting"
    WATCHING = "watching"
    INSPECTING = "inspecting"
    INTERRUPTED = "interrupted"


class Session:
    def __init__(self, http, platform):
        self.http = http
        self.platform = platform
        self.id = uuid.uuid4().hex
        self.peer = RTCPeerConnection(RTCConfiguration(iceServers=[]))
        self.channel = self.peer.createDataChannel("", negotiated=True, id=0)
        self.channel.on("open", lambda: self.send("session.created", session={"id": self.id}))
        self.channel.on("message", self.receive)
        self.peer.on("track", lambda track: self.spawn(self.consume(track)))
        self.jobs = set()
        self.worker = None
        self.state = ServerState.IDLE
        self.latest = None
        self.batch = 0
        self.pending = set()
        self.acked = asyncio.Event()
        self.acked.set()
        self.task = ""
        self.history = []
        self.confirmed = asyncio.Event()
        self.speech = None
        self.ignore_speech = False
        self.finished = False
        self.started_at = time.monotonic()
        self.nack_watermark = 0.0
        self.rtt_s = 0.0
        self.held_modifiers = []
        self.pending_user_text = ""
        self.pending_speech_text = ""
        self.pending_receipt = ""
        self.pending_nack = ""
        self.inspect_base_size = None
        self.inspect_started_stamp = None
        self.watch_heartbeat_s = float(os.getenv("SD_WATCH_HEARTBEAT_S", "2.0"))
        self.max_steps = int(os.getenv("SD_MAX_STEPS", "24"))
        self.audio_buffer = bytearray()
        self.audio_max_bytes = 16000 * 2 * 30
        self.audio_rms_threshold = float(os.getenv("SD_AUDIO_RMS_THRESHOLD", "300"))
        self.stream = (
            sglang_session.SglangStreamSession(http, platform)
            if os.getenv("SD_BACKEND", "chat").lower() == "sglang"
            else None
        )

    def transition(self, next_state):
        if self.state != next_state:
            logging.debug("session %s state: %s -> %s", self.id[:8], self.state.value, next_state.value)
            self.state = next_state

    def spawn(self, coroutine):
        job = asyncio.create_task(coroutine)
        self.jobs.add(job)
        job.add_done_callback(self.jobs.discard)
        return job

    async def close(self):
        self.finished = True
        jobs = list(self.jobs)
        for job in jobs:
            job.cancel()
        await asyncio.gather(*jobs, return_exceptions=True)
        if self.stream:
            await self.stream.close()
        await self.peer.close()

    def send(self, kind, **fields):
        if self.channel.readyState == "open":
            self.channel.send(json.dumps(dict(type=kind, event_id=uuid.uuid4().hex, **fields)))

    def interrupt(self, next_state=ServerState.IDLE):
        if self.worker:
            self.worker.cancel()
        self.worker = None
        self.transition(next_state)

    def fail(self, message):
        self.interrupt()
        self.finished = True
        self.send("error", error={"code": "gateway_error", "message": message})

    def push_audio_pcm(self, pcm_bytes):
        if not pcm_bytes:
            return
        self.audio_buffer.extend(pcm_bytes)
        if len(self.audio_buffer) > self.audio_max_bytes:
            del self.audio_buffer[:-self.audio_max_bytes]
        samples = np.frombuffer(pcm_bytes, dtype=np.int16)
        if samples.size == 0:
            return
        rms = float(np.sqrt(np.mean(samples.astype(np.float32) ** 2)))
        if rms >= self.audio_rms_threshold and self.worker is None and self.state in (
            ServerState.IDLE,
            ServerState.INTERRUPTED,
        ):
            self.confirmed.set()
            self.worker = self.spawn(self.run())

    def drain_audio_pcm(self):
        if not self.audio_buffer:
            return b""
        data = bytes(self.audio_buffer)
        self.audio_buffer.clear()
        return data

    def submit(self, text, final=True, source="text"):
        self.interrupt()
        self.task = text
        if source == "speech":
            self.pending_speech_text = text
        else:
            self.pending_user_text = text
        self.confirmed.clear()
        if final:
            self.confirmed.set()
        self.worker = self.spawn(self.run())

    def transcript(self, text, final):
        if self.finished:
            return
        if self.ignore_speech:
            self.ignore_speech = not final
            return
        if text and text != self.speech:
            self.submit(text, final, source="speech")
        elif final and text:
            self.confirmed.set()
        elif final and self.speech:
            self.interrupt()
        self.speech = None if final else text

    def receive(self, data):
        if self.finished:
            return
        try:
            event = json.loads(data)
            kind = event["type"]
            if kind == "input.text.append":
                text = event["text"]
                if not isinstance(text, str) or not text.strip() or len(text.encode()) > 8192:
                    raise ValueError()
                self.send("input.accepted", delivery="inference_transport", client_event_id=event["event_id"])
                self.ignore_speech |= self.speech is not None
                self.speech = None
                self.submit(text)
            elif kind == "computer.command.results":
                statuses = []
                for result in event["results"]:
                    statuses.append(f"{result['command_id'][:8]}:{result['status']}")
                    if result["command_id"] in self.pending:
                        self.pending.remove(result["command_id"])
                        if result["status"] != "succeeded":
                            self.interrupt()
                if statuses:
                    self.pending_receipt = ", ".join(statuses)
                modifiers = event.get("held_modifiers")
                if isinstance(modifiers, list):
                    self.held_modifiers = [m for m in modifiers if isinstance(m, str)]
                if not self.pending:
                    self.acked.set()
            elif kind == "audio_clear":
                self.speech = None
                self.pending_speech_text = ""
                self.audio_buffer.clear()
            elif kind in ("computer.input.nack", "session.close"):
                next_state = ServerState.INTERRUPTED if kind == "computer.input.nack" else ServerState.IDLE
                self.interrupt(next_state)
                self.ignore_speech |= self.speech is not None
                self.speech = None
                self.pending.clear()
                self.inspect_base_size = None
                self.inspect_started_stamp = None
                self.acked.set()
                if kind == "computer.input.nack":
                    self.nack_watermark = time.monotonic()
                    modifiers = event.get("held_modifiers")
                    if isinstance(modifiers, list):
                        self.held_modifiers = [m for m in modifiers if isinstance(m, str)]
                    raw_nack = event.get("nack")
                    if isinstance(raw_nack, str) and raw_nack.strip():
                        self.pending_nack = raw_nack.strip()
                    else:
                        nack_kind = event.get("kind", "all")
                        since = event.get("since")
                        self.pending_nack = f"kind={nack_kind}, since={since}" if since is not None else f"kind={nack_kind}"
                if kind == "session.close":
                    self.finished = True
                    self.send("session.closed")
        except (KeyError, TypeError, ValueError):
            self.fail("Invalid SD control event")

    async def consume_native_audio(self, track):
        resampler = AudioResampler(format="s16", layout="mono", rate=16000)
        while not self.finished:
            audio = await track.recv()
            for resampled in resampler.resample(audio):
                pcm = bytes(resampled.planes[0])
                if pcm:
                    self.push_audio_pcm(pcm)

    async def consume(self, track):
        try:
            provider = os.getenv("SD_ASR", "sensevoice").lower()
            if track.kind == "audio":
                if provider == "native":
                    await self.consume_native_audio(track)
                    return
                if provider == "sensevoice":
                    await voice.transcribe(track, self.transcript, provider)
                    return
            while not self.finished:
                video = await track.recv()
                if track.kind == "video":
                    stamp = capture_stamp(video)
                    if stamp and (not self.latest or stamp > self.latest.stamp):
                        view_info = sglang_session.parse_view_sei(video)
                        frame = Frame(video, time.monotonic(), stamp, view_info)
                        self.latest = frame
                        if self.inspect_base_size and (
                            frame.size[0] > self.inspect_base_size[0]
                            and frame.size[1] > self.inspect_base_size[1]
                        ):
                            self.inspect_base_size = None
                            self.inspect_started_stamp = frame.stamp
                            self.send("computer.inspect.started", input_video_capture_ntp_ms=frame.stamp)
        except MediaStreamError:
            return
        except Exception as error:
            logging.warning("media failed: %s", type(error).__name__)
            self.fail(f"SD {track.kind} unavailable")

    async def select(self, previous, boundary, allow_static=False):
        self.transition(ServerState.PERCEIVING)
        start = time.monotonic()
        candidate = None
        while time.monotonic() - start < 5:
            frame = self.latest
            if frame:
                if allow_static and previous is None and frame.received >= self.nack_watermark:
                    return frame
                if frame.received > boundary and (not previous or frame.stamp > previous.stamp):
                    if not previous:
                        return frame
                    elapsed = time.monotonic() - start
                    if elapsed > 0.85:
                        return frame
                    if difference(previous, frame) > 0.001:
                        if candidate and difference(candidate, frame) < 0.003:
                            if frame.received - candidate.received >= 0.06:
                                return frame
                        else:
                            candidate = frame
            await asyncio.sleep(0.03)
        raise TimeoutError("video")

    async def watch_for_change(self, previous):
        self.transition(ServerState.WATCHING)
        start = time.monotonic()
        while not self.finished:
            frame = self.latest
            if self.audio_buffer:
                return frame or previous
            if frame and frame.stamp > previous.stamp and difference(previous, frame) > 0.001:
                return frame
            if self.watch_heartbeat_s > 0 and time.monotonic() - start >= self.watch_heartbeat_s:
                return frame or previous
            await asyncio.sleep(0.03)
        return previous

    async def wait_for_inspect(self, base_size, timeout=3.0):
        self.transition(ServerState.INSPECTING)
        self.inspect_base_size = base_size
        self.inspect_started_stamp = None
        start = time.monotonic()
        while time.monotonic() - start < timeout:
            frame = self.latest
            if frame and frame.size[0] > base_size[0] and frame.size[1] > base_size[1]:
                if self.inspect_started_stamp != frame.stamp:
                    self.inspect_base_size = None
                    self.inspect_started_stamp = frame.stamp
                    self.send("computer.inspect.started", input_video_capture_ntp_ms=frame.stamp)
                return frame, True
            await asyncio.sleep(0.03)
        self.inspect_base_size = None
        return self.latest, False

    def dispatch(self, commands, stamp):
        updates = []
        for command in commands:
            command_id = uuid.uuid4().hex
            updates.append(dict(command_id=command_id, op="ready", command=command,
                                input_video_capture_ntp_ms=stamp))
            self.pending.add(command_id)
        self.acked.clear()
        self.batch += 1
        self.transition(ServerState.ACTING)
        self.send("computer.commands", batch_seq=self.batch, updates=updates)

    async def run(self):
        try:
            if not self.confirmed.is_set():
                await asyncio.sleep(0.45)
            previous = None
            boundary = max(self.nack_watermark, time.monotonic() - 0.5)
            prefetched_frame = None
            prefetched_inspect = False
            step = 0
            while self.max_steps <= 0 or step < self.max_steps:
                step += 1
                await asyncio.wait_for(self.acked.wait(), 12)
                if prefetched_frame is not None:
                    frame = prefetched_frame
                    is_inspect = prefetched_inspect
                    prefetched_frame = None
                    prefetched_inspect = False
                    self.transition(ServerState.PERCEIVING)
                else:
                    frame = await self.select(previous, boundary, allow_static=(previous is None))
                    is_inspect = bool(
                        previous and frame.size[0] > previous.size[0] and frame.size[1] > previous.size[1]
                    )
                self.transition(ServerState.THINKING)
                if self.stream:
                    turn = sglang_session.TurnInput(
                        monotonic_s=time.monotonic() - self.started_at,
                        frame_time_s=frame.received - self.started_at,
                        rtt_s=self.rtt_s,
                        held_modifiers=list(self.held_modifiers),
                        confirmed_commands=[a.get("type", "") for a in self.history[-6:]],
                        image=frame.video.to_image(),
                        image_size=frame.size,
                        capture_ntp_ms=frame.stamp,
                        user_text=self.pending_user_text,
                        speech_text=self.pending_speech_text,
                        receipt_summary=self.pending_receipt,
                        nack_summary=self.pending_nack,
                        view_info=frame.view_info,
                        is_inspect=is_inspect,
                        audio_pcm=self.drain_audio_pcm(),
                    )
                    self.pending_user_text = ""
                    self.pending_speech_text = ""
                    self.pending_receipt = ""
                    self.pending_nack = ""
                    action, elapsed = await self.stream.step(turn, self.task)
                    self.rtt_s = elapsed
                else:
                    context = dict(platform=self.platform, task=self.task, previous_actions=self.history[-8:])
                    action = await terra.decide(self.http, frame.video.to_image(), context)
                await asyncio.wait_for(self.confirmed.wait(), 35)
                commands = terra.commands(action, frame.size)
                logging.info("step %d: %s", step, action["type"])
                if self.latest is None:
                    self.fail("Video unavailable during inference")
                    return
                if difference(frame, self.latest) > 0.08:
                    previous, boundary = frame, frame.received
                    continue
                if action["type"] == "wait":
                    previous = frame
                    prefetched_frame = await self.watch_for_change(previous)
                    prefetched_inspect = False
                    boundary = time.monotonic()
                    continue
                if commands:
                    if previous and difference(previous, frame) <= 0.001 and self.history[-1:] == [action]:
                        self.fail("Repeated action on an unchanged screen")
                        return
                    if action["type"] == "inspect":
                        base_size = frame.size
                        self.dispatch(commands, frame.stamp)
                        await asyncio.wait_for(self.acked.wait(), 12)
                        self.history.append(action)
                        self.history = self.history[-8:]
                        previous = frame
                        prefetched_frame, prefetched_inspect = await self.wait_for_inspect(base_size)
                        boundary = time.monotonic()
                        continue
                    self.dispatch(commands, frame.stamp)
                    if action["type"] == "finish":
                        self.transition(ServerState.IDLE)
                        return
                    await asyncio.wait_for(self.acked.wait(), 12)
                    self.history.append(action)
                    self.history = self.history[-8:]
                previous, boundary = frame, time.monotonic()
            self.fail("Action limit reached")
        except Exception as error:
            logging.warning("decision failed: %s", type(error).__name__)
            self.fail(f"SD gateway: {type(error).__name__}")


async def offer(request):
    if ("Origin" in request.headers or request.content_type != "application/json"
            or request.host not in ("127.0.0.1:8790", "localhost:8790")):
        raise web.HTTPForbidden()
    try:
        body = await request.json()
        transport = body["transport"]
        platform = body["session"]["computer"]["platform"]
        if (transport["type"] != "webrtc" or transport["dcid"] != 0 or not isinstance(transport["sdp"], str)
                or body["session"]["type"] != "skydive" or platform not in ("macos", "windows")):
            raise ValueError()
        remote = RTCSessionDescription(sdp=transport["sdp"], type="offer")
    except (KeyError, TypeError, ValueError):
        raise web.HTTPBadRequest()
    session = Session(request.app[HTTP], platform)
    peers = request.app[PEERS]
    peers.add(session)
    peer = session.peer

    async def remove():
        if session in peers:
            peers.remove(session)
            await session.close()

    @peer.on("connectionstatechange")
    async def state():
        if peer.connectionState in ("failed", "closed"):
            await remove()

    @session.channel.on("close")
    async def closed():
        await remove()

    try:
        await peer.setRemoteDescription(remote)
        if remote_audio_sendrecv(remote.sdp):
            for transceiver in peer.getTransceivers():
                if transceiver.kind == "audio":
                    transceiver.sender.replaceTrack(AudioStreamTrack())
                    transceiver.direction = "sendrecv"
        await peer.setLocalDescription(await peer.createAnswer())
    except Exception as error:
        logging.warning("SDP error: %s", type(error).__name__)
        await remove()
        raise web.HTTPBadRequest()
    def expire():
        if session.channel.readyState != "open":
            asyncio.create_task(remove())

    asyncio.get_running_loop().call_later(25, expire)
    return web.json_response({"session": {"id": session.id, "type": "skydive"},
                              "transport": {"type": "webrtc", "dcid": 0, "sdp": peer.localDescription.sdp}})


HTTP = web.AppKey("http", ClientSession)
PEERS = web.AppKey("peers", set)


async def resources(app):
    app[PEERS] = set()
    async with ClientSession(timeout=ClientTimeout(total=40)) as http:
        app[HTTP] = http
        yield
        await asyncio.gather(*(session.close() for session in list(app[PEERS])))


if __name__ == "__main__":
    ignore_empty_h264_packets()
    logging.basicConfig(level=logging.INFO)
    logging.getLogger("aioice").setLevel(logging.WARNING)
    app = web.Application()
    app.cleanup_ctx.append(resources)
    app.router.add_post("/realtime/sd", offer)
    web.run_app(app, host="127.0.0.1", port=8790)
