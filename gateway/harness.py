import re
from dataclasses import dataclass, replace
from datetime import datetime, timezone

import tasks as task_runtime

TASK_COMMANDS = ("tasks", "task")
CHANGE_COMMANDS = ("request", "title", "activate", "queue", "stop")
FILE_COMMANDS = ("list", "read", "write", "append", "search", "patch")
LOCAL_COMMANDS = frozenset(TASK_COMMANDS + FILE_COMMANDS + ("history",))
STATES = ("active", "queued", "paused", "done")
ROLES = ("user", "assistant", "tool", "system")
FILE_BYTES = 64 * 1024
TOTAL_BYTES = 1024 * 1024
MOST_FILES = 512
PATH_CHARS = 256
ITEM_CHARS = 8000
RESULT_CHARS = 6000
LIST_LIMIT = 20
MOST_LISTED = 100
READ_LIMIT = 200
MOST_READ = 1000
SNIPPET_CHARS = 120
RESET_FACTS = 12
RESET_FILES = 40
FIRST_WINDOW = 0
HISTORY_LIMIT = 4096
ENDED_ITEMS = 200
ENDED_CHARS = 256 * 1024
EARLIER_CHARS = 200
EARLIER_TASKS = 8
OBSERVATION_KINDS = ("screen", "audio")
KEPT_OBSERVATION_WINDOWS = 1
SHORT_TASK_ID = re.compile(r"(?:#|task)\d+|\d{1,7}")
CLOCK = re.compile(r"\d{1,2}:\d{2}(?::\d{2})?[Zz]?")
CITATION = re.compile(r"session\d+/window\d+/item\d{6}")
BEGIN_PATCH = "*** Begin Patch"
END_PATCH = "*** End Patch"
END_OF_FILE = "*** End of File"
CHANGE_USAGE = {
    "request": "request vNUMBER SUMMARY", "title": "title TASK TITLE", "activate": "activate TASK",
    "queue": "queue TASK", "stop": "stop TASK [success]",
}
RESET_NOTICE = (
    "Screens, sounds and replies from earlier windows were dropped from this context; they are still in history. "
    "Voice aliases such as v1 belonged to their window and no longer work: use the permanent taskN IDs below. "
    "Read notes with read PATH and earlier turns with history items or history item REF text."
)


class HarnessError(ValueError):
    pass


class Usage(HarnessError):
    pass


def is_local(line):
    words = line.split(None, 1)
    return bool(words) and words[0].lower() in LOCAL_COMMANDS


def opens_patch(line):
    return [word.lower() for word in line.split(None, 1)[:1]] == ["patch"]


def units(text):
    found, block = [], None
    for line in text.split("\n"):
        if block is not None:
            block.append(line)
            if line.strip() == END_PATCH:
                found.append("\n".join(block))
                block = None
        elif opens_patch(line):
            block = [line]
        else:
            found.append(line)
    if block is not None:
        found.append("\n".join(block))
    return found


def normalize(path):
    if not path or len(path) > PATH_CHARS or not path.isprintable():
        raise Usage(f"bad path: {path[:80]!r}")
    parts = []
    for part in path.replace("\\", "/").split("/"):
        if part in ("", "."):
            continue
        if part == "..":
            if not parts:
                raise Usage(f"path escapes /: {path}")
            parts.pop()
        else:
            parts.append(part)
    return "/" + "/".join(parts)


def number(word, name, low=1, high=None):
    if not re.fullmatch(r"-?\d+", word or ""):
        raise Usage(f"{name} needs a whole number, got {word!r}")
    value = int(word)
    if value < low:
        raise Usage(f"{name} must be at least {low}")
    return min(value, high) if high else value


def moment(word):
    try:
        found = datetime.fromisoformat(word)
    except ValueError:
        return None
    return (found if found.tzinfo else found.replace(tzinfo=timezone.utc)).timestamp()


def clip(text, limit):
    return text if len(text) <= limit else f"{text[:limit]}... ({len(text)} characters)"


def file_lines(text):
    if not text:
        return []
    return (text[:-1] if text.endswith("\n") else text).split("\n")


def task_line(task):
    state = "done success" if task.state == "done" and task.success else task.state
    parts = [f"task{task.id} {state}"]
    if task.voice:
        parts.append(f"(voice {task.voice} in window{task.window})")
    if task.label:
        parts.append(f'"{task.label}"')
    return " ".join(parts) + f": {task.request}"


def action_text(action):
    target = action.get("task_alias") or (f"task{action['task_id']}" if "task_id" in action else "")
    if action["op"] == "request":
        return f"request {action.get('voice', '')} {action['text']}".replace("  ", " ")
    if action["op"] == "title":
        return f"title {target} {action['text']}"
    if action["op"] == "stop":
        return f"stop {target}{' success' if action.get('success') else ''}".strip()
    return f"{action['op']} {target}".strip()


def is_change(line):
    words = line.split(None, 1)
    return bool(words) and words[0].lower() in CHANGE_COMMANDS


@dataclass
class Item:
    number: int
    session: int
    window: int
    role: str
    kind: str
    task: str
    text: str

    @property
    def place(self):
        return self.session, self.number

    @property
    def ref(self):
        return f"session{self.session}/window{self.window}/item{self.number:06d}"


class Harness:
    def __init__(self, session=1, book=None, history_limit=HISTORY_LIMIT, memory=None):
        self.session = session
        self.window = FIRST_WINDOW
        self.book = book or task_runtime.TaskBook()
        self.book.describe = task_line
        self.book.window = FIRST_WINDOW
        self.files = {}
        self.items = []
        self.next_item = 1
        self.history_limit = history_limit
        self.window_starts = {FIRST_WINDOW: 1}
        self.pending = []
        self.facts = []
        self.earlier = []
        self.ended = False
        if memory:
            memory.join(self)

    def end(self):
        self.ended = True
        self.book.end("disconnected")
        kept, left = [], ENDED_CHARS
        for item in [item for item in self.items if item.kind not in OBSERVATION_KINDS][:-ENDED_ITEMS - 1:-1]:
            left -= len(item.text)
            if left < 0:
                break
            kept.append(item)
        self.items = kept[::-1]
        self.facts = self.facts[-RESET_FACTS:]
        self.files, self.pending, self.earlier = {}, [], []

    def current_task(self):
        active = self.book.active_id
        return f"task{active}" if active else ""

    def record(self, role, kind, text, task=None):
        item = Item(self.next_item, self.session, self.window, role, kind,
                    self.current_task() if task is None else task, clip(text, ITEM_CHARS))
        self.next_item += 1
        self.items.append(item)
        if len(self.items) > self.history_limit:
            self.trim()
        return item.ref

    def pinned(self):
        return {ref for text in self.files.values() for ref in CITATION.findall(text)}

    def expire_observations(self):
        pinned = self.pinned()
        oldest = self.window - KEPT_OBSERVATION_WINDOWS
        self.items = [item for item in self.items
                      if item.kind not in OBSERVATION_KINDS or item.window >= oldest or item.ref in pinned]

    def trim(self):
        pinned = self.pinned()
        excess = len(self.items) - self.history_limit
        kept = []
        for item in self.items:
            if excess > 0 and item.ref not in pinned:
                excess -= 1
                continue
            kept.append(item)
        self.items = kept

    def window_used(self):
        return any(item.window == self.window and item.kind != "reset" for item in self.items)

    def new_window(self):
        self.window += 1
        self.book.new_window()
        self.book.window = self.window
        self.window_starts[self.window] = self.next_item
        self.expire_observations()
        self.record("system", "reset", f"window{self.window} started")

    def execute(self, command):
        if is_change(command):
            self.record("assistant", "command", command)
            self.change(command)
            return self.pending[-1].split("\n", 1)[1]
        try:
            result = self.run(command)
        except HarnessError as error:
            result = f"error: {error}"
        result = clip(result, RESULT_CHARS)
        shown = command.split("\n", 1)[0]
        if "\n" in command:
            shown += f" ({command.count(chr(10)) + 1} lines)"
        self.pending.append(f"> {shown}\n{result}")
        self.record("assistant", "command", command)
        self.record("tool", "result", result)
        return result

    def drain(self):
        text, self.pending = "\n\n".join(self.pending), []
        return text

    def run(self, command):
        head, *tail = command.strip().split(None, 1)
        operation = head.lower()
        if operation == "patch":
            return self.patch(command.strip())
        rest = tail[0].strip() if tail else ""
        if "\n" in rest:
            raise Usage(f"{operation} takes one line")
        handler = getattr(self, f"do_{operation}", None) if operation in LOCAL_COMMANDS else None
        if handler is None:
            raise Usage(f"unknown command {head!r}")
        return handler(rest)

    def task_of(self, word):
        name = (word or "").lower()
        if match := task_runtime.TASK_ID.fullmatch(name):
            task = self.book.tasks.get(int(match[1]))
            if task is None:
                raise HarnessError(f"no task{match[1]}")
            return task
        if task_runtime.ALIAS.fullmatch(name):
            if name not in self.book.voices:
                raise HarnessError(f"{name} is not a voice request in window{self.window}; voice aliases end with their window, use taskN")
            return self.book.tasks[self.book.voices[name]]
        raise Usage(f"expected taskN or vN, got {word!r}")

    def change(self, line):
        action = task_runtime.parse_line(line)
        if action is None:
            result = f"error: usage: {CHANGE_USAGE[line.split()[0].lower()]}"
            self.pending.append(f"> {line.strip()}\n{result}")
            self.record("tool", "result", result)
            return None
        return self.apply(action)

    def apply(self, action):
        outcome = self.book.apply(action)
        result = self.report(action, outcome)
        self.pending.append(f"> {action_text(action)}\n{result}")
        self.record("tool", "result", result)
        return outcome

    def refuse(self, action, reason):
        result = f"error: task{action['task_id']} {reason}"
        self.pending.append(f"> {action_text(action)}\n{result}")
        self.record("tool", "result", result)

    def report(self, action, outcome):
        task = self.book.tasks.get(outcome.task_id or action.get("task_id"))
        alias = action.get("task_alias")
        if not outcome.applied and alias and alias not in self.book.voices:
            return f"error: {alias} is not a voice request in window{self.window}; voice aliases end with their window, use taskN"
        if task is None:
            return f"error: {outcome.detail or 'unknown task'}"
        if action.get("voice"):
            prefix = f"{action['voice']} is task{task.id}"
            return f"{prefix}; summary updated" if outcome.detail == "summary updated" else f"{prefix} ({task.state}): {task.request}"
        if not outcome.applied:
            return f"error: task{task.id} {outcome.detail}"
        if action["op"] == "title":
            return f"task{task.id} title: {task.label}"
        lines = [task_line(task)] + [task_line(other) for other in self.book.open_tasks() if other is not task]
        return "\n".join(lines)

    def do_tasks(self, rest):
        words, state, limit, after, before, since, until, text = rest.split(), None, LIST_LIMIT, 0, None, None, None, ""
        while words:
            word = words[0].lower()
            if word == "--":
                text = " ".join(words[1:])
                break
            if word in STATES and state is None:
                state = word
                words = words[1:]
            elif word in ("limit", "cursor", "after", "before") and len(words) > 1:
                value = words[1]
                dated = word in ("after", "before") and not SHORT_TASK_ID.fullmatch(value.lower())
                if dated and len(words) > 2 and CLOCK.fullmatch(words[2]) and moment(value) is not None:
                    value, words = f"{value}T{words[2]}", [words[0], *words[2:]]
                if word == "limit":
                    limit = number(value, "limit", 1, MOST_LISTED)
                elif dated and (when := moment(value.upper())) is not None:
                    since, until = (when, until) if word == "after" else (since, when)
                else:
                    bound = number(value.lower().removeprefix("task"), word, 0)
                    if word == "before":
                        before = bound
                    else:
                        after = max(after, bound)
                words = words[2:]
            else:
                text = " ".join(words)
                break
        found = [task for task in sorted(self.book.tasks.values(), key=lambda task: task.id)
                 if (state is None or task.state == state) and task.id > after and (before is None or task.id < before)
                 and (since is None or task.asked >= since) and (until is None or task.asked < until)
                 and (not text or text.lower() in f"{task.label} {task.request}".lower())]
        if not found:
            return "no tasks"
        shown = found[:limit]
        lines = [task_line(task) for task in shown]
        if len(found) > limit:
            lines.append(f"more: cursor task{shown[-1].id}")
        return "\n".join(lines)

    def do_task(self, rest):
        words = rest.split()
        if not 1 <= len(words) <= 2:
            raise Usage("task TASK [NOTE_LIMIT]")
        task = self.task_of(words[0])
        limit = number(words[1], "note limit", 0, MOST_LISTED) if len(words) == 2 else 5
        lines = [task_line(task)]
        if task.label:
            lines.append(f"title: {task.label}")
        shown = task.notes[-limit:] if limit else []
        lines.append(f"notes ({len(shown)} of {len(task.notes)}):")
        lines += [f"- {text}" for text in shown]
        files = [path for path in sorted(self.files) if re.search(rf"\btask{task.id}\b", path)]
        if files:
            lines.append("files: " + ", ".join(files))
        return "\n".join(lines)

    def total_bytes(self, files=None):
        return sum(len(text.encode()) for text in (self.files if files is None else files).values())

    def check_caps(self, files):
        for path, text in files.items():
            if len(text.encode()) > FILE_BYTES:
                raise HarnessError(f"{path} would exceed {FILE_BYTES} bytes")
        if len(files) > MOST_FILES:
            raise HarnessError(f"more than {MOST_FILES} files")
        if self.total_bytes(files) > TOTAL_BYTES:
            raise HarnessError(f"files would exceed {TOTAL_BYTES} bytes in total")

    def store(self, path, text):
        if any(other.startswith(path + "/") for other in self.files) or path == "/":
            raise HarnessError(f"{path} is a directory")
        parent = path
        while (parent := parent.rpartition("/")[0]):
            if parent in self.files:
                raise HarnessError(f"{parent} is a file")
        files = dict(self.files)
        files[path] = text
        self.check_caps(files)
        self.files = files

    def is_directory(self, path):
        return path == "/" or any(other.startswith(path.rstrip("/") + "/") for other in self.files)

    def do_list(self, rest):
        words = rest.split()
        recursive = bool(words) and words[-1].lower() == "recursive"
        words = words[:-1] if recursive else words
        if len(words) > 1:
            raise Usage("list [DIR] [recursive]")
        directory = normalize(words[0]) if words else "/"
        if directory in self.files:
            return f"{directory} ({len(self.files[directory].encode())} bytes)"
        if not self.is_directory(directory):
            raise HarnessError(f"no directory {directory}")
        prefix = directory.rstrip("/") + "/"
        entries = set()
        for path in self.files:
            if not path.startswith(prefix):
                continue
            inside = path[len(prefix):]
            if recursive or "/" not in inside:
                entries.add(f"{path} ({len(self.files[path].encode())} bytes)")
            else:
                entries.add(prefix + inside.split("/", 1)[0] + "/")
        return "\n".join(sorted(entries)) or "empty"

    def do_read(self, rest):
        words = rest.split()
        if not words:
            raise Usage("read PATH [offset LINES] [limit LINES]")
        path, offset, limit = normalize(words[0]), 0, READ_LIMIT
        options = words[1:]
        while options:
            if len(options) < 2 or options[0].lower() not in ("offset", "limit"):
                raise Usage("read PATH [offset LINES] [limit LINES]")
            if options[0].lower() == "offset":
                offset = number(options[1], "offset", -10 ** 9)
            else:
                limit = number(options[1], "limit", 1, MOST_READ)
            options = options[2:]
        if path not in self.files:
            raise HarnessError(f"no file {path}")
        lines = file_lines(self.files[path])
        if not lines:
            return f"{path} is empty"
        start = max(0, len(lines) + offset) if offset < 0 else min(offset, len(lines))
        shown = lines[start:start + limit]
        body = [f"{start + index + 1}: {line}" for index, line in enumerate(shown)]
        body.append(f"(lines {start + 1}-{start + len(shown)} of {len(lines)})" if shown else f"(no lines after line {start}; {len(lines)} lines)")
        return "\n".join(body)

    def do_write(self, rest):
        word, _, text = rest.partition(" ")
        if not word:
            raise Usage("write PATH [TEXT]")
        path = normalize(word)
        self.store(path, f"{text}\n" if text else "")
        return f"wrote {path} ({len(self.files[path].encode())} bytes)"

    def do_append(self, rest):
        word, _, text = rest.partition(" ")
        if not word:
            raise Usage("append PATH [TEXT]")
        path = normalize(word)
        before = self.files.get(path, "")
        joined = before + ("\n" if before and not before.endswith("\n") else "") + f"{text}\n"
        self.store(path, joined)
        return f"appended to {path} ({len(joined.encode())} bytes)"

    def do_search(self, rest):
        words = rest.split()
        if not words:
            raise Usage("search DIR [limit N] [chars N] TEXT")
        directory, words = normalize(words[0]), words[1:]
        limit, chars = LIST_LIMIT, SNIPPET_CHARS
        while words:
            word = words[0].lower()
            if word == "--":
                words = words[1:]
                break
            if word in ("limit", "chars") and len(words) > 2:
                if word == "limit":
                    limit = number(words[1], "limit", 1, MOST_LISTED * 2)
                else:
                    chars = number(words[1], "chars", 10, 1000)
                words = words[2:]
            else:
                break
        text = " ".join(words)
        if not text:
            raise Usage("search DIR [limit N] [chars N] TEXT")
        if directory not in self.files and not self.is_directory(directory):
            raise HarnessError(f"no directory {directory}")
        prefix, wanted, found = directory.rstrip("/") + "/", text.lower(), []
        for path in sorted(self.files):
            if path != directory and not path.startswith(prefix):
                continue
            for index, line in enumerate(file_lines(self.files[path]), 1):
                at = line.lower().find(wanted)
                if at < 0:
                    continue
                begin = max(0, at - chars // 3)
                snippet = line[begin:begin + chars].strip()
                found.append(f"{path}:{index}: {'...' if begin else ''}{snippet}{'...' if begin + chars < len(line) else ''}")
        if not found:
            return "no matches"
        lines = found[:limit]
        if len(found) > limit:
            lines.append(f"({len(found) - limit} more matches)")
        return "\n".join(lines)

    def patch(self, command):
        lines = command.split("\n")
        first = lines[0].strip()[len("patch"):].strip()
        if lines[0].split(None, 1)[0].lower() != "patch":
            raise Usage("patch *** Begin Patch")
        lines = ([first] if first else []) + lines[1:]
        while lines and not lines[-1].strip():
            lines.pop()
        if not lines or lines[0].strip() != BEGIN_PATCH or lines[-1].strip() != END_PATCH:
            raise Usage(f"patch needs {BEGIN_PATCH} ... {END_PATCH}")
        operations = parse_patch(lines[1:-1])
        files, report = dict(self.files), []
        for operation in operations:
            kind, path = operation[0], operation[1]
            if kind == "add":
                if path in files:
                    raise HarnessError(f"{path} already exists")
                files[path] = operation[2]
                report.append(f"A {path}")
            elif kind == "delete":
                if path not in files:
                    raise HarnessError(f"no file {path}")
                del files[path]
                report.append(f"D {path}")
            else:
                _, _, moved, hunks = operation
                if path not in files:
                    raise HarnessError(f"no file {path}")
                text = apply_hunks(path, files[path], hunks)
                if moved and moved != path:
                    if moved in files:
                        raise HarnessError(f"{moved} already exists")
                    del files[path]
                    files[moved] = text
                    report.append(f"M {path} -> {moved}")
                else:
                    files[path] = text
                    report.append(f"M {path}")
        for path in files:
            parent = path
            while (parent := parent.rpartition("/")[0]):
                if parent in files:
                    raise HarnessError(f"{parent} is a file")
        self.check_caps(files)
        self.files = files
        return "\n".join(report) or "nothing to change"

    def do_history(self, rest):
        view, _, rest = rest.partition(" ")
        view = view.lower()
        if view == "windows":
            return self.history_windows(rest.split())
        if view == "items":
            return self.history_items(rest.split())
        if view == "item":
            words = rest.split()
            if len(words) != 2 or words[1].lower() != "text":
                raise Usage("history item REF text")
            return self.history_item(words[0])
        raise Usage("history windows | history items | history item REF text")

    def history_windows(self, words):
        limit, descending = LIST_LIMIT, True
        while words:
            word = words[0].lower()
            if word in ("ascending", "descending"):
                descending = word == "descending"
                words = words[1:]
            elif word == "limit" and len(words) > 1:
                limit = number(words[1], "limit", 1, MOST_LISTED)
                words = words[2:]
            else:
                raise Usage("history windows [limit N] [ascending|descending]")
        windows = [(source, window) for source in (*self.earlier, self) for window in sorted(source.window_starts)]
        if descending:
            windows.reverse()
        lines = []
        for source, window in windows[:limit]:
            inside = [item.number for item in source.items if item.window == window]
            span = f"items {inside[0]:06d}-{inside[-1]:06d}" if inside else "no items"
            current = " (current)" if source is self and window == self.window else ""
            lines.append(f"session{source.session}/window{window} {span}{current}")
        if len(windows) > limit:
            lines.append(f"({len(windows) - limit} more windows)")
        return "\n".join(lines)

    def history_items(self, words):
        session = window = task = cursor = None
        roles = kinds = None
        limit, descending, shown_lines, text = LIST_LIMIT, True, 1, ""
        while words:
            word, lower = words[0], words[0].lower()
            if lower == "--":
                text = " ".join(words[1:])
                break
            if match := re.fullmatch(r"session(\d+)(?:/window(\d+))?", lower):
                session = int(match[1])
                window = int(match[2]) if match[2] else window
                words = words[1:]
            elif match := re.fullmatch(r"window(\d+)", lower):
                window = int(match[1])
                words = words[1:]
            elif re.fullmatch(r"task\d+|v\d+", lower):
                task = f"task{self.task_of(lower).id}"
                words = words[1:]
            elif lower in ("ascending", "descending"):
                descending = lower == "descending"
                words = words[1:]
            elif lower in ("role", "type", "limit", "cursor", "lines") and len(words) > 1:
                value = words[1]
                if lower == "role":
                    roles = set(value.lower().split(","))
                    if not roles <= set(ROLES):
                        raise Usage(f"roles are {', '.join(ROLES)}")
                elif lower == "type":
                    kinds = set(value.lower().split(","))
                elif lower == "limit":
                    limit = number(value, "limit", 1, MOST_LISTED)
                elif lower == "lines":
                    shown_lines = number(value, "lines", 0, 40)
                else:
                    cursor = self.item_of(value).place
                words = words[2:]
            else:
                text = " ".join(words)
                break
        items = [item for source in (*self.earlier, self) for item in source.items]
        found = [item for item in sorted(items, key=lambda item: item.place, reverse=descending)
                 if (session is None or item.session == session) and (window is None or item.window == window)
                 and (task is None or item.task == task) and (roles is None or item.role in roles)
                 and (kinds is None or item.kind in kinds) and (not text or text.lower() in item.text.lower())
                 and (cursor is None or (item.place < cursor if descending else item.place > cursor))]
        if not found:
            return "no items"
        shown = found[:limit]
        lines = []
        for item in shown:
            tag = f" {item.task}" if item.task else ""
            if not shown_lines:
                lines.append(f"{item.ref} {item.role}/{item.kind}{tag}")
                continue
            body = item.text.split("\n")
            head = [clip(line, 200) for line in body[:shown_lines]]
            more = f" (+{len(body) - shown_lines} lines)" if len(body) > shown_lines else ""
            lines.append(f"{item.ref} {item.role}/{item.kind}{tag}: " + "\n  ".join(head) + more)
        if len(found) > limit:
            lines.append(f"more: cursor {shown[-1].ref}")
        return "\n".join(lines)

    def item_of(self, word):
        match = re.fullmatch(r"(?:session(\d+)/)?(?:window(\d+)/)?item(\d+)", word.lower())
        if not match:
            raise Usage(f"expected an item reference like session{self.session}/window{FIRST_WINDOW}/item000001, got {word!r}")
        index, session = int(match[3]), int(match[1] or self.session)
        source = next((source for source in (*self.earlier, self) if source.session == session), None)
        if source is None or not 1 <= index < source.next_item:
            raise HarnessError(f"no item {word}")
        item = next((item for item in source.items if item.number == index), None)
        if item is None:
            raise HarnessError(f"item {word} expired and is no longer available")
        if match[2] and int(match[2]) != item.window:
            raise HarnessError(f"no item {word}; it is {item.ref}")
        return item

    def history_item(self, word):
        item = self.item_of(word)
        tag = f" {item.task}" if item.task else ""
        return f"{item.ref} {item.role}/{item.kind}{tag}\n{item.text}"

    def open_tasks(self):
        return "\n".join(task_line(task) for task in self.book.open_tasks()) or "No active or queued tasks."

    def file_list(self):
        paths = sorted(self.files)
        notes = [f"{path} ({len(self.files[path].encode())} bytes)" for path in paths[:RESET_FILES]]
        if len(paths) > RESET_FILES:
            notes.append(f"({len(paths) - RESET_FILES} more files; use list / recursive)")
        return "\n".join(notes) or "No files."

    def listing(self):
        return f"{self.open_tasks()}\n{self.file_list()}"

    def earlier_body(self):
        earlier = [source for source in self.earlier if source.items]
        if not earlier:
            return ""
        last = earlier[-1]
        done = [task_line(task) for task in self.book.earlier_tasks()[-EARLIER_TASKS:]]
        facts = [fact for source in earlier for fact in source.facts][-RESET_FACTS:]
        lines = [
            f"The previous session was session{last.session}, up to {last.items[-1].ref}. "
            f"Read it with history items session{last.session} or history item REF text.",
            "Everything listed here happened in earlier sessions. Do not continue or repeat it unless the user asks.",
            *(["Tasks from earlier sessions:", *done] if done else []),
            *facts,
        ]
        return "\n".join(clip(" ".join(line.split()), EARLIER_CHARS) for line in lines)

    def session_opening(self):
        earlier = self.earlier_body()
        return earlier and f"This is session{self.session}/window{self.window}.\n{earlier}"

    def window_reset_body(self, facts, window=None):
        window = self.window if window is None else window
        previous = [item for item in self.items if item.window < window]
        ended = f" Window{window - 1} ended at {previous[-1].ref}." if previous else ""
        recent = facts[-RESET_FACTS:]
        parts = [
            f"This is session{self.session}/window{window}.{ended}\n{RESET_NOTICE}",
            f"Open tasks:\n{self.open_tasks()}",
            f"Files:\n{self.file_list()}",
            self.earlier_body(),
            recent and "Everything listed here has already happened. Do not repeat it.\n" + "\n".join(recent),
        ]
        return "\n\n".join(filter(None, parts))


def parse_patch(lines):
    operations, index = [], 0
    while index < len(lines):
        line = lines[index]
        if line.startswith("*** Add File: "):
            path, index, body = normalize(line[len("*** Add File: "):].strip()), index + 1, []
            while index < len(lines) and not lines[index].startswith("*** "):
                if not lines[index].startswith("+"):
                    raise Usage(f"added file lines start with +: {lines[index][:80]!r}")
                body.append(lines[index][1:])
                index += 1
            operations.append(("add", path, "".join(f"{text}\n" for text in body)))
        elif line.startswith("*** Delete File: "):
            operations.append(("delete", normalize(line[len("*** Delete File: "):].strip())))
            index += 1
        elif line.startswith("*** Update File: "):
            path, index, moved, hunks = normalize(line[len("*** Update File: "):].strip()), index + 1, None, []
            if index < len(lines) and lines[index].startswith("*** Move to: "):
                moved = normalize(lines[index][len("*** Move to: "):].strip())
                index += 1
            while index < len(lines) and (not lines[index].startswith("*** ") or lines[index].strip() == END_OF_FILE):
                text = lines[index]
                if text.startswith("@@"):
                    hunks.append({"anchor": text[2:].strip().removesuffix("@@").strip(), "lines": []})
                elif text.strip() == END_OF_FILE:
                    pass
                elif text[:1] in (" ", "+", "-") or text == "":
                    if not hunks:
                        hunks.append({"anchor": "", "lines": []})
                    hunks[-1]["lines"].append((text[:1] or " ", text[1:]))
                else:
                    raise Usage(f"hunk lines start with space, + or -: {text[:80]!r}")
                index += 1
            if not hunks and not moved:
                raise Usage(f"update of {path} has no changes")
            operations.append(("update", path, moved, hunks))
        elif not line.strip():
            index += 1
        else:
            raise Usage(f"unexpected patch line: {line[:80]!r}")
    return operations


def find_lines(lines, wanted, start):
    for same in (lambda a, b: a == b, lambda a, b: a.rstrip() == b.rstrip(), lambda a, b: a.strip() == b.strip()):
        for at in range(start, len(lines) - len(wanted) + 1):
            if all(same(lines[at + offset], line) for offset, line in enumerate(wanted)):
                return at
    return -1


def apply_hunks(path, text, hunks):
    lines, position = file_lines(text), 0
    for number_of_hunk, hunk in enumerate(hunks, 1):
        if hunk["anchor"]:
            at = find_lines(lines, [hunk["anchor"]], position)
            if at < 0:
                raise HarnessError(f"hunk {number_of_hunk} of {path}: no line {hunk['anchor']!r}")
            position = at + 1
        old = [line for kind, line in hunk["lines"] if kind in (" ", "-")]
        new = [line for kind, line in hunk["lines"] if kind in (" ", "+")]
        if not old:
            at = len(lines) if not hunk["anchor"] else position
        else:
            at = find_lines(lines, old, position)
            if at < 0:
                raise HarnessError(f"hunk {number_of_hunk} did not match {path}")
        lines[at:at + len(old)] = new
        position = at + len(new)
    return "".join(f"{line}\n" for line in lines)
