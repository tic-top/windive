import re
import unicodedata

COMMAND_PREFIX = "computer."
LIMIT = 32768
SLEEP_DEFAULT_MS = 32
SLEEP_LIMIT_MS = 10000
CONFIRM_LIMIT_MS = 10000
ANGLE_LIMIT = 360
TEXT_BYTES = 4096
POINTS_LIMIT = 2048
BUTTONS = ("left", "right", "middle")
PENS = ("pen", *(f"pen{number}" for number in range(2, 8)))
CONFIRM_MARKS = " '’-"
SPEED_RANGE = (1, 10000)
CANVAS_ID_BYTES = 128
WHOLE = re.compile(r"[+-]?\d+")
DECIMAL = r"\d+(?:\.\d+)?"
SIGNED_DECIMAL = rf"[+-]?{DECIMAL}"
POINT = re.compile(rf"({SIGNED_DECIMAL}),({SIGNED_DECIMAL})")
HEX_COLOR = re.compile(r"#(?:[0-9a-fA-F]{6}|[0-9a-fA-F]{8})")
MOVE = re.compile(rf"move[ \t]*(\S+?),(\S+?)(?:[ \t]+({DECIMAL}))?")
CLICK = re.compile(r"(click|drag)(?:[ \t]+(\w+))?")
SCROLL = re.compile(r"scroll[ \t]*([+-]?\d+)(?:,([+-]?\d+))?")
SLEEP = re.compile(rf"sleep[ \t]*({DECIMAL})?")
WAIT = re.compile(rf"wait[ \t]+({DECIMAL})")
CONFIRM = re.compile(r"confirm[ \t]+(\d+)[ \t]+(\d+),(\d+)[ \t]*:[ \t]*(.+)")
ANGLE = re.compile(rf"angle[ \t]+(-?{DECIMAL})")
CANVAS = re.compile(r"canvas[ \t]+(\S+)[ \t]+(\d+),(\d+),(\d+),(\d+)[ \t]*:[ \t]*(.*)")
THOUSAND = 1000, 1000
AIMED = re.compile(rf"(confirm[ \t]+\d+[ \t]+|canvas[ \t]+\S+[ \t]+|move[ \t]*|text1[ \t]+[^:]*?)({SIGNED_DECIMAL}),({SIGNED_DECIMAL})(?:(?<=\d),(\d+),(\d+))?(?=[ \t]|:|$)(.*)", re.IGNORECASE)
TEXT = re.compile(r"text[ \t](.*)", re.DOTALL)
CLIENT_COLORS = {"accent": "blue", "primary": "black", "secondary": "gray"}
ADAPTIVE = (("text1", None), ("bg", "on"))
FN = "fn"
WORDS = {"inspect", "release", "hangup", "clear", "canvas-list"}

DRAWING = ("drawing",)
POINTER = ("pointer",)
KEYBOARD = ("keyboard",)
TIMING = ("timing",)
REQUIREMENTS = {
    "inspect": ((), "inspect"),
    "move": (POINTER, None), "click": (POINTER, None), "drag": (POINTER, None), "scroll": (POINTER, None),
    "press": (KEYBOARD, None), "text": (KEYBOARD, None), "hotkey": (KEYBOARD, None), "hold": (KEYBOARD, None),
    "release": (("pointer", "keyboard"), None),
    "sleep": (TIMING, "timing"), "wait": (TIMING, "timing"),
    "hangup": ((), "hangup"),
    "confirm": (POINTER, "confirm"),
    "angle": (POINTER, "ink"),
    "canvas": (DRAWING, "canvas"), "canvas.list": (DRAWING, "canvas.list"),
    "annotations.clear": (DRAWING, "annotations.clear"),
    **{name: (DRAWING, "ink") for name in (
        "text1", "bg.on", "bg.off", "bg.move", "bg.down", "bg.up", "pen", "selection", "eraser",
        "selection.copy", "selection.cut", "selection.paste")},
}
PREREQUISITES = {"bg.on": "bg.off", "bg.down": "bg.up", "selection.copy": "selection", "selection.cut": "selection"}


class DslError(ValueError):
    pass


def moved(value, source, target, edge):
    result = round(float(value) * target / source)
    if value[0] in "+-":
        return f"{result:+d}"
    return str(result - 1 if result == target and not edge else result)


def rescale(line, source, target):
    head = line.split(None, 1)[0].lower() if line.strip() else ""
    edge = target == THOUSAND

    def pair(x_pos, y_pos, edge=edge):
        return f"{moved(x_pos, source[0], target[0], edge)},{moved(y_pos, source[1], target[1], edge)}"

    if head in PENS or head in ("eraser", "erase", "selection", "bg"):
        return re.sub(r"\S+", lambda token: pair(*match.groups(), edge or head.startswith("eras")) if (match := POINT.fullmatch(token[0])) else token[0], line)
    match = AIMED.fullmatch(line.strip())
    if not match:
        return line
    before, x_pos, y_pos, width, height, after = match.groups()
    if before.lower().startswith("move"):
        x_pos, y_pos = (part if part[0] in "+-" else moved(part, side, bound, edge) for part, side, bound in zip((x_pos, y_pos), source, target))
        return f"{before}{x_pos},{y_pos}{after}"
    return f"{before}{pair(x_pos, y_pos)}{',' + pair(width, height, True) if width else ''}{after}"


def action_name(name):
    if not name or len(name) > 32 or len(name.encode()) > 128 or not unicodedata.category(name[0]).startswith("L"):
        return False
    return all(unicodedata.category(char)[0] in "LM" or char in CONFIRM_MARKS for char in name[1:])


def axis(text):
    if not WHOLE.fullmatch(text):
        raise DslError(f"coordinate {text!r} is not an integer")
    value = int(text)
    if abs(value) > LIMIT:
        raise DslError(f"coordinate {text} exceeds {LIMIT}")
    return {"relative": value} if text[0] in "+-" else {"absolute": value}


def number(text):
    value = float(text)
    return int(value) if value.is_integer() else value


def action(kind, *commands, **fields):
    return {"type": kind, "commands": list(commands), **fields}


def character(text):
    normalized = unicodedata.normalize("NFC", text)
    if len(normalized) == 1 and normalized.isprintable():
        return normalized
    return None


def parse(line, abilities):
    raw = line.removesuffix("\r").lstrip(" \t")
    if not raw.strip():
        return None
    if match := TEXT.fullmatch(raw):
        literal = match[1]
        if not literal or len(literal.encode()) > TEXT_BYTES or "\n" in literal:
            raise DslError("text needs the rest of the line")
        return action("text", {"type": "computer.text", "text": literal}, text=literal)
    text = raw.rstrip(" \t")
    head = text.split(None, 1)[0]
    lowered = head.lower()
    rest = text[len(head):].strip(" \t")
    if lowered in WORDS and not rest:
        return word(lowered)
    if lowered == "press":
        found = character(rest) or character(raw[len(head):].removeprefix(" ").removeprefix("\t"))
        if found is None:
            raise DslError("press takes one printable character")
        return action("press", {"type": "computer.press", "character": found}, key=found)
    if lowered == "hold":
        key = rest.lower()
        if key in abilities.named_keys() or key == FN:
            return action("hold", {"type": "computer.hold", "key": key}, key=key)
        if found := character(rest):
            return action("hold", {"type": "computer.hold", "character": found}, key=found)
        raise DslError(f"hold takes a key from keyboard.keys or one character, got {rest!r}")
    if match := MOVE.fullmatch(text):
        command = {"type": "computer.move", "x": axis(match[1]), "y": axis(match[2])}
        if match[3]:
            speed = number(match[3])
            if speed < 1:
                raise DslError("move speed is at least 1")
            command["speed"] = speed
        return action("move", command)
    if match := CLICK.fullmatch(text):
        button = (match[2] or "left").lower()
        if button not in BUTTONS:
            raise DslError(f"{match[1]} takes left, right or middle, got {match[2]!r}")
        kind = match[1].lower()
        return action(kind, {"type": f"computer.{kind}", "button": button}, button=button)
    if match := SCROLL.fullmatch(text):
        dy, dx = int(match[1]), int(match[2] or 0)
        if not dx and not dy:
            raise DslError("scroll needs a non-zero amount")
        command = {"type": "computer.scroll", "dy": dy}
        if dx:
            command["dx"] = dx
        return action("scroll", command)
    if match := SLEEP.fullmatch(text):
        ms = number(match[1]) if match[1] else SLEEP_DEFAULT_MS
        if ms > SLEEP_LIMIT_MS:
            raise DslError(f"sleep is at most {SLEEP_LIMIT_MS} ms")
        return action("sleep", {"type": "computer.sleep", "ms": ms}, ms=ms)
    if lowered == "wait":
        match = WAIT.fullmatch(text)
        if not match:
            raise DslError("wait needs an absolute monotonic TIMESTAMP; return an empty reply to see the next frame")
        timestamp = float(match[1])
        return action("wait", {"type": "computer.wait", "timestamp": timestamp}, timestamp=timestamp)
    if lowered == "confirm":
        return confirm(text, rest)
    if match := ANGLE.fullmatch(text):
        degrees = number(match[1])
        if abs(degrees) > ANGLE_LIMIT:
            raise DslError(f"angle is between -{ANGLE_LIMIT} and {ANGLE_LIMIT}")
        return action("angle", {"type": "computer.angle", "degrees": degrees})
    if lowered == "canvas":
        return canvas(text)
    if lowered == "text1":
        return label(text, abilities)
    if lowered == "bg":
        return marker(rest, abilities)
    if lowered in PENS or lowered in ("eraser", "erase", "selection"):
        return stroke(lowered, rest, abilities)
    if not rest:
        if lowered in abilities.symbolic_hotkeys():
            return action("hotkey", {"type": "computer.hotkey", "name": lowered}, name=lowered)
        if lowered in abilities.named_keys() or lowered == FN:
            return action("press", {"type": "computer.press", "key": lowered}, key=lowered)
    raise DslError(f"unknown command {head!r}")


def word(name):
    if name == "inspect":
        return action("inspect", {"type": "computer.inspect"})
    if name == "release":
        return action("release", {"type": "computer.release"})
    if name == "hangup":
        return action("hangup", {"type": "computer.hangup"})
    if name == "clear":
        return action("annotations.clear", {"type": "computer.annotations.clear"})
    return action("canvas.list", {"type": "computer.canvas.list"})


def confirm(text, rest):
    if rest.lower() == "cancel":
        return action("confirm", {"type": "computer.confirm.cancel"}, cancel=True)
    match = CONFIRM.fullmatch(text)
    if not match:
        raise DslError("confirm MILLISECONDS X,Y : ACTION or confirm cancel")
    ms, x_pos, y_pos, name = int(match[1]), int(match[2]), int(match[3]), match[4].strip()
    if not 0 < ms <= CONFIRM_LIMIT_MS:
        raise DslError(f"confirm lasts 1 to {CONFIRM_LIMIT_MS} ms")
    if not action_name(name):
        raise DslError("confirm names the effect in one to three words")
    if max(x_pos, y_pos) > LIMIT:
        raise DslError(f"coordinate exceeds {LIMIT}")
    return action("confirm", {"type": "computer.confirm", "at": [x_pos, y_pos], "ms": ms, "action": name})


def canvas(text):
    match = CANVAS.fullmatch(text)
    if not match or len(match[1].encode()) > CANVAS_ID_BYTES:
        raise DslError("canvas ID X,Y,WIDTH,HEIGHT : TITLE")
    command = {"type": "computer.canvas", "canvas_id": match[1], "origin": [int(match[2]), int(match[3])],
               "size": [int(match[4]), int(match[5])]}
    if match[6].strip():
        command["title"] = match[6].strip()
    return action("canvas", command)


def color_of(token, abilities):
    if HEX_COLOR.fullmatch(token):
        return token
    if token.lower() in abilities.drawing_colors():
        return token.lower()
    return None


def point_of(token):
    match = POINT.fullmatch(token)
    if not match:
        return None
    for part in match.groups():
        if abs(float(part)) > LIMIT:
            raise DslError(f"coordinate exceeds {LIMIT}")
    return token


def label(text, abilities):
    before, colon, literal = text.partition(":")
    tokens = before.split()[1:]
    if not colon or not tokens or point_of(tokens[-1]) is None:
        raise DslError("text1 [COLOR] [SIZE] X,Y:TEXT")
    command = {"type": "computer.ink", "tool": "text1", "points": [tokens[-1]], "text": literal}
    for token in tokens[:-1]:
        if "size" not in command and re.fullmatch(DECIMAL, token) and float(token) > 0:
            command["size"] = number(token)
        elif "color" not in command and "size" not in command and (found := color_of(token, abilities)):
            command["color"] = found
        else:
            raise DslError(f"text1 does not take {token!r}")
    if not literal.strip() or len(literal.encode()) > 1024:
        raise DslError("text1 needs label text")
    return action("text1", command)


def options(tokens, abilities, *, colored, widths):
    found, points, index = {}, [], 0
    while index < len(tokens) and point_of(tokens[index]) is None:
        token = tokens[index]
        if token.startswith("@") and "speed" not in found and re.fullmatch(DECIMAL, token[1:]):
            found["speed"] = number(token[1:])
            if not SPEED_RANGE[0] <= found["speed"] <= SPEED_RANGE[1]:
                raise DslError(f"@SPEED is {SPEED_RANGE[0]} to {SPEED_RANGE[1]}")
        elif widths and "size" not in found and "speed" not in found and re.fullmatch(DECIMAL, token) and float(token) > 0:
            found["size"] = number(token)
        elif colored and not found and (color := color_of(token, abilities)):
            found["color"] = color
        else:
            raise DslError(f"unexpected {token!r}")
        index += 1
    for token in tokens[index:]:
        if point_of(token) is None:
            raise DslError(f"expected X,Y, got {token!r}")
        points.append(token)
    if len(points) > POINTS_LIMIT:
        raise DslError(f"at most {POINTS_LIMIT} points")
    return found, points


def marker(rest, abilities):
    gesture, _, tail = rest.partition(" ")
    gesture, tokens = gesture.lower(), tail.split()
    base = {"type": "computer.ink", "tool": "bg"}
    if gesture == "on" and len(tokens) <= 1:
        command = base | {"gesture": "on", "points": []}
        if tokens:
            color = color_of(tokens[0], abilities)
            if color is None:
                raise DslError(f"unknown color {tokens[0]!r}")
            command["color"] = color
        return action("bg.on", command)
    if gesture == "off" and not tokens:
        return action("bg.off", base | {"gesture": "off", "points": []})
    if gesture == "up" and not tokens:
        return action("bg.up", base | {"gesture": "lift", "points": []})
    if gesture == "down":
        found, points = options(tokens, abilities, colored=True, widths=True)
        if points:
            raise DslError("bg down takes no points")
        return action("bg.down", base | {"gesture": "down", "points": []} | found)
    if gesture == "move":
        found, points = options(tokens, abilities, colored=False, widths=False)
        if not points:
            raise DslError("bg move needs X,Y")
        return action("bg.move", base | {"gesture": "move", "points": points} | found)
    raise DslError("bg on|off|move|down|up")


def stroke(tool, rest, abilities):
    tokens = rest.split()
    if tool == "selection" and len(tokens) <= 2 and tokens and tokens[0].lower() in ("copy", "cut", "paste", "up"):
        gesture = tokens[0].lower()
        if gesture == "paste":
            points = [token for token in tokens[1:] if point_of(token)]
            if len(points) != len(tokens) - 1:
                raise DslError("selection paste [X,Y]")
            return action("selection.paste", {"type": "computer.ink", "tool": "selection", "gesture": "paste", "points": points})
        if len(tokens) != 1:
            raise DslError(f"selection {gesture} takes nothing else")
        if gesture == "up":
            return action("selection", {"type": "computer.ink", "tool": "selection", "gesture": "lift", "points": []})
        return action(f"selection.{gesture}", {"type": "computer.ink", "tool": "selection", "gesture": gesture, "points": []})
    held = bool(tokens) and tokens[-1] == "+"
    tokens = tokens[:-1] if held else tokens
    found, points = options(tokens, abilities, colored=tool in PENS, widths=tool != "selection")
    if not points:
        raise DslError(f"{tool} needs X,Y")
    name = "eraser" if tool == "erase" else tool
    command = {"type": "computer.ink", "tool": name, "points": points} | found
    if held:
        command["gesture"] = "hold"
    official = "pen" if name in PENS else name
    return action(official, command, **({"alias": "erase"} if tool == "erase" else {}))


def has(abilities, need):
    if not abilities.declared or need is None:
        return True
    if need == "inspect":
        return abilities.inspect
    if need in ("confirm", "hangup"):
        return need in abilities.extensions
    if need == "timing":
        return bool(abilities.sleep_mode)
    return need in abilities.drawing


def allowed(abilities, official):
    return official == "release" or abilities.allowlist is None or COMMAND_PREFIX + official in abilities.allowlist


def ends_reply(found):
    return found["type"] in ("inspect", "confirm", "hangup") and not found.get("cancel")


def refusal(abilities, found):
    official = found["type"]
    groups, need = REQUIREMENTS.get(official, (None, None))
    if groups is None:
        return f"{official} is not a known command"
    if not has(abilities, need):
        return f"{official} needs {need}, which this client does not offer"
    if found.get("alias") == "erase" and not has(abilities, "annotations.clear"):
        return "erase needs annotations.clear, which this client does not offer"
    if reason := abilities.group_refusal(groups, official):
        return reason
    if not allowed(abilities, official):
        return f"{official} is not in the client's desktop command list"
    if (prerequisite := PREREQUISITES.get(official)) and not allowed(abilities, prerequisite):
        return f"{official} needs {prerequisite}, which is not in the client's desktop command list"
    if any("speed" in command for command in found.get("commands", ()) if command["type"] == "computer.move") and not abilities.move_speed:
        return "move SPEED needs timing.move_speed"
    if official == "hotkey" and found["name"] not in abilities.symbolic_hotkeys():
        return f"hotkey {found['name']} is not offered by this client"
    if official in ("press", "hold") and "key" in found["commands"][0] and found["key"] not in abilities.named_keys():
        return f"key {found['key']} is not offered by this client"
    if official == "hold" and "character" in found["commands"][0] and abilities.platform == "windows":
        return "hold takes a key from keyboard.keys on Windows"
    return None


def inside(value, bound, edge=False):
    return 0 <= value < bound or (edge and value == bound)


def check_point(token, size, edge):
    for part, bound in zip(token.split(","), size):
        if part[0] not in "+-" and not inside(float(part), bound, edge):
            raise ValueError("coordinates")


def paint(command):
    color = command.get("color")
    if color == "primary" and (command["tool"], command.get("gesture")) in ADAPTIVE:
        del command["color"]
    elif color in CLIENT_COLORS:
        command["color"] = CLIENT_COLORS[color]


def wire(found, size, clock=None):
    commands = []
    for command in found["commands"]:
        command = dict(command)
        kind = command["type"]
        if kind == "computer.move":
            for name, bound in (("x", size[0]), ("y", size[1])):
                if "absolute" in command[name] and not inside(command[name]["absolute"], bound):
                    raise ValueError("coordinates")
        elif kind == "computer.confirm":
            if not all(inside(value, bound) for value, bound in zip(command["at"], size)):
                raise ValueError("coordinates")
        elif kind == "computer.ink":
            for token in command["points"]:
                check_point(token, size, command["tool"] == "eraser")
            paint(command)
        elif kind == "computer.canvas":
            if not all(inside(value, bound) for value, bound in zip(command["origin"], size)):
                raise ValueError("coordinates")
        elif kind == "computer.wait" and clock is not None:
            command = clock(command["timestamp"])
        commands.append(command)
    return commands
