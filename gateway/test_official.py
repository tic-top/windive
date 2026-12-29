import ctypes
import json
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import patch

import capabilities
import harness
import official_dsl
import official_prompt
import sglang_session
from receipts import ReceiptLedger
from server import Session
from test_gateway import CORE, core_calls

OFFER = {
    "platform": "macos",
    "command_extensions": ["confirm", "hangup"],
    "keyboard": {"keys": [f"f{number}" for number in range(1, 21)] + ["help"], "symbolic_hotkeys": ["space_left", "space_right"]},
    "timing": {"sleep_mode": "relative", "client_monotonic": True, "client_action_freshness": True},
    "inspect": True,
    "previews": ["label_text"],
    "drawing": {"supported": ["canvas", "canvas.list", "ink", "annotations.clear"]},
}
EXAMPLES = {
    "inspect": [{"type": "computer.inspect"}],
    "move512,+20": [{"type": "computer.move", "x": {"absolute": 512}, "y": {"relative": 20}}],
    "move-4,+0": [{"type": "computer.move", "x": {"relative": -4}, "y": {"relative": 0}}],
    "click right": [{"type": "computer.click", "button": "right"}],
    "click": [{"type": "computer.click", "button": "left"}],
    "drag left": [{"type": "computer.drag", "button": "left"}],
    "scroll-120": [{"type": "computer.scroll", "dy": -120}],
    "scroll40,-8": [{"type": "computer.scroll", "dy": 40, "dx": -8}],
    "enter": [{"type": "computer.press", "key": "enter"}],
    "left": [{"type": "computer.press", "key": "left"}],
    "press $": [{"type": "computer.press", "character": "$"}],
    "press é": [{"type": "computer.press", "character": "é"}],
    "text Hello, world!": [{"type": "computer.text", "text": "Hello, world!"}],
    "text  indented": [{"type": "computer.text", "text": " indented"}],
    "spotlight": [{"type": "computer.hotkey", "name": "spotlight"}],
    "hold shift": [{"type": "computer.hold", "key": "shift"}],
    "hold a": [{"type": "computer.hold", "character": "a"}],
    "release": [{"type": "computer.release"}],
    "sleep": [{"type": "computer.sleep", "ms": 32}],
    "sleep12.5": [{"type": "computer.sleep", "ms": 12.5}],
    "wait 12.345678": [{"type": "computer.wait", "timestamp": 12.345678}],
    "confirm 5000 200,300 : send email": [{"type": "computer.confirm", "at": [200, 300], "ms": 5000, "action": "send email"}],
    "confirm cancel": [{"type": "computer.confirm.cancel"}],
    "canvas diagram 100,100,600,400 : Diagram": [
        {"type": "computer.canvas", "canvas_id": "diagram", "origin": [100, 100], "size": [600, 400], "title": "Diagram"}],
    "canvas-list": [{"type": "computer.canvas.list"}],
    "text1 red 120,220:Look here!": [{"type": "computer.ink", "tool": "text1", "points": ["120,220"], "text": "Look here!", "color": "red"}],
    "text1 18 120,260:Second": [{"type": "computer.ink", "tool": "text1", "points": ["120,260"], "text": "Second", "size": 18}],
    "bg on": [{"type": "computer.ink", "tool": "bg", "gesture": "on", "points": []}],
    "bg on #102030CC": [{"type": "computer.ink", "tool": "bg", "gesture": "on", "points": [], "color": "#102030CC"}],
    "bg off": [{"type": "computer.ink", "tool": "bg", "gesture": "off", "points": []}],
    "bg move 100,200": [{"type": "computer.ink", "tool": "bg", "gesture": "move", "points": ["100,200"]}],
    "bg down yellow 30": [{"type": "computer.ink", "tool": "bg", "gesture": "down", "points": [], "color": "yellow", "size": 30}],
    "bg move @400 +60,+0": [{"type": "computer.ink", "tool": "bg", "gesture": "move", "points": ["+60,+0"], "speed": 400}],
    "bg up": [{"type": "computer.ink", "tool": "bg", "gesture": "lift", "points": []}],
    "pen blue 6 100,200 150,180 200,200": [
        {"type": "computer.ink", "tool": "pen", "points": ["100,200", "150,180", "200,200"], "color": "blue", "size": 6}],
    "pen3 @900 300,300 +20,+5": [{"type": "computer.ink", "tool": "pen3", "points": ["300,300", "+20,+5"], "speed": 900}],
    "eraser 80 100,200 200,200": [{"type": "computer.ink", "tool": "eraser", "points": ["100,200", "200,200"], "size": 80}],
    "erase 40 100,300 200,300": [{"type": "computer.ink", "tool": "eraser", "points": ["100,300", "200,300"], "size": 40}],
    "selection 10,10 90,10 90,90 10,90 10,10": [
        {"type": "computer.ink", "tool": "selection", "points": ["10,10", "90,10", "90,90", "10,90", "10,10"]}],
    "selection copy": [{"type": "computer.ink", "tool": "selection", "gesture": "copy", "points": []}],
    "selection paste 300,200": [{"type": "computer.ink", "tool": "selection", "gesture": "paste", "points": ["300,200"]}],
    "selection cut": [{"type": "computer.ink", "tool": "selection", "gesture": "cut", "points": []}],
    "angle 45": [{"type": "computer.angle", "degrees": 45}],
    "clear": [{"type": "computer.annotations.clear"}],
}
UNREADABLE = ["wait", "move1,2,3", "move 99999,1", "scroll0", "sleep20000", "press ab", "click up", "text", "frob",
              "confirm 0 1,1 : Send", "confirm 5000 1,1 : 123", "confirm 5000 1,1 : ²", "text1 120,220", "pen", "bg sideways",
              "angle 400", "cmd+c", "Text hello", "pen 0 1,1 2,2", "pen @20000 1,1 2,2", "text1 0 1,1:Hi",
              f"canvas {'x' * 129} 1,1,2,2 : T"]


def unrestricted(platform="macos"):
    return capabilities.Capabilities.unrestricted(platform)


def core_command(command):
    return {"id": "a", "type": command["type"], "fields": command, "captureNTP": None, "invalidCapture": False}


def core_desktop(command, now=10.0):
    core = ctypes.CDLL(str(CORE))
    core.skydive_commands_call.argtypes, core.skydive_commands_call.restype = [ctypes.c_void_p, ctypes.c_char_p], ctypes.c_void_p
    core.skydive_string_free.argtypes = [ctypes.c_void_p]
    replies = []
    for platform in ("macos", "windows"):
        request = {"op": "action", "command": core_command(command), "pointer": [1, 1], "now": now, "platform": platform}
        reply = core.skydive_commands_call(None, json.dumps(request).encode())
        try:
            replies.append(json.loads(ctypes.string_at(reply)))
        finally:
            core.skydive_string_free(reply)
    return replies


def core_board(commands):
    core = ctypes.CDLL(str(CORE))
    core.skydive_annotations_new.restype = ctypes.c_void_p
    core.skydive_annotations_call.argtypes, core.skydive_annotations_call.restype = [ctypes.c_void_p, ctypes.c_char_p], ctypes.c_void_p
    core.skydive_annotations_free.argtypes = core.skydive_string_free.argtypes = [ctypes.c_void_p]
    board = core.skydive_annotations_new()
    replies = []
    try:
        for command in commands:
            request = {"op": "perform", "command": core_command(command), "frame": {"width": 1000, "height": 1000, "bounds": [0, 0, 1000, 1000]}}
            reply = core.skydive_annotations_call(board, json.dumps(request).encode())
            try:
                replies.append(json.loads(ctypes.string_at(reply))["ok"])
            finally:
                core.skydive_string_free(reply)
    finally:
        core.skydive_annotations_free(board)
    return replies


class OfficialDslTests(unittest.TestCase):
    def test_every_command_form_maps_to_one_wire_command(self):
        abilities = unrestricted()
        for line, expected in EXAMPLES.items():
            with self.subTest(line=line):
                action = official_dsl.parse(line, abilities)
                self.assertEqual(official_dsl.wire(action, (1000, 1000)), expected)
                self.assertIsNone(abilities.refusal(action))

    def test_hangup_is_one_client_command(self):
        action = official_dsl.parse("hangup", unrestricted())
        self.assertEqual(action["type"], "hangup")
        self.assertEqual(official_dsl.wire(action, (10, 10)), [{"type": "computer.hangup"}])

    def test_lines_outside_the_grammar_are_unreadable(self):
        for line in UNREADABLE:
            with self.subTest(line=line), self.assertRaises(ValueError):
                official_dsl.parse(line, unrestricted())
        self.assertIsNone(official_dsl.parse("  \t", unrestricted()))

    def test_confirm_names_follow_the_client_rule(self):
        self.assertEqual(official_dsl.wire(official_dsl.parse("confirm 5000 1,1 : Cafe\u0301 order", unrestricted()), (10, 10))[0]["action"],
                         "Cafe\u0301 order")

    def test_only_the_eraser_may_touch_the_far_edge(self):
        abilities = unrestricted()
        self.assertEqual(len(official_dsl.wire(official_dsl.parse("eraser 10 640,0 640,480", abilities), (640, 480))), 1)
        with self.assertRaises(ValueError):
            official_dsl.wire(official_dsl.parse("pen 640,0 0,0", abilities), (640, 480))

    def test_windows_holds_only_keys(self):
        windows = capabilities.Capabilities.parse(OFFER | {"platform": "windows"}, "windows")
        self.assertIn("on Windows", windows.refusal(official_dsl.parse("hold a", windows)))
        self.assertIsNone(windows.refusal(official_dsl.parse("hold shift", windows)))
        self.assertIsNone(unrestricted().refusal(official_dsl.parse("hold a", unrestricted())))

    def test_absolute_coordinates_stay_inside_the_picture_and_relative_ones_do_not_need_to(self):
        abilities = unrestricted()
        for line in ("move640,10", "move10,480", "confirm 5000 640,1 : Send", "pen 700,10 10,10", "canvas a 640,0,10,10 : A"):
            with self.subTest(line=line), self.assertRaises(ValueError):
                official_dsl.wire(official_dsl.parse(line, abilities), (640, 480))
        self.assertEqual(official_dsl.wire(official_dsl.parse("move+900,-900", abilities), (640, 480)),
                         [{"type": "computer.move", "x": {"relative": 900}, "y": {"relative": -900}}])

    def test_wait_is_resolved_on_the_client_clock(self):
        action = official_dsl.parse("wait 12.5", unrestricted())
        self.assertEqual(official_dsl.wire(action, (10, 10), clock=lambda moment: {"type": "computer.sleep", "ms": moment}),
                         [{"type": "computer.sleep", "ms": 12.5}])

    def test_requirements_follow_the_session_capabilities(self):
        offered = capabilities.Capabilities.parse(OFFER, "macos")
        refused = {
            "move10,10 5200": "move SPEED needs timing.move_speed",
            "f21": "unknown command",
        }
        self.assertIn("help", offered.named_keys())
        self.assertIsNone(offered.refusal(official_dsl.parse("f20", offered)))
        self.assertIsNone(offered.refusal(official_dsl.parse("space_left", offered)))
        self.assertIn(refused["move10,10 5200"], offered.refusal(official_dsl.parse("move10,10 5200", offered)))
        self.assertIsNone(offered.refusal(official_dsl.parse("spotlight", offered)))
        with self.assertRaisesRegex(ValueError, refused["f21"]):
            official_dsl.parse("f21", offered)
        no_ink = capabilities.Capabilities.parse(OFFER | {"drawing": {"supported": []}, "command_extensions": ["hangup"]}, "macos")
        self.assertIn("needs ink", no_ink.refusal(official_dsl.parse("text1 1,1:Hi", no_ink)))
        self.assertIn("needs confirm", no_ink.refusal(official_dsl.parse("confirm cancel", no_ink)))
        self.assertIn("needs annotations.clear", no_ink.refusal(official_dsl.parse("clear", no_ink)))
        no_clear = capabilities.Capabilities.parse(OFFER | {"drawing": {"supported": ["ink"]}}, "macos")
        self.assertIsNone(no_clear.refusal(official_dsl.parse("eraser 10 1,1 5,5", no_clear)))
        self.assertIn("erase needs annotations.clear", no_clear.refusal(official_dsl.parse("erase 10 1,1 5,5", no_clear)))
        self.assertIn("needs canvas", no_clear.refusal(official_dsl.parse("canvas-list", no_clear)))
        quiet = capabilities.Capabilities.parse(OFFER | {"timing": {}, "inspect": False}, "macos")
        self.assertIn("needs timing", quiet.refusal(official_dsl.parse("sleep", quiet)))
        self.assertIn("needs inspect", quiet.refusal(official_dsl.parse("inspect", quiet)))

    def test_the_allowlist_names_official_command_ids(self):
        listed = capabilities.Capabilities.parse(OFFER | {"desktop_command_allowlist": ["move", "click", "pen", "bg.on", "selection.copy"]}, "macos")
        self.assertIsNone(listed.refusal(official_dsl.parse("pen5 1,1 9,9", listed)))
        self.assertIsNone(listed.refusal(official_dsl.parse("release", listed)))
        self.assertIn("not in the client's desktop command list", listed.refusal(official_dsl.parse("text hi", listed)))
        self.assertIn("needs bg.off", listed.refusal(official_dsl.parse("bg on", listed)))
        self.assertIn("needs selection", listed.refusal(official_dsl.parse("selection copy", listed)))
        self.assertEqual(listed.session_data()["desktop_command_allowlist"], ["bg.on", "click", "move", "pen", "selection.copy"])

    def test_turned_off_groups_refuse_their_commands(self):
        pointer = capabilities.Capabilities.parse(OFFER | {"capabilities": ["pointer"]}, "macos")
        self.assertIsNone(pointer.refusal(official_dsl.parse("release", pointer)))
        self.assertIn("keyboard", pointer.refusal(official_dsl.parse("enter", pointer)))
        self.assertIn("drawing", pointer.refusal(official_dsl.parse("bg off", pointer)))
        self.assertEqual(pointer.session_data()["capabilities"], ["pointer"])

    @unittest.skipUnless(CORE.exists(), "client core not built")
    def test_the_client_core_accepts_every_desktop_command(self):
        abilities = unrestricted()
        for line, expected in EXAMPLES.items():
            command = expected[0]
            kind = command["type"]
            with self.subTest(line=line):
                if kind == "computer.confirm":
                    update = {"op": "ready", "command_id": "c", "command": command, "input_video_capture_ntp_ms": 1}
                    request = core_calls([update], lambda call: call(op="confirmRequest", command=call(op="startNext"), holding=False,
                                                                     frame={"width": 1000, "height": 1000}))
                    self.assertEqual(request["at"], command["at"])
                elif kind == "computer.confirm.cancel":
                    self.assertTrue(core_calls([], lambda call: call(op="confirmCancelValid", command=core_command(command))))
                elif kind in ("computer.move", "computer.click", "computer.drag", "computer.scroll", "computer.press", "computer.text",
                              "computer.hotkey", "computer.hold", "computer.release", "computer.sleep", "computer.wait"):
                    if kind == "computer.hotkey" and not abilities.symbolic_hotkeys():
                        continue
                    for reply in core_desktop(command):
                        self.assertIn("ok", reply, reply)

    @unittest.skipUnless(CORE.exists(), "client core not built")
    def test_the_client_core_draws_every_ink_command(self):
        abilities = unrestricted()
        lines = ["canvas diagram 100,100,600,400 : Diagram", "canvas-list", "bg on", "text1 red 120,220:Look here!", "text1 18 120,260:Second",
                 "bg on #102030CC", "bg off", "bg move 100,200", "bg down yellow 30", "bg move @400 +60,+0", "bg up",
                 "pen blue 6 100,200 150,180 200,200", "pen3 @900 300,300 +20,+5", "eraser 80 100,200 200,200",
                 "erase 40 100,300 200,300", "selection 10,10 90,10 90,90 10,90 10,10", "selection copy", "selection paste 300,200",
                 "selection cut", "clear"]
        commands = [command for line in lines for command in official_dsl.wire(official_dsl.parse(line, abilities), (1000, 1000))]
        for line, reply in zip(lines, core_board(commands)):
            with self.subTest(line=line):
                self.assertTrue(reply["handled"], reply)
                self.assertNotIn("refused", reply)


class OfficialPromptTests(unittest.TestCase):
    def test_the_official_prompt_carries_the_session_capabilities(self):
        if not official_prompt.TEMPLATE.is_file():
            self.skipTest("the official prompt is not part of this checkout")
        offered = capabilities.Capabilities.parse(OFFER, "macos")
        prompt = official_prompt.render(offered, "macos")
        original = official_prompt.TEMPLATE.read_text(encoding="utf-8")
        self.assertTrue(prompt.startswith("You are Skydive.\n"))
        self.assertEqual(prompt.count("Session capabilities (data):\n```json\n"), 1)
        block = prompt.split("Session capabilities (data):\n```json\n")[1].split("\n```")[0]
        data = json.loads(block)
        self.assertEqual(data, offered.session_data())
        self.assertEqual(list(data), ["capabilities", "inspect", "command_extensions", "keyboard", "drawing", "timing",
                                      "task_state_enabled", "desktop_command_allowlist"])
        self.assertEqual(data["keyboard"]["keys"][-2:], ["f20", "help"])
        self.assertEqual(data["command_extensions"], ["confirm", "hangup"])
        self.assertEqual(data["drawing"]["supported"], ["annotations.clear", "canvas", "canvas.list", "ink"])
        self.assertEqual(data["timing"], {"sleep_mode": "relative", "move_speed": False, "client_monotonic": True})
        self.assertIsNone(data["desktop_command_allowlist"])
        outside = official_prompt.CAPABILITIES.sub("", original)
        self.assertEqual(official_prompt.CAPABILITIES.sub("", prompt), outside.rstrip("\n"))
        windows = official_prompt.render(capabilities.Capabilities.unrestricted("windows"), "windows")
        self.assertIn("This is a standard Windows desktop which may have multiple virtual desktops open.", windows)
        self.assertNotIn("standard macOS desktop", windows)
        self.assertIn('"fn"', windows)
        self.assertNotIn('"fn"', official_prompt.render(capabilities.Capabilities.unrestricted("macos"), "macos"))

    def test_without_the_official_file_the_harness_uses_its_own_prompt(self):
        with tempfile.TemporaryDirectory() as directory, patch.object(official_prompt, "TEMPLATE", Path(directory) / "missing.md"):
            prompt = official_prompt.render(unrestricted("windows"), "windows")
        self.assertTrue(prompt.startswith(official_prompt.FALLBACK.split("\n")[0]))
        self.assertNotIn("You are Skydive", prompt)
        self.assertIn("This is a standard Windows desktop", prompt)
        self.assertEqual(json.loads(prompt.split("```json\n")[1].split("\n```")[0]), unrestricted("windows").session_data())
        for form in ("moveX,Y [SPEED]", "wait TIMESTAMP", "request vNUMBER SUMMARY", "session1/window0/item000001", "Return an empty reply"):
            self.assertIn(form, prompt)

    def test_a_prompt_file_overrides_both(self):
        with tempfile.TemporaryDirectory() as directory:
            custom = Path(directory) / "prompt.md"
            custom.write_text("Custom rules.\nSession capabilities (data):\n```json\n{}\n```\n", encoding="utf-8")
            with patch.dict("os.environ", SD_SYSTEM_PROMPT_FILE=str(custom)):
                prompt = official_prompt.render(unrestricted(), "macos")
        self.assertTrue(prompt.startswith("Custom rules.\nSession capabilities (data):\n```json\n{\n  \"capabilities\""))


class PictureOrderTests(unittest.TestCase):
    def test_the_picture_comes_before_every_word_of_its_turn(self):
        stream = sglang_session.SglangStreamSession(None, "macos", profile="qwen3_omni")
        turn = sglang_session.TurnInput(monotonic_s=5.0, frame_time_s=4.9, held_modifiers=[], confirmed_commands=[], image=object(), image_size=(1024, 576),
                                        words=["User (task1): open Notes"], audio_pcm=bytes(sglang_session.SLOT_BYTES))
        for first in (True, False):
            said = stream.build_chunk(turn, first).rpartition("<|im_start|>user\n")[2]
            self.assertTrue(said.startswith(sglang_session.QWEN_IMAGE + "\n\n"), said[:80])
            self.assertEqual(said.count(sglang_session.QWEN_IMAGE), 1)
            self.assertLess(said.index("User (task1)"), said.index("<|audio_start|>"))


class ThousandTests(unittest.TestCase):
    size = 1024, 576
    lines = ("move512,288", "move 1023,575 200", "move512,+20", "confirm 5000 200,300 : send 3,4 mails", "canvas a 100,100,600,400 : Plan 1,2",
             "text1 red 20 120,220:Look 3,4: here", "pen blue 6 100,200 150,180 +10,-5 +", "eraser 80 100,200 1024,576", "bg move @300 10,10 20,20",
             "selection paste 300,200", "selection copy", "scroll-360,20", "text move 5,5", "click", "")

    def test_a_line_comes_back_after_both_ways(self):
        for line in self.lines:
            there = official_dsl.rescale(line, self.size, official_dsl.THOUSAND)
            self.assertEqual(official_dsl.rescale(there, official_dsl.THOUSAND, self.size), line)

    def test_only_positions_in_the_picture_change(self):
        for line in ("move+5,-3", "scroll-360,20", "text move 5,5", "confirm cancel", "text1 1,2", "stop task1"):
            self.assertEqual(official_dsl.rescale(line, official_dsl.THOUSAND, self.size), line if line != "text1 1,2" else "text1 1,1")
        self.assertEqual(official_dsl.rescale("move500,+20", official_dsl.THOUSAND, self.size), "move512,+20")
        self.assertEqual(official_dsl.rescale("move1000,1000", official_dsl.THOUSAND, self.size), "move1023,575")

    def test_the_client_gets_pixels_and_the_model_keeps_its_own_words(self):
        reader = sglang_session.ReplyReader(thousand=True)
        reader.size = self.size
        reader.feed("move500,500\nclick\ntext1 250,750:Here\n")
        self.assertEqual(reader.actions[0]["commands"], [{"type": "computer.move", "x": {"absolute": 512}, "y": {"absolute": 288}}])
        self.assertEqual(reader.actions[2]["commands"][0]["points"], ["256,432"])
        self.assertEqual(reader.lines, ["move500,500", "click", "text1 250,750:Here"])

    def test_a_position_outside_the_scale_is_refused_in_the_models_terms(self):
        reader = sglang_session.ReplyReader(thousand=True)
        reader.size = self.size
        reader.feed("move1200,500\n")
        self.assertEqual((reader.actions, reader.refused), ([], ["move1200,500 was not carried out: coordinates outside 0 to 1000"]))

    def test_the_prompt_says_which_scale(self):
        for template in (official_prompt.TEMPLATE, Path("missing.md")):
            with patch.object(official_prompt, "TEMPLATE", template):
                plain, scaled = (official_prompt.render(unrestricted(), "macos", thousand) for thousand in (False, True))
            self.assertNotIn(official_prompt.SCALE, plain)
            self.assertIn(official_prompt.SCALE, scaled)
            self.assertNotRegex(scaled, "absolute pixels|picture-pixel|picture's pixels")

    def test_a_prompt_that_never_mentions_the_scale_is_refused(self):
        with self.assertRaises(ValueError):
            official_prompt.in_thousands("Custom rules.")

    def test_an_unknown_setting_is_refused(self):
        with patch.dict("os.environ", SD_COORDINATES="percent"), self.assertRaises(ValueError):
            official_prompt.thousand()


class HarnessHistoryPinTests(unittest.TestCase):
    def test_cited_items_survive_the_history_cap(self):
        memory = harness.Harness(history_limit=4)
        refs = [memory.record("user", "text", f"note {index}") for index in range(3)]
        self.assertEqual(refs[0], "session1/window0/item000001")
        memory.execute(f"write task1/progress.md Code is in {refs[0]}")
        for index in range(6):
            memory.record("user", "text", f"later {index}")
        kept = [item.ref for item in memory.items]
        self.assertEqual(len(kept), 4)
        self.assertEqual(kept[0], refs[0])
        self.assertIn("note 0", memory.execute(f"history item {refs[0]} text"))
        self.assertIn("expired", memory.execute(f"history item {refs[1]} text"))
        self.assertTrue(memory.execute("history item item000999 text").startswith("error: no item"))

    def test_old_pictures_expire_unless_a_note_cites_them(self):
        memory = harness.Harness()
        cited = memory.record("user", "screen", "640x480 frame 1")
        dropped = memory.record("user", "screen", "640x480 frame 2")
        spoken = memory.record("user", "speech", "Keep this")
        memory.execute(f"append preferences.md Layout reference {cited}")
        memory.new_window()
        self.assertEqual(memory.window, 1)
        self.assertIn("frame 2", memory.execute(f"history item {dropped} text"))
        memory.new_window()
        self.assertIn("expired", memory.execute(f"history item {dropped} text"))
        self.assertIn("frame 1", memory.execute(f"history item {cited} text"))
        self.assertIn("Keep this", memory.execute(f"history item {spoken} text"))
        self.assertEqual(sorted(memory.files), ["/preferences.md"])

    def test_stopping_the_last_runnable_task_stops_the_client(self):
        memory = harness.Harness()
        memory.execute("request v1 Draw a box")
        outcome = memory.apply({"type": "task", "op": "stop", "task_alias": "v1", "success": True})
        self.assertEqual(outcome.commands, [{"type": "computer.stop"}])
        memory.execute("request v2 One")
        memory.execute("request v3 Two")
        outcome = memory.apply({"type": "task", "op": "stop", "task_alias": "v3"})
        self.assertEqual(outcome.commands, [])


class HarnessClockTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        with patch.dict("os.environ", SD_BACKEND="sglang"):
            self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)

    def test_confirmed_commands_carry_their_start_times(self):
        ledger = ReceiptLedger(0.0, platform="macos")
        ledger.issue("move", [("a", "computer.move")], 1, 1.0)
        ledger.issue("inspect", [("b", "computer.inspect")], 1, 1.0)
        ledger.issue("click", [("c", "computer.click")], 1, 1.0)
        ledger.receive({"command_id": "a", "status": "succeeded"}, 1.2)
        ledger.receive({"command_id": "b", "status": "succeeded", "timestamp": 5.0}, 1.4)
        ledger.receive({"command_id": "c", "status": "failed"}, 1.5)
        shown = ledger.confirmed_times()
        self.assertEqual(shown[0], "move")
        self.assertRegex(shown[1], r"^inspect \d+\.\d{6}$")
        self.assertEqual(len(shown), 2)

    def test_wait_uses_the_client_clock_once_it_is_known(self):
        now = self.session.receipts.session_time(time.monotonic())
        self.assertEqual(self.session.client_wait(now - 1), {"type": "computer.sleep", "ms": 0.0})
        self.assertAlmostEqual(self.session.client_wait(now + 2)["ms"], 2000, delta=100)
        self.session.receipts.clock.observe(10.0, 10.2, 4.0)
        self.assertEqual(self.session.client_wait(20.0), {"type": "computer.wait", "timestamp": 13.9})

    def test_a_mouse_that_keeps_moving_is_one_line(self):
        for moment in range(1, 40):
            line = f"NACK user-input scope=pointer since={moment}.000000 latest={moment}.500000"
            self.session.receive(json.dumps({"type": "computer.input.nack", "nack": line}))
        self.session.receive(json.dumps({"type": "computer.input.nack", "nack": "NACK user-input scope=keyboard since=41.000000 latest=41.000000"}))
        self.assertEqual(self.session.pending_nack, "NACK user-input scope=pointer since=1.000000 latest=39.500000\n"
                                                     "NACK user-input scope=keyboard since=41.000000 latest=41.000000")

    def test_a_nack_is_written_like_the_client_writes_it_on_the_session_clock(self):
        self.session.receive(json.dumps({"type": "computer.input.nack", "kind": "click", "since": 3.25}))
        self.assertEqual(self.session.pending_nack, "NACK user-input scope=all since=3.250000 latest=3.250000")
        self.session.pending_nack = ""
        line = "NACK user-input scope=keyboard since=1.000000 latest=2.000000\nNACK user-input scope=pointer since=1.500000 latest=1.500000"
        self.session.receive(json.dumps({"type": "computer.input.nack", "nack": line}))
        self.assertEqual(self.session.pending_nack, line)
        self.session.pending_nack = ""
        self.session.receipts.clock.observe(10.0, 10.2, 4.0)
        self.session.receive(json.dumps({"type": "computer.input.nack", "nack": line}))
        self.assertEqual(self.session.pending_nack, "NACK user-input scope=keyboard since=7.100000 latest=8.100000\n"
                                                     "NACK user-input scope=pointer since=7.600000 latest=7.600000")
