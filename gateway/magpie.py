import asyncio
import json
import math
import os
import uuid

from sglang_session import Profile, SglangStreamSession


class MagpieSession(SglangStreamSession):
    hears = False
    quiet_wake_s = math.inf
    profile = Profile("", "", (), "{body}", "{body}")

    def __init__(self, http, platform, **options):
        super().__init__(http, platform, base_url=os.getenv("SD_CHAT_URL", "http://127.0.0.1:3425/v1/chat/completions"),
                         model=os.getenv("SD_MODEL", "genai/gpt-6.1-terra"), **options)
        self.async_compact = False
        self.talks = {}

    async def resolve_profile(self):
        self.profile_name = "magpie"

    async def _open_id(self):
        sid = uuid.uuid4().hex
        self.talks[sid] = []
        return sid

    async def _close_id(self, sid):
        self.talks.pop(sid, None)

    async def generate_until(self, stopped, payload, reader):
        asking, stop = asyncio.create_task(self.generate(payload, reader)), asyncio.create_task(stopped.wait())
        await asyncio.wait([asking, stop], return_when=asyncio.FIRST_COMPLETED)
        stop.cancel()
        if not asking.done():
            asking.cancel()
            await asyncio.wait([asking])
        return {"text": reader.text} if asking.cancelled() else asking.result()

    async def generate(self, payload, reader=None):
        talk = self.talks[payload["session_params"]["id"]]
        content = [{"type": "text", "text": payload["text"]}]
        content += [{"type": "image_url", "image_url": {"url": url}} for url in payload.get("image_data", ())]
        if talk and talk[-1]["role"] == "user":
            talk[-1]["content"] += content
        else:
            talk.append({"role": "user", "content": content})
        if reader is None:
            return {}
        try:
            meta = await self.ask(talk, payload["sampling_params"]["max_new_tokens"], reader)
        finally:
            if reader.text.strip():
                talk.append({"role": "assistant", "content": reader.text})
        return {"text": reader.text, "meta_info": meta}

    async def ask(self, talk, limit, reader):
        request = {"model": self.model, "stream": True, "stream_options": {"include_usage": True}, "max_tokens": limit,
                   "messages": [{"role": "system", "content": self.system_prompt()}, *talk]}
        text, meta = "", {}
        async with self.http.post(self.base_url, json=request, allow_redirects=False) as response:
            response.raise_for_status()
            async for line in response.content:
                data = line.strip().removeprefix(b"data:").strip()
                if not data.startswith(b"{"):
                    continue
                event = json.loads(data)
                if "error" in event:
                    raise RuntimeError("Magpie generation failed")
                meta |= event.get("usage") or {}
                for choice in event.get("choices", ()):
                    text += (choice.get("delta") or {}).get("content") or ""
                    if choice.get("finish_reason"):
                        meta["finish_reason"] = {"type": choice["finish_reason"]}
                    reader.feed(text)
        return meta
