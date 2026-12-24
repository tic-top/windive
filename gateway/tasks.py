import os
import re
import time
from dataclasses import dataclass, field

TITLE_CHARS = 100
LINE_CHARS = 160
QUEUED_LIMIT = 8
TASK_LIMIT = 64
KEY_LIMIT = 256
ACTIVE = object()
ALIAS = re.compile(r"v\d{1,3}", re.IGNORECASE)

ALIASES = {
    "stop": "finish", "task.stop": "finish", "task.finish": "finish",
    "activate": "activate", "task.activate": "activate",
    "queue": "queue", "task.queue": "queue",
    "request": "request", "task.request": "request",
}
TASK_ID = re.compile(r"#?(\d{1,9})")
HARNESS_ID = re.compile(r"(?:#|task)?(\d{1,9})", re.IGNORECASE)
NOTE_LIMIT = 32

PROMPT_LINES = (
    "stop | stop N | activate N | queue N | queue CONTENT | request CONTENT\n"
    "Tasks are numbered. A new user request becomes the active task and the unfinished one it interrupted waits as queued. "
    "[TASKS] lists them when more than one is open. Work only on the active task.\n"
    "wait only observes: a task that is still loading or waiting for the user stays open and comes back when the newer one is done. "
    "When the active task is done, output stop for it, then wait for the next instruction. "
    "stop N marks task N done (stop alone: the active task) and the next queued task becomes active. "
    "stop is not finish: it never ends the session. activate N resumes task N and queues the active one. "
    "queue N puts task N behind the others. queue CONTENT adds a task to do later. "
    "request CONTENT records what the user just said aloud as a new active task. "
    "Inside one reply the tasks that request and queue CONTENT create are called v1, v2, ... in order, "
    "so a later line can use stop v1, activate v1 or queue v1. These names last only for that reply: "
    "afterwards use the numbers in [TASKS]."
)


def enabled():
    return os.getenv("SD_TASKS", "0") == "1"


def parse_harness(head, rest):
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
        return reference(words[0], {"type": "task", "op": "finish", "success": len(words) == 2})
    return None


def reference(word, action):
    if number := HARNESS_ID.fullmatch(word):
        return action | {"task_id": int(number[1])}
    if ALIAS.fullmatch(word):
        return action | {"task_alias": word.lower()}
    return None


def parse_line(line, harness=False):
    head, _, rest = line.strip().partition(" ")
    rest = rest.strip()
    if harness:
        return parse_harness(head.lower(), rest)
    op = ALIASES.get(head.lower())
    if op is None:
        return None
    number = TASK_ID.fullmatch(rest)
    if op == "request":
        return {"type": "task", "op": op, "text": rest} if rest else None
    if number:
        return {"type": "task", "op": op, "task_id": int(number[1])}
    if ALIAS.fullmatch(rest):
        return {"type": "task", "op": op, "task_alias": rest.lower()}
    if op == "queue":
        return {"type": "task", "op": op, "text": rest} if rest else None
    if op == "finish" and not rest:
        return {"type": "task", "op": op}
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
    displaced_from: int = None
    rank: int = 0
    label: str = ""
    success: bool = False
    voice: str = ""
    window: int = 0
    notes: list = field(default_factory=list)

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
    def __init__(self, clock=time.monotonic, keeps=None):
        self.clock = clock
        self.keeps = keeps or (lambda: True)
        self.engaged = False
        self.tasks = {}
        self.next_id = 1
        self.keys = {}
        self.draft = None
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

    def open_tasks(self):
        active = self.active
        return ([active] if active else []) + self.queued()

    def request(self):
        active = self.active
        return active.request if active else ""

    def touch(self):
        self.version += 1

    def create(self, text, source, state, event_id=None, submission_id=None):
        task = Task(self.next_id, text, source, "done", event_id, submission_id, self.clock())
        self.next_id += 1
        self.tasks[task.id] = task
        if state == "queued":
            self.enqueue(task)
        else:
            task.state = state
        self.touch()
        self.trim()
        return task

    def trim(self):
        queued = self.queued()
        for task in queued[:max(0, len(queued) - QUEUED_LIMIT)]:
            self.close(task, "expired")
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
        current = self.active
        if current is None:
            return None
        if self.keeps():
            self.enqueue(current)
        else:
            self.close(current, "replaced")
        return current

    def known(self, key, text):
        task = self.tasks.get(self.keys.get(key)) if key else None
        return task if task and task.request == text else None

    def submit(self, text, event_id=None, submission_id=None, source="typed"):
        found = self.known(("event", event_id), text) if event_id else None
        found = found or (self.known(("submission", submission_id), text) if submission_id else None)
        if found:
            return Submission(found, True)
        if self.draft:
            self.drop_draft()
        displaced = self.displace()
        task = self.create(text, source, "active", event_id, submission_id)
        task.displaced_from = displaced.id if displaced else None
        for key, value in ((("event", event_id), event_id), (("submission", submission_id), submission_id)):
            if value:
                self.keys[key] = task.id
        return Submission(task, False)

    def hear(self, text, final):
        text = text.strip()
        if not text:
            return None
        draft = self.tasks.get(self.draft)
        if draft and draft.state == "active":
            if draft.request != text:
                draft.request = text
                self.touch()
        else:
            displaced = self.displace()
            draft = self.create(text, "speech", "active")
            draft.displaced_from = displaced.id if displaced else None
        self.draft = None if final else draft.id
        return draft

    def drop_draft(self):
        draft = self.tasks.pop(self.draft, None) if self.draft else None
        self.draft = None
        if draft is None:
            return
        self.touch()
        previous = self.tasks.get(draft.displaced_from)
        reopened = previous and (previous.state == "queued" or previous.reason == "replaced")
        if draft.state == "active" and reopened:
            previous.state, previous.reason = "active", None

    def promote(self):
        queued = self.queued()
        if self.active is None and queued:
            queued[0].state = "active"
            self.touch()

    def apply(self, action, current=ACTIVE, aliases=None):
        aliases = {} if aliases is None else aliases
        op = action.get("op")
        task_id = action.get("task_id")
        text = action.get("text")
        if text is not None and (not isinstance(text, str) or not text.strip()):
            return Outcome(False, [], "text")
        if action.get("task_alias") is not None:
            alias = action["task_alias"]
            task_id = self.voices.get(alias) or aliases.get(alias, 0)
        voice = action.get("voice")
        if voice and voice in self.voices and self.voices[voice] in self.tasks:
            return self.resummarize(self.tasks[self.voices[voice]], text.strip())
        if op == "title":
            return self.retitle(self.tasks.get(task_id), text) if task_id in self.tasks else Outcome(False, [], "unknown task")
        outcome = self.perform(op, task_id, text, current)
        if op in ("request", "queue") and text and outcome.task_id is not None and not voice:
            aliases[f"v{len(aliases) + 1}"] = outcome.task_id
        task = self.tasks.get(outcome.task_id)
        if task and voice:
            self.voices[voice] = task.id
            task.voice, task.window = voice, self.window
        if task and outcome.applied:
            if op == "finish":
                task.success = bool(action.get("success"))
            self.note(task, {"request": f"requested as {voice}" if voice else "requested", "queue": "queued",
                             "activate": "activated", "finish": "stopped with success" if task.success else "stopped"}.get(op, op))
        return outcome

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

    def perform(self, op, task_id, text, current):
        if op == "finish" and task_id is None:
            task_id = self.active_id if current is ACTIVE else current
        if task_id is not None and (type(task_id) is not int or task_id not in self.tasks):
            return Outcome(False, [], "unknown task")
        if op != "finish" and task_id is None and not text:
            return Outcome(False, [], "unsupported")
        task = self.tasks.get(task_id)
        if op == "finish":
            return self.finish(task)
        if op in ("activate", "queue") and task:
            return self.activate(task) if op == "activate" else self.requeue(task)
        if op in ("queue", "request") and text:
            return self.add(text.strip(), op == "request")
        return Outcome(False, [], "unsupported")

    def finish(self, task):
        if task is None or not task.open:
            return Outcome(False, [], "not open")
        was_active = task.state == "active"
        self.close(task, "finished")
        self.promote()
        ended = was_active and not self.open_tasks()
        commands = [{"type": "computer.task.finish", "task_id": task.id}] if ended else []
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

    def add(self, text, now):
        known = next((task for task in self.open_tasks() if task.request == text), None)
        if known:
            return Outcome(False, [], "known", known.id)
        if now or self.active is None:
            displaced = self.displace()
            task = self.create(text, "spoken_summary", "active")
            task.displaced_from = displaced.id if displaced else None
        else:
            task = self.create(text, "spoken_summary", "queued")
        return Outcome(True, [], task_id=task.id)

    def end(self, reason):
        for task in self.open_tasks():
            self.close(task, reason)
        self.draft = None

    def lines(self):
        if self.describe:
            return [self.describe(task) for task in self.open_tasks()]
        return [f"#{task.id} {task.state}: {title_of(task.request, LINE_CHARS)}" for task in self.open_tasks()]

    def context(self):
        active = self.active
        if active is None:
            return ""
        if not self.keeps() or len(self.open_tasks()) < 2:
            return active.request
        return f"{active.request}\n\nOpen tasks:\n" + "\n".join(self.lines())

    def unseen(self):
        return self.version != self.shown_version

    def attention(self):
        return self.keeps() and self.unseen() and (len(self.open_tasks()) >= 2 or self.shown_many)

    def notice(self, include=True):
        if not self.keeps() or not self.unseen():
            return ""
        notable = self.attention()
        self.shown_version = self.version
        self.shown_many = len(self.open_tasks()) >= 2
        if not include or not notable:
            return ""
        return "\n".join(self.lines()) or "No open tasks."
