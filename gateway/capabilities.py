import logging
import re
from dataclasses import dataclass, replace

LIST_LIMIT = 64
NAME_LIMIT = 64
NAME_PATTERN = re.compile(r"[a-z0-9_.+\-]+")
SLEEP_MODES = ("relative", "elapsed_credit")
SPECIAL_KEY = re.compile(r"f\d{1,2}|help")
KEY_TOKEN = re.compile(r"[a-z0-9]+")
COMMAND_PREFIX = "computer."
SAFE_COMMANDS = frozenset({"computer.release", "computer.stop"})
SERVER_ACTIONS = frozenset({"task"})
GROUPS = frozenset({"pointer", "keyboard", "drawing", "timing"})
ACTION_GROUPS = {
    "click": ("pointer",), "dclick": ("pointer",), "move": ("pointer",), "drag": ("pointer",),
    "scroll": ("pointer",), "press": ("keyboard",), "hold": ("keyboard",), "text": ("keyboard",),
    "hotkey": ("keyboard",), "confirm": ("pointer",), "sleep": ("timing",),
    "box": ("drawing",), "circle": ("drawing",), "line": ("drawing",), "stroke": ("drawing",),
    "say": ("drawing",), "label": ("drawing",), "clear": ("drawing",),
}
COMMAND_GROUPS = {
    "computer.move": ("pointer",), "computer.click": ("pointer",), "computer.drag": ("pointer",),
    "computer.scroll": ("pointer",), "computer.press": ("keyboard",), "computer.hold": ("keyboard",),
    "computer.text": ("keyboard",), "computer.hotkey": ("keyboard",), "computer.confirm": ("pointer",),
    "computer.sleep": ("timing",), "computer.ink": ("drawing",), "computer.box": ("drawing",),
    "computer.circle": ("drawing",), "computer.line": ("drawing",), "computer.annotations.clear": ("drawing",),
}

SHAPES = ("box", "circle", "line")
INK_ACTIONS = ("stroke", "say", "label")
PLAIN_ACTIONS = (
    "click", "dclick", "move", "drag", "scroll", "press", "hold", "release", "text", "wait", "finish",
)
ACTION_NEEDS = (
    {kind: "" for kind in PLAIN_ACTIONS}
    | {kind: "shapes" for kind in SHAPES}
    | {kind: "ink" for kind in INK_ACTIONS}
    | {"clear": "annotations.clear", "confirm": "confirm", "inspect": "inspect", "sleep": "timing", "hotkey": "hotkey"}
)
ACTION_COMMANDS = {
    "click": ("move", "click"), "dclick": ("move", "click"), "move": ("move",), "drag": ("move", "drag"),
    "scroll": ("move", "scroll"), "press": ("press",), "hold": ("hold",), "release": (), "text": ("text",),
    "wait": (), "finish": (), "confirm": ("confirm",), "inspect": ("inspect",), "sleep": ("sleep",),
    "hotkey": ("hotkey",), "box": ("box",), "circle": ("circle",), "line": ("line",), "stroke": ("ink",),
    "say": ("ink",), "label": ("ink",), "clear": ("annotations.clear",),
}
PREVIEW_NEEDS = {"say": "label_text", "label": "label_text"}
UNAVAILABLE_GROUPS = (
    ("confirm",), ("inspect",), ("sleep",), ("box", "circle", "line"), ("stroke", "say", "label"), ("clear",),
    ("hotkey",), ("click",), ("dclick",), ("move",), ("drag",), ("scroll",), ("press",), ("hold",), ("text",),
)
PROBES = {"press": {"key": "a"}, "hold": {"key": "a"}, "text": {"text": "a"}}


def names(value):
    if not isinstance(value, list):
        return frozenset()
    lowered = (item.strip().lower() for item in value[:LIST_LIMIT] if isinstance(item, str))
    return frozenset(name for name in lowered if len(name) <= NAME_LIMIT and NAME_PATTERN.fullmatch(name))


def command_names(value):
    return frozenset(
        name if name.startswith(COMMAND_PREFIX) else COMMAND_PREFIX + name for name in names(value)
    )


def granted_names(value):
    if isinstance(value, dict):
        flagged = [key for key, flag in list(value.items())[:LIST_LIMIT] if flag is True and isinstance(key, str)]
        return names(value.get("supported")) | names(flagged)
    return names(value)


def key_tokens(value):
    return KEY_TOKEN.findall(value.lower()) if isinstance(value, str) else []


def ranges(keys):
    numbers = sorted(int(key[1:]) for key in keys if re.fullmatch(r"f\d{1,2}", key))
    others = sorted(key for key in keys if not re.fullmatch(r"f\d{1,2}", key))
    spans, start = [], None
    for index, number in enumerate(numbers):
        if start is None:
            start = number
        if index + 1 == len(numbers) or numbers[index + 1] != number + 1:
            spans.append(f"f{start}" if start == number else f"f{start}-f{number}")
            start = None
    return spans + others


@dataclass(frozen=True)
class Capabilities:
    platform: str = ""
    declared: bool = False
    extensions: frozenset = frozenset()
    keys: frozenset = frozenset()
    hotkeys: frozenset = frozenset()
    drawing: frozenset = frozenset()
    previews: frozenset = frozenset()
    inspect: bool = False
    sleep_mode: str = ""
    shapes: bool = False
    allowlist: frozenset | None = None
    groups: frozenset | None = None

    @classmethod
    def unrestricted(cls, platform=""):
        return cls(platform=platform)

    @classmethod
    def parse(cls, computer, platform=""):
        if not isinstance(computer, dict):
            return cls.unrestricted(platform)
        keyboard = computer.get("keyboard") if isinstance(computer.get("keyboard"), dict) else {}
        drawing = computer.get("drawing") if isinstance(computer.get("drawing"), dict) else {}
        timing = computer.get("timing") if isinstance(computer.get("timing"), dict) else {}
        mode = timing.get("sleep_mode")
        found = cls(
            platform=platform,
            declared=True,
            extensions=names(computer.get("command_extensions")),
            keys=names(keyboard.get("keys")),
            hotkeys=names(keyboard.get("symbolic_hotkeys")),
            drawing=names(drawing.get("supported")),
            previews=names(computer.get("previews")),
            inspect=computer.get("inspect") is True,
            sleep_mode=mode if mode in SLEEP_MODES else "",
        )
        found = replace(found, shapes=bool(found.drawing))
        if computer.get("capabilities") is not None:
            granted = granted_names(computer.get("capabilities"))
            if not granted & GROUPS:
                logging.info("capabilities names no known group, desktop input is off")
            found = replace(found, groups=granted & GROUPS)
        if computer.get("desktop_command_allowlist") is not None:
            found = found.allowing(command_names(computer.get("desktop_command_allowlist")))
        return found

    def allowing(self, allowed):
        extensions = self.extensions if "computer.hangup" in allowed else self.extensions - {"hangup"}
        return replace(self, allowlist=allowed, extensions=extensions)

    @property
    def hangup(self):
        return "hangup" in self.extensions

    def with_hangup(self, enabled):
        if enabled and self.allowlist is not None and "computer.hangup" not in self.allowlist:
            return self
        extensions = self.extensions | {"hangup"} if enabled else self.extensions - {"hangup"}
        return replace(self, extensions=extensions)

    def has(self, need):
        if not self.declared or not need:
            return True
        if need == "confirm":
            return "confirm" in self.extensions
        if need == "inspect":
            return self.inspect
        if need == "timing":
            return bool(self.sleep_mode)
        if need == "shapes":
            return self.shapes
        if need == "hotkey":
            return bool(self.hotkeys)
        return need in self.drawing

    def group_refusal(self, groups, what):
        if self.groups is None or not groups or self.groups & set(groups):
            return None
        return f"{what} needs {' or '.join(groups)} input, which this client turned off"

    def command_refusal(self, command):
        kind = command.get("type") if isinstance(command, dict) else None
        if kind in SAFE_COMMANDS:
            return None
        if reason := self.group_refusal(COMMAND_GROUPS.get(kind, ()), kind):
            return reason
        if self.allowlist is None or kind in self.allowlist:
            return None
        return f"{kind} is not in the client's desktop command list"

    def allowlist_refusal(self, kind):
        for command in ACTION_COMMANDS.get(kind, ()):
            if reason := self.command_refusal({"type": COMMAND_PREFIX + command}):
                return reason
        return None

    def refusal(self, action):
        kind = action.get("type") if isinstance(action, dict) else None
        if not isinstance(kind, str):
            return "the action has no type" if self.declared else None
        if kind in SERVER_ACTIONS:
            return None
        need = ACTION_NEEDS.get(kind)
        if need is None:
            return f"{kind} is not a known action" if self.declared else None
        if not self.has(need):
            return self.missing(kind, need)
        if reason := self.group_refusal(ACTION_GROUPS.get(kind, ()), kind):
            return reason
        if reason := self.allowlist_refusal(kind):
            return reason
        if not self.declared:
            return None
        if kind == "hotkey":
            name = action.get("name")
            if not isinstance(name, str) or name.strip().lower() not in self.hotkeys:
                return f"hotkey {name} is not offered by this client"
        if kind in ("press", "hold"):
            for token in key_tokens(action.get("key")):
                if SPECIAL_KEY.fullmatch(token) and token not in self.keys:
                    return f"key {token} is not offered by this client"
        return None

    def available(self, kind):
        probe = {"type": kind} | PROBES.get(kind, {})
        if kind == "hotkey" and self.hotkeys:
            probe["name"] = sorted(self.hotkeys)[0]
        return self.refusal(probe) is None

    def missing(self, kind, need):
        if need == "ink":
            return f"{kind} needs the ink drawing the user turned off"
        if need == "annotations.clear":
            return "this client cannot clear drawings"
        if need == "shapes":
            return "this client has no drawing layer"
        if need == "timing":
            return "this client declared no sleep timing"
        if need == "hotkey":
            return "this client offers no symbolic hotkeys"
        return f"this client does not support {kind}"

    def preview_refusal(self, action):
        if reason := self.refusal(action):
            return reason
        need = PREVIEW_NEEDS.get(action.get("type"))
        if self.declared and need and need not in self.previews:
            return f"this client does not preview {action.get('type')}"
        return None

    def restrict(self, action):
        reason = self.refusal(action)
        if reason is None:
            if self.declared and action.get("type") == "hotkey":
                action = dict(action, name=action["name"].strip().lower())
            return action, None
        kind = action.get("type") if isinstance(action, dict) else None
        return {"type": "wait"}, f"{kind} was not carried out: {reason}"

    def unavailable(self):
        return [" ".join(kind for kind in group if not self.available(kind)) for group in UNAVAILABLE_GROUPS
                if any(not self.available(kind) for kind in group)]

    def prompt(self):
        if not self.declared:
            return ""
        lines = ["Client limits (the client refuses anything else, and a refused command is not carried out):"]
        if unavailable := self.unavailable():
            lines.append(f"Not available: {', '.join(unavailable)}.")
        if self.available("press") or self.available("hold"):
            lines.append(f"Special keys for press and hold: {', '.join(ranges(self.keys)) or 'none'}.")
        if self.hotkeys and self.available("hotkey"):
            lines.append(f"hotkey NAME takes only: {', '.join(sorted(self.hotkeys))}.")
        return "\n".join(lines) + "\n"
