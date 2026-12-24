import asyncio
import json
import unittest
from unittest.mock import Mock, patch

import boundary
import sglang_session
from server import Reply, Session
from test_gateway import FakeResponse, screen


def act(kind, **fields):
    return {"type": kind, **fields}


CLICK = act("click", x=1, y=1, button="left")
TEXT = act("text", text="hello")
ENTER = act("press", key="ENTER")
SHIFT_ENTER = act("press", key="SHIFT+ENTER")
TAB = act("press", key="TAB")
SLEEP = act("sleep", ms=100)
MOVE = act("move", x=2, y=2)
LABEL = act("label", x=1, y=1, text="hi")


class BoundaryTests(unittest.TestCase):
    def test_text_after_a_click_waits(self):
        for click in (CLICK, act("dclick", x=1, y=1), act("click", x=1, y=1, button="right")):
            self.assertEqual(boundary.reobserve_reason([click], [TEXT]), "after_click")

    def test_sleeps_and_moves_do_not_hide_the_click(self):
        self.assertEqual(boundary.reobserve_reason([CLICK, SLEEP, MOVE, SLEEP], [TEXT]), "after_click")

    def test_other_commands_between_click_and_text_do_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([CLICK, TAB], [TEXT]))
        self.assertIsNone(boundary.reobserve_reason([CLICK, act("scroll", x=1, y=1, dy=3)], [TEXT]))

    def test_text_without_a_click_before_it_does_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([], [TEXT]))
        self.assertIsNone(boundary.reobserve_reason([TEXT, ENTER], [TEXT]))
        self.assertIsNone(boundary.reobserve_reason([act("press", key="CTRL+A")], [TEXT]))

    def test_a_click_after_text_does_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([TEXT], [CLICK]))

    def test_submit_after_text_waits(self):
        for key in ("ENTER", "enter", "Return", "CTRL+ENTER", "cmd+return", "ALT+Enter"):
            self.assertEqual(boundary.reobserve_reason([TEXT], [act("press", key=key)]), "before_submit", key)
        self.assertEqual(boundary.reobserve_reason([TEXT, SLEEP], [ENTER, ENTER]), "before_submit")
        self.assertEqual(boundary.reobserve_reason([TEXT], [ENTER, TAB]), "before_submit")
        self.assertEqual(boundary.reobserve_reason([TEXT], [ENTER, LABEL]), "before_submit")

    def test_enter_before_more_text_is_an_editor_newline(self):
        self.assertIsNone(boundary.reobserve_reason([TEXT], [ENTER, TEXT]))
        self.assertIsNone(boundary.reobserve_reason([TEXT], [ENTER, ENTER, SLEEP, ENTER, TEXT]))
        self.assertIsNone(boundary.reobserve_reason([TEXT], [ENTER, SHIFT_ENTER, TEXT]))

    def test_shift_enter_is_never_a_submit(self):
        self.assertIsNone(boundary.reobserve_reason([TEXT], [SHIFT_ENTER]))
        self.assertIsNone(boundary.reobserve_reason([TEXT], [act("press", key="ctrl+shift+return")]))

    def test_submit_after_shift_enter_still_follows_the_text(self):
        self.assertEqual(boundary.reobserve_reason([TEXT, SHIFT_ENTER], [ENTER]), "before_submit")

    def test_enter_that_does_not_follow_text_does_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([], [ENTER]))
        self.assertIsNone(boundary.reobserve_reason([CLICK], [ENTER]))
        self.assertIsNone(boundary.reobserve_reason([TEXT, TAB], [ENTER]))
        self.assertIsNone(boundary.reobserve_reason([TEXT, ENTER], [ENTER]))

    def test_other_keys_do_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([TEXT], [TAB]))
        self.assertIsNone(boundary.reobserve_reason([TEXT], [act("press", key="ESCAPE")]))


class ReobserveTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.latest = screen("green", 1)

    def events(self):
        return [json.loads(call.args[0]) for call in self.session.channel.send.call_args_list]

    def updates(self):
        return [update for event in self.events() if event["type"] == "computer.commands" for update in event["updates"]]

    def sent(self):
        return [update["command"] for update in self.updates() if update["op"] == "ready"]

    def converse(self, first, *later):
        gate = asyncio.Event()
        self.addCleanup(gate.set)
        replies = iter(later)
        requests = []

        async def lines(parts):
            text = ""
            for part in parts:
                if part is None:
                    await gate.wait()
                    continue
                text += part
                yield b"data: " + json.dumps({"text": text, "meta_info": {"id": "r"}}).encode() + b"\n"

        def post(url, json, allow_redirects):
            response = FakeResponse({"session_id": json.get("session_id")})
            if url.endswith("/generate"):
                requests.append(json["text"])
                response.content_type = "text/event-stream"
                response.content = lines(first if len(requests) == 1 else [next(replies, "wait")])
            return response

        with patch.dict("os.environ", SD_PROMPT_MODE="extended"):
            self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos", coord_mode="norm1000")
        self.session.submit("write")
        return requests, gate

    async def reply_of(self, *parts):
        requests, gate = self.converse(list(parts))
        await asyncio.sleep(0.2)
        return requests, gate

    def acknowledge(self):
        results = [{"command_id": update["command_id"], "status": "succeeded"}
                   for update in self.updates() if update["op"] == "ready"]
        self.session.receive(json.dumps({"type": "computer.command.results", "results": results}))
        self.session.latest = screen("green", self.session.latest.stamp + 1)

    def types(self):
        return [command["type"] for command in self.sent()]

    async def test_text_after_a_click_is_not_previewed_or_sent(self):
        requests, gate = await self.reply_of("click 500 500\ntext hel", None, "lo\nfinish")
        self.assertEqual([update["op"] for update in self.updates()], ["ready", "ready"])
        self.assertEqual(self.types(), ["computer.move", "computer.click"])
        gate.set()
        await asyncio.sleep(0.2)
        self.assertEqual(self.types(), ["computer.move", "computer.click"])
        self.assertNotIn("begin", [update["op"] for update in self.updates()])
        self.assertIsNone(self.session.draft)
        self.assertEqual(len(requests), 1)

    async def test_the_model_is_asked_again_after_the_receipt_and_a_new_picture(self):
        requests, gate = await self.reply_of("click 500 500\ntext hello\npress ENTER\nfinish")
        self.assertEqual(len(requests), 1)
        self.acknowledge()
        await asyncio.sleep(0.25)
        self.assertEqual(len(requests), 2)
        self.assertIn("[HELD]\nCommands sent: 1. Held until the next picture: text (after a click).", requests[1])
        self.assertIn(sglang_session.HELD_NOTICE, requests[1])
        self.assertEqual([item["type"] for item in self.session.history], ["click"])
        self.assertEqual(self.session.pending_hold, "")

    async def test_the_notice_is_given_once(self):
        requests, gate = await self.reply_of("click 500 500\ntext hello")
        self.acknowledge()
        await asyncio.sleep(0.25)
        self.assertIn("[HELD]", requests[1])
        self.assertEqual(self.session.pending_hold, "")
        self.assertEqual(self.session.draft, None)

    async def test_nothing_is_held_for_a_normal_reply(self):
        requests, gate = await self.reply_of("click 500 500\nfinish")
        self.assertEqual(self.session.pending_hold, "")
        self.acknowledge()
        await asyncio.sleep(0.25)
        self.assertNotIn("[HELD]", "".join(requests))

    async def test_sleep_between_the_click_and_the_text_still_waits(self):
        requests, gate = await self.reply_of("click 500 500\nsleep 200\ntext hello")
        self.assertEqual(self.types(), ["computer.move", "computer.click", "computer.sleep"])
        self.assertIsNone(self.session.draft)

    async def test_another_key_between_the_click_and_the_text_does_not_wait(self):
        requests, gate = await self.reply_of("click 500 500\npress TAB\ntext hello\nfinish")
        self.assertEqual(self.types(), ["computer.move", "computer.click", "computer.press", "computer.text", "computer.stop"])

    async def test_a_click_that_follows_text_does_not_wait(self):
        requests, gate = await self.reply_of("text hello\nclick 500 500\nfinish")
        self.assertEqual(self.types(), ["computer.text", "computer.move", "computer.click", "computer.stop"])

    async def test_the_submit_key_after_text_is_not_sent(self):
        requests, gate = await self.reply_of("text hello\npress ENTER")
        self.assertEqual(self.types(), ["computer.text"])
        self.assertEqual([update["op"] for update in self.updates()], ["begin", "delta", "ready"])
        self.assertIsNone(self.session.draft)
        self.acknowledge()
        await asyncio.sleep(0.25)
        self.assertIn("Commands sent: 1. Held until the next picture: press ENTER (to submit the text).", requests[1])

    async def test_a_trailing_run_of_enters_is_a_submit(self):
        requests, gate = await self.reply_of("text hello\npress ENTER\npress ENTER\nfinish")
        self.assertEqual(self.types(), ["computer.text"])

    async def test_only_the_last_enter_is_held_between_paragraphs(self):
        requests, gate = await self.reply_of("text one\npress ENTER\npress ENTER\ntext two\npress ENTER\n")
        self.assertEqual(self.types(), ["computer.text", "computer.press", "computer.press", "computer.text"])
        self.assertEqual([command["text"] for command in self.sent() if "text" in command], ["one", "two"])
        self.assertIsNone(self.session.draft)

    async def test_a_shift_enter_at_the_end_is_a_newline(self):
        requests, gate = await self.reply_of("text hello\npress SHIFT+ENTER\nfinish")
        self.assertEqual(self.types(), ["computer.text", "computer.press", "computer.stop"])

    async def test_a_submit_with_a_modifier_is_held(self):
        requests, gate = await self.reply_of("text hello\npress CTRL+ENTER\nfinish")
        self.assertEqual(self.types(), ["computer.text"])

    async def test_text_and_submit_after_a_click_hold_at_the_text(self):
        requests, gate = await self.reply_of("click 500 500\ntext hello\npress ENTER")
        self.assertEqual(self.types(), ["computer.move", "computer.click"])

    async def test_the_same_boundaries_apply_when_the_reply_is_flushed_at_the_end(self):
        frame = self.session.latest
        self.session.confirmed.set()
        for actions, expected in (
            ([CLICK, TEXT, ENTER], ["move", "click"]),
            ([TEXT, ENTER, ENTER], ["text"]),
            ([TEXT, ENTER, TEXT, ENTER], ["text", "press", "text"]),
            ([TEXT, SHIFT_ENTER], ["text", "press"]),
        ):
            with self.subTest(actions=actions):
                self.session.channel.send.reset_mock()
                reply = Reply(self.session, frame)
                for action in actions:
                    reply.add(action)
                reply.flush()
                self.assertEqual([command["type"].split(".")[1] for command in self.sent()], expected)
                self.assertIsNone(self.session.draft)
                self.session.pending.clear()

    async def test_the_held_summary_counts_only_what_was_sent(self):
        self.session.confirmed.set()
        reply = Reply(self.session, self.session.latest)
        for action in (CLICK, SLEEP, TEXT, ENTER):
            reply.add(action)
        reply.flush()
        self.assertEqual(reply.sent, 2)
        self.assertEqual(reply.held_summary(),
                         "Commands sent: 2. Held until the next picture: text (after a click).")
        self.assertEqual(reply.verdict, "held")

    async def test_a_takeover_after_the_boundary_is_still_reported(self):
        requests, gate = await self.reply_of("click 500 500\ntext hello")
        self.assertIsNone(self.session.draft)
        self.session.receive(json.dumps({"type": "input.text.append", "event_id": "e", "text": "stop"}))
        await asyncio.sleep(0.25)
        self.assertIsNone(self.session.draft)
        self.assertNotIn("cancelled", [update["op"] for update in self.updates()])

    async def test_a_nack_after_the_boundary_stops_waiting_for_the_held_commands(self):
        requests, gate = await self.reply_of("click 500 500\ntext hello")
        results = [{"command_id": update["command_id"], "status": "skipped", "code": "stale_context"}
                   for update in self.updates() if update["op"] == "ready"]
        self.session.receive(json.dumps({"type": "computer.command.results", "results": results}))
        self.session.latest = screen("green", self.session.latest.stamp + 1)
        await asyncio.sleep(0.25)
        self.assertEqual(len(requests), 2)
        self.assertIsNone(self.session.draft)
        self.assertEqual([update["op"] for update in self.updates()], ["ready", "ready"])
