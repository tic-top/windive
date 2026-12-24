CLICKS = ("click", "dclick")
PASSING = ("sleep", "move")
SUBMIT_KEYS = ("enter", "return")

AFTER_CLICK = "after_click"
BEFORE_SUBMIT = "before_submit"

DESCRIPTIONS = {AFTER_CLICK: "after a click", BEFORE_SUBMIT: "to submit the text"}


def enter_key(action):
    if action.get("type") != "press":
        return None
    parts = [part.strip().lower() for part in str(action.get("key", "")).split("+")]
    if parts[-1] not in SUBMIT_KEYS:
        return None
    return "newline" if "shift" in parts[:-1] else "submit"


def preceding(done, skipped):
    for action in reversed(done):
        if action["type"] not in PASSING and enter_key(action) not in skipped:
            return action
    return None


def next_after_enters(upcoming):
    for action in upcoming[1:]:
        if action["type"] not in PASSING and enter_key(action) is None:
            return action
    return None


def submits(done, upcoming):
    if enter_key(upcoming[0]) != "submit":
        return False
    previous = preceding(done, ("newline",))
    return bool(previous and previous["type"] == "text")


def reobserve_reason(done, upcoming):
    action = upcoming[0]
    if action["type"] == "text":
        previous = preceding(done, ())
        return AFTER_CLICK if previous and previous["type"] in CLICKS else None
    if submits(done, upcoming):
        following = next_after_enters(upcoming)
        if not following or following["type"] != "text":
            return BEFORE_SUBMIT
    return None
