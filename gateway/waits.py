import asyncio

HANG_S = 30
POLL_S = 0.001


async def until(condition, poll_s=POLL_S):
    async with asyncio.timeout(HANG_S):
        while not (value := condition()):
            await asyncio.sleep(poll_s)
        return value


async def elapse(seconds):
    await asyncio.sleep(seconds)
