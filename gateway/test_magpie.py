import asyncio
import copy
import json
import tempfile
import time
import unittest
from unittest.mock import AsyncMock, Mock, patch

from PIL import Image

from magpie import MagpieSession
from server import ServerState, Session
from sglang_session import ReplyReader, TurnInput
from test_gateway import FakeResponse, first, screen
from waits import elapse, until


class MagpieTests(unittest.IsolatedAsyncioTestCase):
    def open(self, *replies, **options):
        self.requests, left = [], iter(replies)

        async def lines(parts):
            for part in parts:
                if isinstance(part, asyncio.Event):
                    await part.wait()
                    continue
                yield b"data: " + json.dumps({"choices": [{"delta": part if isinstance(part, dict) else {"content": part}}]}).encode() + b"\n"
            yield b'data: {"choices":[],"usage":{"prompt_tokens":900,"completion_tokens":5}}\n'
            yield b"data: [DONE]\n"

        def post(url, json, allow_redirects):
            self.requests.append((url, copy.deepcopy(json)))
            response = FakeResponse({})
            response.content = lines(next(left))
            return response

        stream = MagpieSession(Mock(post=post), "macos", **options)
        self.addAsyncCleanup(stream.close)
        return stream

    def turn(self, stamp, picture=True, **fields):
        image = Image.new("RGB", (640, 480), "green") if picture else None
        return TurnInput(monotonic_s=stamp, frame_time_s=stamp, held_modifiers=[], confirmed_commands=[], image=image,
                         image_size=(640, 480), capture_ntp_ms=stamp, **fields)

    async def test_it_speaks_the_official_language_with_its_own_memory(self):
        stream = self.open(["move40,", "30\nclick"], [{"role": "assistant"}, "stop task1"])
        await stream.step(self.turn(1, user_text="Open A", words=("User (task1): Open A",)))
        self.assertEqual([action["type"] for action in stream.reader.actions], ["move", "click"])
        await stream.step(self.turn(2, succeeded=(True, True)))
        url, request = self.requests[1]
        self.assertTrue(url.endswith("/v1/chat/completions"))
        self.assertEqual([message["role"] for message in request["messages"]], ["system", "user", "assistant", "user"])
        self.assertEqual(request["messages"][0]["content"], stream.system_prompt())
        self.assertEqual(request["messages"][2]["content"], "move40,30\nclick")
        words, picture = request["messages"][1]["content"]
        self.assertTrue(words["text"].startswith("Date: ") and words["text"].endswith("User (task1): Open A"))
        self.assertTrue(picture["image_url"]["url"].startswith("data:image/jpeg;base64,"))
        self.assertEqual(stream.estimated_tokens, max(905, stream.estimated_tokens))

    async def test_an_empty_reply_is_followed_by_the_next_observation(self):
        stream = self.open([], ["click"])
        await stream.step(self.turn(1, user_text="Wait"))
        self.assertIsNone(first(stream))
        await stream.step(self.turn(2))
        self.assertEqual([message["role"] for message in self.requests[1][1]["messages"]], ["system", "user"])
        self.assertEqual(len(self.requests[1][1]["messages"][1]["content"]), 4)

    async def test_an_interrupted_reply_stops_at_once_and_is_remembered(self):
        gate = asyncio.Event()
        stream = self.open(["text Every eve", gate, "ning"], ["stop task1"])
        running = asyncio.create_task(stream.step(self.turn(1, user_text="Write"), Mock()))
        while not stream.reader or not stream.reader.text:
            await asyncio.sleep(0)
        running.cancel()
        await asyncio.gather(running, return_exceptions=True)
        await stream.step(self.turn(2, user_text="Stop"))
        self.assertFalse(gate.is_set())
        self.assertEqual(self.requests[1][1]["messages"][2], {"role": "assistant", "content": "text Every eve"})

    async def test_a_full_context_continues_in_a_new_window(self):
        stream = self.open(["click"], ["click"], context_limit=1000)
        await stream.step(self.turn(1, user_text="Open A"))
        await stream.step(self.turn(2, succeeded=(True,)))
        messages = self.requests[1][1]["messages"]
        self.assertEqual([message["role"] for message in messages], ["system", "user"])
        self.assertIn("This is session1/window1.", messages[1]["content"][0]["text"])
        self.assertIn("Done: click", messages[1]["content"][0]["text"])
        self.assertEqual((stream.rollovers, len(stream.talks)), (1, 1))

    async def test_a_still_screen_costs_no_requests(self):
        session = Session(None, "macos")
        self.addAsyncCleanup(session.close)
        session.channel = Mock(readyState="open")
        session.latest = screen("green", 1)
        session.stream.ask = AsyncMock(return_value={})
        looked = []
        moved = session.moved
        session.moved = lambda before, after: looked.append(after) or moved(before, after)
        session.submit("Wait for the page")
        await until(lambda: session.state is ServerState.WATCHING)
        for stamp in range(2, 40):
            session.latest = frame = screen("green", stamp)
            await until(lambda: frame in looked)
        self.assertEqual(session.stream.ask.await_count, 1)
        session.latest = screen("blue", 50)
        await until(lambda: session.stream.ask.await_count >= 2)
        self.assertEqual(session.stream.ask.await_count, 2)

    async def test_an_upstream_error_fails_the_turn(self):
        stream = self.open([])

        async def broken():
            yield b'data: {"error":{"message":"no model"}}\n'

        response = FakeResponse({})
        response.content = broken()
        stream.http = Mock(post=Mock(return_value=response))
        with self.assertRaises(RuntimeError):
            await stream.step(self.turn(1, user_text="Open A"))
        self.assertIsNone(stream.session_id)

    async def test_a_reply_at_the_length_limit_never_runs_its_last_line(self):
        stream = self.open(["click\nmove100,20"], ["click"])
        original = stream.http.post

        def post(url, json, allow_redirects):
            response = original(url, json, allow_redirects)

            async def cut(lines):
                async for line in lines:
                    yield line
                yield b'data: {"choices":[{"delta":{},"finish_reason":"length"}]}\n'

            response.content = cut(response.content)
            return response

        stream.http = Mock(post=post)
        listener = Mock()
        await stream.step(self.turn(1, user_text="Open A"), listener)
        self.assertEqual([action["type"] for action in stream.reader.actions], ["click"])
        self.assertIn("move100,20 was not carried out: the reply reached the length limit", listener.refuse.call_args.args[0][0])


class MagpieSessionCase(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        settings = patch.dict("os.environ", SD_STUCK_DIR=folder.name)
        settings.start()
        self.addCleanup(settings.stop)
        self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.channel.send.side_effect = self.answer
        self.session.latest = screen("green", 1)
        self.replies, self.asked, self.sent = [], [], []
        self.session.stream.ask = self.ask

    async def ask(self, talk, limit, reader):
        self.asked.append([part["text"] for part in talk[-1]["content"] if part["type"] == "text"][-1])
        await elapse(0.01)
        reader.feed(self.replies.pop(0) if self.replies else "")
        return {}

    def answer(self, data):
        event = json.loads(data)
        self.sent.append(event)
        ready = [update["command_id"] for update in event.get("updates", ()) if update["op"] == "ready"]
        if ready:
            asyncio.get_running_loop().call_soon(self.succeed, ready)

    def succeed(self, ready):
        self.event("computer.command.results", results=[{"command_id": name, "status": "succeeded"} for name in ready])
        self.session.latest = screen("green", self.session.latest.stamp + 1)

    def event(self, kind, **fields):
        self.session.receive(json.dumps({"type": kind, **fields}))

    def commands(self):
        return [update["command"]["type"] for event in self.sent for update in event.get("updates", ()) if update["op"] == "ready"]


class MagpieSessionTests(MagpieSessionCase):
    async def test_nothing_is_asked_once_the_work_is_done(self):
        self.replies = ["move5,6\nclick", "stop task1 success"]
        self.event("input.text.append", event_id="e", text="Open A")
        await until(lambda: not self.replies and not self.session.busy())
        asked = len(self.asked)
        self.assertLessEqual(asked, 3)
        for stamp in range(100, 120):
            self.session.latest = screen(("white", "blue")[stamp % 2], stamp)
            await asyncio.sleep(0)
        self.assertFalse(self.session.busy())
        self.assertEqual((len(self.asked), self.session.state), (asked, ServerState.IDLE))
        self.event("input.text.append", event_id="f", text="Open B")
        await until(lambda: len(self.asked) > asked)

    async def test_what_follows_the_last_stop_is_reported(self):
        self.replies = ["stop task1\nrequest v1 Open the mail\nmove5,6"]
        self.event("input.text.append", event_id="e", text="Open A")
        await until(lambda: self.asked and self.session.reply is None)
        self.event("input.text.append", event_id="f", text="hello")
        await until(lambda: len(self.asked) == 2)
        self.assertIn("The last task was stopped, so what followed was not run: request v1 Open the mail, move.", "\n".join(self.asked))

    async def test_a_reply_with_only_task_commands_is_continued_at_once(self):
        self.replies = ["request v1 Open Safari", "move5,6\nclick"]
        self.session.transcript("Open Safari", True)
        await until(lambda: len(self.commands()) >= 2)
        self.assertEqual(self.commands(), ["computer.move", "computer.click"])

    async def test_endless_task_commands_stop_costing_money(self):
        self.replies = [f"title task1 Name {number}" for number in range(40)]
        self.event("input.text.append", event_id="e", text="Open A")
        await until(lambda: self.session.state is ServerState.WATCHING or not self.session.busy())
        self.assertLessEqual(len(self.asked), 8)

    async def test_a_waiting_task_outlives_the_idle_limit(self):
        self.session.quiet_idle_s = 0.05
        self.replies = ["", "move5,6\nclick"]
        self.event("input.text.append", event_id="e", text="Click OK when the build is done")
        await until(lambda: self.session.state is ServerState.WATCHING)
        await elapse(self.session.quiet_idle_s * 2)
        self.assertEqual(self.session.state, ServerState.WATCHING)
        self.session.latest = screen("white", 50)
        await until(lambda: len(self.commands()) >= 2)
        self.assertEqual(self.commands(), ["computer.move", "computer.click"])

    async def test_unfinished_speech_is_withdrawn_when_the_user_types(self):
        self.session.transcript("delete the", False)
        self.event("input.text.append", event_id="e", text="open mail")
        await until(lambda: self.asked)
        self.assertNotIn("delete the", "".join(self.asked))
        self.assertIn("open mail", self.asked[0])

    async def test_speech_already_sent_is_taken_back(self):
        self.session.transcript("delete the", False)
        await until(lambda: self.asked)
        self.event("input.text.append", event_id="e", text="open mail")
        await until(lambda: len(self.asked) == 2)
        self.assertIn("The user did not finish saying “delete the”. Do not act on it.", self.asked[-1])
        self.session.transcript("delete the draft", True)
        await until(lambda: len(self.asked) == 3)
        self.assertIn("User said: delete the draft", self.asked[-1])

    async def test_noise_does_not_end_the_typed_task(self):
        self.replies = ["", "", "move5,6\nclick"]
        for end in (lambda: self.session.transcript("", True), lambda: self.event("audio_clear")):
            before = len(self.asked)
            self.event("input.text.append", event_id=str(end), text="Open A")
            await until(lambda: len(self.asked) > before and self.session.reply is None)
            asked = len(self.asked)
            self.session.transcript("uh", False)
            end()
            await until(lambda: len(self.asked) > asked)
            self.assertGreater(len(self.asked), asked)

    async def test_noise_does_not_lose_the_sentence_before_it(self):
        self.replies = ["move5,6\nclick"]
        answer = self.session.stream.ask

        async def answering(talk, limit, reader):
            if self.asked:
                return await answer(talk, limit, reader)
            self.asked.append("Open A")
            await asyncio.Event().wait()

        self.session.stream.ask = answering
        self.session.transcript("Open A", True)
        await until(lambda: self.asked)
        self.session.transcript("uh", False)
        self.session.transcript("", True)
        await until(self.commands)
        self.assertEqual(self.commands(), ["computer.move", "computer.click"])


class ReviewTests(MagpieSessionCase):
    def answer(self, data):
        event = json.loads(data)
        self.sent.append(event)
        for update in event.get("updates", ()):
            if update["op"] == "ready" and update["command"]["type"] not in ("computer.confirm", "computer.sleep"):
                asyncio.get_running_loop().call_soon(self.succeed, [update["command_id"]])

    async def test_an_objection_reaches_the_model_while_the_review_runs(self):
        self.replies = ["confirm 5000 5,6 : send", "confirm cancel"]
        self.event("input.text.append", event_id="e", text="Send it")
        await until(self.commands)
        self.session.transcript("No, don't send it", True)
        await until(lambda: len(self.commands()) == 2)
        self.assertIn("User said: No, don't send it", self.asked[-1])
        self.assertIn("confirm in flight", self.asked[-1])
        self.assertEqual(self.commands(), ["computer.confirm", "computer.confirm.cancel"])

    async def test_a_review_goes_on_when_only_the_mouse_moves(self):
        self.replies = ["confirm 5000 5,6 : send", "click"]
        self.event("input.text.append", event_id="e", text="Send it")
        await until(lambda: self.commands() and self.session.reply is None)
        self.event("computer.input.nack", nack="NACK user-input scope=pointer since=1.000000 latest=1.000000", held_modifiers=[])
        self.assertEqual(len(self.asked), 1)
        self.succeed(list(self.session.pending))
        await until(lambda: len(self.commands()) >= 2)
        self.assertEqual(self.commands(), ["computer.confirm", "computer.click"])

    async def test_an_objection_is_carried_out_even_if_the_screen_changes(self):
        async def ask(talk, limit, reader):
            if len(self.asked) == 1:
                self.session.latest = screen("white", 50)
            return await self.ask(talk, limit, reader)

        self.session.stream.ask = ask
        self.replies = ["confirm 5000 5,6 : send", "confirm cancel\nmove5,6"]
        self.event("input.text.append", event_id="e", text="Send it")
        await until(self.commands)
        self.session.transcript("No, don't send it", True)
        await until(lambda: len(self.commands()) > 1)
        self.assertEqual(self.commands(), ["computer.confirm", "computer.confirm.cancel"])

    async def test_moving_the_mouse_while_the_model_writes_a_review_holds_it(self):
        self.replies = ["confirm 5000 5,6 : send", "confirm 5000 7,8 : send"]
        self.event("input.text.append", event_id="e", text="Send it")
        await until(self.commands)
        self.session.transcript("Yes", True)
        await until(lambda: len(self.asked) == 2)
        self.event("computer.input.nack", nack="NACK user-input scope=pointer since=1.000000 latest=1.000000", held_modifiers=[])
        await until(lambda: self.session.reply is None)
        self.succeed(list(self.session.pending))
        await until(lambda: len(self.asked) == 3)
        self.assertEqual(self.commands(), ["computer.confirm"])
        self.assertIn("Held until the next picture: confirm (the user did something first)", self.asked[-1])

    async def test_after_the_user_took_over_the_old_picture_is_not_used(self):
        self.replies = ["sleep5000", "click"]
        refresh = self.session.request_video_refresh = AsyncMock()
        self.event("input.text.append", event_id="e", text="Open A")
        await until(self.commands)
        self.event("computer.command.results", results=[{"command_id": name, "status": "interrupted", "code": "user_input"} for name in self.session.pending])
        await until(lambda: refresh.await_count)
        self.assertEqual(len(self.asked), 1)
        self.session.latest = screen("green", 50)
        await until(lambda: len(self.commands()) > 1)
        self.assertEqual(self.commands(), ["computer.sleep", "computer.click"])

    async def test_nothing_is_clicked_while_the_review_runs(self):
        self.replies = ["confirm 5000 5,6 : send", "click", "click"]
        self.event("input.text.append", event_id="e", text="Send it")
        await until(self.commands)
        self.session.transcript("Yes, go ahead", True)
        await until(lambda: len(self.replies) == 1 and self.session.reply is None)
        self.assertEqual(self.commands(), ["computer.confirm"])
        self.succeed(list(self.session.pending))
        await until(lambda: len(self.commands()) > 1)
        self.assertIn("Held until the next picture: click (the review is still running)", self.asked[-1])
        self.assertEqual(self.commands(), ["computer.confirm", "computer.click"])

    async def test_an_objection_withdraws_what_waits_behind_a_sleep(self):
        self.replies = ["sleep5000\nmove5,6\nclick"]
        self.session.channel.send = lambda data: self.sent.append(json.loads(data))
        self.event("input.text.append", event_id="e", text="Open A")
        await until(self.commands)
        ids = set(self.session.pending)
        self.session.transcript("No, don't", False)
        self.assertEqual(self.session.pending, ids)
        self.session.transcript("No, don't", True)
        await until(lambda: len(self.asked) == 2)
        withdrawn = {update["command_id"] for event in self.sent for update in event.get("updates", ()) if update["op"] == "cancelled"}
        self.assertEqual((withdrawn, len(ids)), (ids, 3))
        self.assertIn("User said: No, don't", self.asked[-1])
        self.assertIn("withdrawn", self.asked[-1])

    async def test_an_objection_before_the_review_opens_is_heard_during_it(self):
        self.replies = ["sleep2000\nconfirm 9000 5,6 : send", "confirm cancel"]
        self.event("input.text.append", event_id="e", text="Send it")
        await until(self.commands)
        waits = []
        wait_acked = self.session.wait_acked

        async def waiting():
            waits.append(self.session.worker)
            await wait_acked()

        self.session.wait_acked = waiting
        self.session.transcript("No, don't send it", True)
        await until(lambda: self.session.worker in waits)
        self.assertEqual(len(self.asked), 1)
        self.succeed([name for name in self.session.pending if self.session.issued[name]["type"] == "computer.sleep"])
        await until(lambda: "computer.confirm.cancel" in self.commands())

    async def test_finishing_a_task_is_never_withdrawn(self):
        self.replies = ["sleep2000\nstop task1 success"]
        self.session.channel.send = lambda data: self.sent.append(json.loads(data))
        self.event("input.text.append", event_id="e", text="Open A")
        await until(self.commands)
        self.session.transcript("Thanks", True)
        await until(lambda: any(update["op"] == "cancelled" for event in self.sent for update in event.get("updates", ())))
        names = {update["command_id"]: update["command"]["type"] for event in self.sent for update in event.get("updates", ()) if update["op"] == "ready"}
        withdrawn = [names[update["command_id"]] for event in self.sent for update in event.get("updates", ()) if update["op"] == "cancelled"]
        self.assertEqual(withdrawn, ["computer.sleep"])

    async def test_a_request_after_the_last_stop_survives_a_changed_screen(self):
        async def ask(talk, limit, reader):
            if not self.asked:
                self.session.latest = screen("white", 50)
            return await self.ask(talk, limit, reader)

        self.session.stream.ask = ask
        self.replies = ["stop task1\nrequest v1 Open the mail", "request v1 Open the mail\nmove5,6"]
        self.event("input.text.append", event_id="e", text="Forget it, open the mail instead")
        await until(lambda: "computer.move" in self.commands())

    async def test_typing_during_a_task_only_reply_waits_for_a_new_picture(self):
        self.session.interruptible = False
        self.session.video_flows = lambda: True
        self.replies = ["title task1 Alpha", "move5,6"]
        self.event("input.text.append", event_id="e", text="Open A")
        await until(lambda: self.asked)
        first = self.session.latest
        self.event("input.text.append", event_id="f", text="Now B")
        await until(lambda: len(self.replies) == 1 and self.session.reply is None)
        await until(lambda: self.session.state is ServerState.PERCEIVING)
        self.assertEqual(len(self.asked), 1)
        self.session.latest = screen("green", first.stamp + 1)
        await until(self.commands)

    async def test_a_sentence_whose_last_guess_was_right_is_not_lost(self):
        self.replies = ["sleep5000"]
        self.event("input.text.append", event_id="e", text="Open A")
        await until(self.commands)
        self.session.transcript("wait a moment", False)
        self.event("computer.command.results", results=[{"command_id": name, "status": "interrupted", "code": "user_input"} for name in self.session.pending])
        self.session.latest = screen("green", 50)
        self.session.transcript("wait a moment", True)
        await until(lambda: len(self.asked) == 2)
        self.assertIn("User said: wait a moment", self.asked[-1])

    async def test_a_request_written_after_the_last_stop_is_asked_for_again(self):
        self.replies = ["stop task1\nrequest v1 Open the mail", "request v1 Open the mail\nmove5,6"]
        self.event("input.text.append", event_id="e", text="Forget it, open the mail instead")
        await until(lambda: "computer.move" in self.commands())

    async def test_half_a_sentence_is_never_carried_out(self):
        self.session.interruptible = False
        self.replies = ["enter"]
        self.session.transcript("delete the", False)
        await until(lambda: not self.replies)
        self.event("computer.input.nack", nack="NACK user-input scope=pointer since=1.000000 latest=1.000000", held_modifiers=[])
        self.session.latest = screen("green", 50)
        await until(lambda: len(self.asked) == 2 and not self.session.busy())
        self.assertEqual(self.commands(), [])

    async def test_a_review_written_before_the_user_typed_is_held(self):
        self.session.interruptible = False
        self.replies = ["confirm 5000 5,6 : send"]
        self.event("input.text.append", event_id="e", text="Send it")
        await until(lambda: self.asked)
        self.event("input.text.append", event_id="f", text="No, open A")
        await until(lambda: self.session.pending_hold)
        self.session.latest = screen("green", 50)
        await until(lambda: len(self.asked) == 2)
        self.assertEqual(self.commands(), [])
        self.assertIn("Held until the next picture: confirm (the user did something first)", self.asked[-1])

    async def test_typing_over_noise_is_answered(self):
        self.session.interruptible = False
        self.replies = ["", "move5,6"]
        self.session.transcript("uh", False)
        await until(lambda: len(self.replies) == 1)
        self.event("input.text.append", event_id="e", text="Open A")
        self.session.transcript("", True)
        await until(self.commands)
        self.assertIn("User (task1): Open A", "\n".join(self.asked))

    async def test_a_user_who_types_slowly_does_not_end_the_session(self):
        self.replies = ["click", "move5,6"]
        self.succeed = lambda ready: self.event("computer.command.results", results=[{"command_id": name, "status": "succeeded"} for name in ready])
        refresh = self.session.request_video_refresh = AsyncMock()
        with patch("server.time", wraps=time) as clock:
            self.event("input.text.append", event_id="e", text="Open A")
            await until(lambda: self.commands() and not self.session.pending and refresh.await_count)
            count = refresh.await_count
            clock.monotonic.side_effect = lambda: time.monotonic() + 60.0
            await until(lambda: self.session.finished or refresh.await_count > count)
            self.assertFalse(self.session.finished)
            self.session.latest = screen("white", 50, received=clock.monotonic())
            await until(lambda: "computer.move" in self.commands())

    async def test_a_goodbye_after_the_last_stop_still_hangs_up(self):
        self.replies = ["stop task1\nhangup"]
        self.event("input.text.append", event_id="e", text="That's all, bye")
        await until(lambda: "computer.hangup" in self.commands())
        self.assertEqual(self.commands()[-1], "computer.hangup")
        self.assertTrue(self.session.finished)


class HeldInputTests(unittest.TestCase):
    def test_a_line_that_cannot_run_lets_go_of_the_button(self):
        for reply in ("move10,10\ndrag\nmove9999,10\nrelease", "move10,10\ndrag\nfly 5\nrelease", "hold shift\nfly 5\nrelease"):
            with self.subTest(reply=reply):
                reader = ReplyReader()
                reader.size = (640, 480)
                reader.feed(reply)
                reader.close()
                self.assertEqual(reader.actions[-1]["type"], "release")


if __name__ == "__main__":
    unittest.main()
