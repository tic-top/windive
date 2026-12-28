import json
import math
from collections import OrderedDict, deque
from dataclasses import dataclass

IN_FLIGHT = "in_flight"
SUCCEEDED = "succeeded"
FINAL_STATUSES = (SUCCEEDED, "skipped", "failed", "interrupted")
ACCEPTED = "accepted"
UNKNOWN = "unknown"
DUPLICATE = "duplicate"
INVALID = "invalid"
LEDGER_LIMIT = 512
BATCH_LIMIT = 128
OUTPUT_LIMIT = 2048
OUTPUT_SHOWN = 120
OFFSET_WINDOW = 16
CAPTURE_WINDOW_S = 60.0
SHOWN = 6
APPROVED_REVIEW = "continued"
STARTED_COMMANDS = {("macos", "computer.inspect")}


def client_seconds(value):
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    return float(value) if math.isfinite(value) and value >= 0 else None


def bounded_output(value):
    if value is None:
        return None, None
    try:
        size = len(json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",", ":")))
    except (TypeError, ValueError):
        return None, None
    return (value, size) if size <= OUTPUT_LIMIT else ({"truncated_characters": size}, size)


@dataclass
class Receipt:
    command_id: str
    command_type: str
    action: str
    sent_at: float
    frame_stamp: int | None = None
    status: str = IN_FLIGHT
    nacked: str = ""
    received_at: float | None = None
    client_timestamp: float | None = None
    timestamp_is: str | None = None
    client_time_at: float | None = None
    clock_error: float | None = None
    code: str | None = None
    output: object = None
    output_characters: int | None = None

    @property
    def confirmed(self):
        return self.status == SUCCEEDED

    @property
    def name(self):
        return self.command_type.removeprefix("computer.")


@dataclass(frozen=True)
class Batch:
    action: str
    ids: tuple


class ClientClock:
    def __init__(self, window=OFFSET_WINDOW):
        self.spans, self.window = [], window
        self.low = self.high = None

    @property
    def aligned(self):
        return self.low is not None

    def observe(self, sent, received, timestamp):
        span = (sent - timestamp, received - timestamp)
        self.spans.append(span)
        if len(self.spans) > self.window:
            self.spans.remove(max(self.spans, key=lambda known: known[1] - known[0]))
        while (low := max(known[0] for known in self.spans)) > (high := min(known[1] for known in self.spans)):
            self.spans.pop(0)
        self.low, self.high = low, high

    def to_session(self, timestamp):
        return timestamp + (self.low + self.high) / 2

    @property
    def error(self):
        return (self.high - self.low) / 2


class CaptureClock:
    def __init__(self, window_s=CAPTURE_WINDOW_S):
        self.window_s = window_s
        self.offsets = deque()

    def observe(self, stamp_ms, received):
        captured = stamp_ms / 1000
        offset = received - captured
        while self.offsets and self.offsets[-1][1] >= offset:
            self.offsets.pop()
        self.offsets.append((received, offset))
        while self.offsets[0][0] < received - self.window_s:
            self.offsets.popleft()
        return min(received, captured + self.offsets[0][1])


class ReceiptLedger:
    def __init__(self, origin, limit=LEDGER_LIMIT, platform=""):
        self.origin = origin
        self.platform = platform
        self.limit = limit
        self.entries = OrderedDict()
        self.batches = deque(maxlen=BATCH_LIMIT)
        self.clock = ClientClock()
        self.rejected = {UNKNOWN: 0, DUPLICATE: 0, INVALID: 0}
        self.evicted = 0

    def session_time(self, monotonic):
        return monotonic - self.origin

    def issue(self, action, commands, frame_stamp, now):
        names = [command_id for command_id, _ in commands]
        if len(set(names)) != len(names) or any(name in self.entries for name in names):
            raise ValueError("command_id")
        ids = []
        for command_id, command_type in commands:
            self.entries[command_id] = Receipt(
                command_id, command_type, action, self.session_time(now), frame_stamp)
            ids.append(command_id)
        self.trim()
        batch = Batch(action, tuple(ids))
        self.batches.append(batch)
        return batch

    def trim(self):
        while len(self.entries) > self.limit:
            victim = next((key for key, item in self.entries.items() if item.status != IN_FLIGHT), None)
            if victim is None:
                return
            del self.entries[victim]
            self.evicted += 1

    def receive(self, result, now):
        command_id = result.get("command_id")
        status = result.get("status")
        if not isinstance(command_id, str) or not isinstance(status, str):
            return self.reject(INVALID, None)
        entry = self.entries.get(command_id)
        if entry is None:
            return self.reject(UNKNOWN, None)
        if entry.status != IN_FLIGHT:
            return self.reject(DUPLICATE, entry)
        code = result.get("code")
        code = code if isinstance(code, str) and code else None
        if status not in FINAL_STATUSES:
            status, code = "failed", code or f"status:{result['status']}"
        entry.status = status
        entry.received_at = self.session_time(now)
        if status == SUCCEEDED:
            self.confirm(entry, result)
        else:
            entry.code = code
        return ACCEPTED, entry

    def reject(self, verdict, entry):
        self.rejected[verdict] += 1
        return verdict, entry

    def confirm(self, entry, result):
        output = result.get("output")
        if output is None and entry.command_type == "computer.confirm":
            output = APPROVED_REVIEW
        entry.output, entry.output_characters = bounded_output(output)
        timestamp = client_seconds(result.get("timestamp"))
        if timestamp is None:
            return
        entry.client_timestamp = timestamp
        entry.timestamp_is = "started" if (self.platform, entry.command_type) in STARTED_COMMANDS else "completed"
        self.clock.observe(entry.sent_at, entry.received_at, timestamp)
        entry.client_time_at = self.clock.to_session(timestamp)
        entry.clock_error = self.clock.error

    def nack(self, why="user took over", ids=None):
        for entry in self.entries.values():
            if entry.status == IN_FLIGHT and (ids is None or entry.command_id in ids):
                entry.nacked = why

    def last_completed(self):
        return max((entry.client_time_at for entry in self.recent() if entry.client_time_at is not None), default=0.0)

    def in_flight(self):
        return [entry.command_id for entry in self.entries.values() if entry.status == IN_FLIGHT]

    def succeeded(self, groups):
        return tuple(
            bool(ids) and all(self.entries.get(item) is not None and self.entries[item].confirmed for item in ids)
            for ids in groups)

    def confirmed_actions(self, limit=SHOWN):
        done = [batch.action for batch in self.batches if self.succeeded([batch.ids])[0]]
        return done[-limit:]

    def confirmed_times(self, limit=SHOWN):
        shown = []
        for batch in self.batches:
            entries = [self.entries.get(item) for item in batch.ids]
            if not entries or not all(entry is not None and entry.confirmed for entry in entries):
                continue
            times = [entry.client_time_at for entry in entries if entry.client_time_at is not None]
            shown.append(f"{batch.action} {min(times):.6f}" if times else batch.action)
        return shown[-limit:]

    def recent(self, limit=SHOWN):
        return list(self.entries.values())[-limit:]

    def describe(self, limit=SHOWN):
        return "; ".join(describe(entry) for entry in self.recent(limit) if entry.status != SUCCEEDED or entry.output is not None)


def describe(entry):
    sent = f"sent {entry.sent_at:.3f}"
    if entry.status == IN_FLIGHT:
        note = f", {entry.nacked}" if entry.nacked else ""
        return f"{entry.name} in flight ({sent}{note})"
    if entry.status != SUCCEEDED:
        return f"{entry.name} {entry.status} {entry.code or 'code unknown'} ({sent})"
    if entry.client_time_at is None:
        when = "time unknown"
    else:
        when = f"{entry.timestamp_is} at {entry.client_time_at:.3f}"
    shown = ""
    if entry.output is not None:
        text = json.dumps(entry.output, ensure_ascii=False, separators=(",", ":"))
        shown = f", output {text}" if len(text) <= OUTPUT_SHOWN else f", output {entry.output_characters} characters"
    return f"{entry.name} ok, {when} ({sent}){shown}"
