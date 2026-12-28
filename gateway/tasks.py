import re
import time
from dataclasses import dataclass, field, replace

TITLE_CHARS = 100
LINE_CHARS = 160
QUEUED_LIMIT = 8
TASK_LIMIT = 64
KEY_LIMIT = 256
ALIAS = re.compile(r"v\d{1,3}", re.IGNORECASE)
TASK_ID = re.compile(r"(?:#|task)?(\d{1,9})", re.IGNORECASE)
NOTE_LIMIT = 32


def parse_line(line):
    head, _, rest = line.strip().partition(" ")
    head, rest = head.lower(), rest.strip()
    words = rest.split()
    if head == "request":
        voice = words[0].lower() if words else ""
        summary = rest[len(voice):].strip()
        if not ALIAS.fullmatch(voice) or not summary:
            return None
        return {"type": "task", "op": "request", "text": summary, "voice": voice}
    if head == "title":
        if len(words) < 2:
            return None
        return reference(words[0], {"type": "task", "op": "title", "text": rest[len(words[0]):].strip()})
    if head in ("activate", "queue") and len(words) == 1:
        return reference(words[0], {"type": "task", "op": head})
    if head == "stop" and 1 <= len(words) <= 2 and (len(words) == 1 or words[1].lower() == "success"):
        return reference(words[0], {"type": "task", "op": "stop", "success": len(words) == 2})
    return None


def reference(word, action):
    if number := TASK_ID.fullmatch(word):
        return action | {"task_id": int(number[1])}
    if ALIAS.fullmatch(word):
        return action | {"task_alias": word.lower()}
    return None


def title_of(text, limit=TITLE_CHARS):
    line = " ".join(text.split())
    return line if len(line) <= limit else f"{line[:limit - 3]}..."


@dataclass
class Task:
    id: int
    request: str
    source: str
    state: str
    event_id: str = None
    submission_id: str = None
    created: float = 0.0
    reason: str = None
    rank: int = 0
    label: str = ""
    success: bool = False
    voice: str = ""
    window: int = 0
    notes: list = field(default_factory=list)
    asked: float = field(default_factory=time.time)

    @property
    def title(self):
        return self.label or title_of(self.request)

    @property
    def open(self):
        return self.state in ("active", "queued")


@dataclass
class Submission:
    task: Task
    duplicate: bool


@dataclass
class Outcome:
    applied: bool
    commands: list
    detail: str = ""
    task_id: int = None


class TaskBook:
    def __init__(self, clock=time.monotonic):
        self.clock = clock
        self.tasks = {}
        self.next_id = 1
        self.reserve = lambda wanted: wanted
        self.carried = {}
        self.dropped = []
        self.keys = {}
        self.version = 0
        self.shown_version = 0
        self.shown_many = False
        self.ranks = 0
        self.window = 1
        self.voices = {}
        self.describe = None

    @property
    def active(self):
        return next((task for task in self.tasks.values() if task.state == "active"), None)

    @property
    def active_id(self):
        active = self.active
        return active.id if active else None

    def queued(self):
        return sorted((task for task in self.tasks.values() if task.state == "queued"), key=lambda task: task.rank)

    def enqueue(self, task):
        self.ranks += 1
        task.state, task.rank = "queued", self.ranks
        self.touch()

    def set_aside(self, task):
        first = min((other.rank for other in self.queued()), default=1)
        task.state, task.rank = "queued", first - 1
        self.touch()

    def open_tasks(self):
        active = self.active
        return ([active] if active else []) + self.queued()

    def request(self):
        active = self.active
        return active.request if active else ""

    def touch(self):
        self.version += 1

    def create(self, text, source, state, event_id=None, submission_id=None):
        task = Task(self.reserve(self.next_id), text, source, "done", event_id, submission_id, self.clock())
        self.next_id = task.id + 1
        self.tasks[task.id] = task
        if state == "queued":
            self.enqueue(task)
        else:
            task.state = state
        self.touch()
        self.trim()
        return task

    def carry(self, tasks):
        self.tasks = dict(sorted(tasks.items())[-TASK_LIMIT:])
        self.carried = {id: replace(task, notes=list(task.notes)) for id, task in self.tasks.items()}

    def changed(self, task):
        return task != self.carried.get(task.id)

    def earlier_tasks(self):
        return [self.tasks[id] for id in self.carried if id in self.tasks and not self.tasks[id].open]

    def trim(self):
        queued = self.queued()
        for task in sorted(queued[1:], key=lambda task: task.id)[:max(0, len(queued) - QUEUED_LIMIT)]:
            self.close(task, "expired")
            task.state = "paused"
            self.dropped.append(task)
        while len(self.tasks) > TASK_LIMIT:
            stale = next((task for task in self.tasks.values() if not task.open), None)
            if stale is None:
                break
            del self.tasks[stale.id]
            self.keys = {key: id for key, id in self.keys.items() if id != stale.id}
        while len(self.keys) > KEY_LIMIT:
            del self.keys[next(iter(self.keys))]

    def close(self, task, reason):
        task.state = "done"
        task.reason = reason
        self.touch()

    def displace(self):
        if self.active:
            self.set_aside(self.active)

    def known(self, key, text):
        task = self.tasks.get(self.keys.get(key)) if key else None
        return task if task and task.request == text else None

    def submit(self, text, event_id=None, submission_id=None, source="typed"):
        found = self.known(("event", event_id), text) if event_id else None
        found = found or (self.known(("submission", submission_id), text) if submission_id else None)
        if found:
            return Submission(found, True)
        self.displace()
        task = self.create(text, source, "active", event_id, submission_id)
        for key, value in ((("event", event_id), event_id), (("submission", submission_id), submission_id)):
            if value:
                self.keys[key] = task.id
        return Submission(task, False)

    def promote(self):
        queued = self.queued()
        if self.active is None and queued:
            queued[0].state = "active"
            self.touch()

    def apply(self, action):
        op = action["op"]
        task_id = action.get("task_id")
        if "task_alias" in action:
            task_id = self.voices.get(action["task_alias"])
        if op == "request":
            return self.record_request(action["voice"], action["text"].strip())
        task = self.tasks.get(task_id)
        if task is None:
            return Outcome(False, [], "unknown task")
        if op == "title":
            return self.retitle(task, action["text"])
        outcome = {"stop": self.stop, "activate": self.activate, "queue": self.requeue}[op](task)
        if outcome.applied:
            if op == "stop":
                task.success = bool(action.get("success"))
            self.note(task, {"queue": "queued", "activate": "activated",
                             "stop": "stopped with success" if task.success else "stopped"}[op])
        return outcome

    def record_request(self, voice, text):
        spoken = self.tasks.get(self.voices.get(voice))
        if spoken:
            return self.resummarize(spoken, text)
        task = next((task for task in self.open_tasks() if task.request == text), None)
        known = task is not None
        if not known:
            self.displace()
            task = self.create(text, "spoken_summary", "active")
        self.voices[voice] = task.id
        task.voice, task.window = voice, self.window
        if known:
            return Outcome(False, [], "known", task.id)
        self.note(task, f"requested as {voice}")
        return Outcome(True, [], task_id=task.id)

    def note(self, task, text):
        task.notes = (task.notes + [f"window{self.window}: {text}"])[-NOTE_LIMIT:]

    def resummarize(self, task, text):
        task.request = text
        self.note(task, f"{task.voice} summary updated")
        self.touch()
        return Outcome(True, [], "summary updated", task.id)

    def retitle(self, task, text):
        task.label = title_of(text)
        self.note(task, f"titled {task.label}")
        self.touch()
        return Outcome(True, [], task_id=task.id)

    def new_window(self):
        self.window += 1
        self.voices.clear()

    def last_stop(self, action):
        task_id = self.voices.get(action["task_alias"]) if "task_alias" in action else action.get("task_id")
        if action["op"] != "stop" or [task.id for task in self.open_tasks()] != [task_id]:
            return None
        return {"type": "task", "op": "stop", "task_id": task_id, "success": bool(action.get("success"))}

    def stop(self, task):
        if task.state == "done":
            return Outcome(False, [], "not open")
        was_active = task.state == "active"
        self.close(task, "finished")
        self.promote()
        ended = was_active and not self.open_tasks()
        commands = [{"type": "computer.stop"}] if ended else []
        return Outcome(True, commands, task_id=task.id)

    def activate(self, task):
        if task.state == "active":
            return Outcome(False, [], "already active", task.id)
        self.displace()
        task.state, task.reason = "active", None
        self.touch()
        return Outcome(True, [], task_id=task.id)

    def requeue(self, task):
        if task.state == "queued":
            return Outcome(False, [], "already queued", task.id)
        if task.state == "active" and not self.queued():
            return Outcome(False, [], "nothing else to run", task.id)
        task.reason = None
        self.enqueue(task)
        self.promote()
        return Outcome(True, [], task_id=task.id)

    def end(self, reason):
        for task in self.open_tasks():
            self.close(task, reason)
            task.state = "paused"

    def lines(self):
        if self.describe:
            return [self.describe(task) for task in self.open_tasks()]
        return [f"#{task.id} {task.state}: {title_of(task.request, LINE_CHARS)}" for task in self.open_tasks()]

    def unseen(self):
        return self.version != self.shown_version

    def attention(self):
        return self.unseen() and (len(self.open_tasks()) >= 2 or self.shown_many)

    def drain_dropped(self):
        dropped, self.dropped = self.dropped, []
        return [f"task{task.id} was set aside because more than {QUEUED_LIMIT} tasks were waiting: {title_of(task.request, LINE_CHARS)}"
                for task in dropped if not task.open]

    def notice(self, include=True):
        if not self.unseen():
            return ""
        notable = self.attention()
        self.shown_version = self.version
        self.shown_many = len(self.open_tasks()) >= 2
        if not include or not notable:
            return ""
        return "\n".join(self.lines()) or "No open tasks."
