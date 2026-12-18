import base64
import io
import json
import math
import os
import time
import uuid
from dataclasses import dataclass
from datetime import datetime, timezone

import terra

STREAM_PROMPT = (
    terra.PROMPT
    + "\n"
    + '{"type":"inspect"}\n'
    + "Use inspect with no arguments when small text or UI details are unreadable at the current resolution.\n"
    + "Return <SILENT> or {\"type\":\"wait\"} when the screen is still loading or user speech is incomplete."
)

REENTRY_GUARD = (
    "Earlier commands may already have taken effect. "
    "Use this picture to decide what to do next. "
    "Do not repeat those actions blindly."
)

NACK_NOTICE = (
    "Blocked or interrupted by user input. "
    "The rest of the affected reply was skipped. "
    "All held keys, modifiers, and mouse buttons were released."
)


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
    rtt_s: float
    held_modifiers: list
    confirmed_commands: list
    image: object = None
    image_size: tuple = (0, 0)
    capture_ntp_ms: int = 0
    user_text: str = ""
    speech_text: str = ""
    receipt_summary: str = ""
    nack_summary: str = ""
    view_info: ViewInfo = None
    is_inspect: bool = False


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


def format_clock_block(turn):
    now = datetime.now(timezone.utc)
    modifiers = ", ".join(turn.held_modifiers) if turn.held_modifiers else "none"
    recent = ", ".join(turn.confirmed_commands[-6:]) if turn.confirmed_commands else "none"
    lines = [
        f"Date: {now.strftime('%Y-%m-%d')}",
        f"Time: {now.strftime('%H:%M:%S')}Z",
        f"Monotonic time: {turn.monotonic_s:.3f}",
        f"Frame time: {turn.frame_time_s:.3f}",
        f"Round-trip time: {turn.rtt_s:.3f}",
        f"Held modifiers: {modifiers}",
        f"Confirmed commands: {recent}",
    ]
    if turn.view_info:
        lines.append(
            f"Display view: {turn.view_info.view}, cursor display: {turn.view_info.cursor}, "
            f"pointer: ({turn.view_info.x}, {turn.view_info.y})"
        )
    if turn.image_size != (0, 0):
        width, height = turn.image_size
        tag = "inspect_hd" if turn.is_inspect else "normal"
        lines.append(f"Image: {width}x{height} ({visual_blocks(turn.image_size)} blocks, {tag})")
    return "\n".join(lines)


def encode_jpeg_data_url(image, quality=90):
    buffer = io.BytesIO()
    image.save(buffer, "JPEG", quality=quality)
    return "data:image/jpeg;base64," + base64.b64encode(buffer.getvalue()).decode("ascii")


def parse_model_reply(raw_text):
    text = (raw_text or "").strip()
    if not text or text in ("<SILENT>", "<EOS>", "SILENT"):
        return {"type": "wait"}
    if text.startswith("```"):
        lines = [line for line in text.splitlines() if not line.strip().startswith("```")]
        text = "\n".join(lines).strip()
    start = text.find("{")
    end = text.rfind("}")
    if start != -1 and end > start:
        text = text[start:end + 1]
    action = json.loads(text)
    if not isinstance(action, dict):
        raise ValueError("expected action object")
    return action


class SglangStreamSession:
    def __init__(
        self,
        http,
        platform,
        base_url=None,
        model=None,
        context_limit=None,
        reset_percent=None,
        capacity_of_str_len=None,
    ):
        self.http = http
        self.platform = platform
        self.base_url = (base_url or os.getenv("SD_SGLANG_URL", "http://127.0.0.1:30000")).rstrip("/")
        self.model = model or os.getenv("SD_MODEL", "qwen-vl")
        self.context_limit = int(context_limit or os.getenv("SD_CONTEXT_LIMIT", "131072"))
        self.reset_percent = float(reset_percent or os.getenv("SD_CONTEXT_RESET_PERCENT", "0.8"))
        self.capacity_of_str_len = int(capacity_of_str_len or max(65536, self.context_limit * 4))
        self.session_id = None
        self.last_rid = None
        self.estimated_tokens = 0
        self.turns = 0
        self.rollovers = 0

    def needs_rollover(self, next_tokens):
        return self.session_id is not None and (
            self.estimated_tokens + next_tokens >= int(self.context_limit * self.reset_percent)
        )

    async def open(self):
        if self.session_id:
            return self.session_id
        requested_id = f"sd_{uuid.uuid4().hex}"
        payload = {
            "capacity_of_str_len": self.capacity_of_str_len,
            "session_id": requested_id,
            "streaming": True,
        }
        async with self.http.post(
            f"{self.base_url}/open_session", json=payload, allow_redirects=False
        ) as response:
            response.raise_for_status()
            data = await response.json()
        if isinstance(data, dict):
            if data.get("success") is False:
                raise RuntimeError("sglang open_session failed")
            self.session_id = data.get("session_id") or requested_id
        elif isinstance(data, str) and data:
            self.session_id = data
        else:
            self.session_id = requested_id
        self.last_rid = None
        self.estimated_tokens = 0
        self.turns = 0
        return self.session_id

    async def close(self):
        if not self.session_id:
            return
        sid = self.session_id
        self.session_id = None
        self.last_rid = None
        try:
            async with self.http.post(
                f"{self.base_url}/close_session",
                json={"session_id": sid},
                allow_redirects=False,
            ) as response:
                await response.read()
        except Exception:
            pass

    def build_chunk(self, turn, task, is_first_turn):
        parts = []
        if is_first_turn:
            parts.append(f"[SYSTEM]\nPlatform: {self.platform}\n{STREAM_PROMPT}")
            if task:
                parts.append(f"[TASK]\n{task}")
        parts.append(f"[CLOCK]\n{format_clock_block(turn)}")
        if turn.nack_summary:
            parts.append(f"[NACK]\n{turn.nack_summary}\n{NACK_NOTICE}")
        if turn.receipt_summary:
            parts.append(f"[RECEIPT]\n{turn.receipt_summary}\n{REENTRY_GUARD}")
        if turn.user_text:
            parts.append(f"[USER_TEXT]\n{turn.user_text}")
        if turn.speech_text:
            parts.append(f"[USER_SPEECH]\n{turn.speech_text}")
        if turn.image is not None:
            parts.append("[VISION]\n<image>")
        parts.append("[ACTION]\n")
        return "\n\n".join(parts)

    async def step(self, turn, task):
        frame_tokens = visual_blocks(turn.image_size) if turn.image is not None else 0
        preview_chunk = self.build_chunk(turn, task, self.turns == 0)
        incoming_tokens = frame_tokens + estimate_text_tokens(preview_chunk)
        if self.needs_rollover(incoming_tokens):
            await self.close()
            self.rollovers += 1
        if not self.session_id:
            await self.open()
        chunk = self.build_chunk(turn, task, self.turns == 0)
        payload = {
            "text": chunk,
            "sampling_params": {
                "temperature": 0.0,
                "max_new_tokens": int(os.getenv("SD_MAX_TOKENS", "128")),
            },
            "session_params": {
                "id": self.session_id,
                "rid": self.last_rid,
            },
        }
        if turn.image is not None:
            payload["image_data"] = [encode_jpeg_data_url(turn.image)]
        started = time.monotonic()
        async with self.http.post(
            f"{self.base_url}/generate", json=payload, allow_redirects=False
        ) as response:
            response.raise_for_status()
            reply = await response.json()
        meta = reply.get("meta_info") or {}
        if meta.get("id"):
            self.last_rid = meta["id"]
        raw_text = reply.get("text", "")
        prompt_tokens = meta.get("prompt_tokens")
        completion_tokens = meta.get("completion_tokens")
        if isinstance(prompt_tokens, int) and isinstance(completion_tokens, int):
            self.estimated_tokens = max(self.estimated_tokens + incoming_tokens, prompt_tokens + completion_tokens)
        else:
            self.estimated_tokens += incoming_tokens + estimate_text_tokens(raw_text)
        self.turns += 1
        action = parse_model_reply(raw_text)
        return action, time.monotonic() - started

    async def fork(self, prompt, offset=-1, max_new_tokens=256):
        if not self.session_id:
            raise RuntimeError("cannot fork before opening session")
        payload = {
            "text": prompt,
            "sampling_params": {"temperature": 0.0, "max_new_tokens": max_new_tokens},
            "session_params": {
                "id": self.session_id,
                "rid": self.last_rid,
                "offset": offset,
            },
        }
        async with self.http.post(
            f"{self.base_url}/generate", json=payload, allow_redirects=False
        ) as response:
            response.raise_for_status()
            reply = await response.json()
        return reply.get("text", "")
