import asyncio
import json
import unittest
from unittest.mock import AsyncMock, Mock, patch

import scheduler
import sglang_session
from server import ServerState, Session
from test_gateway import FakeResponse, screen


class SchedulerTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.latest = screen("green", 1)
        self.session.watch_heartbeat_s = 10.0
        self.session.quiet_wake_s = 0.02

    def listen(self, *actions):
        replies = iter(actions)
        turns = []

        async def step(turn, task, reply):
            turns.append(turn)
            return next(replies, {"type": "wait"}), 0.0

        self.session.stream = Mock(close=AsyncMock(), step=step, profile_name="qwen3_omni")
        return turns

    def event(self, kind, **values):
        self.session.receive(json.dumps(dict(type=kind, **values)))

    def events(self):
        return [json.loads(call.args[0]) for call in self.session.channel.send.call_args_list]

    async def feed(self, count, *, color="green", first=2, gap=0.03):
        for stamp in range(first, first + count):
            self.session.latest = screen(color, stamp)
            await asyncio.sleep(gap)

    async def test_a_new_frame_of_an_unchanged_screen_wakes_the_model(self):
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.1)
        self.assertEqual((len(turns), self.session.state), (1, ServerState.WATCHING))
        self.session.latest = screen("green", 2)
        await asyncio.sleep(0.1)
        self.assertEqual(len(turns), 2)
        self.assertEqual((turns[1].capture_ntp_ms, turns[1].unchanged), (2, True))
        self.assertFalse(turns[0].unchanged)
        self.session.interrupt()

    async def test_no_new_frame_means_no_wake_before_the_heartbeat(self):
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.4)
        self.assertEqual(len(turns), 1)
        self.session.interrupt()

    async def test_a_changed_screen_wakes_at_once_with_its_picture(self):
        self.session.quiet_wake_s = 30
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.1)
        self.session.latest = screen("white", 2)
        await asyncio.sleep(0.1)
        self.assertEqual((len(turns), turns[1].capture_ntp_ms, turns[1].unchanged), (2, 2, False))
        self.session.interrupt()

    async def test_quiet_frames_come_no_faster_than_the_quiet_interval(self):
        self.session.quiet_wake_s = 0.1
        turns = self.listen()
        self.session.submit("watch")
        started = asyncio.get_running_loop().time()
        await self.feed(60, gap=0.005)
        elapsed = asyncio.get_running_loop().time() - started
        self.assertTrue(2 <= len(turns) <= elapsed / 0.1 + 2, (len(turns), elapsed))
        self.session.interrupt()

    async def test_the_quiet_interval_counts_from_the_end_of_the_last_reply(self):
        self.session.quiet_wake_s = 0.15
        stamps = []

        async def step(turn, task, reply):
            stamps.append(asyncio.get_running_loop().time())
            await asyncio.sleep(0.2)
            return {"type": "wait"}, 0.2

        self.session.stream = Mock(close=AsyncMock(), step=step, profile_name="qwen3_omni")
        self.session.submit("watch")
        await self.feed(40, gap=0.01)
        self.assertGreaterEqual(len(stamps), 2)
        gaps = [after - before for before, after in zip(stamps, stamps[1:])]
        self.assertTrue(all(gap >= 0.2 + 0.15 - 0.03 for gap in gaps), gaps)
        self.session.interrupt()

    async def test_a_chat_backend_is_not_woken_by_quiet_frames(self):
        self.session.stream = None
        decide = AsyncMock(return_value={"type": "wait"})
        with patch("terra.decide", decide):
            self.session.submit("watch")
            await self.feed(15)
            self.assertEqual(decide.await_count, 1)
            self.session.latest = screen("white", 99)
            await asyncio.sleep(0.1)
            self.assertEqual(decide.await_count, 2)
            self.session.interrupt()

    async def test_quiet_frames_do_not_use_up_the_step_budget(self):
        self.session.max_steps = 3
        turns = self.listen()
        self.session.submit("watch")
        await self.feed(12)
        self.assertGreaterEqual(len(turns), 10)
        self.assertFalse(self.session.finished)
        self.assertEqual(self.session.state, ServerState.WATCHING)
        self.session.interrupt()

    async def test_changing_screens_still_use_up_the_step_budget(self):
        self.session.max_steps = 3
        turns = self.listen()
        self.session.submit("watch")
        for stamp, color in enumerate(["white", "green", "white", "green", "white", "green"], 2):
            self.session.latest = screen(color, stamp)
            await asyncio.sleep(0.03)
        self.assertEqual(len(turns), 4)
        self.assertEqual(self.session.state, ServerState.IDLE)
        self.assertFalse(self.session.finished)

    async def test_a_long_quiet_stretch_ends_with_the_session_idle(self):
        self.session.quiet_idle_s = 0.15
        turns = self.listen()
        self.session.submit("watch")
        await self.feed(15)
        self.assertEqual(self.session.state, ServerState.IDLE)
        self.assertFalse(self.session.finished)
        self.assertTrue(self.session.worker is None or self.session.worker.done())
        woken = len(turns)
        await self.feed(3, first=40)
        self.assertEqual(len(turns), woken)

    async def test_the_quiet_time_runs_out_even_when_no_frame_arrives(self):
        self.session.quiet_idle_s = 0.1
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.4)
        self.assertEqual(len(turns), 1)
        self.assertEqual(self.session.state, ServerState.IDLE)

    async def test_quiet_time_does_not_end_a_session_with_no_step_limit(self):
        self.session.max_steps = 0
        self.session.quiet_idle_s = 0.05
        turns = self.listen()
        self.session.submit("watch")
        await self.feed(10)
        self.assertGreaterEqual(len(turns), 8)
        self.assertEqual(self.session.state, ServerState.WATCHING)
        self.session.interrupt()

    async def test_acting_starts_the_quiet_time_again(self):
        self.session.quiet_idle_s = 0.3
        click = {"type": "click", "x": 5, "y": 6}
        turns = self.listen(click)
        self.session.submit("watch")
        await asyncio.sleep(0.05)
        loop = asyncio.get_running_loop()
        for update in self.events()[0]["updates"]:
            self.event("computer.command.results", results=[{"command_id": update["command_id"], "status": "succeeded"}])
        acted = loop.time()
        stamp = 2
        while self.session.state != ServerState.IDLE and loop.time() - acted < 3:
            self.session.latest = screen("green", stamp)
            stamp += 1
            await asyncio.sleep(0.02)
        self.assertEqual(self.session.state, ServerState.IDLE)
        self.assertGreaterEqual(loop.time() - acted, 0.3 - 0.05)
        self.assertGreaterEqual(len(turns), 3)

    async def test_audio_wakes_with_the_newest_frame_and_without_a_second_picture(self):
        self.session.quiet_wake_s = 30
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.1)
        self.session.latest = screen("green", 7)
        self.session.push_audio_pcm(bytes(3200))
        await asyncio.sleep(0.1)
        self.assertEqual(len(turns), 2)
        self.assertEqual((turns[1].capture_ntp_ms, turns[1].unchanged, len(turns[1].audio_pcm)), (7, True, 3200))
        self.session.interrupt()

    async def test_typed_text_wakes_with_the_newest_frame(self):
        self.session.quiet_wake_s = 30
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.1)
        self.session.latest = screen("green", 8)
        self.event("input.text.append", text="now click", event_id="t")
        await asyncio.sleep(0.1)
        self.assertEqual(turns[-1].capture_ntp_ms, 8)
        self.assertEqual(turns[-1].user_text, "now click")
        self.session.interrupt()

    async def test_a_repeated_action_waits_for_a_change_not_for_frames(self):
        click = {"type": "click", "x": 5, "y": 6}
        turns = self.listen(click, click)
        self.session.submit("watch")
        await asyncio.sleep(0.05)
        for update in self.events()[0]["updates"]:
            self.event("computer.command.results", results=[{"command_id": update["command_id"], "status": "succeeded"}])
        await asyncio.sleep(0.05)
        self.session.latest = screen("green", 2)
        await asyncio.sleep(0.1)
        self.assertEqual(len(turns), 2)
        await self.feed(10, first=3)
        self.assertEqual(len(turns), 2)
        self.assertEqual(self.session.state, ServerState.WATCHING)
        self.session.latest = screen("white", 30)
        await asyncio.sleep(0.1)
        self.assertEqual(len(turns), 3)
        self.session.interrupt()

    async def test_the_heartbeat_only_asks_for_a_keyframe_and_never_acts_on_an_old_frame(self):
        self.session.watch_heartbeat_s = 0.05
        self.session.request_video_refresh = AsyncMock()
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.4)
        self.assertEqual(len(turns), 1)
        self.assertGreaterEqual(self.session.request_video_refresh.await_count, 3)
        self.assertEqual(self.session.state, ServerState.WATCHING)
        self.session.latest = screen("green", 9)
        await asyncio.sleep(0.1)
        self.assertEqual((len(turns), turns[1].capture_ntp_ms), (2, 9))
        self.session.interrupt()

    async def test_an_old_frame_never_starts_a_new_action_without_a_heartbeat_frame(self):
        self.session.watch_heartbeat_s = 0.02
        self.session.request_video_refresh = AsyncMock()
        click = {"type": "click", "x": 5, "y": 6}
        turns = self.listen(click, {"type": "wait"}, click)
        self.session.submit("watch")
        await asyncio.sleep(0.05)
        for update in self.events()[0]["updates"]:
            self.event("computer.command.results", results=[{"command_id": update["command_id"], "status": "succeeded"}])
        self.session.latest = screen("green", 2)
        await asyncio.sleep(0.2)
        sent = len([event for event in self.events() if event["type"] == "computer.commands"])
        await asyncio.sleep(0.3)
        self.assertEqual(len([event for event in self.events() if event["type"] == "computer.commands"]), sent)
        self.assertEqual(len(turns), 2)
        self.session.interrupt()

    async def test_takeover_while_watching_waits_for_a_frame_after_it(self):
        turns = self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.1)
        self.event("computer.input.nack")
        await asyncio.sleep(0.1)
        self.assertEqual(len(turns), 1)
        self.session.latest = screen("green", 5)
        await asyncio.sleep(0.15)
        self.assertGreaterEqual(len(turns), 2)
        self.assertEqual(turns[1].capture_ntp_ms, 5)
        self.session.interrupt()

    async def test_a_session_that_ends_stops_watching(self):
        self.listen()
        self.session.submit("watch")
        await asyncio.sleep(0.1)
        self.event("session.close")
        await asyncio.sleep(0.05)
        self.assertTrue(self.session.finished)

    async def test_thumbnails_are_made_once_per_frame(self):
        frame = screen("green", 1)
        self.assertIs(frame.thumbnail(), frame.thumbnail())
        self.assertFalse(self.session.moved(frame, screen("green", 2)))
        self.assertTrue(self.session.moved(frame, screen("white", 3)))

    async def test_watch_returns_when_the_session_has_finished(self):
        self.session.finished = True
        previous = self.session.latest
        watched = await scheduler.watch(self.session, previous, previous)
        self.assertEqual((watched.frame, watched.same), (previous, True))


class StreamPictureTests(unittest.IsolatedAsyncioTestCase):
    def stream(self):
        self.requests = []

        def post(url, json=None, allow_redirects=False):
            if url.endswith("/open_session"):
                return FakeResponse({"session_id": f"s{len(self.requests)}", "success": True})
            self.requests.append(json)
            return FakeResponse({"text": "wait", "meta_info": {"id": f"r{len(self.requests)}"}})

        return sglang_session.SglangStreamSession(Mock(post=post), "macos")

    def turn(self, stamp, **fields):
        return sglang_session.TurnInput(
            monotonic_s=1.0, frame_time_s=1.0, rtt_s=0.0, held_modifiers=[], confirmed_commands=[],
            image=screen("green", stamp).video.to_image(), image_size=(640, 480), capture_ntp_ms=stamp, **fields)

    async def test_an_unchanged_screen_costs_no_picture_but_keeps_its_new_time(self):
        stream = self.stream()
        await stream.step(self.turn(10), "task")
        await stream.step(self.turn(20, unchanged=True), "task")
        await stream.step(self.turn(30), "task")
        self.assertEqual(["image_data" in request for request in self.requests], [True, False, True])
        self.assertNotIn("[VISION]", self.requests[1]["text"])
        self.assertEqual(stream.sent_stamp, 30)

    async def test_a_new_session_gets_the_picture_even_when_the_screen_is_unchanged(self):
        stream = self.stream()
        await stream.step(self.turn(10), "task")
        stream.sent_stamp = 0
        await stream.step(self.turn(20, unchanged=True), "task")
        self.assertIn("image_data", self.requests[1])

    async def test_a_picture_is_kept_while_a_compaction_is_catching_up(self):
        stream = self.stream()
        await stream.step(self.turn(10), "task")
        stream.compaction_task = Mock()
        self.assertFalse(stream.image_known(self.turn(20, unchanged=True)))
        self.assertTrue(stream.image_known(self.turn(10)))
        stream.compaction_task = None
        stream.ready_session = {"session_id": "x"}
        self.assertFalse(stream.image_known(self.turn(20, unchanged=True)))


if __name__ == "__main__":
    unittest.main()
