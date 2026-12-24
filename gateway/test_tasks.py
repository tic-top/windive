import asyncio
import json
import time
import unittest
from unittest.mock import AsyncMock, Mock, patch

from PIL import Image
from av import VideoFrame

import sglang_session
import tasks
from server import Frame, Reply, Session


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
        book.apply({"op": "finish"})
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active")])

    def test_a_task_that_was_only_waiting_can_be_resumed_after_newer_input(self):
        book = tasks.TaskBook()
        book.submit("load the report")
        book.submit("check the mail")
        self.assertEqual(book.tasks[1].state, "queued")
        self.assertTrue(book.apply({"op": "activate", "task_id": 1}).applied)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])

    def test_without_task_actions_new_input_replaces_the_old_task(self):
        book = tasks.TaskBook(keeps=lambda: False)
        book.submit("one")
        book.submit("two")
        self.assertEqual([(task.id, task.state) for task in book.tasks.values()], [(1, "done"), (2, "active")])
        self.assertEqual(book.tasks[1].reason, "replaced")
        self.assertEqual(book.context(), "two")

    def test_stopping_the_active_task_continues_with_the_next_queued_one(self):
        book = tasks.TaskBook()
        for text in ("one", "two", "three"):
            book.submit(text)
        outcome = book.apply({"type": "task", "op": "finish", "task_id": 3})
        self.assertEqual(outcome.commands, [])
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])
        self.assertEqual(book.request(), "one")

    def test_only_the_last_task_ending_tells_the_client(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        self.assertEqual(book.apply({"op": "finish", "task_id": 2}).commands, [])
        self.assertEqual(book.apply({"op": "finish", "task_id": 1}).commands,
                         [{"type": "computer.task.finish", "task_id": 1}])

    def test_names_from_one_reply_point_at_the_tasks_it_created(self):
        book = tasks.TaskBook()
        book.submit("one")
        names = {}
        book.apply({"op": "request", "text": "heard this"}, aliases=names)
        book.apply({"op": "queue", "text": "later"}, aliases=names)
        self.assertEqual(names, {"v1": 2, "v2": 3})
        book.apply({"op": "queue", "task_alias": "v1"}, aliases=names)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()],
                         [(1, "active"), (3, "queued"), (2, "queued")][:1] + [(3, "queued"), (2, "queued")])
        self.assertTrue(book.apply({"op": "finish", "task_alias": "v2"}, aliases=names).applied)
        self.assertFalse(book.apply({"op": "finish", "task_alias": "v9"}, aliases=names).applied)
        self.assertFalse(book.apply({"op": "finish", "task_alias": "v1"}).applied)

    def test_stopping_a_queued_task_sends_nothing_to_the_client(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        outcome = book.apply({"type": "task", "op": "finish", "task_id": 1})
        self.assertEqual((outcome.applied, outcome.commands), (True, []))
        self.assertEqual(book.active_id, 2)

    def test_a_bare_stop_belongs_to_the_task_the_model_was_answering(self):
        book = tasks.TaskBook()
        book.submit("old")
        answering = book.active_id
        book.submit("new")
        outcome = book.apply({"type": "task", "op": "finish"}, answering)
        self.assertEqual(outcome.commands, [])
        self.assertEqual(book.request(), "new")
        nothing = book.apply({"type": "task", "op": "finish"}, None)
        self.assertFalse(nothing.applied)
        self.assertEqual(book.request(), "new")

    def test_unknown_or_finished_tasks_change_nothing(self):
        book = tasks.TaskBook()
        book.submit("one")
        version = book.version
        for action in ({"op": "finish", "task_id": 9}, {"op": "finish", "task_id": True}, {"op": "finish", "task_id": "1"},
                       {"op": "activate", "task_id": 7}, {"op": "queue", "text": "  "}, {"op": "request"}, {"op": "nope"}):
            self.assertFalse(book.apply(dict(action, type="task")).applied, action)
        book.apply({"type": "task", "op": "finish", "task_id": 1})
        again = book.apply({"type": "task", "op": "finish", "task_id": 1})
        self.assertFalse(again.applied)
        self.assertGreater(book.version, version)

    def test_activate_swaps_with_the_active_task_and_reopens_a_done_one(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        self.assertTrue(book.apply({"op": "activate", "task_id": 1}).applied)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])
        self.assertFalse(book.apply({"op": "activate", "task_id": 1}).applied)
        book.apply({"op": "finish", "task_id": 1})
        book.apply({"op": "finish", "task_id": 2})
        self.assertEqual(book.open_tasks(), [])
        book.apply({"op": "activate", "task_id": 1})
        self.assertEqual(book.request(), "one")

    def test_queue_moves_the_active_task_back_or_adds_a_later_one(self):
        book = tasks.TaskBook()
        book.submit("one")
        self.assertFalse(book.apply({"op": "queue", "task_id": 1}).applied)
        self.assertTrue(book.apply({"op": "queue", "text": "later"}).applied)
        self.assertFalse(book.apply({"op": "queue", "text": "later"}).applied)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active"), (2, "queued")])
        self.assertTrue(book.apply({"op": "queue", "task_id": 1}).applied)
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(2, "active"), (1, "queued")])

    def test_a_queued_request_with_nothing_active_starts_at_once(self):
        book = tasks.TaskBook()
        book.apply({"op": "queue", "text": "later"})
        self.assertEqual(book.request(), "later")

    def test_a_spoken_request_becomes_the_active_task(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.apply({"op": "request", "text": "close the window"})
        self.assertEqual([(task.id, task.state, task.source) for task in book.open_tasks()],
                         [(2, "active", "spoken_summary"), (1, "queued", "typed")])
        self.assertFalse(book.apply({"op": "request", "text": "close the window"}).applied)

    def test_speech_revisions_update_one_task_and_a_dropped_draft_restores_the_old_one(self):
        book = tasks.TaskBook()
        book.submit("one")
        book.hear("open", False)
        book.hear("open the mail", False)
        self.assertEqual([task.request for task in book.open_tasks()], ["open the mail", "one"])
        book.drop_draft()
        self.assertEqual([(task.id, task.state) for task in book.open_tasks()], [(1, "active")])
        book.hear("open the mail", True)
        book.hear("then the calendar", True)
        self.assertEqual(len(book.tasks), 3)

    def test_typed_input_replaces_a_speech_draft(self):
        book = tasks.TaskBook()
        book.hear("open", False)
        book.submit("type this")
        self.assertEqual([task.request for task in book.open_tasks()], ["type this"])
        self.assertEqual(len(book.tasks), 1)
        self.assertIsNone(book.draft)

    def test_context_stays_plain_for_one_task_and_lists_the_rest_for_more(self):
        book = tasks.TaskBook()
        self.assertEqual(book.context(), "")
        book.submit("one")
        self.assertEqual(book.context(), "one")
        book.submit("two\nlines")
        self.assertEqual(book.context(), "two\nlines\n\nOpen tasks:\n#2 active: two lines\n#1 queued: one")

    def test_the_model_hears_about_tasks_only_when_there_is_more_than_one(self):
        book = tasks.TaskBook()
        book.submit("one")
        self.assertEqual(book.notice(), "")
        book.submit("two")
        self.assertTrue(book.attention())
        self.assertEqual(book.notice(), "#2 active: two\n#1 queued: one")
        self.assertEqual(book.notice(), "")
        book.apply({"op": "finish", "task_id": 2})
        self.assertEqual(book.notice(), "#1 active: one")
        book.apply({"op": "finish", "task_id": 1})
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
    def test_compact_lines_and_aliases(self):
        task = lambda **fields: {"type": "task"} | fields
        parse = tasks.parse_line
        self.assertEqual(parse("stop"), task(op="finish"))
        self.assertEqual(parse("stop 3"), task(op="finish", task_id=3))
        self.assertEqual(parse("Stop #3"), task(op="finish", task_id=3))
        self.assertEqual(parse("task.finish 3"), task(op="finish", task_id=3))
        self.assertEqual(parse("task.stop"), task(op="finish"))
        self.assertEqual(parse("activate 2"), task(op="activate", task_id=2))
        self.assertEqual(parse("task.activate 2"), task(op="activate", task_id=2))
        self.assertEqual(parse("queue 4"), task(op="queue", task_id=4))
        self.assertEqual(parse("queue send the report"), task(op="queue", text="send the report"))
        self.assertEqual(parse("request open the mail"), task(op="request", text="open the mail"))
        self.assertEqual(parse("task.request 12 apples"), task(op="request", text="12 apples"))
        self.assertEqual(parse("stop v1"), task(op="finish", task_alias="v1"))
        self.assertEqual(parse("activate V2"), task(op="activate", task_alias="v2"))
        self.assertIsNone(parse("finish"))

    def test_malformed_task_lines_are_not_actions(self):
        for line in ("stop the music", "activate", "activate later", "queue", "request", "stop 3 4"):
            self.assertIsNone(tasks.parse_line(line), line)

    def test_task_verbs_are_only_read_where_the_model_was_taught_them(self):
        for line in ("stop 2", "request v1 open the mail", "queue send it", "activate 3"):
            self.assertIsNone(sglang_session.parse_compact_action(line), line)
            reader = sglang_session.ReplyReader(True, lambda action: action)
            reader.feed(line)
            reader.close()
            self.assertEqual([action["type"] for action in reader.actions], ["wait"], line)
        reader = sglang_session.ReplyReader(True, lambda action: action, taught_tasks=True)
        reader.feed('request fix {"a": 1} in the file')
        reader.close()
        self.assertEqual(reader.actions, [{"type": "task", "op": "request", "text": 'fix {"a": 1} in the file'}])
        json_action = {"type": "task", "op": "finish", "task_id": 2}
        self.assertEqual(sglang_session.parse_model_reply(json.dumps(json_action)), json_action)

    def test_a_reply_can_stop_a_task_and_go_on(self):
        reader = sglang_session.ReplyReader(True, lambda action: action, taught_tasks=True)
        reader.feed("stop 2\nrequest read the page\nclick 5 6\nwait")
        reader.close()
        self.assertEqual([action["type"] for action in reader.actions], ["task", "task", "click", "wait"])

    def test_inspect_may_follow_a_task_action_but_not_a_command(self):
        reader = sglang_session.ReplyReader(True, lambda action: action, taught_tasks=True)
        reader.feed("stop 2\ninspect\n")
        reader.close()
        self.assertEqual([action["type"] for action in reader.actions], ["task", "inspect"])
        self.assertEqual(reader.cut, "")
        mixed = sglang_session.ReplyReader(True, lambda action: action)
        mixed.feed("click 5 5\ninspect\n")
        mixed.close()
        self.assertEqual((mixed.cut, [action["type"] for action in mixed.actions]), ("inspect_with_others", ["click"]))

    def test_the_prompt_teaches_tasks_only_when_switched_on_and_only_in_extended(self):
        def prompt(mode):
            with patch.dict("os.environ", SD_PROMPT_MODE=mode):
                return sglang_session.SglangStreamSession(Mock(), "macos").system_prompt()
        with patch.dict("os.environ", SD_TASKS="1"):
            self.assertIn("stop is not finish", prompt("extended"))
            self.assertNotIn("stop N", prompt("compact"))
            self.assertNotIn("stop N", prompt("harness"))
        with patch.dict("os.environ", {}, clear=True):
            self.assertEqual(prompt("extended"), f"Platform: macos\n{sglang_session.EXTENDED_ACTION_PROMPT}")

    def test_the_task_list_reaches_the_model_and_the_new_window(self):
        stream = sglang_session.SglangStreamSession(Mock(), "macos")
        turn = sglang_session.TurnInput(0, 0, 0, [], [], task_summary="#2 active: two\n#1 queued: one")
        chunk = stream.build_chunk(turn, "two", False)
        self.assertIn("[TASKS]\n#2 active: two\n#1 queued: one", chunk)
        self.assertLess(chunk.index("[TASKS]"), chunk.index("[VISION]") if "[VISION]" in chunk else len(chunk))
        book = tasks.TaskBook()
        book.submit("one")
        book.submit("two")
        body = sglang_session.compacted_body(book.context(), ["User: one"])
        self.assertIn("#1 queued: one", body)
        self.assertIn("#2 active: two", body)
        self.assertNotIn("[TASKS]", stream.build_chunk(sglang_session.TurnInput(0, 0, 0, [], []), "two", False))


class SessionTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        switch = patch.dict("os.environ", SD_TASKS="1")
        switch.start()
        self.addCleanup(switch.stop)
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

    def listen(self, *actions, prompt_mode="extended"):
        replies = iter(actions)
        turns = []

        async def step(turn, task, reply):
            turns.append((turn, task))
            return next(replies, {"type": "wait"}), 0.0

        self.session.stream = Mock(close=AsyncMock(), step=step, profile_name="qwen3_omni",
                                   prompt_mode=prompt_mode, turns=1)
        return turns

    async def test_a_retried_input_is_acknowledged_again_and_runs_once(self):
        turns = self.listen()
        self.event("input.text.append", event_id="e1", submission_id="s1", text="open Safari")
        await asyncio.sleep(0.1)
        self.event("input.text.append", event_id="e1", submission_id="s1", text="open Safari")
        self.event("input.text.append", event_id="e2", submission_id="s1", text="open Safari")
        await asyncio.sleep(0.1)
        accepted = [event for event in self.events() if event["type"] == "input.accepted"]
        self.assertEqual([(event["client_event_id"], event["submission_id"]) for event in accepted],
                         [("e1", "s1")] * 2 + [("e2", "s1")])
        self.assertEqual(len(turns), 1)
        self.assertEqual(len(self.session.book.tasks), 1)
        self.assertEqual(self.session.task, "open Safari")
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
        await asyncio.sleep(0.05)
        self.event("input.text.append", event_id="e2", submission_id="s2", text="second")
        await asyncio.sleep(0.1)
        self.assertEqual(self.session.book.request(), "second")
        self.assertIn("second", [turn.user_text for turn, _ in turns])
        self.session.interrupt()

    async def test_stopping_a_task_never_hangs_up(self):
        self.session.supports_hangup = True
        turns = self.listen({"type": "task", "op": "finish", "task_id": 1})
        self.event("input.text.append", event_id="e1", text="open Safari")
        await asyncio.sleep(0.1)
        self.assertEqual([update["command"] for update in self.updates()],
                         [{"type": "computer.task.finish", "task_id": 1}])
        self.assertFalse(self.session.finished)
        self.assertEqual(self.session.book.open_tasks(), [])
        self.session.push_audio_pcm(bytes(3200))
        self.assertTrue(self.session.audio_buffer or self.session.busy())
        self.session.interrupt()
        self.assertEqual(len(turns), 1)

    async def test_stopping_a_task_does_not_wait_for_a_receipt_that_never_comes(self):
        self.listen({"type": "task", "op": "queue", "text": "later"}, {"type": "task", "op": "finish", "task_id": 9})
        self.event("input.text.append", event_id="e1", text="one")
        await asyncio.sleep(0.15)
        self.assertEqual(self.updates(), [])
        self.assertTrue(self.session.acked.is_set())
        self.assertEqual(self.session.book.queued()[0].request, "later")
        self.session.interrupt()

    async def test_the_next_queued_task_continues_and_the_model_is_told(self):
        turns = self.listen({"type": "task", "op": "finish"})
        self.session.book.submit("first")
        self.session.book.submit("second")
        self.session.submit("second", registered=True)
        await asyncio.sleep(0.15)
        self.assertEqual(self.updates(), [])
        self.assertGreaterEqual(len(turns), 2)
        self.assertEqual(turns[0][0].task_summary, "#2 active: second\n#1 queued: first")
        self.assertEqual(turns[1][0].task_summary, "#1 active: first")
        self.assertEqual(turns[1][1], "first")
        self.session.interrupt()

    async def test_a_task_the_model_only_waited_on_comes_back_after_newer_input(self):
        turns = self.listen({"type": "wait"}, {"type": "task", "op": "finish"})
        self.event("input.text.append", event_id="e1", text="load the report")
        await asyncio.sleep(0.1)
        self.event("input.text.append", event_id="e2", text="check the mail")
        await asyncio.sleep(0.15)
        self.assertEqual(self.session.book.tasks[1].state, "active")
        self.assertEqual(self.session.book.tasks[2].state, "done")
        self.assertEqual([update["command"]["type"] for update in self.updates()], [])
        summaries = [turn.task_summary for turn, _ in turns]
        self.assertIn("#2 active: check the mail\n#1 queued: load the report", summaries)
        self.assertEqual(summaries[-1], "#1 active: load the report")
        self.session.interrupt()

    async def test_names_in_one_reply_work_before_the_model_knows_the_numbers(self):
        self.session.confirmed.set()
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="extended")
        self.session.book.submit("one")
        reply = Reply(self.session, self.session.latest)
        reply.add({"type": "task", "op": "request", "text": "heard this"})
        reply.add({"type": "task", "op": "queue", "task_alias": "v1"})
        reply.add({"type": "task", "op": "finish", "task_alias": "v1"})
        self.assertEqual(reply.finished(), [])
        self.assertEqual({task.id: task.state for task in self.session.book.tasks.values()}, {1: "active", 2: "done"})

    async def test_only_the_last_task_ending_sends_a_client_command(self):
        self.session.confirmed.set()
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="extended")
        self.session.book.submit("one")
        self.session.book.submit("two")
        self.assertEqual(self.session.dispatch({"type": "task", "op": "finish", "task_id": 2}, self.session.latest), [])
        updates = self.session.dispatch({"type": "task", "op": "finish", "task_id": 1}, self.session.latest)
        self.assertEqual([update["command"] for update in updates], [{"type": "computer.task.finish", "task_id": 1}])

    async def test_compact_sessions_track_tasks_without_telling_the_model(self):
        turns = self.listen({"type": "wait"}, prompt_mode="compact")
        self.session.book.submit("first")
        self.session.book.submit("second")
        self.session.submit("second", registered=True)
        await asyncio.sleep(0.1)
        self.assertEqual(turns[0][0].task_summary, "")
        self.assertEqual(turns[0][1], "second")
        self.assertEqual(self.session.book.tasks[1].reason, "replaced")
        self.session.interrupt()

    async def test_a_stale_bare_stop_cannot_end_a_newer_task(self):
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="extended", turns=1)
        self.session.confirmed.set()
        self.session.book.submit("old")
        reply = Reply(self.session, self.session.latest)
        self.session.book.submit("new")
        reply.add({"type": "task", "op": "finish"})
        self.assertEqual(reply.finished(), [])
        self.assertEqual(self.session.book.request(), "new")
        self.assertEqual(self.session.book.tasks[1].state, "done")

    async def test_task_actions_run_even_when_the_screen_has_changed(self):
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="extended", turns=1)
        self.session.confirmed.set()
        self.session.book.submit("one")
        reply = Reply(self.session, self.session.latest)
        self.session.latest = Frame(VideoFrame.from_image(Image.new("RGB", (640, 480), "red")), time.monotonic(), 2)
        reply.add({"type": "task", "op": "request", "text": "heard this"})
        reply.add({"type": "click", "x": 1, "y": 1})
        updates = reply.finished()
        self.assertEqual(updates, [])
        self.assertEqual(reply.verdict, "changed")
        self.assertEqual(self.session.book.request(), "heard this")

    async def test_task_actions_keep_the_receipt_summary_in_step_with_the_actions(self):
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="extended", turns=1)
        self.session.confirmed.set()
        updates = self.session.dispatch({"type": "task", "op": "queue", "text": "later"}, self.session.latest)
        self.assertEqual(updates, [])
        self.assertEqual(self.session.unreported, [()])
        self.assertTrue(self.session.acked.is_set())
        self.assertEqual(self.session.history, [])

    async def test_finish_still_ends_the_session_and_every_task(self):
        self.session.supports_hangup = True
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="extended")
        self.session.book.submit("one")
        self.session.book.submit("two")
        updates = self.session.dispatch({"type": "finish"}, self.session.latest)
        self.assertEqual([update["command"] for update in updates], [{"type": "computer.hangup"}])
        self.assertTrue(self.session.finished)
        self.assertEqual(self.session.book.open_tasks(), [])

    async def test_finish_without_hangup_leaves_tasks_for_the_next_request(self):
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="compact")
        self.session.book.submit("one")
        updates = self.session.dispatch({"type": "finish"}, self.session.latest)
        self.assertEqual([update["command"] for update in updates], [{"type": "computer.stop"}])
        self.assertFalse(self.session.finished)
        self.assertEqual(self.session.book.request(), "one")

    async def test_speech_makes_one_task_per_utterance_and_typing_drops_the_draft(self):
        self.listen()
        self.session.transcript("open the", False)
        self.session.transcript("open the mail", False)
        self.assertEqual([task.request for task in self.session.book.open_tasks()], ["open the mail"])
        self.session.transcript("open the mail", True)
        self.assertIsNone(self.session.book.draft)
        self.session.transcript("and then", False)
        self.event("input.text.append", event_id="e1", text="type this")
        self.assertEqual([task.request for task in self.session.book.open_tasks() if task.state == "active"], ["type this"])
        self.assertNotIn("and then", [task.request for task in self.session.book.tasks.values()])
        self.session.interrupt()

    async def test_a_cleared_audio_buffer_drops_the_unfinished_utterance(self):
        self.listen()
        self.session.transcript("open the", False)
        self.event("audio_clear")
        self.assertEqual(self.session.book.open_tasks(), [])
        self.session.interrupt()

    @patch("terra.decide", new_callable=AsyncMock)
    async def test_the_chat_backend_sees_the_open_tasks(self, decide):
        decide.return_value = {"type": "wait"}
        self.session.book.submit("first")
        self.session.book.submit("second")
        self.session.submit("second", registered=True)
        await asyncio.sleep(0.1)
        self.assertNotIn("tasks", decide.await_args.args[2])
        self.assertEqual(decide.await_args.args[2]["task"], "second")
        self.session.interrupt()


class LegacyModelTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        switch = patch.dict("os.environ", {}, clear=True)
        switch.start()
        self.addCleanup(switch.stop)
        self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.latest = screen(1)
        self.session.stream = Mock(close=AsyncMock(), prompt_mode="extended", turns=1)

    async def test_a_model_that_never_sends_task_actions_sees_and_keeps_the_old_behaviour(self):
        self.session.book.submit("first")
        self.session.book.submit("second")
        self.assertEqual([(task.id, task.state) for task in self.session.book.tasks.values()],
                         [(1, "done"), (2, "active")])
        self.assertEqual(self.session.book.context(), "second")
        self.assertEqual(self.session.book.notice(), "")
        self.assertFalse(self.session.book.attention())

    async def test_the_first_task_action_switches_queueing_on(self):
        self.session.confirmed.set()
        self.session.book.submit("first")
        self.session.dispatch({"type": "task", "op": "queue", "text": "later"}, self.session.latest)
        self.assertTrue(self.session.book.engaged)
        self.session.book.submit("second")
        self.assertEqual([(task.id, task.state) for task in self.session.book.open_tasks()],
                         [(3, "active"), (2, "queued"), (1, "queued")])

    async def test_other_prompt_modes_run_no_second_task_system(self):
        self.session.confirmed.set()
        for mode in ("compact",):
            self.session.stream.prompt_mode = mode
            self.session.book.submit("one")
            self.assertEqual(self.session.dispatch({"type": "task", "op": "finish"}, self.session.latest), [])
            self.assertEqual(self.session.book.request(), "one")
            self.assertFalse(self.session.book.engaged)
            self.assertEqual(self.session.book.notice(), "")
