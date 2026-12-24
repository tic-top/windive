import asyncio
from enum import Enum
from ipaddress import IPv4Address
import json
import logging
import math
import os
import re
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
import magpie
import official_dsl
import receipts
import scheduler
import sglang_session
import tasks
import voice
from boundary import DESCRIPTIONS, reobserve_reason

AUDIO_RATE = 16000
AUDIO_TOKEN_BYTES = AUDIO_RATE * 2 * 80 // 1000
AUDIO_MAX_BYTES = AUDIO_RATE * 2 * 30
STUCK_TURNS_SAVED = 60
TASK_ONLY_REPLIES = 6
BACKENDS = {"chat": magpie.MagpieSession, "sglang": sglang_session.SglangStreamSession}
NACK_TIME = re.compile(r"\b(since|latest)=(None|\d+(?:\.\d+)?)")
STUCK_MESSAGES = {
    "changed": "The screen kept changing before the model could act",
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

    @property
    def taken(self):
        return self.received if self.captured is None else self.captured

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
        self.held = None
        self.turn_ended = False

    def carried(self):
        return [action for action in self.actions[:self.sent] if action["type"] != "task"]

    @property
    def idle(self):
        return all(action["type"] == "task" for action in self.actions)

    def stop(self):
        self.verdict = "interrupted"
        shown = self.typed[:-1] if self.session.draft else ""
        typed = f' The text being written stopped after "{shown[-80:]}"' if shown.strip() else ""
        return f"Commands sent: {len(self.carried())}.{typed}"

    def preview(self, action, added):
        session = self.session
        if self.turn_ended:
            return
        if not session.confirmed.is_set() or self.verdict not in (None, "run"):
            return
        if self.verdict is None:
            if session.screen_changed(self.frame):
                return
            self.verdict = "run"
        updates = self.finished(action)
        if self.sent == len(self.actions) and not self.turn_ended:
            self.blocked([action])
        if self.verdict not in (None, "run") or self.turn_ended:
            session.drop_draft()
            if updates:
                session.send_batch(updates)
            return
        if not session.draft:
            session.draft, added = uuid.uuid4().hex, action["text"]
            updates.append({"op": "begin", "command_id": session.draft, "input_video_capture_ntp_ms": self.frame.stamp,
                            "command_type": "computer.text"})
        if added:
            updates.append({"op": "delta", "command_id": session.draft, "field": "text", "append": added})
        self.typed = action["text"]
        session.send_batch(updates)

    def cancel_preview(self):
        self.typed = ""
        self.session.drop_draft()

    def refuse(self, reasons):
        self.refused = list(reasons)

    def add(self, action):
        if not self.turn_ended:
            self.actions.append(action)

    def flush(self):
        if self.actions and self.actions[-1]["type"] == "hangup" and (self.session.unread() or self.session.pending_nack):
            self.actions.pop()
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
        reason, kind = self.held
        return f"Commands sent: {len(self.carried())}. Held until the next picture: {kind} ({DESCRIPTIONS[reason]})."

    def finished(self, ahead=None):
        updates = []
        while self.session.confirmed.is_set() and self.verdict in (None, "run") and self.sent < len(self.actions):
            action = self.actions[self.sent]
            if action["type"] == "task":
                self.sent += 1
                dispatched = self.session.dispatch(action, self.frame)
                updates += dispatched
                if any(update["command"]["type"] == "computer.task.finish" for update in dispatched):
                    del self.actions[self.sent:]
                    self.turn_ended = True
                continue
            if self.verdict is None:
                self.verdict = "changed" if self.session.screen_changed(self.frame) else "run"
                continue
            if self.blocked([ahead] if ahead else []):
                break
            self.sent += 1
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
        self.book = tasks.TaskBook()
        self.last_action_frame = None
        self.confirmed = asyncio.Event()
        self.speech = None
        self.ignore_speech = False
        self.finished = False
        self.started_at = self.receipts.origin
        self.nack_watermark = 0.0
        self.held_modifiers = []
        self.pending_user_text = ""
        self.pending_user_tasks = []
        self.pending_speech_text = ""
        self.pending_receipt = ""
        self.pending_refused = ""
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
        self.quiet_idle_s = float(os.getenv("SD_QUIET_IDLE_S", "60"))
        self.stuck_limit = int(os.getenv("SD_STUCK_LIMIT", "5"))
        self.stuck_replies = 0
        self.last_reply = None
        self.repeats = 0
        self.repeated_replies = 0
        self.issued = {}
        self.refusal = None
        self.refused_replies = 0
        self.audio_buffer = bytearray()
        backend = BACKENDS[os.getenv("SD_BACKEND", "chat").lower()]
        self.stream = backend(http, platform, abilities=self.capabilities, book=self.book)
        self.quiet_wake_s = float(os.getenv("SD_QUIET_WAKE_S", backend.quiet_wake_s))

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
        await self.stream.close()
        await self.peer.close()
        await asyncio.gather(*self.stream.closing, return_exceptions=True)
        await self.stream.close()

    def send(self, kind, **fields):
        if self.channel.readyState == "open":
            self.channel.send(json.dumps(dict(type=kind, event_id=uuid.uuid4().hex, **fields)))

    def unread(self):
        return bool(self.pending_user_text)

    def busy(self):
        return self.worker is not None and not self.worker.done()

    def interrupt(self, next_state=ServerState.IDLE, resume=False):
        resume = resume and self.busy() and self.confirmed.is_set()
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
        unsupported = reply.refused and reply.idle and reply.verdict != "interrupted"
        reason = "unreadable" if reply.unreadable else "unsupported" if unsupported else "changed" if reply.verdict == "changed" else None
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
        report = {
            "reason": reason, "count": count, "session": self.id, "platform": self.platform,
            "seconds": round(time.monotonic() - self.started_at, 1), "task": self.book.request(),
            "action": action,
            "turns": self.stream.transcript_log[-STUCK_TURNS_SAVED:],
            "stream": {name: getattr(self.stream, name) for name in (
                "profile_name", "context_limit", "estimated_tokens", "rollovers")},
        }
        try:
            folder = await asyncio.to_thread(evidence.save, report, frame.video.to_image())
            logging.warning("Stuck session saved to %s", folder)
        except OSError as error:
            logging.warning("Stuck session could not be saved: %s", error)
        self.fail(f"{STUCK_MESSAGES[reason]} ({', '.join(filter(None, [f'{count} times', detail]))})", type="model_stuck")

    def push_audio_pcm(self, pcm_bytes):
        if self.finished or not self.stream.hears:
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

    def submit(self, text, final=True, source="text", task=None):
        if source == "speech":
            self.pending_speech_text = text
        else:
            task = task or self.book.submit(text).task
            self.pending_user_tasks.append(task.id)
            self.pending_user_text = "\n".join(filter(None, [self.pending_user_text, text]))
            if self.busy() and not self.interruptible:
                return
        self.interrupt()
        self.refusal, self.refused_replies = None, 0
        self.confirmed.clear()
        if final:
            self.confirmed.set()
        self.worker = self.spawn(self.run())

    def session_nack(self, text):
        clock = self.receipts.clock
        now = self.receipts.session_time(time.monotonic())

        def moment(match):
            if match[2] == "None":
                return f"{match[1]}={now:.6f}"
            value = float(match[2])
            return f"{match[1]}={clock.to_session(value) if clock.aligned else value:.6f}"

        return NACK_TIME.sub(moment, text)

    def client_wait(self, timestamp):
        clock = self.receipts.clock
        if clock.aligned:
            return {"type": "computer.wait", "timestamp": round(max(0.0, timestamp - (clock.low + clock.high) / 2), 6)}
        remaining = timestamp - self.receipts.session_time(time.monotonic())
        return {"type": "computer.sleep", "ms": round(min(max(remaining, 0.0) * 1000, official_dsl.SLEEP_LIMIT_MS), 3)}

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
            self.drop_speech()
            self.interrupt()
            self.go_on()
            return
        self.speech = None if final else text

    def drop_speech(self):
        if self.speech and not self.pending_speech_text:
            self.pending_refused = "\n".join(filter(None, [
                self.pending_refused, f"The user did not finish saying “{self.speech}”. Do not act on it."]))
        self.speech, self.pending_speech_text = None, ""

    def go_on(self):
        if self.book.open_tasks():
            self.confirmed.set()
            self.worker = self.spawn(self.run())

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
                if self.speech is not None:
                    self.drop_speech()
                self.submit(text, task=entry.task)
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
                speaking = self.speech is not None
                self.drop_speech()
                self.audio_buffer.clear()
                if speaking:
                    self.interrupt()
                    self.go_on()
            elif kind in ("computer.input.nack", "session.close"):
                takeover = kind == "computer.input.nack"
                if self.speech is not None:
                    self.ignore_speech = True
                    self.drop_speech()
                    if self.book.open_tasks():
                        self.confirmed.set()
                if self.interruptible or not takeover:
                    self.interrupt(ServerState.INTERRUPTED if takeover else ServerState.IDLE, resume=takeover)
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
                        self.pending_nack = self.session_nack(raw_nack.strip())
                    else:
                        nack_kind = event.get("kind", "all")
                        since = event.get("since")
                        scope = {"click": "all"}.get(nack_kind, nack_kind)
                        moment = since if isinstance(since, (int, float)) and not isinstance(since, bool) else None
                        self.pending_nack = self.session_nack(f"NACK user-input scope={scope} since={moment} latest={moment}")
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
            statuses.append(f"{entry.name} {entry.status}")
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
                    if self.interruptible:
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
                if frame.taken > boundary and (not previous or frame.stamp > previous.stamp):
                    return frame
            await asyncio.sleep(0.03)
        raise TimeoutError("video")

    def moved(self, before, after):
        return difference(before, after) > 0.001

    async def watch_for_change(self, previous, shown, *, since=None, deadline=None):
        self.transition(ServerState.WATCHING)
        return await scheduler.watch(self, previous, shown, since=since, deadline=deadline)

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

    def count_repeat(self, done, frame):
        same = done == self.last_reply and self.last_action_frame and difference(self.last_action_frame, frame) <= 0.001
        self.repeats = self.repeats + 1 if same else 0
        self.last_reply = done
        if self.repeats:
            self.repeated_replies += 1
            logging.info("The model sent the same commands again on an unchanged screen, %d in a row", self.repeats)

    def dispatch_task(self, action, frame):
        outcome = self.stream.harness.apply(action)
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

    def dispatch(self, action, frame):
        if action["type"] == "task":
            return self.dispatch_task(action, frame)
        updates, issued = [], []
        for command in official_dsl.wire(action, frame.size, self.client_wait):
            if command["type"] == "computer.hangup":
                self.finished = True
                self.book.end("hangup")
                self.audio_buffer.clear()
            streamed = self.draft and command["type"] == "computer.text"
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
            task_only = 0
            while True:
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
                reply = Reply(self, frame)
                turn = sglang_session.TurnInput(
                    monotonic_s=time.monotonic() - self.started_at,
                    frame_time_s=frame.taken - self.started_at,
                    command_receipts=self.receipts.describe(),
                    held_modifiers=list(self.held_modifiers),
                    confirmed_commands=self.receipts.confirmed_actions(),
                    confirmed_times=tuple(self.receipts.confirmed_times()),
                    image=frame.video.to_image(),
                    image_size=frame.size,
                    capture_ntp_ms=frame.stamp,
                    user_text=self.pending_user_text,
                    user_tasks=tuple(self.pending_user_tasks),
                    speech_text=self.pending_speech_text,
                    receipt_summary=self.pending_receipt,
                    refused_summary=self.pending_refused,
                    nack_summary=self.pending_nack,
                    interrupted_summary=self.pending_interruption,
                    held_summary=self.pending_hold,
                    view_info=frame.view_info,
                    is_inspect=is_inspect,
                    unchanged=unchanged,
                    audio_pcm=self.drain_audio_pcm(),
                    succeeded=self.receipts.succeeded(self.unreported),
                    task_summary=self.book.notice(include=self.stream.turns != 0),
                )
                self.unreported = []
                self.reply = reply
                self.pending_user_text = ""
                self.pending_user_tasks = []
                self.pending_speech_text = ""
                self.pending_receipt = ""
                self.pending_refused = ""
                self.pending_nack = ""
                self.pending_interruption = ""
                self.pending_hold = ""
                elapsed = await self.stream.step(turn, reply)
                logging.info("Model %s frame=%dx%d audio_ms=%d generate_ms=%.1f",
                             self.stream.profile_name, *frame.size, len(turn.audio_pcm) // 32, elapsed * 1000)
                await asyncio.wait_for(self.confirmed.wait(), 35)
                reply.flush()
                self.reply = None
                if reply.refused and reply.verdict != "interrupted":
                    self.pending_refused = "\n".join(filter(None, [self.pending_refused, *reply.refused]))
                logging.info("reply: %s", [item["type"] for item in reply.actions])
                if reason := self.stuck_reason(reply):
                    detail = reply.refused[0] if reason == "unsupported" else ""
                    await self.end_stuck(reason, self.stuck_replies, reply.refused[:1], reply.frame, detail)
                    return
                if reply.verdict == "changed":
                    quiet.reset()
                    previous, boundary = frame, frame.received
                    continue
                if reply.idle:
                    self.last_action_frame, self.refused_replies = None, 0
                    previous, boundary = frame, time.monotonic()
                    task_only = task_only + 1 if reply.actions else 0
                    working = bool(self.book.open_tasks())
                    answered = working and 0 < task_only <= TASK_ONLY_REPLIES and self.stream.harness.pending
                    if (reply.refused or answered) and not self.screen_changed(frame):
                        prefetched_frame, prefetched_same, prefetched_inspect = frame, True, False
                        continue
                    free = math.isfinite(self.quiet_wake_s)
                    if not free and not working:
                        self.transition(ServerState.IDLE)
                        return
                    deadline = quiet.deadline(boundary) if free else None
                    watched = await self.watch_for_change(previous, shown, since=boundary, deadline=deadline)
                    prefetched_frame, prefetched_same, prefetched_inspect = watched.frame, watched.same, False
                    boundary = time.monotonic()
                    if watched.expired:
                        self.transition(ServerState.IDLE)
                        return
                    if not watched.idle:
                        quiet.reset()
                    continue
                quiet.reset()
                task_only = 0
                done = reply.actions[:reply.sent]
                self.count_repeat(done, frame)
                self.pending_hold = reply.held_summary()
                last = done[-1]["type"]
                if last == "hangup":
                    self.transition(ServerState.IDLE)
                    return
                if last == "inspect":
                    await self.wait_peers_acked(self.inspect_command_id)
                else:
                    await self.wait_acked()
                if not self.refusal:
                    self.refused_replies = 0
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
    if os.getenv("SD_BACKEND", "chat").lower() not in BACKENDS:
        raise SystemExit(f"SD_BACKEND is one of {', '.join(BACKENDS)}")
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
