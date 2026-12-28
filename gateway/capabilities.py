import logging
import re
from dataclasses import dataclass, replace

import official_dsl

LIST_LIMIT = 64
NAME_LIMIT = 64
NAME_PATTERN = re.compile(r"[a-z0-9_.+\-]+")
SLEEP_MODES = ("relative", "elapsed_credit")
STANDARD_KEYS = (
    "backspace", "cmd", "ctrl", "delete", "down", "end", "enter", "escape", "home", "left", "option",
    "pagedown", "pageup", "right", "shift", "space", "tab", "up",
)
PLATFORM_KEYS = {"windows": ("fn",)}
DEFAULT_SPECIAL_KEYS = tuple(f"f{number}" for number in range(1, 13))
DEFAULT_HOTKEYS = ("spotlight", "space_left", "space_right")
DEFAULT_COLORS = ("accent", "black", "blue", "cyan", "gray", "green", "orange", "pink", "primary", "purple", "red", "secondary", "white", "yellow")
DEFAULT_DRAWING = ("ink", "annotations.clear")
DEFAULT_EXTENSIONS = ("confirm", "hangup")
STYLE_PROFILE = "ink"
COMMAND_PREFIX = "computer."
GROUP_ORDER = ("pointer", "keyboard", "drawing", "timing")
GROUPS = frozenset(GROUP_ORDER)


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


def key_order(keys):
    numbered = sorted((key for key in keys if re.fullmatch(r"f\d{1,2}", key)), key=lambda key: int(key[1:]))
    return numbered + sorted(key for key in keys if not re.fullmatch(r"f\d{1,2}", key))


@dataclass(frozen=True)
class Capabilities:
    platform: str = ""
    declared: bool = False
    extensions: frozenset = frozenset()
    keys: frozenset = frozenset()
    hotkeys: frozenset = frozenset()
    drawing: frozenset = frozenset()
    inspect: bool = False
    sleep_mode: str = ""
    allowlist: frozenset | None = None
    groups: frozenset | None = None
    colors: tuple = ()
    style_profile: str = ""
    move_speed: bool = False
    client_monotonic: bool = True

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
            inspect=computer.get("inspect") is True,
            sleep_mode=mode if mode in SLEEP_MODES else "",
            colors=tuple(sorted(names(drawing.get("colors")))),
            style_profile=drawing.get("style_profile") if isinstance(drawing.get("style_profile"), str) else "",
            move_speed=timing.get("move_speed") is True,
            client_monotonic=timing.get("client_monotonic") is not False,
        )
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

    def group_refusal(self, groups, what):
        if self.groups is None or not groups or self.groups & set(groups):
            return None
        return f"{what} needs {' or '.join(groups)} input, which this client turned off"

    def refusal(self, action):
        return None if action["type"] == "task" else official_dsl.refusal(self, action)

    def named_keys(self):
        special = sorted(self.keys) if self.declared else DEFAULT_SPECIAL_KEYS
        standard = STANDARD_KEYS + PLATFORM_KEYS.get(self.platform, ())
        return [*sorted(standard), *(key for key in key_order(special) if key not in standard)]

    def symbolic_hotkeys(self):
        if not self.declared:
            return list(DEFAULT_HOTKEYS)
        return sorted(self.hotkeys | {"spotlight"}) if self.hotkeys else []

    def drawing_supported(self):
        return sorted(self.drawing) if self.declared else list(DEFAULT_DRAWING)

    def drawing_colors(self):
        return list(self.colors or DEFAULT_COLORS)

    def command_extensions(self):
        return sorted(self.extensions if self.declared else DEFAULT_EXTENSIONS)

    def granted_groups(self):
        if self.groups is not None:
            return [group for group in GROUP_ORDER if group in self.groups]
        drawing = not self.declared or bool(self.drawing)
        timing = not self.declared or bool(self.sleep_mode)
        return [group for group in GROUP_ORDER if group in ("pointer", "keyboard") or (group == "drawing" and drawing)
                or (group == "timing" and timing)]

    def session_data(self):
        return {
            "capabilities": self.granted_groups(),
            "inspect": self.inspect if self.declared else True,
            "command_extensions": self.command_extensions(),
            "keyboard": {"keys": self.named_keys(), "symbolic_hotkeys": self.symbolic_hotkeys()},
            "drawing": {
                "style_profile": self.style_profile or STYLE_PROFILE,
                "supported": self.drawing_supported(),
                "colors": self.drawing_colors(),
            },
            "timing": {
                "sleep_mode": self.sleep_mode if self.declared else "relative",
                "move_speed": self.move_speed,
                "client_monotonic": self.client_monotonic,
            },
            "task_state_enabled": True,
            "desktop_command_allowlist": None if self.allowlist is None else sorted(
                name.removeprefix(COMMAND_PREFIX) for name in self.allowlist),
        }
