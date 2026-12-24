import asyncio
import time
from typing import NamedTuple

CHANGE = "change"
QUIET = "quiet"
INPUT = "input"
EXPIRED = "expired"
POLL_S = 0.01


class Watched(NamedTuple):
    frame: object
    reason: str
    same: bool

    @property
    def expired(self):
        return self.reason == EXPIRED

    @property
    def idle(self):
        return self.reason == QUIET


class Quiet:
    def __init__(self, idle_s):
        self.idle_s = idle_s
        self.since = None

    def reset(self):
        self.since = None

    def deadline(self, now, limited=True):
        if self.since is None:
            self.since = now
        return self.since + self.idle_s if limited and self.idle_s > 0 else None


async def watch(session, previous, shown, *, quiet=True, since=None, deadline=None, now=time.monotonic):
    requested = now()
    since = previous.received if since is None else since
    seen = None
    moved = False
    while not session.finished:
        frame = session.latest
        current = now()
        if frame is not seen:
            seen = frame
            moved = frame.stamp > previous.stamp and session.moved(shown, frame)
        fresh = frame.stamp > previous.stamp
        if fresh and moved:
            return Watched(frame, CHANGE, False)
        if session.audio_ready() or session.unread() or session.book.attention():
            return Watched(frame, INPUT, not moved)
        if quiet:
            if deadline is not None and current >= deadline:
                return Watched(frame, EXPIRED, True)
            if fresh and current - since >= session.quiet_wake_s:
                return Watched(frame, QUIET, True)
            if 0 < session.watch_heartbeat_s <= current - requested:
                requested = current
                await session.request_video_refresh()
        await asyncio.sleep(POLL_S)
    return Watched(previous, INPUT, True)
