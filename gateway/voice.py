import asyncio
import base64
import json
import logging
from collections import deque
from pathlib import Path

import av
import numpy as np


async def transcribe(track, update, provider):
    arguments = [Path.home() / ".cache/openskydive/sensevoice"]
    child = await asyncio.create_subprocess_exec(
        "node", str(Path(__file__).with_name(provider + ".cjs")), *arguments,
        stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
    )

    async def read():
        while line := await child.stdout.readline():
            result = json.loads(line)
            if result.get("failed"):
                logging.warning("ASR could not complete recognition")
                raise RuntimeError("ASR failed")
            update(result["text"], result.get("final", False))
        raise RuntimeError("ASR exited")

    async def write():
        resample = av.AudioResampler(format="s16", layout="mono", rate=16000, frame_size=320)
        preroll = deque(maxlen=10)
        active = silence = 0
        while True:
            try:
                audio = await asyncio.wait_for(track.recv(), 1) if active else await track.recv()
            except TimeoutError:
                child.stdin.write(b"\n")
                active = silence = 0
                continue
            for frame in resample.resample(audio):
                samples = frame.to_ndarray()
                packet = base64.b64encode(samples.tobytes()) + b"\n"
                loud = np.mean(np.abs(samples.astype(np.int32))) > 120
                if not active:
                    if not loud:
                        preroll.append(packet)
                        continue
                    child.stdin.writelines(preroll)
                    preroll.clear()
                child.stdin.write(packet)
                active += 1
                silence = 0 if loud else silence + 1
                if silence >= 40 or active >= 1500:
                    child.stdin.write(b"\n")
                    active = silence = 0
                await child.stdin.drain()

    try:
        async with asyncio.TaskGroup() as group:
            group.create_task(read())
            group.create_task(write())
    finally:
        if child.returncode is None:
            try:
                child.kill()
            except ProcessLookupError:
                pass
        await child.wait()
