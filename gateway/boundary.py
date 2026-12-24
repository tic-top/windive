PASSING = ("sleep", "wait", "move")

AFTER_CLICK = "after_click"
BEFORE_SUBMIT = "before_submit"

DESCRIPTIONS = {AFTER_CLICK: "after a click", BEFORE_SUBMIT: "to submit the text"}


def is_enter(action):
    return action["type"] == "press" and action["key"] == "enter"


def visible(actions):
    return [action for action in actions if action["type"] not in PASSING]


def reobserve_reason(done, upcoming):
    before = visible(done)[-1:]
    if not before:
        return None
    if upcoming[0]["type"] == "text":
        return AFTER_CLICK if before[0]["type"] == "click" else None
    if before[0]["type"] == "text" and is_enter(upcoming[0]):
        following = next((action for action in visible(upcoming[1:]) if not is_enter(action)), None)
        if not following or following["type"] != "text":
            return BEFORE_SUBMIT
    return None
