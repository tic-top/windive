import asyncio
import json
import time
import unittest
from unittest.mock import Mock

import boundary
import official_dsl
import sglang_session
from server import Reply, Session
from test_gateway import FakeResponse, acts, screen


CLICK, TEXT, ENTER, TAB, SLEEP, MOVE, INK = acts("click\ntext hello\nenter\ntab\nsleep100\nmove2,2\npen 1,1 2,2")
SHIFT_ENTER = acts("hold shift\nenter\nrelease")


class BoundaryTests(unittest.TestCase):
    def test_text_after_a_click_waits(self):
        for click in (CLICK, *acts("click right")):
            self.assertEqual(boundary.reobserve_reason([click], [TEXT]), "after_click")

    def test_sleeps_and_moves_do_not_hide_the_click(self):
        self.assertEqual(boundary.reobserve_reason([CLICK, SLEEP, MOVE, SLEEP], [TEXT]), "after_click")

    def test_other_commands_between_click_and_text_do_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([CLICK, TAB], [TEXT]))
        self.assertIsNone(boundary.reobserve_reason([CLICK, *acts("scroll3")], [TEXT]))

    def test_text_without_a_click_before_it_does_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([], [TEXT]))
        self.assertIsNone(boundary.reobserve_reason([TEXT, ENTER], [TEXT]))
        self.assertIsNone(boundary.reobserve_reason([*acts("hold ctrl\npress a\nrelease")], [TEXT]))

    def test_a_click_after_text_does_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([TEXT], [CLICK]))

    def test_submit_after_text_waits(self):
        self.assertEqual(boundary.reobserve_reason([TEXT], [ENTER]), "before_submit")
        self.assertEqual(boundary.reobserve_reason([TEXT, SLEEP], [ENTER, ENTER]), "before_submit")
        self.assertEqual(boundary.reobserve_reason([TEXT], [ENTER, TAB]), "before_submit")
        self.assertEqual(boundary.reobserve_reason([TEXT], [ENTER, INK]), "before_submit")

    def test_enter_before_more_text_is_an_editor_newline(self):
        self.assertIsNone(boundary.reobserve_reason([TEXT], [ENTER, TEXT]))
        self.assertIsNone(boundary.reobserve_reason([TEXT], [ENTER, ENTER, SLEEP, ENTER, TEXT]))

    def test_shift_enter_is_never_a_submit(self):
        for place in range(3):
            self.assertIsNone(boundary.reobserve_reason([TEXT, *SHIFT_ENTER[:place]], SHIFT_ENTER[place:]))

    def test_enter_that_does_not_follow_text_does_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([], [ENTER]))
        self.assertIsNone(boundary.reobserve_reason([CLICK], [ENTER]))
        self.assertIsNone(boundary.reobserve_reason([TEXT, TAB], [ENTER]))
        self.assertIsNone(boundary.reobserve_reason([TEXT, ENTER], [ENTER]))

    def test_other_keys_do_not_wait(self):
        self.assertIsNone(boundary.reobserve_reason([TEXT], [TAB]))
        self.assertIsNone(boundary.reobserve_reason([TEXT], acts("escape")))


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
        self.gate = gate
        self.addCleanup(gate.set)
        replies = iter(later)
        requests = []
        self.requests, self.paused, self.ended = requests, False, 0

        async def lines(parts):
            text = ""
            for part in parts:
                if part is None:
                    self.paused = True
                    await gate.wait()
                    self.paused = False
                    continue
                text += part
                yield b"data: " + json.dumps({"text": text, "meta_info": {"id": "r"}}).encode() + b"\n"
            self.ended += 1

        def post(url, json, allow_redirects):
            response = FakeResponse({"session_id": json.get("session_id")})
            if url.endswith("/generate"):
                requests.append(json["text"])
                response.content_type = "text/event-stream"
                response.content = lines(first if len(requests) == 1 else [next(replies, "")])
            return response

        self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos")
        self.session.submit("write")
        return requests, gate

    async def until(self, condition, seconds=5):
        end = time.monotonic() + seconds
        while not condition():
            self.assertLess(time.monotonic(), end)
            await asyncio.sleep(0.005)

    async def settle(self, requests=1):
        def settled():
            if len(self.requests) < requests:
                return False
            return (self.paused and not self.gate.is_set()) or (self.ended == len(self.requests) and self.session.reply is None)
        await self.until(settled)

    async def reply_of(self, *parts):
        requests, gate = self.converse(list(parts))
        await self.settle()
        return requests, gate

    def acknowledge(self):
        results = [{"command_id": update["command_id"], "status": "succeeded"}
                   for update in self.updates() if update["op"] == "ready"]
        self.session.receive(json.dumps({"type": "computer.command.results", "results": results}))
        self.session.latest = screen("green", self.session.latest.stamp + 1)

    def types(self):
        return [command["type"] for command in self.sent()]

    async def test_text_after_a_click_is_not_previewed_or_sent(self):
        requests, gate = await self.reply_of("move320,240\nclick\ntext hel", None, "lo\nhangup")
        self.assertEqual([update["op"] for update in self.updates()], ["ready", "ready"])
        self.assertEqual(self.types(), ["computer.move", "computer.click"])
        gate.set()
        await self.settle()
        self.assertEqual(self.types(), ["computer.move", "computer.click"])
        self.assertNotIn("begin", [update["op"] for update in self.updates()])
        self.assertIsNone(self.session.draft)
        self.assertEqual(len(requests), 1)

    async def test_the_model_is_asked_again_after_the_receipt_and_a_new_picture(self):
        requests, gate = await self.reply_of("move320,240\nclick\ntext hello\nenter\nhangup")
        self.assertEqual(len(requests), 1)
        self.acknowledge()
        await self.settle(2)
        self.assertEqual(len(requests), 2)
        self.assertIn("Commands sent: 2. Held until the next picture: text (after a click).", requests[1])
        self.assertIn(sglang_session.HELD_NOTICE, requests[1])
        self.assertEqual(self.session.pending_hold, "")

    async def test_the_notice_is_given_once(self):
        requests, gate = await self.reply_of("move320,240\nclick\ntext hello")
        self.acknowledge()
        await self.settle(2)
        self.assertIn(sglang_session.HELD_NOTICE, requests[1])
        self.assertEqual(self.session.pending_hold, "")
        self.assertEqual(self.session.draft, None)

    async def test_nothing_is_held_for_a_normal_reply(self):
        requests, gate = await self.reply_of("move320,240\nclick\nhangup")
        self.assertEqual(self.session.pending_hold, "")
        self.acknowledge()
        await self.until(self.session.worker.done)
        self.assertNotIn(sglang_session.HELD_NOTICE, "".join(requests))

    async def test_sleep_between_the_click_and_the_text_still_waits(self):
        requests, gate = await self.reply_of("move320,240\nclick\nsleep200\ntext hello")
        self.assertEqual(self.types(), ["computer.move", "computer.click", "computer.sleep"])
        self.assertIsNone(self.session.draft)

    async def test_another_key_between_the_click_and_the_text_does_not_wait(self):
        requests, gate = await self.reply_of("move320,240\nclick\ntab\ntext hello\nhangup")
        self.assertEqual(self.types(), ["computer.move", "computer.click", "computer.press", "computer.text", "computer.hangup"])

    async def test_a_click_that_follows_text_does_not_wait(self):
        requests, gate = await self.reply_of("text hello\nmove320,240\nclick\nhangup")
        self.assertEqual(self.types(), ["computer.text", "computer.move", "computer.click", "computer.hangup"])

    async def test_the_submit_key_after_text_is_not_sent(self):
        requests, gate = await self.reply_of("text hello\nenter")
        self.assertEqual(self.types(), ["computer.text"])
        self.assertEqual([update["op"] for update in self.updates()], ["begin", "delta", "ready"])
        self.assertIsNone(self.session.draft)
        self.acknowledge()
        await self.settle(2)
        self.assertIn("Commands sent: 1. Held until the next picture: press enter (to submit the text).", requests[1])

    async def test_a_trailing_run_of_enters_is_a_submit(self):
        requests, gate = await self.reply_of("text hello\nenter\nenter\nhangup")
        self.assertEqual(self.types(), ["computer.text"])

    async def test_only_the_last_enter_is_held_between_paragraphs(self):
        requests, gate = await self.reply_of("text one\nenter\nenter\ntext two\nenter\n")
        self.assertEqual(self.types(), ["computer.text", "computer.press", "computer.press", "computer.text"])
        self.assertEqual([command["text"] for command in self.sent() if "text" in command], ["one", "two"])
        self.assertIsNone(self.session.draft)

    async def test_a_shift_enter_at_the_end_is_a_newline(self):
        requests, gate = await self.reply_of("text hello\nhold shift\nenter\nrelease\nhangup")
        self.assertEqual(self.types(), ["computer.text", "computer.hold", "computer.press", "computer.release", "computer.hangup"])

    async def test_text_and_submit_after_a_click_hold_at_the_text(self):
        requests, gate = await self.reply_of("move320,240\nclick\ntext hello\nenter")
        self.assertEqual(self.types(), ["computer.move", "computer.click"])

    async def test_the_same_boundaries_apply_when_the_reply_is_flushed_at_the_end(self):
        frame = self.session.latest
        self.session.confirmed.set()
        for actions, expected in (
            ([CLICK, TEXT, ENTER], ["click"]),
            ([TEXT, ENTER, ENTER], ["text"]),
            ([TEXT, ENTER, TEXT, ENTER], ["text", "press", "text"]),
            ([TEXT, *SHIFT_ENTER], ["text", "hold", "press", "release"]),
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
        for action in (CLICK, official_dsl.parse("sleep100", self.session.capabilities), TEXT, ENTER):
            reply.add(action)
        reply.flush()
        self.assertEqual(reply.sent, 2)
        self.assertEqual(reply.held_summary(),
                         "Commands sent: 2. Held until the next picture: text (after a click).")
        self.assertEqual(reply.verdict, "held")

    async def test_task_changes_are_not_counted_as_sent_commands(self):
        requests, gate = await self.reply_of("title task1 Note\nmove320,240\nclick\ntext hello")
        self.acknowledge()
        await asyncio.sleep(0.25)
        self.assertIn("Commands sent: 2. Held until the next picture: text (after a click).", requests[1])

    async def test_a_takeover_after_the_boundary_is_still_reported(self):
        requests, gate = await self.reply_of("move320,240\nclick\ntext hello")
        self.assertIsNone(self.session.draft)
        self.session.receive(json.dumps({"type": "input.text.append", "event_id": "e", "text": "stop"}))
        self.assertIsNone(self.session.draft)
        self.acknowledge()
        await self.settle(2)
        self.assertIsNone(self.session.draft)
        self.assertNotIn("cancelled", [update["op"] for update in self.updates()])

    async def test_a_nack_after_the_boundary_stops_waiting_for_the_held_commands(self):
        requests, gate = await self.reply_of("move320,240\nclick\ntext hello")
        results = [{"command_id": update["command_id"], "status": "skipped", "code": "stale_context"}
                   for update in self.updates() if update["op"] == "ready"]
        self.session.receive(json.dumps({"type": "computer.command.results", "results": results}))
        self.session.latest = screen("green", self.session.latest.stamp + 1)
        await self.settle(2)
        self.assertEqual(len(requests), 2)
        self.assertIsNone(self.session.draft)
        self.assertEqual([update["op"] for update in self.updates()], ["ready", "ready"])
