import asyncio
from collections import Counter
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
import harness
import magpie
import memory
import official_dsl
import receipts
import scheduler
import sglang_session
import tasks
import voice
from boundary import DESCRIPTIONS, reobserve_reason

AUDIO_RATE = 16000
AUDIO_MAX_BYTES = AUDIO_RATE * 2 * 30
STUCK_TURNS_SAVED = 60
TASK_ONLY_REPLIES = 6
WITHOUT_PICTURE = ("hangup", "release", "confirm cancel")
DRAWN = ("computer.ink", "computer.canvas", "computer.canvas.list", "computer.annotations.clear")
CHANGED = "the screen changed first"
BACKENDS = {"chat": magpie.MagpieSession, "sglang": sglang_session.SglangStreamSession}
NACK_SCOPE = re.compile(r"\bscope=(\w+)")
MOUSE = {"move", "click", "drag", "scroll", "angle", "inspect"}
KEYS = {"text", "press", "hold", "hotkey"}
STOPPED_BY = {"pointer": MOUSE, "keyboard": MOUSE | KEYS, "all": MOUSE | KEYS | {"sleep", "wait"}}
VIDEO_PAUSE_S = 600
UNCHANGED_S = 2
REVIEW = {"computer.confirm"}
CONFIRMING = {"computer.confirm", "computer.confirm.cancel"}
PAUSES = {"computer.sleep", "computer.wait"}
STOP = "computer.stop"
KEPT = {"computer.release", STOP}
TOUCHED = "the user did something first"
REVIEWING = "the review is still running"
NACK_TIME = re.compile(r"\b(since|latest)=(None|\d+(?:\.\d+)?)")
STUCK_MESSAGES = {
    "cut": "The model kept writing the same text up to the length limit",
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


def merged_nacks(before, after):
    lines = {}
    for line in filter(None, f"{before}\n{after}".split("\n")):
        scope = NACK_SCOPE.search(line)
        key = scope[1] if scope else line
        since = NACK_TIME.search(lines.get(key, line))
        times = dict(NACK_TIME.findall(line))
        first = since[0] if since and since[2] != "None" and float(since[2]) <= float(times.get("latest", 0)) else None
        lines[key] = NACK_TIME.sub(lambda match: first if first and match[1] == "since" else match[0], line)
    return "\n".join(lines.values())


def name(action):
    return "confirm cancel" if action.get("cancel") else action["type"]


def described(action):
    return harness.action_text(action) if action["type"] == "task" else action["type"]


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
        self.partial = False
        self.cut_text = ""
        self.verdict = None
        self.unreadable = False
        self.refused = []
        self.held = None
        self.turn_ended = False
        self.unheard = []
        self.stayed = []
        self.stopped = set()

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
            if session.outdated(self.frame):
                return
            self.judge()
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
        typed, self.typed = self.typed[:-1] if self.session.draft else "", ""
        self.session.drop_draft()
        self.partial = bool(typed.strip())
        return self.partial

    def judge(self):
        self.verdict = "changed" if self.session.outdated(self.frame) else "run"

    def refuse(self, reasons):
        self.refused = list(reasons)

    def add(self, action):
        if self.turn_ended and action["type"] != "hangup":
            self.unheard.append(described(action))
        else:
            self.actions.append(action)

    def left_out(self):
        return self.stayed + ([f"The last task was stopped, so what followed was not run: {', '.join(self.unheard)}."] if self.unheard else [])

    def flush(self):
        if self.actions and self.actions[-1]["type"] == "hangup" and self.session.unread():
            self.actions.pop()
            self.stayed = [sglang_session.STILL_HERE]
        updates = self.finished()
        if self.verdict not in (None, "run"):
            self.session.drop_draft()
        if updates:
            self.session.send_batch(updates)

    def blocked(self, ahead):
        done = self.actions[:self.sent]
        upcoming = self.actions[self.sent:] + ahead
        if name(upcoming[0]) in self.stopped:
            reason = TOUCHED
        elif name(upcoming[0]) not in WITHOUT_PICTURE and self.session.waiting_for() & REVIEW:
            reason = REVIEWING
        else:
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
        return f"Commands sent: {len(self.carried())}. Held until the next picture: {kind} ({DESCRIPTIONS.get(reason, reason)})."

    def finished(self, ahead=None):
        updates = []
        while self.session.confirmed.is_set() and self.verdict in (None, "run") and self.sent < len(self.actions):
            action = self.actions[self.sent]
            if action["type"] == "task":
                self.sent += 1
                before = self.session.ending
                dispatched = self.session.dispatch(action, self.frame)
                updates += dispatched
                if self.session.ending is not before:
                    self.turn_ended, rest = True, self.actions[self.sent:]
                    del self.actions[self.sent:]
                    for item in rest:
                        self.add(item)
                continue
            if self.verdict is None and name(action) not in WITHOUT_PICTURE:
                self.judge()
                if self.verdict == "changed":
                    self.held = CHANGED, self.describe(action)
                continue
            if self.blocked([ahead] if ahead else []):
                break
            self.sent += 1
            updates += self.session.dispatch(action, self.frame)
        return updates


class Session:
    def __init__(self, http, platform, *, abilities=None, memory=None, context="", voice=True):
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
        self.voice = voice
        self.ending = None
        self.holding = False
        self.last_action_frame = None
        self.confirmed = asyncio.Event()
        self.speech = None
        self.finished = False
        self.started_at = self.receipts.origin
        self.nack_watermark = 0.0
        self.held_modifiers = []
        self.words = []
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
        self.restless = False
        self.last_cut = ""
        self.last_reply = None
        self.repeats = 0
        self.repeated_replies = 0
        self.issued = {}
        self.refusal = None
        self.refused_replies = Counter()
        self.audio_buffer = bytearray()
        self.heard = b""
        backend = BACKENDS[os.getenv("SD_BACKEND", "chat").lower()]
        self.stream = backend(http, platform, abilities=self.capabilities, book=self.book, memory=memory, context=context)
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
        self.stream.settle(self.receipts.succeeded(self.unreported))
        try:
            await self.stream.close()
            await self.peer.close()
            await asyncio.gather(*self.stream.closing, return_exceptions=True)
            await self.stream.close()
        finally:
            self.stream.harness.end()

    def send(self, kind, **fields):
        if self.channel.readyState == "open":
            self.channel.send(json.dumps(dict(type=kind, event_id=uuid.uuid4().hex, **fields)))

    def unread(self):
        return bool(self.said("text"))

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
        self.conclude()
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
        repeated, self.last_cut = reply.cut_text and reply.cut_text == self.last_cut, reply.cut_text
        reason = "cut" if repeated else "unreadable" if reply.unreadable else "unsupported" if unsupported else None
        self.stuck_replies = self.stuck_replies + 1 if reason else 0
        return reason if 0 < self.stuck_limit <= self.stuck_replies else None

    async def refused_too_often(self):
        if not self.refusal:
            return False
        refusal, self.refusal = self.refusal, None
        command = refusal["command"]
        drawn = command["type"] in DRAWN
        self.refused_replies[drawn] += 1
        count = self.refused_replies[drawn]
        if drawn:
            tool = command.get("tool", command["type"].removeprefix("computer."))
            self.pending_refused = "\n".join(filter(None, [
                self.pending_refused, f"The client refused {tool} ({refusal['code']}). The user may have turned this drawing tool off. "
                                      "Carry on without it."]))
        if not 0 < self.stuck_limit <= count:
            return False
        if drawn:
            logging.warning("The client refused %s %d times in a row, waiting for the user", tool, count)
            self.refused_replies.clear()
            self.transition(ServerState.IDLE)
            return True
        detail = f"{refusal['command']['type']} {refusal['code']}"
        await self.end_stuck("refused", count, refusal, self.latest, detail)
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
        return len(self.audio_buffer) >= sglang_session.SLOT_BYTES

    def forget_sound(self):
        self.audio_buffer.clear()
        self.heard = b""

    def listen_now(self):
        before, new = self.heard, self.drain_audio_pcm()
        self.heard = (before + new)[-sglang_session.CONTEXT_BYTES:]
        return {"audio_before": before, "audio_pcm": new}

    def drain_audio_pcm(self):
        if not self.audio_ready():
            return b""
        size = len(self.audio_buffer) // sglang_session.SLOT_BYTES * sglang_session.SLOT_BYTES
        data = bytes(self.audio_buffer[:size])
        del self.audio_buffer[:size]
        return data

    def submit(self, text, final=True, source="text", task=None):
        if source == "speech":
            if self.speech:
                self.forget_last_speech()
            self.words.append(("speech", text, f"User said: {text}"))
        else:
            task = task or self.book.submit(text).task
            self.words.append(("text", text, f"User (task{task.id}): {text}"))
            if self.busy() and self.confirmed.is_set() and not self.interruptible:
                self.hold_the_review()
                return
        self.interrupt()
        self.refusal = None
        self.refused_replies.clear()
        self.confirmed.clear()
        if final:
            self.withdraw_after_a_pause()
            self.confirmed.set()
        self.worker = self.spawn(self.run())

    def hold_the_review(self, stopped=()):
        if self.reply:
            self.reply.stopped |= {"confirm", *stopped}

    def withdraw_after_a_pause(self):
        kinds = self.waiting_for()
        if not self.interruptible or not kinds & PAUSES or kinds & REVIEW:
            return
        withdrawn = [command_id for command_id in self.pending if self.issued.get(command_id, {}).get("type") not in KEPT]
        self.send_batch([{"op": "cancelled", "command_id": command_id} for command_id in withdrawn])
        self.receipts.nack("withdrawn", withdrawn)
        self.pending.difference_update(withdrawn)
        if withdrawn:
            self.keep_task()
        self.pending_changed.set()
        if not self.pending:
            self.acked_at = time.monotonic()
            self.acked.set()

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
        if text and text != self.speech:
            self.submit(text, final, source="speech")
        elif final and text:
            self.withdraw_after_a_pause()
            self.confirmed.set()
            if not self.busy():
                self.go_on()
        elif final and self.speech:
            self.drop_speech()
            self.interrupt()
            self.go_on()
            return
        self.speech = None if final else text

    def drop_speech(self):
        if self.speech and not self.forget_last_speech():
            self.pending_refused = "\n".join(filter(None, [
                self.pending_refused, f"The user did not finish saying “{self.speech}”. Do not act on it."]))
        self.speech = None

    def forget_last_speech(self):
        place = next((index for index in reversed(range(len(self.words))) if self.words[index][0] == "speech"), None)
        if place is not None:
            del self.words[place]
        return place is not None

    def said(self, source):
        return "\n".join(text for kind, text, _ in self.words if kind == source)

    def unfinished(self):
        return bool(self.book.open_tasks() or self.words or self.reply or self.pending_interruption)

    def go_on(self):
        if self.unfinished():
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
                self.conclude()
                if not self.pending and not self.acked.is_set():
                    self.acked_at = time.monotonic()
                    self.acked.set()
            elif kind == "audio_clear":
                speaking = self.speech is not None
                self.drop_speech()
                self.forget_sound()
                if speaking:
                    self.interrupt()
                    self.go_on()
            elif kind in ("computer.input.nack", "session.close"):
                takeover = kind == "computer.input.nack"
                if takeover:
                    self.nack_watermark = time.monotonic()
                    modifiers = event.get("held_modifiers")
                    if isinstance(modifiers, list):
                        self.held_modifiers = [m for m in modifiers if isinstance(m, str)]
                    line = self.session_nack(self.nack_line(event))
                    self.pending_nack = merged_nacks(self.pending_nack, line)
                    stopped = set().union(*(STOPPED_BY.get(scope, STOPPED_BY["all"]) for scope in NACK_SCOPE.findall(line)))
                    if self.carries_on(stopped):
                        self.hold_the_review(stopped)
                        return
                    self.hold_the_review()
                    self.keep_task()
                speaking = self.speech is not None
                if speaking:
                    self.drop_speech()
                    if self.unfinished():
                        self.confirmed.set()
                if self.interruptible or speaking or not takeover:
                    self.interrupt(ServerState.INTERRUPTED if takeover else ServerState.IDLE, resume=takeover)
                self.pending.clear()
                if takeover:
                    self.receipts.nack()
                self.pending_changed.set()
                self.cancel_inspect()
                self.acked.set()
                if kind == "session.close":
                    self.finished = True
                    self.send("session.closed")
        except (KeyError, TypeError, ValueError):
            self.fail("Invalid SD control event")

    @staticmethod
    def nack_line(event):
        line = event.get("nack")
        if isinstance(line, str) and line.strip():
            return line.strip()
        kind, since = event.get("kind", "all"), event.get("since")
        moment = since if isinstance(since, (int, float)) and not isinstance(since, bool) else None
        return f"NACK user-input scope={'all' if kind == 'click' else kind} since={moment} latest={moment}"

    def waiting_for(self):
        return {self.issued[command_id]["type"] for command_id in self.pending if command_id in self.issued}

    def carries_on(self, stopped):
        kinds = {kind.removeprefix("computer.") for kind in self.waiting_for()} | ({"text"} if self.draft else set())
        return bool(kinds and stopped) and not kinds & stopped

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
                    if result.get("code") in ("user_input", "stale_context"):
                        self.nack_watermark = time.monotonic()
                    logging.info("Command interrupted by client, user_input=%s", result.get("code") == "user_input")
                    if self.issued.get(command_id, {}).get("type") not in CONFIRMING:
                        self.keep_task()
                    self.hold_the_review()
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

    def video_flows(self):
        return bool(self.peer.getReceivers())

    async def request_video_refresh(self):
        for receiver in self.peer.getReceivers():
            if receiver.track and receiver.track.kind == "video":
                for source in receiver.getSynchronizationSources():
                    await receiver._send_rtcp_pli(source.source)
                    logging.info("Requested video keyframe after unchanged screen")

    async def select(self, previous, boundary, allow_static=False):
        self.transition(ServerState.PERCEIVING)
        start = time.monotonic()
        asked, patience = (start, 0.5) if allow_static and self.unread() and self.video_flows() else (0, 0)
        refresh = start + 0.25
        while time.monotonic() - start < VIDEO_PAUSE_S:
            frame = self.latest
            stale = frame and (frame.received < self.nack_watermark or allow_static and frame.taken <= max(self.acked_at, asked))
            waited = time.monotonic() - start
            if previous and frame and frame.stamp > previous.stamp and not stale and waited >= 0.25 and (
                    frame.taken >= self.receipts.last_completed() + self.started_at or waited >= UNCHANGED_S):
                return frame
            if (previous or stale) and time.monotonic() >= refresh:
                refresh = time.monotonic() + max(self.watch_heartbeat_s, 2)
                await self.request_video_refresh()
            frame = self.latest
            if frame:
                if allow_static and previous is None and frame.received >= self.nack_watermark:
                    waited = time.monotonic() - start
                    if frame.taken <= self.acked_at and waited < 1 or frame.taken < asked and waited < patience:
                        await asyncio.sleep(0.01)
                        continue
                    return frame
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

    def outdated(self, frame):
        return self.screen_changed(frame) and not self.restless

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
        ending = self.book.last_stop(action)
        if ending:
            self.ending = ending
            if self.waiting_for() & CONFIRMING == REVIEW:
                return self.dispatch(official_dsl.parse("confirm cancel", self.capabilities), frame)
        self.unreported.append(())
        if not ending:
            outcome = self.stream.harness.apply(action)
            if not outcome.applied:
                logging.info("Ignored task action: %s", outcome.detail)
        return []

    def conclude(self):
        if not self.ending or self.reply or self.pending:
            return
        action, self.ending = self.ending, None
        outcome = self.stream.harness.apply(action)
        if "then" in action:
            self.send_batch(self.dispatch(action["then"], self.latest))
        elif outcome.commands:
            self.send_batch(self.stop_client())

    def keep_task(self):
        action, self.ending = self.ending, None
        if action:
            self.stream.harness.refuse(action, "is not done: not everything before stop was carried out"
                                       + ", and hangup was not run" * ("then" in action))

    def stop_client(self):
        kinds, self.holding = ["computer.release"] * self.holding + [STOP], False
        updates = [{"op": "ready", "command_id": uuid.uuid4().hex, "command": {"type": kind}} for kind in kinds]
        issued = {update["command_id"]: update["command"] for update in updates}
        self.pending.update(issued)
        self.issued |= issued
        self.receipts.issue("task", [(name, command["type"]) for name, command in issued.items()], self.latest.stamp, time.monotonic())
        self.acked.clear()
        self.transition(ServerState.ACTING)
        return updates

    async def wait_ended(self):
        while self.ending:
            self.pending_changed.clear()
            await asyncio.wait_for(self.pending_changed.wait(), 12)

    def dispatch(self, action, frame):
        if action["type"] == "task":
            return self.dispatch_task(action, frame)
        if action["type"] == "hangup" and self.ending:
            self.ending["then"] = action
            self.unreported.append(())
            return []
        if action["type"] in ("hold", "drag", "release"):
            self.holding = action["type"] != "release"
        updates, issued = [], []
        for command in official_dsl.wire(action, frame.size, self.client_wait):
            if command["type"] == "computer.hangup":
                self.finished = True
                self.book.end("hangup")
                self.forget_sound()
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
        while not self.acked.is_set() and not (self.words and self.waiting_for() <= REVIEW):
            waiting = len(self.pending)
            self.pending_changed.clear()
            try:
                await asyncio.wait_for(self.pending_changed.wait(), 12)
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
            self.restless = False
            quiet = scheduler.Quiet(self.quiet_idle_s)
            task_only = 0
            while True:
                await self.wait_acked()
                if await self.refused_too_often():
                    return
                self.issued = {command_id: self.issued[command_id] for command_id in self.pending if command_id in self.issued}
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
                self.pending_refused = "\n".join(filter(None, [self.pending_refused, *self.book.drain_dropped()]))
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
                    user_text=self.said("text"),
                    speech_text=self.said("speech"),
                    words=tuple(line for _, _, line in self.words),
                    receipt_summary=self.pending_receipt,
                    refused_summary=self.pending_refused,
                    nack_summary=self.pending_nack,
                    interrupted_summary=self.pending_interruption,
                    held_summary=self.pending_hold,
                    view_info=frame.view_info,
                    is_inspect=is_inspect,
                    unchanged=unchanged,
                    **self.listen_now(),
                    succeeded=self.receipts.succeeded(self.unreported),
                    task_summary=self.book.notice(include=self.stream.turns != 0),
                )
                self.unreported = []
                self.reply = reply
                self.words = []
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
                self.conclude()
                self.restless = reply.verdict == "changed" or self.restless and self.screen_changed(frame)
                if reply.verdict != "interrupted":
                    self.pending_refused = "\n".join(filter(None, [self.pending_refused, *reply.refused, *reply.left_out()]))
                logging.info("reply: %s", [item["type"] for item in reply.actions])
                if reason := self.stuck_reason(reply):
                    detail = reply.refused[0] if reason == "unsupported" else ""
                    await self.end_stuck(reason, self.stuck_replies, reply.refused[:1], reply.frame, detail)
                    return
                await self.wait_ended()
                if reply.turn_ended and not self.voice and not self.book.open_tasks():
                    self.transition(ServerState.IDLE)
                    return
                if reply.verdict == "changed" or reply.held and not reply.sent:
                    self.pending_hold = reply.held_summary()
                    quiet.reset()
                    previous, boundary = frame, frame.received
                    continue
                if reply.idle:
                    self.last_action_frame = None
                    self.refused_replies.clear()
                    if self.pending and self.waiting_for() <= REVIEW:
                        await self.wait_acked()
                        previous, boundary = frame, self.acked_at
                        continue
                    previous, boundary = frame, time.monotonic()
                    task_only = task_only + 1 if reply.actions else 0
                    working = bool(self.book.open_tasks())
                    answered = working and 0 < task_only <= TASK_ONLY_REPLIES and self.stream.harness.pending
                    if reply.refused or reply.unheard or answered:
                        if reply.partial:
                            continue
                        if self.unread() or self.screen_changed(frame):
                            previous = None
                        else:
                            prefetched_frame, prefetched_same, prefetched_inspect = frame, True, False
                        continue
                    if not working and not self.audio_ready():
                        self.transition(ServerState.IDLE)
                        return
                    deadline = quiet.deadline(boundary) if math.isfinite(self.quiet_wake_s) else None
                    watched = await self.watch_for_change(previous, shown, since=boundary, deadline=deadline)
                    if self.unread():
                        previous = None
                    else:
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
                if last == "hangup" and self.finished:
                    self.transition(ServerState.IDLE)
                    return
                if last == "inspect":
                    await self.wait_peers_acked(self.inspect_command_id)
                else:
                    await self.wait_acked()
                if not self.refusal:
                    self.refused_replies.clear()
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


def is_local(request):
    return "Origin" not in request.headers and request.host in ("127.0.0.1:8790", "localhost:8790")


async def forget(request):
    if not is_local(request):
        raise web.HTTPForbidden()
    if request.app[PEERS]:
        raise web.HTTPConflict(text="Stop every session before clearing memory.\n")
    request.app[MEMORY].forget()
    return web.Response(status=204)


async def offer(request):
    if not is_local(request) or request.content_type != "application/json":
        raise web.HTTPForbidden()
    try:
        body = await request.json()
        transport = body["transport"]
        platform = body["session"]["computer"]["platform"]
        if (transport["type"] != "webrtc" or transport["dcid"] != 0 or not isinstance(transport["sdp"], str)
                or body["session"]["type"] != "skydive" or platform not in ("macos", "windows")):
            raise ValueError()
        context = body["session"].get("context", "")
        if not isinstance(context, str):
            raise ValueError()
        remote = RTCSessionDescription(sdp=transport["sdp"], type="offer")
    except (KeyError, TypeError, ValueError):
        raise web.HTTPBadRequest()
    abilities = capabilities.Capabilities.parse(body["session"]["computer"], platform)
    session = Session(request.app[HTTP], platform, abilities=abilities, memory=request.app[MEMORY], context=context,
                      voice=remote_audio_sendrecv(remote.sdp))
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
MEMORY = web.AppKey("memory", memory.Memory)


async def resources(app):
    app[PEERS] = set()
    app[MEMORY] = memory.Memory()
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
    app.router.add_delete("/realtime/sd/memory", forget)
    if signal_socket := os.getenv("SD_SIGNAL_SOCKET"):
        web.run_app(app, path=signal_socket)
    else:
        web.run_app(app, host="127.0.0.1", port=8790)
