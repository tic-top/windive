import json
import time
import unittest
from unittest.mock import AsyncMock, Mock, patch

from PIL import Image
from av import VideoFrame

import harness
import sglang_session
import tasks
from server import Frame, Reply, ServerState, Session
from test_gateway import acts, official
from waits import until


def screen(stamp):
    return Frame(VideoFrame.from_image(Image.new("RGB", (640, 480), "green")), time.monotonic(), stamp)


class BookTests(unittest.TestCase):
    def test_every_input_gets_a_stable_id_and_retries_do_not_repeat_it(self):
        book = tasks.TaskBook()
        first = book.submit("open Safari", "e1", "s1")
        again = book.submit("open Safari", "e1", "s1")
        resent = book.submit("open Safari", "e2", "s1")
        other = book.submit("open Mail", "e3", "s2")
        self.assertEqual((first.task.id, first.duplicate), (1, False))
        self.assertEqual([again.task.id, again.duplicate, resent.task.id, resent.duplicate], [1, True, 1, True])
        self.assertEqual((other.task.id, other.duplicate), (2, False))
        self.assertEqual(len(book.tasks), 2)

    def test_a_reused_event_id_with_new_text_is_new_input(self):
        book = tasks.TaskBook()
        book.submit("first", "e")
        second = book.submit("second", "e")
        self.assertFalse(second.duplicate)
        self.assertEqual(book.request(), "second")

    def test_an_interrupted_task_waits_for_its_turn_whatever_the_model_last_did(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        self.assertEqual([(task.id, task.state) for task in book.tasks.values()], [(1, "queued"), (2, "active")])
        book.apply({"op": "stop", "task_id": 2})
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active")])

    def test_a_task_that_was_only_waiting_can_be_resumed_after_newer_input(self):
        book = tasks.TaskBook()
        book.submit("load the report")
        book.submit("check the mail")
        self.assertEqual(book.tasks[1].state, "queued")
        self.assertTrue(book.apply({"op": "activate", "task_id": 1}).applied)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])

    def test_stopping_the_active_task_continues_with_the_next_queued_one(self):
        book = tasks.TaskBook()
        for text in ("one", "two", "three"):
            book.submit(text)
        outcome = book.apply(*acts("stop task3"))
        self.assertEqual(outcome.commands, [])
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(2, "active"), (1, "queued")])
        self.assertEqual(book.request(), "two")

    def test_a_remark_returns_to_the_work_it_interrupted_not_to_the_queue(self):
        book = tasks.TaskBook()
        book.submit("write the report")
        book.submit("then check the mail")
        book.apply(*acts("queue task2"))
        book.submit("thanks")
        book.apply(*acts("stop task3"))
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])

    def test_a_full_queue_never_drops_the_work_just_interrupted(self):
        book = tasks.TaskBook()
        book.submit("main")
        for number in range(8):
            book.apply(*acts(f"request v{number + 1} errand {number}"))
            book.apply(*acts(f"queue v{number + 1}"))
        book.submit("thanks")
        book.apply(*acts("stop task10"))
        self.assertEqual(book.request(), "main")
        self.assertEqual([task.request for task in book.tasks.values() if task.reason == "expired"], ["errand 0"])

    def test_things_said_in_one_breath_can_be_kept_in_order(self):
        book = tasks.TaskBook()
        for line in ("request v1 one", "request v2 two", "queue v2", "request v3 three", "queue v3"):
            book.apply(*acts(line))
        self.assertEqual([task.request for task in book.open_tasks()], ["one", "two", "three"])

    def test_only_the_last_task_ending_tells_the_client(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        self.assertEqual(book.apply({"op": "stop", "task_id": 2}).commands, [])
        self.assertEqual(book.apply({"op": "stop", "task_id": 1}).commands,
                         [{"type": "computer.stop"}])

    def test_voice_names_point_at_the_tasks_they_created(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.apply({"op": "request", "voice": "v1", "text": "heard this"})
        book.apply({"op": "request", "voice": "v2", "text": "and this"})
        self.assertEqual(book.voices, {"v1": 2, "v2": 3})
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(3, "active"), (2, "queued"), (1, "queued")])
        self.assertTrue(book.apply({"op": "stop", "task_alias": "v2"}).applied)
        self.assertFalse(book.apply({"op": "stop", "task_alias": "v9"}).applied)
        self.assertEqual(book.active_id, 2)
        self.assertTrue(book.apply({"op": "queue", "task_alias": "v1"}).applied)
        self.assertEqual(book.active_id, 1)

    def test_stopping_a_queued_task_sends_nothing_to_the_client(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        outcome = book.apply(*acts("stop task1"))
        self.assertEqual((outcome.applied, outcome.commands), (True, []))
        self.assertEqual(book.active_id, 2)

    def test_unknown_or_finished_tasks_change_nothing(self):
        book = tasks.TaskBook()
        book.submit("one")
        version = book.version
        for action in ({"op": "stop", "task_id": 9}, {"op": "activate", "task_id": 7}, {"op": "queue", "task_id": 8},
                       {"op": "title", "task_id": 9, "text": "x"}, {"op": "stop", "task_alias": "v3"}):
            self.assertFalse(book.apply(dict(action, type="task")).applied, action)
        book.apply(*acts("stop task1"))
        again = book.apply(*acts("stop task1"))
        self.assertFalse(again.applied)
        self.assertGreater(book.version, version)

    def test_activate_swaps_with_the_active_task_and_reopens_a_done_one(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        self.assertTrue(book.apply({"op": "activate", "task_id": 1}).applied)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])
        self.assertFalse(book.apply({"op": "activate", "task_id": 1}).applied)
        book.apply({"op": "stop", "task_id": 1})
        book.apply({"op": "stop", "task_id": 2})
        self.assertEqual(book.open_tasks(), [])
        book.apply({"op": "activate", "task_id": 1})
        self.assertEqual(book.request(), "one")

    def test_queue_moves_the_active_task_back(self):
        book = tasks.TaskBook()
        book.submit("one")
        self.assertFalse(book.apply({"op": "queue", "task_id": 1}).applied)
        book.submit("two")
        self.assertTrue(book.apply({"op": "queue", "task_id": 2}).applied)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])

    def test_a_spoken_request_becomes_the_active_task(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.apply({"op": "request", "voice": "v1", "text": "close the window"})
        self.assertEqual([(task.id, task.state, task.source) for task in book.open_tasks()],
                         [(2, "active", "spoken_summary"), (1, "queued", "typed")])
        self.assertFalse(book.apply({"op": "request", "voice": "v2", "text": "close the window"}).applied)
        self.assertEqual(book.voices, {"v1": 2, "v2": 2})

    def test_the_model_hears_about_tasks_only_when_there_is_more_than_one(self):
        book = tasks.TaskBook()
        book.submit("one")
        self.assertEqual(book.notice(), "")
        book.submit("two")
        self.assertTrue(book.attention())
        self.assertEqual(book.notice(), "#2 active: two\n#1 queued: one")
        self.assertEqual(book.notice(), "")
        book.apply({"op": "stop", "task_id": 2})
        self.assertEqual(book.notice(), "#1 active: one")
        book.apply({"op": "stop", "task_id": 1})
        self.assertEqual(book.notice(), "")
        self.assertFalse(book.attention())

    def test_the_first_turn_marks_changes_as_seen_without_repeating_them(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        self.assertEqual(book.notice(include=False), "")
        self.assertFalse(book.unseen())

    def test_ending_the_session_closes_every_open_task(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        book.end("hangup")
        self.assertEqual(book.open_tasks(), [])
        self.assertEqual({task.reason for task in book.tasks.values()}, {"hangup"})

    def test_memory_stays_bounded(self):
        book = tasks.TaskBook()
        for index in range(tasks.TASK_LIMIT * 3):
            book.submit(f"task {index}", f"e{index}", f"s{index}")
        self.assertLessEqual(len(book.tasks), tasks.TASK_LIMIT)
        self.assertLessEqual(len(book.keys), tasks.KEY_LIMIT)
        for index in range(30):
            book.submit(f"open {index}")
        self.assertLessEqual(len(book.queued()), tasks.QUEUED_LIMIT)

    def test_long_requests_are_shortened_in_lists_only(self):
        book = tasks.TaskBook()
        book.submit("x" * 500)
        book.submit("y")
        self.assertEqual(book.tasks[1].request, "x" * 500)
        self.assertLessEqual(len(book.lines()[1]), len("#1 queued: ") + tasks.LINE_CHARS)


class ParseTests(unittest.TestCase):
    def read(self, reply):
        reader = sglang_session.ReplyReader()
        reader.feed(reply)
        reader.close()
        return reader

    def test_task_lines(self):
        task = lambda **fields: {"type": "task"} | fields
        parse = tasks.parse_line
        self.assertEqual(parse("stop 3"), task(op="stop", task_id=3, success=False))
        self.assertEqual(parse("Stop #3"), task(op="stop", task_id=3, success=False))
        self.assertEqual(parse("stop task3 success"), task(op="stop", task_id=3, success=True))
        self.assertEqual(parse("stop v1"), task(op="stop", task_alias="v1", success=False))
        self.assertEqual(parse("activate V2"), task(op="activate", task_alias="v2"))
        self.assertEqual(parse("queue 4"), task(op="queue", task_id=4))
        self.assertEqual(parse("request v1 Book it"), task(op="request", text="Book it", voice="v1"))
        self.assertEqual(parse("title task1 Trip"), task(op="title", task_id=1, text="Trip"))

    def test_malformed_task_lines_are_not_actions(self):
        for line in ("stop", "stop the music", "stop task1 maybe", "stop 3 4", "activate", "activate later", "queue", "queue send it",
                     "request", "request open the mail", "title task1", "finish", "task.finish 3"):
            self.assertIsNone(tasks.parse_line(line), line)

    def test_a_reply_can_stop_a_task_and_go_on(self):
        reader = self.read('stop 2\nrequest v1 fix {"a": 1} in the file\nmove5,6\nclick')
        self.assertEqual([action["type"] for action in reader.actions], ["task", "task", "move", "click"])
        self.assertEqual(reader.actions[1]["text"], 'fix {"a": 1} in the file')

    def test_inspect_may_follow_a_task_action_but_not_a_command(self):
        reader = self.read("stop 2\ninspect\n")
        self.assertEqual(([action["type"] for action in reader.actions], reader.cut), (["task", "inspect"], ""))
        mixed = self.read("click\ninspect\n")
        self.assertEqual((mixed.cut, [action["type"] for action in mixed.actions]), ("inspect_with_others", ["click"]))

    def test_the_task_list_reaches_the_model_and_the_new_window(self):
        book = tasks.TaskBook()
        stream = sglang_session.SglangStreamSession(Mock(), "macos", book=book)
        book.submit("one")
        book.submit("two")
        chunk = stream.build_chunk(sglang_session.TurnInput(0, 0, [], [], task_summary=book.notice()), False)
        self.assertIn("Open tasks:\ntask2 active: two\ntask1 queued: one", chunk)
        body = stream.reset_body()
        self.assertIn("task1 queued: one", body)
        self.assertIn("task2 active: two", body)
        self.assertNotIn("Open tasks", stream.build_chunk(sglang_session.TurnInput(0, 0, [], []), False))


class SessionTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.latest = screen(1)

    def event(self, kind, **values):
        self.session.receive(json.dumps(dict(type=kind, **values)))

    def events(self):
        return [json.loads(call.args[0]) for call in self.session.channel.send.call_args_list]

    def updates(self):
        return [update for event in self.events() if event["type"] == "computer.commands" for update in event["updates"]]

    def attach(self, **fields):
        self.session.stream = Mock(close=AsyncMock(), closing=set(), hears=True, harness=harness.Harness(book=self.session.book), turns=1, **fields)

    def listen(self, *actions):
        replies = iter(actions)
        turns = []

        async def step(turn, reply):
            turns.append(turn)
            for action in acts(next(replies, "")):
                reply.add(action)
            return 0.0

        self.attach(step=step, profile_name="qwen3_omni")
        return turns

    async def watching(self):
        await until(lambda: self.session.state == ServerState.WATCHING)

    async def test_a_retried_input_is_acknowledged_again_and_runs_once(self):
        turns = self.listen()
        self.event("input.text.append", event_id="e1", submission_id="s1", text="open Safari")
        await self.watching()
        self.event("input.text.append", event_id="e1", submission_id="s1", text="open Safari")
        self.event("input.text.append", event_id="e2", submission_id="s1", text="open Safari")
        await self.watching()
        accepted = [event for event in self.events() if event["type"] == "input.accepted"]
        self.assertEqual([(event["client_event_id"], event["submission_id"]) for event in accepted],
                         [("e1", "s1")] * 2 + [("e2", "s1")])
        self.assertEqual(len(turns), 1)
        self.assertEqual(len(self.session.book.tasks), 1)
        self.assertEqual(self.session.book.request(), "open Safari")
        self.session.interrupt()

    async def test_acceptance_carries_a_submission_id_only_when_the_client_sent_one(self):
        self.listen()
        self.event("input.text.append", event_id="e1", text="hello")
        accepted = next(event for event in self.events() if event["type"] == "input.accepted")
        self.assertNotIn("submission_id", accepted)
        self.session.interrupt()

    async def test_a_malformed_submission_id_is_a_protocol_error(self):
        self.listen()
        self.event("input.text.append", event_id="e1", submission_id=5, text="hello")
        self.assertEqual(self.events()[-1]["error"]["code"], "gateway_error")

    async def test_new_input_after_a_retry_is_not_swallowed(self):
        turns = self.listen()
        self.event("input.text.append", event_id="e1", submission_id="s1", text="first")
        await self.watching()
        self.event("input.text.append", event_id="e2", submission_id="s2", text="second")
        await self.watching()
        self.assertEqual(self.session.book.request(), "second")
        self.assertIn("second", [turn.user_text for turn in turns])
        self.session.interrupt()

    async def test_stopping_a_task_never_hangs_up(self):
        turns = self.listen("stop task1")
        self.event("input.text.append", event_id="e1", text="open Safari")
        await until(lambda: not self.session.busy())
        self.assertEqual([update["command"] for update in self.updates()],
                         [{"type": "computer.stop"}])
        self.assertFalse(self.session.finished)
        self.assertEqual(self.session.book.open_tasks(), [])
        self.session.push_audio_pcm(bytes(7680))
        self.assertTrue(self.session.audio_buffer or self.session.busy())
        self.session.interrupt()
        self.assertEqual(len(turns), 1)

    async def test_stopping_a_task_does_not_wait_for_a_receipt_that_never_comes(self):
        self.listen("request v1 later", "stop task9")
        self.event("input.text.append", event_id="e1", text="one")
        await self.watching()
        self.assertEqual(self.updates(), [])
        self.assertTrue(self.session.acked.is_set())
        self.assertEqual(self.session.book.request(), "later")
        self.session.interrupt()

    async def test_the_next_queued_task_continues_and_the_model_is_told(self):
        turns = self.listen("stop task2")
        self.session.book.submit("first")
        self.session.book.submit("second")
        self.session.submit("second", task=self.session.book.active)
        await self.watching()
        self.assertEqual(self.updates(), [])
        self.assertGreaterEqual(len(turns), 2)
        self.assertEqual(turns[0].task_summary, "task2 active: second\ntask1 queued: first")
        self.assertEqual(turns[1].task_summary, "task1 active: first")
        self.session.interrupt()

    async def test_a_task_the_model_only_waited_on_comes_back_after_newer_input(self):
        turns = self.listen("", "stop task2")
        self.event("input.text.append", event_id="e1", text="load the report")
        await self.watching()
        self.event("input.text.append", event_id="e2", text="check the mail")
        await self.watching()
        self.assertEqual(self.session.book.tasks[1].state, "active")
        self.assertEqual(self.session.book.tasks[2].state, "done")
        self.assertEqual([update["command"]["type"] for update in self.updates()], [])
        summaries = [turn.task_summary for turn in turns]
        self.assertIn("task2 active: check the mail\ntask1 queued: load the report", summaries)
        self.assertEqual(summaries[-1], "task1 active: load the report")
        self.session.interrupt()

    async def test_names_in_one_reply_work_before_the_model_knows_the_numbers(self):
        self.session.confirmed.set()
        self.attach()
        self.session.book.submit("one")
        reply = Reply(self.session, self.session.latest)
        reply.add({"type": "task", "op": "request", "voice": "v1", "text": "heard this"})
        reply.add({"type": "task", "op": "queue", "task_alias": "v1"})
        reply.add({"type": "task", "op": "stop", "task_alias": "v1"})
        self.assertEqual(reply.finished(), [])
        self.assertEqual({task.id: task.state for task in self.session.book.tasks.values()}, {1: "active", 2: "done"})

    async def test_only_the_last_task_ending_sends_a_client_command(self):
        self.session.confirmed.set()
        self.attach()
        self.session.book.submit("one")
        self.session.book.submit("two")
        self.assertEqual(self.session.dispatch({"type": "task", "op": "stop", "task_id": 2}, self.session.latest), [])
        self.assertEqual(self.session.dispatch({"type": "task", "op": "stop", "task_id": 1}, self.session.latest), [])
        self.session.conclude()
        self.assertEqual([update["command"] for update in self.updates()], [{"type": "computer.stop"}])

    async def test_task_actions_run_even_when_the_screen_has_changed(self):
        self.attach()
        self.session.confirmed.set()
        self.session.book.submit("one")
        reply = Reply(self.session, self.session.latest)
        self.session.latest = Frame(VideoFrame.from_image(Image.new("RGB", (640, 480), "red")), time.monotonic(), 2)
        reply.add({"type": "task", "op": "request", "voice": "v1", "text": "heard this"})
        reply.add(official("move1,1"))
        updates = reply.finished()
        self.assertEqual(updates, [])
        self.assertEqual(reply.verdict, "changed")
        self.assertEqual(self.session.book.request(), "heard this")

    async def test_task_actions_keep_the_receipt_summary_in_step_with_the_actions(self):
        self.attach()
        self.session.confirmed.set()
        updates = self.session.dispatch({"type": "task", "op": "request", "voice": "v1", "text": "later"}, self.session.latest)
        self.assertEqual(updates, [])
        self.assertEqual(self.session.unreported, [()])
        self.assertTrue(self.session.acked.is_set())

    async def test_hangup_ends_the_session_and_every_task(self):
        self.attach()
        self.session.book.submit("one")
        self.session.book.submit("two")
        updates = self.session.dispatch(official("hangup"), self.session.latest)
        self.assertEqual([update["command"] for update in updates], [{"type": "computer.hangup"}])
        self.assertTrue(self.session.finished)
        self.assertEqual(self.session.book.open_tasks(), [])
