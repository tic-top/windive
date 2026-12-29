import asyncio
import json
import unittest
from datetime import datetime, timezone
from unittest.mock import AsyncMock, Mock, patch

from aiohttp import ClientConnectionResetError, ServerDisconnectedError

import harness
import official_dsl
import sglang_session
import tasks
from capabilities import Capabilities
from server import ServerState
from test_gateway import CORE, FakeResponse, core_ink, core_reply, screen
from test_magpie import MagpieSessionCase
from waits import elapse, until

REAL = Capabilities.parse({
    "keyboard": {"keys": ["f1", "help"], "symbolic_hotkeys": ["space_left", "space_right"]},
    "timing": {"sleep_mode": "relative"}, "drawing": {"supported": ["ink", "annotations.clear"]}}, "macos")


class IdleTests(MagpieSessionCase):
    async def test_a_finished_task_stops_asking_even_when_frames_keep_coming(self):
        self.session.quiet_wake_s = 0.02
        self.replies = ["stop task1 success"]
        self.event("input.text.append", event_id="e", text="Hello")
        await until(lambda: self.asked and self.session.state == ServerState.IDLE and not self.session.busy())
        asked = len(self.asked)
        for stamp in range(100, 110):
            self.session.latest = screen(("white", "blue")[stamp % 2], stamp)
            await elapse(0.01)
        await until(lambda: not self.session.busy())
        self.assertEqual((len(self.asked), self.session.finished), (asked, False))
        self.event("input.text.append", event_id="f", text="Open B")
        await until(lambda: len(self.asked) > asked)

    async def test_sound_still_wakes_the_model_after_the_work_is_done(self):
        self.session.quiet_wake_s, self.session.stream.hears = 0.02, True
        self.replies = ["stop task1 success"]
        self.event("input.text.append", event_id="e", text="Hello")
        await until(lambda: self.asked and not self.session.busy())
        asked = len(self.asked)
        self.session.push_audio_pcm(bytes(7680))
        await until(lambda: len(self.asked) > asked)


    async def test_sound_that_arrived_during_the_last_reply_is_heard(self):
        self.session.stream.hears = True
        ask = self.ask

        async def noisy(talk, limit, reader):
            if not self.asked:
                self.session.push_audio_pcm(bytes(7680))
            return await ask(talk, limit, reader)

        self.session.stream.ask = noisy
        self.replies = ["stop task1 success"]
        self.event("input.text.append", event_id="e", text="Hello")
        await until(lambda: len(self.asked) == 2)


class MovingScreenTests(MagpieSessionCase):
    async def test_a_playing_video_costs_one_reply_not_the_session(self):
        self.replies = ["move5,6\nclick"] * 12 + ["stop task1"]
        ask = self.ask

        async def moving(talk, limit, reader):
            self.session.latest = screen(("white", "blue")[len(self.asked) % 2], self.session.latest.stamp + 1)
            return await ask(talk, limit, reader)

        self.session.stream.ask = moving
        self.event("input.text.append", event_id="e", text="Pause the video")
        await until(lambda: self.asked and not self.session.busy())
        self.assertFalse([event for event in self.sent if event["type"] == "error"])
        self.assertEqual(self.commands().count("computer.click"), 11)
        self.assertIn("the screen changed first", self.asked[1])

    async def test_one_sudden_change_still_holds_the_reply(self):
        self.replies = ["move5,6\nclick", "move7,8\nclick", "stop task1"]
        ask = self.ask

        async def once(talk, limit, reader):
            if not self.asked:
                self.session.latest = screen("white", self.session.latest.stamp + 1)
            return await ask(talk, limit, reader)

        self.session.stream.ask = once
        self.event("input.text.append", event_id="e", text="Click it")
        await until(lambda: self.asked and not self.session.busy())
        self.assertEqual(self.commands().count("computer.click"), 1)


    async def test_a_settled_screen_is_protected_again_even_after_empty_replies(self):
        self.replies = ["move5,6\nclick", "", "move7,8\nclick", "stop task1"]
        self.session.quiet_wake_s = 0.02
        ask = self.ask

        async def jumps(talk, limit, reader):
            turn = len(self.asked)
            if turn in (0, 2):
                self.session.latest = screen(("white", "blue")[turn // 2], self.session.latest.stamp + 1)
            result = await ask(talk, limit, reader)
            if turn == 1:
                asyncio.get_running_loop().call_later(0.03, setattr, self.session, "latest", screen("white", 50))
            return result

        self.session.stream.ask = jumps
        self.event("input.text.append", event_id="e", text="Click it")
        await until(lambda: len(self.asked) >= 4 and not self.session.busy())
        self.assertEqual(self.commands().count("computer.click"), 0)


class DrawingTests(MagpieSessionCase):
    async def test_a_drawing_tool_the_user_turned_off_never_disconnects(self):
        self.replies = ["text1 64,48:Hi"] * 20

        def refuse(ready):
            self.event("computer.command.results", results=[
                {"command_id": name, "status": "failed", "code": "execution_failed"} for name in ready])
            self.session.latest = screen("green", self.session.latest.stamp + 1)

        self.succeed = refuse
        self.event("input.text.append", event_id="e", text="Write hi")
        await until(lambda: self.asked and not self.session.busy())
        self.assertFalse(self.session.finished)
        self.assertEqual(len(self.asked), 5)
        self.assertIn("The client refused text1 (execution_failed). The user may have turned this drawing tool off.", self.asked[1])
        self.event("input.text.append", event_id="f", text="Again")
        await until(lambda: len(self.asked) > 5)

    async def test_refused_drawings_do_not_count_against_other_commands(self):
        self.session.stuck_limit = 3
        self.replies = ["text1 64,48:Hi", "text1 64,48:Hi", "scroll-10", "stop task1"]
        results = lambda ready, **outcome: self.event(
            "computer.command.results", results=[{"command_id": name, **outcome} for name in ready])

        def refuse(ready):
            results(ready, status="failed", code="execution_failed")
            self.session.latest = screen("green", self.session.latest.stamp + 1)

        self.succeed = refuse
        self.event("input.text.append", event_id="e", text="Write hi")
        await until(lambda: len(self.asked) == 4 or self.session.finished)
        self.assertFalse(self.session.finished)

    async def test_the_model_hears_which_waiting_task_was_dropped(self):
        for index in range(tasks.QUEUED_LIMIT + 2):
            self.session.book.submit(f"errand {index}")
        self.event("input.text.append", event_id="e", text="last")
        await until(lambda: self.asked)
        dropped = [task for task in self.session.book.tasks.values() if task.reason == "expired"]
        self.assertTrue(dropped)
        for task in dropped:
            self.assertEqual(task.state, "paused")
            self.assertIn(f"task{task.id} was set aside because more than 8 tasks were waiting: {task.request}", self.asked[0])


class LongTextTests(MagpieSessionCase):
    def write(self, *texts):
        texts = iter(texts)

        async def ask(talk, limit, reader):
            self.asked.append([part["text"] for part in talk[-1]["content"] if part["type"] == "text"][-1])
            await asyncio.sleep(0)
            text = next(texts, None)
            for end in range(4, len(text or "") + 4, 4):
                reader.feed(text[:end])
            return {"finish_reason": {"type": "length" if text else "stop"}}

        self.session.stream.ask = ask
        self.event("input.text.append", event_id="e", text="Write the letter")

    async def test_text_cut_at_the_limit_is_finished_and_the_model_goes_on_from_there(self):
        self.write("text Dear Mara, thank you for")
        await until(lambda: len(self.asked) == 2)
        updates = [update for event in self.sent for update in event.get("updates", ())]
        self.assertEqual((updates[0]["op"], updates[-1]["op"]), ("begin", "ready"))
        self.assertEqual(updates[-1]["command"], {"type": "computer.text", "text": "Dear Mara, thank you for"})
        self.assertIn('its last text line was cut after "Dear Mara, thank you for"', self.asked[1])
        self.assertIn("do not type it again", self.asked[1])
        self.assertNotIn("was not carried out", self.asked[1])

    async def test_a_long_letter_in_many_parts_never_counts_as_stuck(self):
        self.write(*(f"text part {index} of the letter" for index in range(12)))
        await until(lambda: len(self.asked) == 13)
        self.assertFalse(self.session.finished)

    async def test_the_same_cut_text_again_and_again_ends_the_session(self):
        self.write(*["text the same words"] * 40)
        await until(lambda: self.session.finished)
        self.assertEqual(len(self.asked), 6)
        self.assertIn("same text", [event for event in self.sent if event["type"] == "error"][0]["error"]["message"])

    async def test_a_cut_command_still_says_it_did_not_run(self):
        self.write("move100,20")
        await until(lambda: len(self.asked) == 2)
        self.assertIn("move100,20 was not carried out: the reply reached the length limit", self.asked[1])
        self.assertEqual(self.commands(), [])

    async def test_a_line_refused_after_part_was_shown_asks_for_a_look_at_a_new_picture(self):
        self.replies = ["text " + "a" * 5000]
        stamps = []
        step = self.session.stream.step

        async def watch(turn, reply):
            stamps.append(turn.capture_ntp_ms)
            return await step(turn, reply)

        self.session.stream.step = watch
        self.event("input.text.append", event_id="e", text="Write")
        await until(lambda: self.asked and self.session.state == ServerState.PERCEIVING)
        self.session.latest = screen("green", 2)
        await until(lambda: len(self.asked) == 2)
        self.assertIn("Part of it may already be typed. Check the picture", self.asked[1])
        self.assertEqual(stamps, [1, 2])


class CommandTests(unittest.TestCase):
    def test_spotlight_is_offered_as_the_official_server_does(self):
        self.assertEqual(REAL.symbolic_hotkeys(), ["space_left", "space_right", "spotlight"])
        command, = official_dsl.wire(official_dsl.parse("spotlight", REAL), (1000, 1000))
        self.assertEqual(command, {"type": "computer.hotkey", "name": "spotlight"})
        self.assertIsNone(REAL.refusal(official_dsl.parse("spotlight", REAL)))
        if CORE.exists():
            self.assertIn("ok", core_reply(command))
        self.assertEqual(Capabilities.parse({}, "macos").symbolic_hotkeys(), [])

    def test_fn_is_refused_by_name_where_the_client_cannot_press_it(self):
        for line in ("fn", "hold fn"):
            with self.subTest(line=line):
                reader = sglang_session.ReplyReader(abilities=REAL)
                reader.feed(line)
                reader.close()
                self.assertFalse(reader.misread)
                self.assertIn("key fn is not offered by this client", reader.refused[0])
        windows = Capabilities.parse({"keyboard": {"keys": []}}, "windows")
        self.assertIsNone(windows.refusal(official_dsl.parse("fn", windows)))

    def test_semantic_colors_become_colors_the_client_knows(self):
        for line, color in (("text1 accent 10,10:Hi", "blue"), ("text1 secondary 10,10:Hi", "gray"), ("text1 primary 10,10:Hi", None),
                            ("pen primary 4 10,10 20,20", "black"), ("pen accent 10,10 20,20", "blue"), ("bg on primary", None),
                            ("bg on secondary", "gray"), ("bg down primary 30", "black"), ("text1 red 10,10:Hi", "red")):
            with self.subTest(line=line):
                command, = official_dsl.wire(official_dsl.parse(line, REAL), (1000, 1000))
                self.assertEqual(command.get("color"), color)
                if CORE.exists() and command["tool"] in ("pen", "text1"):
                    core_ink(command)
        self.assertTrue({"accent", "primary", "secondary"} <= set(REAL.drawing_colors()))


class HarnessQueryTests(unittest.TestCase):
    def setUp(self):
        self.harness = harness.Harness()

    def test_lines_0_lists_only_the_metadata(self):
        self.harness.record("user", "text", "Open Notes\nplease")
        self.assertEqual(self.harness.execute("history items lines 0"), "session1/window0/item000001 user/text")

    def test_tasks_filter_by_date_or_number(self):
        for day in (26, 27, 28):
            self.harness.book.submit(f"day {day}").task.asked = datetime(2026, 12, day, 9, tzinfo=timezone.utc).timestamp()
        listed = lambda query: [line.split()[0] for line in self.harness.execute(query).split("\n")]
        self.assertEqual(listed("tasks after 2026-12-27"), ["task2", "task3"])
        self.assertEqual(listed("tasks before 2026-12-27"), ["task1"])
        self.assertEqual(listed("tasks after 2026-12-27T10:00:00Z"), ["task3"])
        self.assertEqual(listed("tasks after 2026-12-27 before 2026-12-28"), ["task2"])
        self.assertEqual(listed("tasks after 2026-12-26 before task3"), ["task1", "task2"])
        self.assertEqual(listed("tasks after 20261228"), ["task3"])
        self.assertEqual(listed("tasks after 2026-12-27 10:00 day"), ["task3"])
        self.assertIn("error:", self.harness.execute("tasks after yesterday"))


class RetryTests(unittest.IsolatedAsyncioTestCase):
    def stream(self, *failures, body="click"):
        self.sent = []
        failures = list(failures)

        class Broken(FakeResponse):
            async def __aenter__(self):
                raise self.payload

        def post(url, json=None, allow_redirects=False):
            if not url.endswith("/generate"):
                return FakeResponse({"session_id": json.get("session_id"), "success": True})
            self.sent.append(json)
            return Broken(failures.pop(0)) if failures else FakeResponse({"text": body, "meta_info": {"id": "r"}})

        stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        self.addAsyncCleanup(stream.close)
        return stream

    def turn(self):
        return sglang_session.TurnInput(1.0, 1.0, [], [], user_text="go")

    async def test_a_connection_lost_before_the_answer_is_tried_once_more_and_logged(self):
        for error in (ServerDisconnectedError(), ClientConnectionResetError("reset")):
            with self.subTest(error=error):
                stream = self.stream(error)
                with self.assertLogs(level="WARNING") as logs:
                    await stream.step(self.turn())
                self.assertEqual([action["type"] for action in stream.reader.actions], ["click"])
                self.assertEqual(self.sent[0], self.sent[1])
                warnings = [record.getMessage() for record in logs.records if record.name != "asyncio"]
                self.assertIn("trying once more", warnings[0])

    async def test_a_second_failure_ends_the_step(self):
        stream = self.stream(ServerDisconnectedError(), ServerDisconnectedError())
        with self.assertLogs(level="WARNING"), self.assertRaises(ServerDisconnectedError):
            await stream.step(self.turn())
        self.assertEqual(len(self.sent), 2)

    async def test_a_timeout_is_not_tried_again(self):
        stream = self.stream(TimeoutError())
        with self.assertRaises(TimeoutError):
            await stream.step(self.turn())
        self.assertEqual(len(self.sent), 1)

    async def test_an_answer_that_breaks_off_is_not_tried_again(self):
        stream = self.stream()
        with patch.object(stream, "read_reply", AsyncMock(side_effect=ServerDisconnectedError())), \
                self.assertRaises(ServerDisconnectedError):
            await stream.step(self.turn(), Mock())
        self.assertEqual(len(self.sent), 1)


class ContextTests(unittest.IsolatedAsyncioTestCase):
    CONTEXT = 'Screen 1024×664, inspect 1182×768.\nDefault text1 SIZE=13.5\nDefault save folder: "/tmp"\n\nUser\'s custom instructions:\nAnswer in Chinese.'

    async def offer(self, context):
        from aiortc import RTCConfiguration, RTCPeerConnection
        from memory import Memory
        from server import HTTP, MEMORY, PEERS, offer, rtc_addresses
        client = RTCPeerConnection(RTCConfiguration(iceServers=[]))
        self.addAsyncCleanup(client.close)
        client.createDataChannel("", negotiated=True, id=0)
        await client.setLocalDescription(await client.createOffer())
        body = {"session": {"type": "skydive", "computer": {"platform": "macos"}} | context,
                "transport": {"type": "webrtc", "dcid": 0, "sdp": client.localDescription.sdp}}
        peers = set()
        with patch("aioice.ice.get_host_addresses", rtc_addresses):
            await offer(Mock(headers={}, content_type="application/json", host="127.0.0.1:8790",
                             app={HTTP: None, PEERS: peers, MEMORY: Memory()}, json=AsyncMock(return_value=body)))
        session, = peers
        self.addAsyncCleanup(session.close)
        return session.stream.system_prompt()

    async def test_the_context_from_the_offer_ends_the_prompt_word_for_word(self):
        plain = await self.offer({})
        self.assertEqual(await self.offer({"context": self.CONTEXT}), f"{plain}\n\n{self.CONTEXT}")

    async def test_the_context_never_contradicts_the_thousand_scale(self):
        context = "Screen: 1024 x 768. Coordinates are pixels in the image.\nDefault text1 SIZE=20"
        self.assertIn(context, await self.offer({"context": context}))
        with patch.dict("os.environ", SD_COORDINATES="thousand"):
            self.assertTrue((await self.offer({"context": context})).endswith("\n\nScreen: 1024 x 768.\nDefault text1 SIZE=20"))

    async def test_a_context_that_breaks_the_protocol_is_refused(self):
        from aiohttp import web
        for context in (5, ["a"]):
            with self.subTest(kind=type(context)), self.assertRaises(web.HTTPBadRequest):
                await self.offer({"context": context})


del MagpieSessionCase


if __name__ == "__main__":
    unittest.main()
