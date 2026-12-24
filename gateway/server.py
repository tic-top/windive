import asyncio
from enum import Enum
from ipaddress import IPv4Address
import json
import logging
import os
import time
import uuid
from dataclasses import dataclass, field

import aioice.ice
import numpy as np
from aiohttp import ClientSession, ClientTimeout, web
from aiortc import RTCConfiguration, RTCPeerConnection, RTCSessionDescription
from aiortc.codecs.h264 import H264Decoder
from aiortc.mediastreams import AudioStreamTrack, MediaStreamError
from av import AudioResampler, VideoFrame

import capabilities
import evidence
import receipts
import scheduler
import sglang_session
import tasks
import terra
import voice
from boundary import DESCRIPTIONS, reobserve_reason

AUDIO_RATE = 16000
AUDIO_TOKEN_BYTES = AUDIO_RATE * 2 * 80 // 1000
AUDIO_MAX_BYTES = AUDIO_RATE * 2 * 30
STUCK_TURNS_SAVED = 60
STUCK_MESSAGES = {
    "repeated": "The model got stuck repeating the same action",
    "unreadable": "The model got stuck sending unreadable replies",
    "refused": "The model got stuck sending commands the computer refused",
    "unsupported": "The model got stuck sending commands this client does not offer",
}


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


def rtc_addresses(use_ipv4, use_ipv6):
    address = IPv4Address(os.getenv("SD_RTC_BIND", "127.0.0.1"))
    if address.is_unspecified or address.is_multicast:
        raise ValueError("SD_RTC_BIND requires a specific local IPv4 address")
    return [str(address)] if use_ipv4 else []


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
    captured: float | None = None
    cached_thumbnail: object = field(default=None, repr=False, compare=False)

    @property
    def size(self):
        return self.video.width, self.video.height

    def thumbnail(self):
        if self.cached_thumbnail is None:
            self.cached_thumbnail = self.video.reformat(width=96, height=64, format="rgb24").to_ndarray().astype(np.int16)
        return self.cached_thumbnail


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


class Reply:
    def __init__(self, session, frame):
        self.session = session
        self.frame = frame
        self.actions = []
        self.sent = 0
        self.typed = ""
        self.verdict = None
        self.unreadable = False
        self.refused = []
        self.task_id = getattr(getattr(session, "book", None), "active_id", None)
        self.aliases = {}
        self.held = None

    def stop(self):
        self.verdict = "interrupted"
        sent = sum(action["type"] not in ("wait", "task") for action in self.actions[:self.sent])
        shown = self.typed[:-1] if self.session.draft else ""
        typed = f' The text being written stopped after "{shown[-80:]}"' if shown.strip() else ""
        return f"Commands sent: {sent}.{typed}"

    def preview(self, action, added):
        session = self.session
        if session.capabilities.preview_refusal(action):
            return
        if not session.confirmed.is_set() or self.verdict not in (None, "run") or self.may_repeat(action):
            return
        if not self.sent and session.screen_changed(self.frame):
            return
        updates = self.finished(action)
        if self.sent == len(self.actions):
            self.blocked([action])
        if self.verdict not in (None, "run"):
            session.drop_draft()
            if updates:
                session.send_batch(updates)
            return
        field = "points" if action["type"] == "stroke" else "text"
        if not session.draft:
            session.draft, added = uuid.uuid4().hex, action[field]
            typing = action["type"] == "text"
            begin = {"op": "begin", "command_id": session.draft, "input_video_capture_ntp_ms": self.frame.stamp,
                     "command_type": "computer.text" if typing else "computer.ink"}
            if field == "points":
                begin["preview"] = terra.PEN | {"points": terra.ink_points(added)}
                added = []
            elif not typing:
                at = [action["x"], action["y"]] if "x" in action else terra.say_position(self.frame.size)
                begin["preview"] = {"tool": "text1", "points": [f"{at[0]},{at[1]}"]}
            updates.append(begin)
        if added:
            updates.append({"op": "delta", "command_id": session.draft, "field": field,
                            "append": terra.ink_points(added) if field == "points" else added})
        self.typed = action["text"] if action["type"] == "text" else ""
        session.send_batch(updates)

    def may_repeat(self, action):
        last = self.session.history[-1:]
        if self.actions or not last or last[0]["type"] != action["type"]:
            return False
        if action["type"] == "stroke":
            return last[0]["points"][:len(action["points"])] == action["points"]
        return last[0]["text"].startswith(action["text"])

    def refuse(self, reasons):
        self.refused = list(reasons)

    def add(self, action):
        action, reason = self.session.capabilities.restrict(action)
        if reason:
            self.refused.append(reason)
        self.actions.append(action)

    def flush(self):
        if self.actions and self.actions[-1]["type"] == "finish" and (self.session.unread() or self.session.pending_nack):
            self.actions[-1] = {"type": "wait"}
        updates = self.finished()
        if self.verdict not in (None, "run"):
            self.session.drop_draft()
        if updates:
            self.session.send_batch(updates)

    def blocked(self, ahead):
        done = self.actions[:self.sent]
        upcoming = self.actions[self.sent:] + ahead
        reason = reobserve_reason(done, upcoming)
        if reason:
            self.verdict, self.held = "held", (reason, self.describe(upcoming[0]))
        return bool(reason)

    @staticmethod
    def describe(action):
        return f"press {action['key']}" if action["type"] == "press" else action["type"]

    def held_summary(self):
        if not self.held:
            return ""
        sent = sum(action["type"] != "wait" for action in self.actions[:self.sent])
        reason, kind = self.held
        return f"Commands sent: {sent}. Held until the next picture: {kind} ({DESCRIPTIONS[reason]})."

    def finished(self, ahead=None):
        updates = []
        while self.session.confirmed.is_set() and self.verdict in (None, "run") and self.sent < len(self.actions):
            action = self.actions[self.sent]
            if action["type"] == "task":
                self.sent += 1
                updates += self.session.dispatch(action, self.frame, self.task_id, self.aliases)
                continue
            if self.verdict is None:
                self.verdict = self.session.judge(action, self.frame)
                continue
            if self.blocked([ahead] if ahead else []):
                break
            self.sent += 1
            if action["type"] != "wait":
                updates += self.session.dispatch(action, self.frame)
        return updates


class Session:
    def __init__(self, http, platform, *, abilities=None):
        self.capabilities = abilities or capabilities.Capabilities.unrestricted(platform)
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
        self.draft = None
        self.reply = None
        self.interruptible = os.getenv("SD_INTERRUPT", "1") != "0"
        self.pending = set()
        self.unreported = []
        self.receipts = receipts.ReceiptLedger(time.monotonic(), platform=platform)
        self.capture_clock = receipts.CaptureClock()
        self.acked = asyncio.Event()
        self.acked.set()
        self.acked_at = 0.0
        self.book = tasks.TaskBook(keeps=self.keeps_tasks)
        self.history = []
        self.last_action_frame = None
        self.confirmed = asyncio.Event()
        self.speech = None
        self.ignore_speech = False
        self.finished = False
        self.started_at = self.receipts.origin
        self.nack_watermark = 0.0
        self.held_modifiers = []
        self.pending_user_text = ""
        self.pending_speech_text = ""
        self.pending_receipt = ""
        self.pending_nack = ""
        self.pending_interruption = ""
        self.pending_hold = ""
        self.inspect_base_size = None
        self.inspect_base_stamp = 0
        self.inspect_started_stamp = None
        self.inspect_frame = None
        self.inspect_command_id = None
        self.inspect_detail = None
        self.inspect_timeout_s = 8.0
        self.pending_changed = asyncio.Event()
        self.watch_heartbeat_s = float(os.getenv("SD_WATCH_HEARTBEAT_S", "2.0"))
        self.quiet_wake_s = float(os.getenv("SD_QUIET_WAKE_S", "0.3"))
        self.quiet_idle_s = float(os.getenv("SD_QUIET_IDLE_S", "60"))
        self.max_steps = int(os.getenv("SD_MAX_STEPS", "24"))
        self.stuck_limit = int(os.getenv("SD_STUCK_LIMIT", "5"))
        self.stuck_replies = 0
        self.issued = {}
        self.refusal = None
        self.refused_replies = 0
        self.audio_buffer = bytearray()
        self.stream = (
            sglang_session.SglangStreamSession(http, platform, abilities=self.capabilities, book=self.book)
            if os.getenv("SD_BACKEND", "chat").lower() == "sglang"
            else None
        )

    def taught_tasks(self):
        return self.stream is not None and getattr(self.stream, "prompt_mode", "") in ("extended", "harness")

    def keeps_tasks(self):
        return self.taught_tasks() and (tasks.enabled() or self.book.engaged or self.stream.prompt_mode == "harness")

    @property
    def task(self):
        return self.book.request()

    @property
    def supports_hangup(self):
        return self.capabilities.hangup

    @supports_hangup.setter
    def supports_hangup(self, enabled):
        self.capabilities = self.capabilities.with_hangup(enabled)
        if self.stream:
            self.stream.abilities = self.capabilities

    @property
    def rtt_s(self):
        return self.receipts.round_trip_bound()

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
        if isinstance(self.stream, sglang_session.SglangStreamSession):
            await asyncio.gather(*self.stream.closing, return_exceptions=True)
            await self.stream.close()

    def send(self, kind, **fields):
        if self.channel.readyState == "open":
            self.channel.send(json.dumps(dict(type=kind, event_id=uuid.uuid4().hex, **fields)))

    def unread(self):
        return bool(self.stream and self.pending_user_text)

    def busy(self):
        return self.worker is not None and not self.worker.done()

    def interrupt(self, next_state=ServerState.IDLE, resume=False):
        resume = resume and self.busy() and self.stream and self.confirmed.is_set()
        if self.worker:
            self.worker.cancel()
        self.worker = None
        self.cancel_inspect()
        if self.reply:
            self.pending_interruption = self.reply.stop()
            self.reply = None
        self.drop_draft()
        self.transition(next_state)
        if resume:
            self.worker = self.spawn(self.resume())

    async def resume(self):
        start = time.monotonic()
        refreshed = False
        while not self.visible():
            if not refreshed and time.monotonic() - start >= 0.25:
                refreshed = True
                await self.request_video_refresh()
            await asyncio.sleep(0.03)
        await self.run()

    def visible(self):
        return self.latest and self.latest.received >= self.nack_watermark

    def fail(self, message, **details):
        logging.warning("SD session failed: %s", message)
        self.interrupt()
        self.finished = True
        self.send("error", error={"code": "gateway_error", "message": message, **details})

    def stuck_reason(self, reply):
        idle = all(action["type"] in ("wait", "task") for action in reply.actions)
        unsupported = bool(reply.refused) and idle and reply.verdict != "interrupted"
        reason = ("unreadable" if reply.unreadable else "repeated" if reply.verdict == "repeated"
                  else "unsupported" if unsupported else None)
        self.stuck_replies = self.stuck_replies + 1 if reason else 0
        return reason if 0 < self.stuck_limit <= self.stuck_replies else None

    async def refused_too_often(self):
        if not self.refusal:
            return False
        refusal, self.refusal = self.refusal, None
        self.refused_replies += 1
        if not 0 < self.stuck_limit <= self.refused_replies:
            return False
        detail = f"{refusal['command']['type']} {refusal['code']}"
        await self.end_stuck("refused", self.refused_replies, refusal, self.latest, detail)
        return True

    async def end_stuck(self, reason, count, action, frame, detail=""):
        native = isinstance(self.stream, sglang_session.SglangStreamSession)
        report = {
            "reason": reason, "count": count, "session": self.id, "platform": self.platform,
            "seconds": round(time.monotonic() - self.started_at, 1), "task": self.task,
            "action": action, "history": self.history,
            "turns": self.stream.transcript_log[-STUCK_TURNS_SAVED:] if native else [],
            "stream": {name: getattr(self.stream, name) for name in (
                "profile_name", "prompt_mode", "context_limit", "estimated_tokens", "rollovers")} if native else None,
        }
        try:
            folder = await asyncio.to_thread(evidence.save, report, frame.video.to_image())
            logging.warning("Stuck session saved to %s", folder)
        except OSError as error:
            logging.warning("Stuck session could not be saved: %s", error)
        self.fail(f"{STUCK_MESSAGES[reason]} ({', '.join(filter(None, [f'{count} times', detail]))})", type="model_stuck")

    def push_audio_pcm(self, pcm_bytes):
        if self.finished or not self.stream:
            return
        self.audio_buffer.extend(pcm_bytes)
        del self.audio_buffer[:-AUDIO_MAX_BYTES]
        if not self.busy() and self.visible() and self.audio_ready():
            self.confirmed.set()
            self.worker = self.spawn(self.run())

    def audio_ready(self):
        return len(self.audio_buffer) >= AUDIO_TOKEN_BYTES

    def drain_audio_pcm(self):
        if not self.audio_ready():
            return b""
        data = bytes(self.audio_buffer)
        self.audio_buffer.clear()
        return data

    def submit(self, text, final=True, source="text", registered=False):
        if source == "speech":
            self.hear(text, final)
            self.pending_speech_text = text
        else:
            if not registered:
                self.book.submit(text)
            self.pending_user_text = "\n".join(filter(None, [self.pending_user_text, text]))
            if self.stream and self.busy() and not self.interruptible:
                return
        self.interrupt()
        self.refusal, self.refused_replies = None, 0
        self.confirmed.clear()
        if final:
            self.confirmed.set()
        self.worker = self.spawn(self.run())

    def harness(self):
        return self.stream.harness if isinstance(self.stream, sglang_session.SglangStreamSession) else None

    def hear(self, text, final):
        if self.harness() is None:
            self.book.hear(text, final)

    def transcript(self, text, final):
        if self.finished:
            return
        if self.ignore_speech:
            self.ignore_speech = not final
            return
        if text and text != self.speech:
            self.submit(text, final, source="speech")
        elif final and text:
            self.hear(text, True)
            self.confirmed.set()
        elif final and self.speech:
            self.book.drop_draft()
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
                event_id, submission_id = event["event_id"], event.get("submission_id")
                if submission_id is not None and not (
                        isinstance(submission_id, str) and 0 < len(submission_id) <= 512 and submission_id.strip()):
                    raise ValueError()
                accepted = dict(client_event_id=event_id)
                if submission_id is not None:
                    accepted["submission_id"] = submission_id
                self.send("input.accepted", delivery="inference_transport", **accepted)
                entry = self.book.submit(text, event_id, submission_id)
                if entry.duplicate:
                    return
                self.ignore_speech |= self.speech is not None
                self.speech = None
                self.submit(text, registered=True)
            elif kind == "computer.command.results":
                statuses = self.apply_results(event["results"])
                if statuses:
                    self.pending_receipt = ", ".join(filter(None, [self.pending_receipt, *statuses]))
                modifiers = event.get("held_modifiers")
                if isinstance(modifiers, list):
                    self.held_modifiers = [m for m in modifiers if isinstance(m, str)]
                if not self.pending and not self.acked.is_set():
                    self.acked_at = time.monotonic()
                    self.acked.set()
            elif kind == "audio_clear":
                if self.speech is not None:
                    self.book.drop_draft()
                self.speech = None
                self.pending_speech_text = ""
                self.audio_buffer.clear()
            elif kind in ("computer.input.nack", "session.close"):
                takeover = kind == "computer.input.nack"
                if self.interruptible or not self.stream or not takeover:
                    self.interrupt(ServerState.INTERRUPTED if takeover else ServerState.IDLE, resume=takeover)
                if self.speech is not None:
                    self.book.drop_draft()
                self.ignore_speech |= self.speech is not None
                self.speech = None
                self.pending.clear()
                if takeover:
                    self.receipts.nack()
                self.pending_changed.set()
                self.cancel_inspect()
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

    def apply_results(self, results):
        statuses = []
        now = time.monotonic()
        for result in results:
            if not isinstance(result, dict) or "command_id" not in result or "status" not in result:
                raise ValueError()
            verdict, entry = self.receipts.receive(result, now)
            if verdict != receipts.ACCEPTED:
                logging.info("Ignored %s command receipt", verdict)
                continue
            command_id = entry.command_id
            statuses.append(f"{command_id[:8]}:{entry.status}")
            if self.issued.get(command_id, {}).get("type") == "computer.confirm":
                self.nack_watermark = time.monotonic()
            if command_id in self.pending:
                self.pending.remove(command_id)
                self.pending_changed.set()
                if command_id == self.inspect_command_id and not entry.confirmed:
                    self.cancel_inspect()
                if entry.status == "failed" and command_id in self.issued:
                    self.refusal = {"command": self.issued[command_id], "code": result.get("code")}
                if not entry.confirmed:
                    logging.info("Command interrupted by client, user_input=%s", result.get("code") == "user_input")
                    if self.interruptible or not self.stream:
                        self.interrupt(resume=True)
        return statuses

    async def consume_native_audio(self, track):
        resampler = AudioResampler(format="s16", layout="mono", rate=AUDIO_RATE)
        while not self.finished:
            audio = await track.recv()
            for resampled in resampler.resample(audio):
                pcm = resampled.to_ndarray().tobytes()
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
                        received = time.monotonic()
                        frame = Frame(video, received, stamp, view_info, captured=self.capture_clock.observe(stamp, received))
                        self.latest = frame
                        self.accept_inspect_frame(frame)
        except MediaStreamError:
            return
        except Exception as error:
            logging.warning("media failed: %s", type(error).__name__)
            self.fail(f"SD {track.kind} unavailable")

    async def request_video_refresh(self):
        for receiver in self.peer.getReceivers():
            if receiver.track and receiver.track.kind == "video":
                for source in receiver.getSynchronizationSources():
                    await receiver._send_rtcp_pli(source.source)
                    logging.info("Requested video keyframe after unchanged screen")

    async def select(self, previous, boundary, allow_static=False):
        self.transition(ServerState.PERCEIVING)
        start = time.monotonic()
        submitted_ntp_ms = time.time_ns() // 1_000_000 + 2_208_988_800_000
        prefer_fresh = allow_static and self.pending_user_text and self.peer.getReceivers()
        static_deadline = None
        requested_refresh = False
        while time.monotonic() - start < 5:
            frame = self.latest
            stale = frame and frame.received < self.nack_watermark
            if (previous or stale) and not requested_refresh and time.monotonic() - start >= 0.25:
                if previous and frame and frame.stamp > previous.stamp and not stale:
                    return frame
                requested_refresh = True
                await self.request_video_refresh()
            frame = self.latest
            if frame:
                if allow_static and previous is None and frame.received >= self.nack_watermark:
                    if not prefer_fresh or frame.stamp >= submitted_ntp_ms:
                        return frame
                    if static_deadline is None:
                        static_deadline = time.monotonic() + 0.25
                    if time.monotonic() >= static_deadline:
                        return frame
                    await asyncio.sleep(0.01)
                    continue
                if frame.received > boundary and (not previous or frame.stamp > previous.stamp):
                    return frame
            await asyncio.sleep(0.03)
        raise TimeoutError("video")

    def moved(self, before, after):
        return difference(before, after) > 0.001

    async def watch_for_change(self, previous, shown, *, heartbeat=True, since=None, deadline=None):
        self.transition(ServerState.WATCHING)
        return await scheduler.watch(self, previous, shown, quiet=heartbeat, since=since, deadline=deadline)

    def begin_inspect(self, command_id, frame):
        self.inspect_command_id = command_id
        self.inspect_base_size = frame.size
        self.inspect_base_stamp = frame.stamp
        self.inspect_started_stamp = None
        self.inspect_frame = None

    def cancel_inspect(self):
        self.inspect_command_id = None
        self.inspect_base_size = None
        self.inspect_started_stamp = None
        self.inspect_frame = None

    def accept_inspect_frame(self, frame):
        base = self.inspect_base_size
        if not base or frame.stamp <= self.inspect_base_stamp:
            return False
        if frame.size[0] <= base[0] or frame.size[1] <= base[1]:
            return False
        self.inspect_base_size = None
        self.inspect_frame = frame
        if self.inspect_started_stamp != frame.stamp:
            self.inspect_started_stamp = frame.stamp
            self.send("computer.inspect.started", input_video_capture_ntp_ms=frame.stamp)
        return True

    async def wait_for_inspect(self, timeout=None):
        self.transition(ServerState.INSPECTING)
        timeout = self.inspect_timeout_s if timeout is None else timeout
        start = time.monotonic()
        while time.monotonic() - start < timeout:
            if self.inspect_frame is None and self.latest:
                self.accept_inspect_frame(self.latest)
            if self.inspect_frame is not None:
                frame, self.inspect_frame = self.inspect_frame, None
                return frame, True
            if self.inspect_base_size is None:
                break
            await asyncio.sleep(0.01)
        self.cancel_inspect()
        return self.latest, False

    def send_batch(self, updates):
        self.batch += 1
        self.send("computer.commands", batch_seq=self.batch, updates=updates)

    def drop_draft(self):
        if self.draft:
            self.send_batch([{"op": "cancelled", "command_id": self.draft}])
            self.draft = None

    def screen_changed(self, frame):
        detail = self.inspect_detail
        if detail and detail[0] is frame and detail[1].size == self.latest.size:
            return difference(detail[1], self.latest) > 0.08
        return difference(frame, self.latest) > 0.08

    def judge(self, action, frame):
        if self.screen_changed(frame):
            return "changed"
        reference = self.last_action_frame
        if (action["type"] != "wait" and reference and self.history[-1:] == [action]
                and difference(reference, frame) <= 0.001):
            logging.info("Suppressed repeated action on an unchanged screen")
            return "repeated"
        return "run"

    def dispatch_task(self, action, frame, current, aliases):
        if not self.taught_tasks():
            logging.info("Ignored task action: this prompt mode has no task actions")
            self.unreported.append(())
            return []
        self.book.engaged = True
        harness = self.harness()
        outcome = (harness.apply if harness else self.book.apply)(action, current, aliases)
        if not outcome.applied:
            logging.info("Ignored task action: %s", outcome.detail)
        updates, issued = [], []
        for command in outcome.commands:
            command_id = uuid.uuid4().hex
            updates.append(dict(command_id=command_id, op="ready", command=command,
                                input_video_capture_ntp_ms=frame.stamp))
            self.pending.add(command_id)
            self.issued[command_id] = command
            issued.append((command_id, command["type"]))
        if not updates:
            self.unreported.append(())
            return updates
        self.unreported.append(self.receipts.issue("task", issued, frame.stamp, time.monotonic()).ids)
        self.acked.clear()
        self.transition(ServerState.ACTING)
        return updates

    def dispatch(self, action, frame, current=tasks.ACTIVE, aliases=None):
        if action["type"] == "task":
            return self.dispatch_task(action, frame, current, aliases)
        updates = []
        if reason := self.capabilities.refusal(action):
            logging.info("Refused %s: %s", action.get("type"), reason)
            return updates
        hangup = self.supports_hangup and self.stream is not None and self.stream.prompt_mode in ("extended", "harness")
        commands = terra.commands(action, frame.size, hangup=hangup)
        if reason := next(filter(None, map(self.capabilities.command_refusal, commands)), None):
            logging.info("Refused %s: %s", action.get("type"), reason)
            return updates
        issued = []
        for command in commands:
            if command["type"] == "computer.hangup":
                self.finished = True
                self.book.end("hangup")
                self.audio_buffer.clear()
            streamed = self.draft and command["type"] in ("computer.text", "computer.ink")
            command_id = self.draft if streamed else uuid.uuid4().hex
            if streamed:
                self.draft = None
            if command["type"] == "computer.inspect":
                self.begin_inspect(command_id, frame)
            updates.append(dict(command_id=command_id, op="ready", command=command,
                                input_video_capture_ntp_ms=frame.stamp))
            self.pending.add(command_id)
            self.issued[command_id] = command
            issued.append((command_id, command["type"]))
        self.unreported.append(self.receipts.issue(action["type"], issued, frame.stamp, time.monotonic()).ids)
        self.acked.clear()
        self.transition(ServerState.ACTING)
        return updates

    async def wait_acked(self):
        while not self.acked.is_set():
            waiting = len(self.pending)
            try:
                await asyncio.wait_for(self.acked.wait(), 12)
            except TimeoutError:
                if len(self.pending) >= waiting:
                    raise

    async def wait_peers_acked(self, inspect_id):
        while self.pending - {inspect_id}:
            waiting = len(self.pending)
            self.pending_changed.clear()
            try:
                await asyncio.wait_for(self.pending_changed.wait(), 12)
            except TimeoutError:
                if len(self.pending) >= waiting:
                    raise

    async def run(self):
        try:
            if not self.confirmed.is_set():
                await asyncio.sleep(0.45)
            previous = None
            boundary = max(self.nack_watermark, time.monotonic() - 0.5)
            prefetched_frame = None
            prefetched_inspect = False
            prefetched_same = False
            shown = None
            quiet = scheduler.Quiet(self.quiet_idle_s)
            step = 0
            while self.max_steps <= 0 or step < self.max_steps:
                step += 1
                await self.wait_acked()
                if await self.refused_too_often():
                    return
                self.issued.clear()
                if prefetched_frame is not None and prefetched_frame.received >= self.nack_watermark:
                    frame = prefetched_frame
                    is_inspect = prefetched_inspect
                    unchanged = prefetched_same
                    confirmed_detail = prefetched_inspect
                    prefetched_frame = None
                    prefetched_inspect = False
                    self.transition(ServerState.PERCEIVING)
                else:
                    prefetched_frame = None
                    confirmed_detail = False
                    frame = await self.select(previous, max(boundary, self.nack_watermark), allow_static=(previous is None))
                    is_inspect = bool(
                        previous and frame.size[0] > previous.size[0] and frame.size[1] > previous.size[1]
                    )
                    unchanged = False
                prefetched_same = False
                if not unchanged:
                    shown = frame
                self.inspect_detail = (frame, previous) if confirmed_detail else None
                self.transition(ServerState.THINKING)
                heard = False
                reply = Reply(self, frame)
                if self.stream:
                    extended = self.stream.prompt_mode in ("extended", "harness")
                    turn = sglang_session.TurnInput(
                        monotonic_s=time.monotonic() - self.started_at,
                        frame_time_s=(frame.received if frame.captured is None else frame.captured) - self.started_at,
                        frame_time_note="arrival time" if frame.captured is None else "",
                        rtt_s=self.rtt_s,
                        rtt_note="" if self.rtt_s is None else "upper bound",
                        command_receipts=self.receipts.describe(),
                        held_modifiers=list(self.held_modifiers),
                        confirmed_commands=self.receipts.confirmed_actions(),
                        image=frame.video.to_image(),
                        image_size=frame.size,
                        capture_ntp_ms=frame.stamp,
                        user_text=self.pending_user_text,
                        speech_text=self.pending_speech_text,
                        receipt_summary=self.pending_receipt,
                        nack_summary=self.pending_nack,
                        interrupted_summary=self.pending_interruption,
                        held_summary=self.pending_hold,
                        view_info=frame.view_info,
                        is_inspect=is_inspect,
                        unchanged=unchanged,
                        audio_pcm=self.drain_audio_pcm(),
                        succeeded=self.receipts.succeeded(self.unreported),
                        task_summary=self.book.notice(include=extended and self.stream.turns != 0),
                    )
                    self.unreported = []
                    heard = bool(turn.audio_pcm or turn.user_text)
                    self.reply = reply
                    self.pending_user_text = ""
                    self.pending_speech_text = ""
                    self.pending_receipt = ""
                    self.pending_nack = ""
                    self.pending_interruption = ""
                    self.pending_hold = ""
                    action, elapsed = await self.stream.step(turn, self.book.context() or sglang_session.VOICE_TASK, reply)
                    logging.info("SGLang %s frame=%dx%d audio_ms=%d generate_ms=%.1f",
                                 self.stream.profile_name, *frame.size, len(turn.audio_pcm) // 32, elapsed * 1000)
                else:
                    context = dict(platform=self.platform, task=self.task, previous_actions=self.history[-8:])
                    if limits := self.capabilities.prompt():
                        context["client_limits"] = limits
                    action = await terra.decide(self.http, frame.video.to_image(), context)
                    self.unreported = []
                if not reply.actions:
                    reply.add(action)
                await asyncio.wait_for(self.confirmed.wait(), 35)
                reply.flush()
                self.reply = None
                if self.stream and reply.refused and reply.verdict != "interrupted":
                    self.pending_receipt = ", ".join(filter(None, [self.pending_receipt, *reply.refused]))
                logging.info("step %d: %s", step, [item["type"] for item in reply.actions])
                idle = all(item["type"] in ("wait", "task") for item in reply.actions)
                if reason := self.stuck_reason(reply):
                    detail = reply.refused[0] if reason == "unsupported" else ""
                    await self.end_stuck(reason, self.stuck_replies, reply.actions[0], reply.frame, detail)
                    return
                if reply.verdict == "changed":
                    quiet.reset()
                    previous, boundary = frame, frame.received
                    continue
                repeated = reply.verdict == "repeated"
                if idle or repeated:
                    if heard or self.unread():
                        step = 0
                        quiet.reset()
                    elif step == self.max_steps:
                        self.transition(ServerState.IDLE)
                        return
                    if not repeated:
                        self.last_action_frame = None
                        self.refused_replies = 0
                    previous = frame
                    if reply.refused and not repeated and reply.verdict == "run":
                        prefetched_frame, prefetched_same, prefetched_inspect = frame, True, False
                        boundary = time.monotonic()
                        continue
                    quiet_wakes = not repeated and self.stream is not None
                    boundary = time.monotonic()
                    deadline = quiet.deadline(boundary, self.max_steps > 0) if quiet_wakes else None
                    watched = await self.watch_for_change(
                        previous, shown, heartbeat=quiet_wakes, since=boundary, deadline=deadline)
                    prefetched_frame, prefetched_same, prefetched_inspect = watched.frame, watched.same, False
                    boundary = time.monotonic()
                    if watched.expired:
                        self.transition(ServerState.IDLE)
                        return
                    if watched.idle:
                        step = max(step - 1, 0)
                    else:
                        quiet.reset()
                    continue
                quiet.reset()
                done = reply.actions[:reply.sent]
                self.pending_hold = reply.held_summary()
                last = done[-1]["type"]
                if last == "finish" and not self.unread():
                    self.transition(ServerState.IDLE)
                    return
                if last == "inspect":
                    await self.wait_peers_acked(self.inspect_command_id)
                else:
                    await self.wait_acked()
                if not self.refusal:
                    self.refused_replies = 0
                self.history = (self.history + [item for item in done if item["type"] not in ("wait", "task")])[-8:]
                if last == "inspect":
                    self.last_action_frame = None
                    previous = frame
                    prefetched_frame, prefetched_inspect = await self.wait_for_inspect()
                    if not prefetched_inspect:
                        await self.wait_acked()
                        prefetched_frame = self.latest
                    boundary = time.monotonic()
                    continue
                self.last_action_frame = frame
                previous, boundary = frame, self.acked_at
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
    abilities = capabilities.Capabilities.parse(body["session"]["computer"], platform)
    session = Session(request.app[HTTP], platform, abilities=abilities)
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
    aioice.ice.get_host_addresses = rtc_addresses
    ignore_empty_h264_packets()
    logging.basicConfig(level=logging.INFO)
    logging.getLogger("aioice").setLevel(logging.WARNING)
    app = web.Application()
    app.cleanup_ctx.append(resources)
    app.router.add_post("/realtime/sd", offer)
    if signal_socket := os.getenv("SD_SIGNAL_SOCKET"):
        web.run_app(app, path=signal_socket)
    else:
        web.run_app(app, host="127.0.0.1", port=8790)
