import asyncio
import base64
import io
import json
import logging
import math
import os
import re
import time
import uuid
import wave
from contextlib import asynccontextmanager
from dataclasses import dataclass, replace
from datetime import datetime, timezone

import av
import numpy as np
from aiohttp import ClientOSError, ConnectionTimeoutError, ServerDisconnectedError

import capabilities
import harness
import official_dsl
import official_prompt
import tasks

HELD_NOTICE = (
    "The held commands were not carried out and the rest of that reply was dropped. "
    "Look at this new picture and decide again."
)

STILL_HERE = "hangup was skipped: the user typed something new."
INTERRUPTED_NOTICE = (
    "The user stopped your last reply before it was finished. "
    "Nothing after the commands and text listed here was carried out."
)

CUT_NOTICES = {
    "confirm": "Your last reply continued after confirm. Every command after confirm was not run and will not be run later. "
               "Decide again from the confirm result and this picture.",
    "inspect": "Your last reply continued after inspect. Every command after inspect was not run.",
    "inspect_with_others": "Your last reply sent inspect together with other commands, so inspect was not run. "
                           "Send inspect alone if you still need it.",
}


def told(turn):
    words = turn.words or [f"User: {text}" for text in (turn.user_text, turn.speech_text) if text]
    return ["User took over the mouse or keyboard."] * bool(turn.nack_summary) + list(words)


def performed(actions, lines, succeeded):
    sent = [(action["type"], " ".join(line.split())) for action, line in zip(actions, lines)]
    return [f"Done: {line if len(line) <= 200 else f'{line[:200]}... ({len(line)} characters)'}"
            for (kind, line), good in zip(sent, succeeded) if good and kind not in ("hangup", "inspect")]


CHATML = ("<|im_start|>system\n{system}<|im_end|>\n<|im_start|>user\n{body}<|im_end|>\n<|im_start|>assistant\n",
          "<|im_end|>\n<|im_start|>user\n{body}<|im_end|>\n<|im_start|>assistant\n")
QWEN_IMAGE = "<|vision_start|><|image_pad|><|vision_end|>"


@dataclass(frozen=True)
class Profile:
    image: str
    audio: str
    stop: tuple
    first: str
    later: str

    def write(self, system, body, first):
        before, after = (self.first if first else self.later).split("{body}")
        return before.replace("{system}", system) + body + after


MODEL_PROFILES = {
    "raw": Profile("<image>", "<audio>", (), "{system}\n\n{body}\n\n", "{body}\n\n"),
    "qwen3_omni": Profile(QWEN_IMAGE, "<|audio_start|><|audio_pad|><|audio_end|>", ("<|im_end|>",), *CHATML),
    "qwen_vl": Profile(QWEN_IMAGE, "<|audio_bos|><|AUDIO|><|audio_eos|>", ("<|im_end|>",), *CHATML),
    "minicpm_o": Profile("(<image>./</image>)", "(<audio>./</audio>)", ("<|im_end|>",), *CHATML),
    "gemma4": Profile(
        "<|image|>", "<|audio|>", ("<turn|>",),
        "<|turn>system\n{system}<turn|>\n<|turn>user\n{body}<turn|>\n<|turn>model\n<|channel>thought\n<channel|>",
        "<turn|>\n<|turn>user\n{body}<turn|>\n<|turn>model\n<|channel>thought\n<channel|>"),
    "phi4mm": Profile("<|image_1|>", "<|audio_1|>", ("<|end|>",),
                      "<|system|>{system}<|end|><|user|>{body}<|end|><|assistant|>", "<|end|><|user|>{body}<|end|><|assistant|>"),
}


def detect_profile_name(model_path):
    lower = (model_path or "").lower()
    if any(k in lower for k in ("minicpm", "gander")):
        return "minicpm_o"
    if "gemma" in lower:
        return "gemma4"
    if any(k in lower for k in ("phi-4", "phi4")):
        return "phi4mm"
    if "qwen3" in lower and "omni" in lower:
        return "qwen3_omni"
    if any(k in lower for k in ("qwen", "ui-tars", "uitars")):
        return "qwen_vl"
    return "raw"


@dataclass
class ViewInfo:
    view: int
    cursor: int
    x: int
    y: int


@dataclass
class TurnInput:
    monotonic_s: float
    frame_time_s: float
    held_modifiers: list
    confirmed_commands: list
    image: object = None
    image_size: tuple = (0, 0)
    capture_ntp_ms: int = 0
    user_text: str = ""
    speech_text: str = ""
    words: tuple = ()
    receipt_summary: str = ""
    refused_summary: str = ""
    nack_summary: str = ""
    interrupted_summary: str = ""
    held_summary: str = ""
    view_info: ViewInfo = None
    is_inspect: bool = False
    unchanged: bool = False
    audio_pcm: bytes = b""
    audio_sample_rate: int = 16000
    succeeded: tuple = ()
    command_receipts: str = ""
    cut_summary: str = ""
    harness_summary: str = ""
    task_summary: str = ""
    confirmed_times: tuple = ()


def parse_view_sei(video):
    for entry in video.side_data[:]:
        if entry.type.name == "SEI_UNREGISTERED":
            payload = bytes(entry)
            if len(payload) >= 26 and payload[10:16] == b"SVIEW\x01":
                view = payload[16]
                cursor = payload[17]
                x_pos = int.from_bytes(payload[18:22], "big", signed=True)
                y_pos = int.from_bytes(payload[22:26], "big", signed=True)
                if 1 <= view <= 255:
                    return ViewInfo(view=view, cursor=cursor, x=x_pos, y=y_pos)
    return None


def visual_blocks(size):
    width, height = size
    if width <= 0 or height <= 0:
        return 0
    return math.ceil(width / 32) * math.ceil(height / 32)


def estimate_text_tokens(text):
    if not text:
        return 0
    return max(1, math.ceil(len(text.encode("utf-8")) / 3.5))


def format_observation(turn):
    now = datetime.now(timezone.utc)
    confirmed = list(turn.confirmed_times or turn.confirmed_commands)[-6:]
    lines = [
        f"Date: {now.strftime('%Y-%m-%d')}",
        f"Time: {now.strftime('%H:%M:%S')}Z",
        f"Monotonic time: {turn.monotonic_s:.6f}",
        f"Frame time: {turn.frame_time_s:.6f}",
        f"Held modifiers: {', '.join(turn.held_modifiers) if turn.held_modifiers else 'none'}",
    ]
    if confirmed:
        lines.append(f"Confirmed commands: {', '.join(confirmed)}")
    if turn.command_receipts:
        lines.append(f"Command results: {turn.command_receipts}")
    if turn.view_info:
        view = turn.view_info
        lines.append(f"Display {view.view} cursor {view.cursor} ({view.x},{view.y})")
    if turn.image is not None and turn.image_size != (0, 0):
        width, height = turn.image_size
        lines.append(f"Picture: {width}x{height}{' inspect' if turn.is_inspect else ''}")
    if turn.nack_summary:
        lines.append(turn.nack_summary)
    return "\n".join(lines)


def encode_webp_data_url(image):
    buffer = io.BytesIO()
    image.save(buffer, "WEBP", quality=72, method=2)
    lossless = io.BytesIO()
    image.save(lossless, "WEBP", lossless=True, method=2)
    data = lossless.getvalue() if lossless.tell() <= buffer.tell() else buffer.getvalue()
    return "data:image/webp;base64," + base64.b64encode(data).decode("ascii")


def encode_jpeg_data_url(image, quality=90):
    buffer = io.BytesIO()
    image.save(buffer, "JPEG", quality=quality)
    return "data:image/jpeg;base64," + base64.b64encode(buffer.getvalue()).decode("ascii")


def encode_opus_data_url(pcm_bytes, sample_rate):
    buffer = io.BytesIO()
    samples = np.frombuffer(pcm_bytes, dtype=np.int16).reshape(1, -1)
    frame = av.AudioFrame.from_ndarray(samples, format="s16", layout="mono")
    frame.sample_rate = sample_rate
    with av.open(buffer, mode="w", format="ogg") as container:
        stream = container.add_stream("libopus", rate=sample_rate)
        stream.codec_context.layout = "mono"
        stream.codec_context.bit_rate = 24000
        container.mux(stream.encode(frame))
        container.mux(stream.encode(None))
    return "data:audio/ogg;base64," + base64.b64encode(buffer.getvalue()).decode("ascii")


def encode_wav_data_url(pcm_bytes, sample_rate=16000):
    buffer = io.BytesIO()
    with wave.open(buffer, "wb") as wav_file:
        wav_file.setnchannels(1)
        wav_file.setsampwidth(2)
        wav_file.setframerate(sample_rate)
        wav_file.writeframes(pcm_bytes)
    return "data:audio/wav;base64," + base64.b64encode(buffer.getvalue()).decode("ascii")


def estimate_audio_tokens(pcm_bytes, sample_rate=16000):
    if not pcm_bytes or sample_rate <= 0:
        return 0
    seconds = len(pcm_bytes) / (sample_rate * 2)
    return max(1, math.ceil(seconds * 10))


UNREADABLE_SHOWN = 120
PIXELS_NOTE = " Coordinates are pixels in the image."
TYPED_SHOWN = 80
LOST_BEFORE_ANSWER = (ServerDisconnectedError, ClientOSError, ConnectionResetError, ConnectionTimeoutError)
TEXT_LINE = re.compile(r"[ \t]*text ")


class ReplyReader:
    def __init__(self, listener=None, abilities=None, local=None, thousand=False):
        self.listener = listener
        self.abilities = abilities or capabilities.Capabilities.unrestricted()
        self.local = local or harness.Harness()
        self.size = None
        self.thousand = thousand
        self.block = None
        self.ran = 0
        self.refused = []
        self.misread = False
        self.holding = False
        self.actions = []
        self.lines = []
        self.text = ""
        self.line_start = 0
        self.shown = 0
        self.ended = False
        self.cut = ""
        self.cut_text = ""

    @property
    def idle(self):
        return bool(self.ran) and not self.actions

    @property
    def unreadable(self):
        return self.misread and not self.actions and not self.ran

    def feed(self, text):
        self.text = text
        if text.endswith("\ufffd"):
            return
        while "\n" in text[self.line_start:]:
            end = text.index("\n", self.line_start)
            self.preview(text[self.line_start:end])
            self.finish_line(text[self.line_start:end])
            self.line_start, self.shown = end + 1, 0
        self.preview(text[self.line_start:])

    def preview(self, line):
        match = TEXT_LINE.match(line)
        if self.block is not None or self.ended or not self.listener or not match:
            return
        literal = line[match.end():].removesuffix("\r")
        if not literal[self.shown:].strip() or self.abilities.refusal({"type": "text"}):
            return
        self.listener.preview({"type": "text", "text": literal}, literal[self.shown:])
        self.shown = len(literal)

    def finish_line(self, line):
        if self.block is not None:
            self.block.append(line)
            if line.strip() == harness.END_PATCH:
                self.run_local("\n".join(self.block))
            return
        if not line.strip():
            return
        change = tasks.parse_line(line)
        if harness.is_local(line) or (harness.is_change(line) and not change):
            if harness.opens_patch(line):
                self.block = [line]
            else:
                self.run_local(line.strip())
            return
        if self.ended:
            if self.actions and self.actions[-1]["type"] in CUT_NOTICES and not self.actions[-1].get("cancel") and not self.cut:
                self.cut = self.actions[-1]["type"]
            return
        try:
            action = change or official_dsl.parse(self.in_pixels(line), self.abilities)
        except ValueError as error:
            self.reject(line, error)
        else:
            self.add(action, line)

    def in_pixels(self, line):
        return official_dsl.rescale(line, official_dsl.THOUSAND, self.size) if self.thousand and self.size else line

    def run_local(self, command):
        self.block = None
        self.ran += 1
        self.local.execute(command)

    def reject(self, line, error):
        logging.warning("Unreadable command %r: %s", line.strip()[:300], error)
        begun = self.listener.cancel_preview() if self.listener and self.shown else False
        outcome = f"finished: {error}. Part of it may already be typed. Check the picture" if begun else f"carried out: {error}"
        self.refused.append(f"{line.strip()[:UNREADABLE_SHOWN]} was not {outcome}. Desktop commands after it were not run")
        self.misread = True
        self.release_held()
        self.ended = True

    def settle(self, action):
        if self.ended or not self.listener or action["type"] != "text":
            return
        rest = action["text"][self.shown:]
        if rest:
            self.listener.preview(action, rest)
            self.shown = len(action["text"])

    def refusal(self, action, line):
        if reason := self.abilities.refusal(action):
            return f"{action['type']} was not carried out: {reason}"
        try:
            if self.size and action["type"] != "task":
                official_dsl.wire(action, self.size)
        except ValueError:
            limits = "0 to 1000" if self.thousand else f"the {self.size[0]}x{self.size[1]} picture"
            return f"{line.strip()} was not carried out: coordinates outside {limits}"
        return None

    def add(self, action, line):
        if reason := self.refusal(action, line):
            self.refused.append(reason)
        elif action["type"] == "inspect" and any(item["type"] != "task" for item in self.actions):
            self.cut = "inspect_with_others"
        else:
            self.append(action, line)
            return
        self.release_held()
        self.ended = True

    def release_held(self):
        if self.holding:
            self.append(official_dsl.parse("release", self.abilities), "release")

    def append(self, action, line):
        self.settle(action)
        self.actions.append(action)
        self.lines.append(line)
        self.ended = action["type"] != "task" and official_dsl.ends_reply(action)
        if action["type"] in ("hold", "drag", "release"):
            self.holding = action["type"] != "release"
        if self.listener:
            self.listener.add(action)

    def cut_short(self):
        last, self.text = self.text[self.line_start:].removesuffix("\ufffd"), self.text[:self.line_start]
        text = TEXT_LINE.match(last)
        if self.block is None and not self.ended and text and last[text.end():].strip():
            self.finish_line(last)
            if not self.misread and self.actions and self.actions[-1]["type"] == "text":
                self.cut_text = last[text.end():]
                self.refused.append(
                    f'The reply reached the length limit: its last text line was cut after "{self.cut_text[-TYPED_SHOWN:]}". '
                    "Once that part is typed, go on from there and do not type it again")
            self.ended = True
            return
        self.block = None
        self.reject(last or "The reply", "the reply reached the length limit")

    def close(self):
        self.feed(self.text.removesuffix("\ufffd"))
        self.finish_line(self.text[self.line_start:])
        if self.block is not None:
            self.run_local("\n".join(self.block))


class SglangStreamSession:
    hears = True
    quiet_wake_s = 0.3

    def __init__(
        self,
        http,
        platform,
        base_url=None,
        model=None,
        context_limit=None,
        reset_percent=None,
        capacity_of_str_len=None,
        profile=None,
        abilities=None,
        book=None,
        memory=None,
        context="",
    ):
        self.http = http
        self.platform = platform
        self.abilities = abilities or capabilities.Capabilities.unrestricted(platform)
        self.base_url = (base_url or os.getenv("SD_SGLANG_URL", "http://127.0.0.1:30000")).rstrip("/")
        self.context = context
        self.model = model or os.getenv("SD_MODEL", "qwen-vl")
        self.profile_setting = (profile or os.getenv("SD_MODEL_PROFILE", "raw")).lower()
        self.profile_name = self.profile_setting if self.profile_setting in MODEL_PROFILES else "raw"
        self.thousand = official_prompt.thousand()
        self.harness = harness.Harness(book=book, memory=memory)
        self.local_turns = int(os.getenv("SD_HARNESS_LOCAL_TURNS", "6"))
        self.seeded = ""
        self.context_limit = int(context_limit or os.getenv("SD_CONTEXT_LIMIT", "131072"))
        self.reset_percent = float(reset_percent or os.getenv("SD_CONTEXT_RESET_PERCENT", "0.8"))
        self.capacity_of_str_len = int(capacity_of_str_len or max(65536, self.context_limit * 4))
        self.session_id = None
        self.last_rid = None
        self.estimated_tokens = 0
        self.turns = 0
        self.rollovers = 0
        self.async_swaps = 0
        self.async_compact = os.getenv("SD_ASYNC_COMPACT", "1") != "0"
        self.compress_media = os.getenv("SD_MEDIA_COMPRESSION") == "1"
        self.step_lock = asyncio.Lock()
        self.sent_stamp = 0
        self.compaction_task = None
        self.catchup_queue = []
        self.ready_session = None
        self.transcript_log = []
        self.reader = None
        self.requests = {}
        self.closing = set()

    @property
    def facts(self):
        return self.harness.facts

    def needs_rollover(self, next_tokens):
        return self.session_id is not None and (
            self.estimated_tokens + next_tokens >= int(self.context_limit * self.reset_percent)
        )

    def exceeds_hard_limit(self, next_tokens):
        return self.session_id is not None and (
            self.estimated_tokens + next_tokens >= self.context_limit
        )

    @asynccontextmanager
    async def post(self, url, payload):
        opening = self.http.post(url, json=payload, allow_redirects=False)
        try:
            response = await opening.__aenter__()
        except LOST_BEFORE_ANSWER as error:
            logging.warning("The model service dropped the connection before answering, trying once more: %r", error)
            opening = self.http.post(url, json=payload, allow_redirects=False)
            response = await opening.__aenter__()
        try:
            yield response
        finally:
            await opening.__aexit__(None, None, None)

    async def _open_id(self):
        requested_id = f"sd_{uuid.uuid4().hex}"
        payload = {
            "capacity_of_str_len": self.capacity_of_str_len,
            "session_id": requested_id,
            "streaming": True,
        }
        try:
            async with self.post(f"{self.base_url}/open_session", payload) as response:
                response.raise_for_status()
                data = await response.json()
        except asyncio.CancelledError:
            await self._close_id(requested_id)
            raise
        if isinstance(data, dict):
            if data.get("success") is False:
                raise RuntimeError("sglang open_session failed")
            return data.get("session_id") or requested_id
        if isinstance(data, str) and data:
            return data
        return requested_id

    async def _close_id(self, sid):
        if not sid:
            return
        request = self.requests.pop(sid, None)
        if request and not request.done():
            closing = asyncio.create_task(self._close_after(request, sid))
            self.closing.add(closing)
            closing.add_done_callback(self.closing.discard)
            return
        try:
            async with self.post(f"{self.base_url}/close_session", {"session_id": sid}) as response:
                await response.read()
        except Exception:
            pass

    async def _close_after(self, request, sid):
        await asyncio.wait([request])
        if not request.cancelled():
            request.exception()
        await self._close_id(sid)

    async def resolve_profile(self):
        if self.profile_setting in MODEL_PROFILES:
            self.profile_name = self.profile_setting
            return self.profile_name
        if self.profile_setting == "auto":
            detected = None
            get_fn = getattr(self.http, "get", None)
            if callable(get_fn):
                try:
                    async with get_fn(f"{self.base_url}/get_model_info", allow_redirects=False) as response:
                        if getattr(response, "status", 200) < 400:
                            info = await response.json()
                            if isinstance(info, dict):
                                detected = info.get("model_path") or info.get("served_model_name")
                except Exception:
                    pass
            self.profile_name = detect_profile_name(detected or self.model)
        return self.profile_name

    async def open(self):
        if self.session_id:
            return self.session_id
        await self.resolve_profile()
        if self.harness.window_used():
            self.harness.new_window()
        self.session_id = await self._open_id()
        self.last_rid = None
        self.estimated_tokens = 0
        self.turns = 0
        self.sent_stamp = 0
        return self.session_id

    async def close(self):
        if self.compaction_task and not self.compaction_task.done():
            self.compaction_task.cancel()
            try:
                await self.compaction_task
            except BaseException:
                pass
        self.compaction_task = None
        self.catchup_queue.clear()
        self.transcript_log.clear()
        ready = self.ready_session
        self.ready_session = None
        if ready:
            await self._close_id(ready["session_id"])
        if not self.session_id:
            return
        sid = self.session_id
        self.session_id = None
        self.last_rid = None
        await self._close_id(sid)

    def attach_media(self, payload, turn):
        if turn.image is not None:
            image_encoder = encode_webp_data_url if self.compress_media else encode_jpeg_data_url
            payload["image_data"] = [image_encoder(turn.image)]
        if turn.audio_pcm:
            encoder = encode_opus_data_url if self.compress_media else encode_wav_data_url
            payload["audio_data"] = [encoder(turn.audio_pcm, turn.audio_sample_rate)]

    async def _prefill_session(self, sid, rid, text, turn=None):
        payload = {
            "text": text,
            "sampling_params": {
                "temperature": 0.0,
                "max_new_tokens": 1,
            },
            "session_params": {
                "id": sid,
                "rid": rid,
            },
        }
        if turn is not None:
            self.attach_media(payload, turn)
        reply = await self.generate(payload)
        meta = reply.get("meta_info") or {}
        next_rid = meta.get("id") or rid
        prompt_tokens = meta.get("prompt_tokens")
        completion_tokens = meta.get("completion_tokens")
        tokens = (
            prompt_tokens + completion_tokens
            if isinstance(prompt_tokens, int) and isinstance(completion_tokens, int)
            else estimate_text_tokens(text)
        )
        return next_rid, tokens

    async def _seed_session(self, body):
        new_sid = await self._open_id()
        seed_text = self.profile.write(self.system_prompt(), body, True)
        try:
            new_rid, new_tokens = await self._prefill_session(new_sid, None, seed_text)
        except BaseException:
            await self._close_id(new_sid)
            raise
        return {"session_id": new_sid, "last_rid": new_rid, "estimated_tokens": new_tokens, "turns": 1}

    async def _catch_up(self, ready):
        while self.catchup_queue:
            queued_turn, queued_reply = self.catchup_queue.pop(0)
            queued_turn = replace(queued_turn, image=None, audio_pcm=b"")
            replay_chunk = self.build_chunk(queued_turn, False) + queued_reply
            ready["last_rid"], step_tokens = await self._prefill_session(ready["session_id"], ready["last_rid"], replay_chunk, queued_turn)
            ready["estimated_tokens"] = max(ready["estimated_tokens"] + estimate_text_tokens(replay_chunk), step_tokens)
            ready["turns"] += 1

    async def _compact_and_catchup(self, body):
        ready = await self._seed_session(body)
        try:
            await self._catch_up(ready)
        except BaseException:
            await self._close_id(ready["session_id"])
            raise
        self.ready_session = ready

    def _adopt(self, ready):
        self.session_id = ready["session_id"]
        self.last_rid = ready["last_rid"]
        self.estimated_tokens = ready["estimated_tokens"]
        self.turns = ready["turns"]
        self.sent_stamp = 0
        self.rollovers += 1
        self.harness.new_window()

    async def _apply_ready_session(self):
        if not self.ready_session:
            return False
        await self._catch_up(self.ready_session)
        old_sid = self.session_id
        if self.harness.listing() != self.seeded:
            self.harness.pending.insert(0, f"Tasks and files after the window reset:\n{self.harness.listing()}")
        self._adopt(self.ready_session)
        self.ready_session = None
        self.async_swaps += 1
        self.compaction_task = None
        if old_sid:
            await self._close_id(old_sid)
        return True

    async def _restart_session(self):
        body = self.reset_body()
        await self.close()
        self._adopt(await self._seed_session(body))

    def reset_body(self):
        self.seeded = self.harness.listing()
        return self.harness.window_reset_body(self.facts, self.harness.window + 1)

    @property
    def profile(self):
        return MODEL_PROFILES[self.profile_name]

    def system_prompt(self):
        context = self.context.replace(PIXELS_NOTE, "", 1) if self.thousand else self.context
        return "\n\n".join(filter(None, [official_prompt.render(self.abilities, self.platform, self.thousand), context]))

    def build_chunk(self, turn, is_first_turn):
        user_parts = []
        if is_first_turn:
            user_parts.append(self.harness.window_reset_body(self.facts) if self.harness.window > harness.FIRST_WINDOW
                              else self.harness.session_opening())
        user_parts.append(format_observation(turn))
        if turn.interrupted_summary:
            user_parts.append(f"{INTERRUPTED_NOTICE}\n{turn.interrupted_summary}")
        if turn.held_summary:
            user_parts.append(f"{turn.held_summary}\n{HELD_NOTICE}")
        user_parts += filter(None, [turn.refused_summary, turn.cut_summary])
        if turn.task_summary:
            user_parts.append(f"Open tasks:\n{turn.task_summary}")
        if turn.harness_summary:
            user_parts.append(turn.harness_summary)
        spoken = [f"User: {turn.user_text}"] * bool(turn.user_text) + [f"User said: {turn.speech_text}"] * bool(turn.speech_text)
        user_parts.append("\n".join(turn.words or spoken))
        if turn.audio_pcm:
            user_parts.append(self.profile.audio)
        if turn.image is not None:
            user_parts.append(self.profile.image)
        return self.profile.write(self.system_prompt(), "\n\n".join(filter(None, user_parts)), is_first_turn)

    async def step(self, turn, listener=None):
        stopped = asyncio.Event()
        running = asyncio.create_task(self._whole_step(turn, listener, stopped))
        self.closing.add(running)
        running.add_done_callback(self._step_done)
        try:
            return await asyncio.shield(running)
        except asyncio.CancelledError:
            stopped.set()
            raise

    def settle(self, succeeded):
        if self.reader:
            self.harness.facts += performed(self.reader.actions, self.reader.lines, succeeded)
            self.reader = None

    def _step_done(self, running):
        self.closing.discard(running)
        if not running.cancelled():
            running.exception()

    async def _whole_step(self, turn, listener, stopped):
        async with self.step_lock:
            if self.reader:
                if self.reader.cut and not turn.cut_summary:
                    turn = replace(turn, cut_summary=CUT_NOTICES[self.reader.cut])
                self.settle(turn.succeeded)
            if self.harness.pending:
                turn = replace(turn, harness_summary="\n\n".join(filter(None, [turn.harness_summary, self.harness.drain()])))
            try:
                return await self._step(turn, listener, stopped)
            except BaseException:
                if turn.harness_summary:
                    self.harness.pending.insert(0, turn.harness_summary)
                await self.close()
                raise

    def image_known(self, turn):
        if not (self.session_id and self.sent_stamp and turn.capture_ntp_ms):
            return False
        if turn.capture_ntp_ms == self.sent_stamp:
            return True
        return turn.unchanged and not self.compaction_task and not self.ready_session

    async def _step(self, turn, listener, stopped, depth=0):
        if self.ready_session:
            await self._apply_ready_session()
        elif self.compaction_task and self.compaction_task.done():
            logging.warning("Context compaction failed: %r", None if self.compaction_task.cancelled() else self.compaction_task.exception())
            self.compaction_task = None
            self.catchup_queue.clear()
        full_turn = turn
        if self.image_known(turn):
            turn = replace(turn, image=None)
        frame_tokens = visual_blocks(turn.image_size) if turn.image is not None else 0
        audio_tokens = estimate_audio_tokens(turn.audio_pcm, turn.audio_sample_rate)
        preview_chunk = self.build_chunk(turn, self.turns == 0)
        incoming_tokens = frame_tokens + audio_tokens + estimate_text_tokens(preview_chunk)
        if self.needs_rollover(incoming_tokens):
            if self.async_compact and not self.exceeds_hard_limit(incoming_tokens):
                if self.compaction_task is None:
                    self.compaction_task = asyncio.create_task(self._compact_and_catchup(self.reset_body()))
            else:
                if self.compaction_task is not None:
                    await self.compaction_task
                    await self._apply_ready_session()
                else:
                    await self._restart_session()
        if self.harness.pending:
            summary = "\n\n".join(filter(None, [self.harness.drain(), turn.harness_summary]))
            turn, full_turn = replace(turn, harness_summary=summary), replace(full_turn, harness_summary=summary)
        if not self.session_id:
            await self.open()
        self.harness.facts += told(turn)
        if not self.image_known(full_turn):
            turn = full_turn
        chunk = self.build_chunk(turn, self.turns == 0)
        sampling = {"temperature": 0.0, "max_new_tokens": int(os.getenv("SD_MAX_TOKENS", "2048"))}
        if self.profile.stop:
            sampling["stop"] = list(self.profile.stop)
        payload = {
            "text": chunk,
            "sampling_params": sampling,
            "session_params": {
                "id": self.session_id,
                "rid": self.last_rid,
            },
        }
        self.attach_media(payload, turn)
        payload["stream"] = listener is not None
        payload["rid"] = uuid.uuid4().hex
        reader = ReplyReader(listener, self.abilities, self.harness, self.thousand)
        reader.holding = bool(turn.held_modifiers)
        reader.size = turn.image_size if turn.image_size != (0, 0) else None
        self.remember(turn)
        self.reader = reader
        started = time.monotonic()
        reply = await self.generate_until(stopped, payload, reader)
        meta, raw_text = reply.get("meta_info") or {}, reply.get("text", "")
        if meta.get("id"):
            self.last_rid = meta["id"]
        self.transcript_log.append(
            f"turn {self.turns + 1} (t={turn.monotonic_s:.1f}s, frame={turn.capture_ntp_ms}): "
            f"text={turn.user_text or turn.speech_text or '-'} receipt={turn.receipt_summary or '-'} -> {raw_text.strip()}"
        )
        if self.compaction_task is not None:
            self.catchup_queue.append((turn, raw_text))
        prompt_tokens = meta.get("prompt_tokens")
        completion_tokens = meta.get("completion_tokens")
        if isinstance(prompt_tokens, int) and isinstance(completion_tokens, int):
            self.estimated_tokens = max(self.estimated_tokens + incoming_tokens, prompt_tokens + completion_tokens)
        else:
            self.estimated_tokens += incoming_tokens + estimate_text_tokens(raw_text)
        self.turns += 1
        self.sent_stamp = turn.capture_ntp_ms
        if stopped.is_set():
            self.remember_reply(raw_text)
            return time.monotonic() - started
        if (meta.get("finish_reason") or {}).get("type") == "length":
            reader.feed(raw_text)
            reader.cut_short()
        reader.close()
        self.remember_reply(raw_text)
        if listener is not None:
            listener.unreadable = reader.unreadable
            listener.cut_text = reader.cut_text
            listener.refuse(reader.refused)
        if reader.idle and depth < self.local_turns and not stopped.is_set():
            followup = TurnInput(
                monotonic_s=turn.monotonic_s, frame_time_s=turn.frame_time_s,
                held_modifiers=turn.held_modifiers, confirmed_commands=turn.confirmed_commands,
                confirmed_times=turn.confirmed_times, image_size=turn.image_size, capture_ntp_ms=turn.capture_ntp_ms, view_info=turn.view_info,
                harness_summary=self.harness.drain(),
            )
            self.reader = None
            return await self._step(followup, listener, stopped, depth + 1) + time.monotonic() - started
        return time.monotonic() - started

    def remember(self, turn):
        for role, kind, text in (
            ("user", "text", turn.user_text), ("user", "speech", turn.speech_text),
            ("tool", "nack", turn.nack_summary), ("tool", "interrupted", turn.interrupted_summary),
            ("tool", "receipt", turn.receipt_summary), ("tool", "not_run", turn.refused_summary), ("tool", "not_run", turn.cut_summary),
        ):
            if text:
                self.harness.record(role, kind, text)
        if turn.audio_pcm:
            self.harness.record("user", "audio", f"{len(turn.audio_pcm) * 1000 // (2 * turn.audio_sample_rate)} ms of audio")
        if turn.image is not None:
            width, height = turn.image_size
            self.harness.record("user", "screen", f"{width}x{height} {'inspect' if turn.is_inspect else 'frame'} {turn.capture_ntp_ms}")

    def remember_reply(self, raw_text):
        if raw_text.strip():
            self.harness.record("assistant", "reply", raw_text.strip())

    async def generate_until(self, stopped, payload, reader):
        if stopped.is_set():
            payload["sampling_params"]["max_new_tokens"] = 1
        running = asyncio.create_task(self.generate(payload, reader))
        stop = asyncio.create_task(stopped.wait())
        await asyncio.wait([running, stop], return_when=asyncio.FIRST_COMPLETED)
        stop.cancel()
        while not running.done():
            if reader.text:
                async with self.post(f"{self.base_url}/abort_request", {"rid": payload["rid"]}) as response:
                    await response.read()
            await asyncio.wait([running], timeout=0.02)
        return running.result()

    async def generate(self, payload, reader=None):
        sid = payload.get("session_params", {}).get("id")
        request = asyncio.create_task(self._request(payload, reader))
        self.requests[sid] = request
        return await asyncio.shield(request)

    async def _request(self, payload, reader):
        async with self.post(f"{self.base_url}/generate", payload) as response:
            response.raise_for_status()
            return await self.read_reply(response, reader) if reader else await response.json()

    async def read_reply(self, response, reader):
        if getattr(response, "content_type", None) != "text/event-stream":
            reply = await response.json()
            reader.text = reply.get("text", "")
            return reply
        reply = {}
        async for line in response.content:
            data = line.strip().removeprefix(b"data:").strip()
            if not data or data == b"[DONE]":
                continue
            reply = json.loads(data)
            if "error" in reply:
                raise RuntimeError("sglang generation failed")
            reader.feed(reply.get("text", ""))
        return reply
