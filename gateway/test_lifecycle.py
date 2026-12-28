import asyncio
import json
import unittest
from unittest.mock import Mock

import sglang_session
from memory import Memory
from server import ServerState, Session
from test_core_client import CLICK, FOCUS, CoreClient
from test_gateway import CORE, FakeResponse, screen


@unittest.skipUnless(CORE.exists(), "core library not built")
class LifecycleTests(unittest.IsolatedAsyncioTestCase):
    def connect(self, voice=False, memory=None, blocked=()):
        self.session = session = Session(None, "macos", memory=memory, voice=voice)
        self.addAsyncCleanup(session.close)
        session.watch_heartbeat_s = 10
        session.channel = Mock(readyState="open")
        session.latest = screen("green", 1)
        self.replies, self.asked, self.sent = [], [], []
        session.stream.ask = self.ask
        self.client = client = CoreClient(CORE, session, voice, blocked)
        self.addCleanup(client.close)

        def receive(data):
            event = json.loads(data)
            self.sent.append(event)
            asyncio.get_running_loop().call_soon(self.deliver, client, event)

        session.channel.send.side_effect = receive
        return client

    def deliver(self, client, event):
        client.receive(event)
        client.pump()
        self.session.latest = screen("green", self.session.latest.stamp + 1)

    async def ask(self, talk, limit, reader):
        self.asked.append([part["text"] for part in talk[-1]["content"] if part["type"] == "text"][-1])
        reply = self.replies.pop(0) if self.replies else ""
        await asyncio.sleep(0.005)
        reader.feed(reply)
        return {}

    async def until(self, ready):
        async with asyncio.timeout(5):
            while not ready():
                await asyncio.sleep(0.001)

    async def quiet(self):
        for _ in range(60):
            await asyncio.sleep(0.001)

    async def test_a_typed_task_shows_working_and_ends_with_the_connection(self):
        client = self.connect()
        self.replies = ["move5,6\nclick", "stop task1 success"]
        client.submit("Open Notes")
        self.assertTrue(client.working())
        await self.until(lambda: "click" in client.ran)
        self.assertTrue(client.working())
        await self.until(lambda: client.disconnected)
        self.assertEqual(client.ran, ["move", "click", "stop"])
        self.assertFalse(client.working())

    async def test_a_bare_stop_ends_too_and_asks_nothing_more(self):
        client = self.connect()
        self.replies = ["stop task1"]
        client.submit("Hello")
        await self.until(lambda: client.disconnected)
        await self.quiet()
        self.assertEqual((len(self.asked), self.session.busy()), (1, False))

    async def test_an_answer_and_a_stop_in_one_reply_ask_nothing_more(self):
        client = self.connect()
        self.replies = ["text1 100,100:It is Monday\nstop task1", "click"]
        client.submit("What day is it?")
        await self.until(lambda: client.disconnected)
        await self.quiet()
        self.assertEqual((len(self.asked), self.session.busy()), (1, False))
        self.assertEqual(client.draw(op="counts")["desktop"], 1)

    async def test_only_the_last_of_several_tasks_ends_the_session(self):
        client = self.connect()
        self.replies = ["move5,6\nclick", ""]
        client.submit("one")
        await self.until(lambda: len(self.asked) == 2)
        await self.quiet()
        self.replies = ["stop task2"]
        client.submit("two")
        await self.until(lambda: not self.session.book.tasks[2].open)
        await self.quiet()
        self.assertFalse(client.disconnected)
        self.assertTrue(client.working())
        self.replies = ["stop task3\nstop task1"]
        client.submit("three")
        await self.until(lambda: client.disconnected)
        self.assertEqual(client.ran.count("stop"), 1)
        self.assertEqual(self.session.book.open_tasks(), [])

    async def test_two_tasks_typed_before_the_first_turn_both_have_to_end(self):
        client = self.connect()
        self.replies = ["stop task2", "stop task1"]
        client.submit("one")
        client.submit("two")
        await self.until(lambda: not self.session.book.tasks[2].open)
        self.assertFalse(client.disconnected)
        await self.until(lambda: client.disconnected)
        self.assertEqual(client.ran.count("stop"), 1)
        self.assertEqual(self.session.book.open_tasks(), [])

    async def test_a_voice_session_goes_on_after_the_task(self):
        client = self.connect(voice=True)
        self.replies = ["request v1 Open Notes\nmove5,6\nclick", "stop v1"]
        self.session.transcript("Open Notes", True)
        await self.until(lambda: "stop" in client.ran)
        await self.quiet()
        self.assertFalse(client.disconnected)
        self.assertFalse(client.working())
        self.replies = ["request v2 Open Mail\nclick", "stop v2"]
        self.session.transcript("Open Mail", True)
        await self.until(lambda: client.ran.count("stop") == 2)
        self.assertFalse(client.disconnected)

    async def test_waiting_for_an_answer_keeps_the_session(self):
        client = self.connect()
        self.replies = ["text1 100,100:Which file?", ""]
        client.submit("Delete the file")
        await self.until(lambda: len(self.asked) == 2)
        await self.quiet()
        self.assertFalse(client.disconnected)
        self.assertTrue(client.working())

    async def test_a_takeover_does_not_end_the_session_and_the_task_still_can(self):
        client = self.connect()
        self.replies = ["move5,6\nclick", ""]
        client.submit("Open Notes")
        await self.until(lambda: len(self.asked) == 2)
        client.control(CLICK)
        self.session.receive(json.dumps({"type": "computer.input.nack", "nack": "NACK user-input scope=all since=1.0 latest=1.0"}))
        self.session.latest = screen("white", self.session.latest.stamp + 1)
        await self.quiet()
        self.assertFalse(client.disconnected)
        self.replies = ["stop task1"]
        self.session.latest = screen("blue", self.session.latest.stamp + 1)
        await self.until(lambda: client.disconnected)

    async def test_hangup_ends_even_a_voice_session(self):
        client = self.connect(voice=True)
        self.replies = ["hangup"]
        self.session.transcript("Goodbye", True)
        await self.until(lambda: client.disconnected)

    async def test_the_end_is_taken_even_while_the_user_is_typing(self):
        client = self.connect()
        self.replies = ["move5,6\nclick", ""]
        client.submit("Open Notes")
        await self.until(lambda: len(self.asked) == 2)
        client.control(FOCUS)
        self.replies = ["stop task1"]
        self.session.latest = screen("white", self.session.latest.stamp + 1)
        await self.until(lambda: client.disconnected)
        self.assertEqual((client.skipped, self.session.state), ([], ServerState.IDLE))

    async def test_the_end_looks_like_the_official_one(self):
        client = self.connect()
        self.replies = ["title task1 Notes\nmove5,6\nclick\nstop task1 success"]
        client.submit("Open Notes")
        await self.until(lambda: client.disconnected)
        update, = self.sent[-1]["updates"]
        self.assertEqual(update, {"op": "ready", "command_id": update["command_id"], "command": {"type": "computer.stop"}})
        kinds = {event["type"] for event in self.sent} | {update["command"]["type"] for event in self.sent for update in event.get("updates", ())}
        self.assertEqual(kinds, {"input.accepted", "computer.commands", "computer.move", "computer.click", "computer.stop"})

    async def test_an_action_that_fails_before_the_stop_keeps_the_task(self):
        for how, kind in (("failing", "computer.click"), ("grabbed", "computer.move")):
            with self.subTest(how=how):
                client = self.connect()
                getattr(client, how).add(kind)
                self.replies = ["move5,6\nclick\nstop task1 success"] * 2
                client.submit("Close it")
                states = set()
                await self.until(lambda: states.add(self.session.book.tasks[1].state) or len(self.asked) == 2 or client.disconnected)
                self.assertFalse(client.disconnected)
                self.assertIn("> stop task1 success\nerror: task1 is not done: not everything before stop was carried out", self.asked[1])
                self.assertNotIn("task1 done", self.asked[1])
                self.assertEqual(states, {"active"})
                await self.until(lambda: client.disconnected)
                self.assertEqual(client.ran[-3:], ["move", "click", "stop"])

    async def test_an_answer_the_client_skipped_is_written_again(self):
        client = self.connect(blocked=["computer.ink"])
        self.replies = ["text1 100,100:It is Monday\nstop task1"] * 2
        client.submit("What day is it?")
        await self.until(lambda: client.disconnected)
        self.assertEqual((len(self.asked), client.draw(op="counts")["desktop"]), (2, 1))

    async def test_a_late_receipt_holds_the_end_back(self):
        for voice in (False, True):
            with self.subTest(voice=voice):
                client = self.connect(voice=voice)
                self.replies = ["request v1 Click it\nmove5,6\nclick\nstop v1"] if voice else ["move5,6\nclick\nstop task1"]
                pump, client.pump = client.pump, lambda: None
                self.session.transcript("Click it", True) if voice else client.submit("Click it")
                await self.until(lambda: self.session.pending)
                await self.quiet()
                self.assertEqual((self.session.book.tasks[1].state, "stop" in client.ran), ("active", False))
                client.pump = pump
                client.pump()
                await self.until(lambda: "stop" in client.ran)
                self.assertEqual((self.session.book.tasks[1].state, client.disconnected), ("done", not voice))

    async def test_words_spoken_while_the_end_waits_do_not_lose_it(self):
        client = self.connect(voice=True)
        self.replies = ["request v1 Click it\nmove5,6\nclick\nstop v1 success"]
        pump, client.pump = client.pump, lambda: None
        self.session.transcript("Click it", True)
        await self.until(lambda: self.session.pending)
        await self.quiet()
        self.session.transcript("Thanks", True)
        await self.quiet()
        client.pump = pump
        client.pump()
        await self.until(lambda: "stop" in client.ran)
        await self.quiet()
        self.assertEqual((self.session.book.tasks[1].state, client.working()), ("done", False))

    async def test_a_goodbye_after_the_stop_still_finishes_the_task(self):
        for work in ("move5,6\nclick\n", ""):
            with self.subTest(work=work):
                client = self.connect(voice=True)
                self.replies = [f"request v1 Click it\n{work}stop v1 success\nhangup"]
                self.session.transcript("Click it, then goodbye", True)
                await self.until(lambda: client.disconnected)
                self.assertEqual((self.session.book.tasks[1].state, self.session.book.tasks[1].success), ("done", True))
                self.assertEqual((client.ran[-1], client.skipped), ("hangup", []))

    async def test_a_failure_after_new_text_leaves_both_tasks_open(self):
        client = self.connect()
        self.replies = ["move5,6\nclick\nstop task1"]
        pump, client.pump = client.pump, lambda: None
        client.submit("one")
        await self.until(lambda: self.session.pending)
        await self.quiet()
        client.submit("two")
        client.failing.add("computer.click")
        client.pump = pump
        client.pump()
        await self.until(lambda: len(self.asked) == 2)
        self.assertIn("error: task1 is not done", self.asked[1])
        self.assertEqual({task.id: task.state for task in self.session.book.tasks.values()}, {1: "queued", 2: "active"})

    async def test_a_cancelled_review_does_not_keep_the_task_open(self):
        for cancelled in ("succeeded", "skipped"):
            with self.subTest(cancelled=cancelled):
                self.connect(voice=True)
                self.session.channel.send.side_effect = lambda data: self.sent.append(json.loads(data))
                self.replies = ["request v1 Send it\nconfirm 5000 5,6 : send mail", "confirm cancel\nstop v1"]
                self.session.transcript("Send it", True)
                await self.until(lambda: self.session.waiting_for() == {"computer.confirm"})
                self.session.transcript("No, stop", True)
                await self.until(lambda: self.session.ending)
                review, cancel = sorted(self.session.pending, key=lambda name: self.session.issued[name]["type"])
                for name, status in ((review, "interrupted"), (cancel, cancelled)):
                    self.session.receive(json.dumps({"type": "computer.command.results", "results": [{"command_id": name, "status": status}]}))
                self.assertEqual(self.session.book.tasks[1].state, "done")
                self.assertEqual(self.sent[-1]["updates"][0]["command"], {"type": "computer.stop"})

    async def test_what_is_still_held_is_released_before_the_end(self):
        for held, let_go in (("hold shift", ["release"]), ("drag", ["release"]), ("hold shift\nrelease", [])):
            with self.subTest(held=held):
                client = self.connect(voice=True)
                self.replies = [f"request v1 Hold it\nmove5,6\n{held}\nstop v1"]
                self.session.transcript("Hold it", True)
                await self.until(lambda: "stop" in client.ran)
                self.assertEqual(client.ran[1 + len(held.split("\n")):], [*let_go, "stop"])
                await self.until(lambda: not self.session.busy())

    async def test_new_text_without_interrupting_waits_for_the_end_and_is_answered(self):
        client = self.connect()
        self.session.interruptible = False
        self.replies = ["move5,6\nclick\nstop task1", "stop task2"]
        pump, client.pump = client.pump, lambda: None
        client.submit("one")
        await self.until(lambda: self.session.ending)
        client.submit("two")
        client.pump = pump
        client.pump()
        await self.until(lambda: client.disconnected)
        self.assertEqual(len(self.asked), 2)
        self.assertEqual({task.state for task in self.session.book.tasks.values()}, {"done"})

    async def test_withdrawn_commands_keep_the_task(self):
        client = self.connect()
        self.replies = ["click\nsleep3000\nmove9,9\nclick\nstop task1"]
        client.pump = lambda: None
        client.submit("one")
        await self.until(lambda: self.session.ending)
        client.submit("two")
        self.assertEqual(self.session.book.tasks[1].state, "queued")
        self.assertIsNone(self.session.ending)

    async def test_a_failure_before_stop_and_hangup_keeps_the_task_and_the_session(self):
        for interruptible in (True, False):
            with self.subTest(interruptible=interruptible):
                client = self.connect(voice=True)
                self.session.interruptible = interruptible
                client.failing.add("computer.click")
                self.replies = ["request v1 Click it\nmove5,6\nclick\nstop v1 success\nhangup", "move5,6\nclick\nstop task1 success\nhangup"]
                self.session.transcript("Click it, then goodbye", True)
                await self.until(lambda: len(self.asked) == 2 or client.disconnected)
                self.assertFalse(client.disconnected)
                self.assertIn("error: task1 is not done", self.asked[1])
                self.assertIn("hangup was not run", self.asked[1])
                await self.until(lambda: client.disconnected)
                self.assertEqual((client.ran[-2:], self.session.book.tasks[1].state), (["click", "hangup"], "done"))

    async def review(self, *replies):
        self.connect(voice=True)
        self.session.channel.send.side_effect = lambda data: self.sent.append(json.loads(data))
        self.replies = ["request v1 Send it\nconfirm 5000 5,6 : send mail", *replies]
        self.session.transcript("Send it", True)
        await self.until(lambda: self.session.waiting_for() == {"computer.confirm"})

    def kinds(self):
        return [update["command"]["type"] for event in self.sent for update in event.get("updates", ()) if update["op"] == "ready"]

    async def test_a_stop_during_a_review_dismisses_it(self):
        await self.review("stop v1")
        self.session.transcript("Never mind", True)
        await self.until(lambda: self.session.ending)
        self.assertEqual(self.kinds(), ["computer.confirm", "computer.confirm.cancel"])

    async def test_an_end_that_waits_does_not_cut_the_next_reply(self):
        await self.review("stop v1", "request v2 Open Mail\ntitle v2 Mail")
        self.session.transcript("Never mind", True)
        await self.until(lambda: self.session.ending and not self.session.reply)
        cancel = next(name for name in self.session.pending if self.session.issued[name]["type"] == "computer.confirm.cancel")
        self.session.receive(json.dumps({"type": "computer.command.results", "results": [{"command_id": cancel, "status": "succeeded"}]}))
        self.session.transcript("Open mail instead", True)
        await self.until(lambda: len(self.session.book.tasks) == 2 and self.session.book.tasks[2].label == "Mail")
        self.assertFalse(any("what followed was not run" in asked for asked in self.asked))

    async def test_text_typed_while_the_end_waits_goes_on(self):
        client = self.connect()
        self.replies = ["move5,6\nclick\nstop task1"]
        pump, client.pump = client.pump, lambda: None
        client.submit("one")
        await self.until(lambda: self.session.pending)
        await self.quiet()
        self.assertEqual(self.session.book.tasks[1].state, "active")
        self.assertFalse([event for event in self.sent for update in event.get("updates", ())
                          if update.get("command", {}).get("type") == "computer.stop"])
        client.submit("two")
        client.pump = pump
        client.pump()
        self.replies = ["stop task2"]
        await self.until(lambda: client.disconnected)
        self.assertEqual(client.ran, ["move", "click", "stop"])

    async def test_a_reopened_task_ends_the_session_again(self):
        client = self.connect(voice=True)
        self.replies = ["request v1 Open Notes\nclick", "stop v1"]
        self.session.transcript("Open Notes", True)
        await self.until(lambda: "stop" in client.ran and not self.session.busy())
        self.replies = ["activate task1\nclick", "stop task1"]
        self.session.transcript("Again", True)
        await self.until(lambda: client.ran.count("stop") == 2)
        await self.quiet()
        self.assertFalse(client.working())

    async def test_the_next_connection_remembers_and_numbers_go_on(self):
        memory = Memory()
        client = self.connect(memory=memory)
        self.replies = ["move5,6\nclick", "stop task1 success"]
        client.submit("Open Notes")
        await self.until(lambda: client.disconnected)
        client = self.connect(memory=memory)
        self.replies = ["stop task2"]
        client.submit("What did you just do?")
        await self.until(lambda: client.disconnected)
        self.assertIn("task1 done success: Open Notes", self.asked[0])
        self.assertIn("User (task2): What did you just do?", self.asked[0])
        self.assertEqual(client.ran, ["stop"])

    async def test_the_model_session_closes_with_the_connection(self):
        client = self.connect()
        opened, running = [], []

        def post(url, json=None, allow_redirects=False):
            if url.endswith("/open_session"):
                opened.append(json["session_id"])
                return FakeResponse({"session_id": json["session_id"], "success": True})
            if url.endswith("/close_session"):
                opened.remove(json["session_id"])
                return FakeResponse({})
            running.append(url)
            return FakeResponse({"text": "text1 100,100:Hi\nstop task1", "meta_info": {"id": "r"}})

        self.session.stream = sglang_session.SglangStreamSession(Mock(post=post), "macos", book=self.session.book)
        client.submit("Hello")
        await self.until(lambda: client.disconnected)
        self.assertEqual(len(opened), 1)
        await asyncio.wait_for(self.session.close(), 1)
        self.assertEqual((opened, len(running), self.session.stream.requests), ([], 1, {}))


if __name__ == "__main__":
    unittest.main()
