import asyncio
import json
import time
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, Mock, patch

from av import VideoFrame
from PIL import Image

import receipts
import sglang_session
from server import Frame, Session

ROOT = Path(__file__).resolve().parents[1]
RECORDING = ROOT / "tests/replay/fixtures/official-pattern-1"


def screen(color, stamp, received=None, captured=None):
    video = VideoFrame.from_image(Image.new("RGB", (640, 480), color))
    return Frame(video, time.monotonic() if received is None else received, stamp, None, captured)


def result(command_id, status="succeeded", **fields):
    return {"command_id": command_id, "status": status} | fields


class LedgerTests(unittest.TestCase):
    def ledger(self, platform=""):
        return receipts.ReceiptLedger(100.0, platform=platform)

    def issue(self, ledger, name="click", at=110.0, commands=("a",)):
        return ledger.issue(name, [(item, f"computer.{name}") for item in commands], 7, at)

    def test_a_command_is_in_flight_until_its_receipt(self):
        ledger = self.ledger()
        batch = self.issue(ledger, commands=("a", "b"))
        self.assertEqual(ledger.in_flight(), ["a", "b"])
        self.assertEqual(ledger.succeeded([batch.ids]), (False,))
        self.assertEqual(ledger.receive(result("a", timestamp=1.0), 110.2)[0], receipts.ACCEPTED)
        self.assertEqual(ledger.in_flight(), ["b"])
        self.assertEqual(ledger.confirmed_actions(), [])
        ledger.receive(result("b", timestamp=1.1), 110.3)
        self.assertEqual(ledger.confirmed_actions(), ["click"])

    def test_only_success_confirms(self):
        ledger = self.ledger()
        groups = []
        for status, code in (("skipped", "user_input"), ("failed", "capture_failed"), ("interrupted", "review_cancelled")):
            groups.append(self.issue(ledger, commands=(status,)).ids)
            verdict, entry = ledger.receive(result(status, status, code=code), 111.0)
            self.assertEqual((verdict, entry.code, entry.confirmed), (receipts.ACCEPTED, code, False))
        groups.append(self.issue(ledger, commands=("ok",)).ids)
        ledger.receive(result("ok", timestamp=2.0), 111.0)
        self.assertEqual(ledger.succeeded(groups), (False, False, False, True))
        self.assertEqual(ledger.confirmed_actions(), ["click"])

    def test_unknown_duplicate_and_malformed_receipts_are_rejected(self):
        ledger = self.ledger()
        self.issue(ledger)
        self.assertEqual(ledger.receive(result("zzz"), 111.0)[0], receipts.UNKNOWN)
        self.assertEqual(ledger.receive(result("a", 5), 111.0)[0], receipts.INVALID)
        self.assertEqual(ledger.receive({"status": "succeeded"}, 111.0)[0], receipts.INVALID)
        self.assertEqual(ledger.receive(result("a", timestamp=1.0), 111.0)[0], receipts.ACCEPTED)
        verdict, entry = ledger.receive(result("a", "failed", code="late"), 112.0)
        self.assertEqual((verdict, entry.status, entry.code), (receipts.DUPLICATE, "succeeded", None))
        self.assertEqual(ledger.rejected, {"unknown": 1, "duplicate": 1, "invalid": 2})
        self.assertEqual(ledger.round_trips.__len__(), 1)

    def test_issuing_the_same_id_twice_is_refused_and_leaves_no_trace(self):
        ledger = self.ledger()
        self.issue(ledger)
        with self.assertRaises(ValueError):
            self.issue(ledger, commands=("fresh", "a"))
        with self.assertRaises(ValueError):
            self.issue(ledger, commands=("x", "x"))
        self.assertEqual(list(ledger.entries), ["a"])
        self.assertEqual(len(ledger.batches), 1)

    def test_the_ledger_is_bounded_and_keeps_in_flight_commands(self):
        ledger = receipts.ReceiptLedger(0.0, limit=4)
        self.issue(ledger, commands=("keep",))
        for index in range(10):
            name = f"c{index}"
            self.issue(ledger, commands=(name,))
            ledger.receive(result(name, timestamp=1.0), 111.0)
        self.assertEqual(len(ledger.entries), 4)
        self.assertIn("keep", ledger.entries)
        self.assertEqual(ledger.receive(result("c0"), 112.0)[0], receipts.UNKNOWN)
        self.assertEqual(ledger.evicted, 7)
        for index in range(6):
            self.issue(ledger, commands=(f"f{index}",))
        self.assertEqual(len(ledger.in_flight()), 7)
        self.assertEqual(ledger.receive(result("keep", timestamp=1.0), 113.0)[0], receipts.ACCEPTED)
        for index in range(receipts.BATCH_LIMIT + 5):
            ledger.issue("wait", [], None, 1.0)
        self.assertEqual(len(ledger.batches), receipts.BATCH_LIMIT)

    def test_nack_marks_in_flight_commands_but_a_late_receipt_still_counts(self):
        ledger = self.ledger()
        self.issue(ledger, commands=("a", "b"))
        ledger.receive(result("a", timestamp=1.0), 110.1)
        ledger.nack()
        self.assertTrue(ledger.entries["b"].nacked)
        self.assertFalse(ledger.entries["a"].nacked)
        self.assertIn("click in flight (sent 10.000, user took over)", ledger.describe())
        verdict, entry = ledger.receive(result("b", "skipped", code="user_input"), 111.0)
        self.assertEqual((verdict, entry.code), (receipts.ACCEPTED, "user_input"))

    def test_an_unrecognised_status_ends_the_command_as_a_failure(self):
        ledger = self.ledger()
        self.issue(ledger, commands=("a", "b"))
        verdict, entry = ledger.receive(result("a", "cancelled"), 111.0)
        self.assertEqual((verdict, entry.status, entry.code, entry.confirmed), (receipts.ACCEPTED, "failed", "status:cancelled", False))
        verdict, entry = ledger.receive(result("b", "cancelled", code="why"), 111.0)
        self.assertEqual(entry.code, "why")
        self.assertEqual(ledger.in_flight(), [])

    def test_success_time_is_labelled_by_what_the_client_measured(self):
        ledger = self.ledger("macos")
        ledger.issue("click", [("m", "computer.move"), ("c", "computer.click")], 5, 110.0)
        ledger.issue("inspect", [("i", "computer.inspect")], 5, 111.0)
        ledger.receive(result("m", timestamp=10.0), 110.3)
        ledger.receive(result("c", timestamp=10.01), 110.3)
        ledger.receive(result("i", timestamp=10.5), 111.4)
        move, click, inspect = (ledger.entries[name] for name in "mci")
        self.assertEqual((move.timestamp_is, inspect.timestamp_is), ("completed", "started"))
        self.assertIsNotNone(move.completed_at)
        self.assertIsNone(move.started_at)
        self.assertIsNotNone(inspect.started_at)
        self.assertIsNone(inspect.completed_at)
        text = ledger.describe()
        self.assertIn("move ok, completed at", text)
        self.assertIn("inspect ok, started at", text)

    def test_windows_inspect_timestamp_is_the_completion_time(self):
        for platform, meaning in (("macos", "started"), ("windows", "completed"), ("", "completed")):
            ledger = self.ledger(platform)
            ledger.issue("inspect", [("i", "computer.inspect")], 5, 111.0)
            ledger.receive(result("i", timestamp=10.5), 111.4)
            entry = ledger.entries["i"]
            self.assertEqual(entry.timestamp_is, meaning)
            self.assertIsNotNone(getattr(entry, f"{meaning}_at"))
            self.assertIsNone(getattr(entry, "completed_at" if meaning == "started" else "started_at"))
            self.assertIn(f"inspect ok, {meaning} at", ledger.describe())

    def test_missing_or_bad_timestamps_are_marked_unknown_not_invented(self):
        ledger = self.ledger()
        for name, extra in (("none", {}), ("nan", {"timestamp": float("nan")}), ("neg", {"timestamp": -1}), ("text", {"timestamp": "1"}), ("flag", {"timestamp": True})):
            self.issue(ledger, commands=(name,))
            self.assertEqual(ledger.receive(result(name, **extra), 111.0)[0], receipts.ACCEPTED)
            entry = ledger.entries[name]
            self.assertTrue(entry.confirmed)
            self.assertIsNone(entry.client_time_at)
            self.assertIsNone(entry.timestamp_is)
        self.assertFalse(ledger.clock.aligned)
        self.assertEqual(ledger.describe(3).count("time unknown"), 3)

    def test_output_is_kept_when_small_and_summarised_when_large(self):
        ledger = self.ledger()
        for name, output in (("small", {"canvases": []}), ("big", {"rows": "x" * 5000}), ("odd", {1, 2})):
            self.issue(ledger, commands=(name,))
            ledger.receive(result(name, timestamp=1.0, output=output) if name != "odd" else result(name, timestamp=1.0), 111.0)
        self.assertEqual(ledger.entries["small"].output, {"canvases": []})
        self.assertEqual(ledger.entries["big"].output, {"truncated_characters": ledger.entries["big"].output_characters})
        self.assertGreater(ledger.entries["big"].output_characters, receipts.OUTPUT_LIMIT)
        text = ledger.describe(3)
        self.assertIn('output {"canvases":[]}', text)
        self.assertIn("characters", text)
        self.assertNotIn("xxxx", text)

    def test_round_trip_is_unknown_until_measured_and_never_the_generate_time(self):
        ledger = self.ledger()
        self.assertIsNone(ledger.round_trip_bound())
        self.issue(ledger, commands=("a", "b"))
        ledger.receive(result("a", timestamp=1.0), 110.4)
        ledger.receive(result("b", timestamp=1.0), 110.25)
        self.assertAlmostEqual(ledger.round_trip_bound(), 0.25)


class ClockTests(unittest.TestCase):
    def test_client_clock_brackets_the_true_offset(self):
        truth = 37.5
        clock = receipts.ClientClock()
        for sent, delay_out, delay_back in ((10.0, 0.020, 0.030), (20.0, 0.004, 0.012), (30.0, 0.050, 0.001)):
            executed = sent + delay_out
            clock.observe(sent, executed + delay_back, executed - truth)
            self.assertLessEqual(clock.low, truth)
            self.assertGreaterEqual(clock.high, truth)
        self.assertLess(clock.error, 0.016)
        self.assertAlmostEqual(clock.to_session(5.0), 5.0 + truth, delta=0.016)

    def test_client_clock_restarts_when_the_clock_origin_moves(self):
        clock = receipts.ClientClock()
        clock.observe(10.0, 10.1, -20.0)
        clock.observe(11.0, 11.1, -19.0)
        clock.observe(12.0, 12.1, 40.0)
        self.assertAlmostEqual(clock.to_session(40.0), 12.05, delta=0.06)
        self.assertEqual(len(clock.spans), 1)

    def test_capture_time_is_never_after_arrival_and_is_off_by_the_least_transit(self):
        clock = receipts.CaptureClock()
        wall = 3_900_000_000.0
        transits = (0.080, 0.045, 0.060, 0.045, 0.120)
        seen = []
        for index, transit in enumerate(transits):
            captured = wall + index * 0.1
            seen.append((captured, clock.observe(round(captured * 1000), 500.0 + index * 0.1 + transit)))
        for index, (captured, estimate) in enumerate(seen):
            received = 500.0 + index * 0.1 + transits[index]
            self.assertLessEqual(estimate, received)
        last = seen[-1]
        self.assertAlmostEqual(last[1], 500.4 + 0.045, delta=0.0006)

    def test_capture_offsets_expire_with_the_window(self):
        clock = receipts.CaptureClock(window_s=10.0)
        clock.observe(1_000_000, 0.0)
        later = clock.observe(1_001_000, 1.0 + 5.0)
        self.assertAlmostEqual(later, 1.0, delta=0.002)
        slow = clock.observe(1_030_000, 30.5)
        self.assertAlmostEqual(slow, 30.5, delta=0.002)


class RecordedSessionTests(unittest.TestCase):
    @unittest.skipUnless(RECORDING.is_dir(), "Optional reference recording not distributed")
    def test_official_recording_aligns_client_clock_and_stime(self):
        rows = [json.loads(line) for line in (RECORDING / "events.jsonl").read_text().splitlines()]
        start = next(row for row in rows if row["kind"] == "meta" and "ntp_ms_at_start" in row)
        ledger = receipts.ReceiptLedger(0.0)
        capture = receipts.CaptureClock()
        for row in rows:
            if row["kind"] == "frame":
                estimate = capture.observe(row["capture_ntp_ms"], row["t"])
                self.assertLessEqual(estimate, row["t"])
                true = (row["capture_ntp_ms"] - start["ntp_ms_at_start"]) / 1000 + start["t"]
                self.assertLess(abs(estimate - true), 0.25)
            event = row.get("event")
            if row["kind"] == "in" and event["type"] == "computer.commands":
                ids = [(item["command_id"], item["command"]["type"]) for item in event["updates"] if item["op"] == "ready"]
                ledger.issue("click", ids, event["updates"][0]["input_video_capture_ntp_ms"], row["t"])
            elif row["kind"] == "out" and event["type"] == "computer.command.results":
                for item in event["results"]:
                    verdict, entry = ledger.receive(item, row["t"])
                    self.assertEqual(verdict, receipts.ACCEPTED)
                    self.assertEqual(entry.timestamp_is, "completed")
                    self.assertLessEqual(entry.sent_at, entry.client_time_at, entry.command_id)
                    self.assertLessEqual(entry.client_time_at, entry.received_at + 1e-9)
        confirmed = [entry for entry in ledger.entries.values() if entry.confirmed]
        self.assertTrue(confirmed)
        self.assertTrue(ledger.clock.aligned)
        self.assertLess(ledger.clock.error, 0.1)
        self.assertIsNotNone(ledger.round_trip_bound())
        self.assertLess(ledger.round_trip_bound(), 0.1)

    def test_core_receipt_fixture_round_trips_through_the_ledger(self):
        steps = json.loads((ROOT / "core/tests/fixtures/application/protocol.json").read_text())
        ledger = receipts.ReceiptLedger(0.0)
        seen = set()
        for step in steps:
            if step["request"]["op"] != "result":
                continue
            expected = step["expect"]["results"][0]
            ledger.issue("click", [(expected["command_id"], "computer.click")], 1, 1.0)
            verdict, entry = ledger.receive(expected, 1.5)
            self.assertEqual(verdict, receipts.ACCEPTED)
            self.assertEqual(entry.status, expected["status"])
            self.assertEqual(entry.code, expected.get("code"))
            self.assertEqual(entry.client_timestamp, expected.get("timestamp"))
            self.assertEqual(entry.output, expected.get("output"))
            seen.add(entry.status)
        self.assertEqual(seen, {"succeeded", "skipped", "interrupted", "failed"})


class SessionReceiptTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        with patch.dict("os.environ", SD_INTERRUPT="0"):
            self.session = Session(None, "macos")
        self.addAsyncCleanup(self.session.close)
        self.session.channel = Mock(readyState="open")
        self.session.latest = screen("green", 1)

    def event(self, kind, **values):
        self.session.receive(json.dumps(dict(type=kind, **values)))

    def commands(self):
        return [update for call in self.session.channel.send.call_args_list
                for update in json.loads(call.args[0]).get("updates", []) if update.get("op") == "ready"]

    async def until(self, condition, seconds=3):
        end = time.monotonic() + seconds
        while not condition():
            self.assertLess(time.monotonic(), end)
            await asyncio.sleep(0.005)

    async def drive(self, outcome, *, generate=0.3, delay=0.05, replies=({"type": "click", "x": 50, "y": 40},)):
        turns = []
        queue = iter(replies)

        async def step(turn, task, reply):
            turns.append(turn)
            await asyncio.sleep(0.01)
            return next(queue, {"type": "wait"}), generate

        self.session.stream = Mock(close=AsyncMock(), step=step, profile_name="qwen3_omni")
        self.session.submit("go")
        await self.until(lambda: len(self.commands()) >= 2)
        sent = self.commands()
        await asyncio.sleep(delay)
        self.event("computer.command.results", results=[outcome(index, item["command_id"]) for index, item in enumerate(sent)])
        await asyncio.sleep(0.01)
        self.session.latest = screen("blue", 2)
        await self.until(lambda: len(turns) >= 2)
        self.session.interrupt()
        return turns, sent

    async def test_a_failed_click_is_not_a_confirmed_command(self):
        turns, _ = await self.drive(lambda index, name: result(name, "succeeded", timestamp=1.0) if index == 0
                                    else result(name, "failed", code="capture_failed"))
        self.assertEqual(turns[1].confirmed_commands, [])
        self.assertEqual(turns[1].succeeded, (False,))
        self.assertIn("click failed capture_failed", turns[1].command_receipts)
        self.assertEqual(self.session.history[-1:], [{"type": "click", "x": 50, "y": 40}])

    async def test_a_successful_click_is_confirmed_with_its_execution_time(self):
        turns, sent = await self.drive(lambda index, name: result(name, "succeeded", timestamp=1.0 + index * 0.001))
        self.assertEqual(turns[1].confirmed_commands, ["click"])
        self.assertEqual(turns[1].succeeded, (True,))
        self.assertIn("move ok, completed at", turns[1].command_receipts)
        self.assertIn("click ok, completed at", turns[1].command_receipts)
        entry = self.session.receipts.entries[sent[1]["command_id"]]
        self.assertAlmostEqual(entry.client_time_at, entry.received_at, delta=0.1)
        self.assertEqual(entry.frame_stamp, 1)
        block = sglang_session.format_clock_block(turns[1])
        self.assertIn("Confirmed commands: click\n", block)
        self.assertIn("Command receipts: move ok, completed at", block)

    async def test_a_success_without_a_timestamp_is_confirmed_but_its_time_is_unknown(self):
        turns, _ = await self.drive(lambda index, name: result(name))
        self.assertEqual(turns[1].confirmed_commands, ["click"])
        self.assertIn("click ok, time unknown", turns[1].command_receipts)

    async def test_round_trip_comes_from_receipts_not_from_generation(self):
        turns, _ = await self.drive(lambda index, name: result(name, timestamp=1.0), generate=0.3, delay=0.05)
        self.assertIsNone(turns[0].rtt_s)
        self.assertIn("Round-trip time: unknown\n", sglang_session.format_clock_block(turns[0]))
        self.assertGreaterEqual(turns[1].rtt_s, 0.04)
        self.assertLess(turns[1].rtt_s, 0.25)
        self.assertEqual(turns[1].rtt_note, "upper bound")
        self.assertRegex(sglang_session.format_clock_block(turns[1]), r"Round-trip time: 0\.\d{3} \(upper bound\)\n")

    async def test_frame_time_is_the_capture_time_when_there_is_one(self):
        now = time.monotonic()
        self.session.latest = screen("green", 1, received=now, captured=now - 0.2)
        turns, _ = await self.drive(lambda index, name: result(name, timestamp=1.0))
        self.assertAlmostEqual(turns[0].frame_time_s, now - 0.2 - self.session.started_at, places=6)
        self.assertEqual(turns[0].frame_time_note, "")

    async def test_frame_time_says_arrival_when_no_capture_time_is_known(self):
        now = time.monotonic()
        self.session.latest = screen("green", 1, received=now)
        turns, _ = await self.drive(lambda index, name: result(name, timestamp=1.0))
        self.assertAlmostEqual(turns[0].frame_time_s, now - self.session.started_at, places=6)
        self.assertIn(f"Frame time: {turns[0].frame_time_s:.3f} (arrival time)\n", sglang_session.format_clock_block(turns[0]))

    async def test_unknown_and_repeated_receipts_change_nothing(self):
        updates = self.session.dispatch({"type": "click", "x": 1, "y": 2}, self.session.latest)
        ids = [update["command_id"] for update in updates]
        self.event("computer.command.results", results=[result("ghost", timestamp=1.0)])
        self.assertEqual(self.session.pending_receipt, "")
        self.assertEqual(self.session.pending, set(ids))
        self.assertFalse(self.session.acked.is_set())
        self.event("computer.command.results", results=[result(ids[0], timestamp=1.0), result(ids[1], timestamp=1.0)])
        self.assertTrue(self.session.acked.is_set())
        before = self.session.pending_receipt
        self.event("computer.command.results", results=[result(ids[0], "failed", code="late")])
        self.assertEqual(self.session.pending_receipt, before)
        self.assertEqual(self.session.receipts.succeeded(self.session.unreported), (True,))
        self.assertEqual(self.session.receipts.rejected["unknown"], 1)
        self.assertEqual(self.session.receipts.rejected["duplicate"], 1)

    async def test_a_takeover_leaves_the_commands_in_flight_and_visible(self):
        updates = self.session.dispatch({"type": "click", "x": 1, "y": 2}, self.session.latest)
        self.event("computer.input.nack", nack="NACK user-input", held_modifiers=[])
        self.assertEqual(self.session.pending, set())
        self.assertEqual(self.session.receipts.in_flight(), [update["command_id"] for update in updates])
        self.assertIn("in flight", self.session.receipts.describe())
        self.assertIn("user took over", self.session.receipts.describe())
        self.assertEqual(self.session.receipts.succeeded(self.session.unreported), (False,))

    async def test_malformed_receipt_events_still_fail_the_session(self):
        self.event("computer.command.results", results=[{"status": "succeeded"}])
        self.assertTrue(self.session.finished)
        errors = [json.loads(call.args[0]) for call in self.session.channel.send.call_args_list]
        self.assertEqual(errors[-1]["error"]["message"], "Invalid SD control event")

    async def test_an_unrecognised_status_still_releases_pending_and_interrupts(self):
        self.session.interruptible = True
        updates = self.session.dispatch({"type": "click", "x": 1, "y": 2}, self.session.latest)
        ids = [update["command_id"] for update in updates]
        with patch.object(self.session, "interrupt") as interrupt:
            self.event("computer.command.results", results=[result(item, "cancelled") for item in ids])
        self.assertTrue(interrupt.called)
        self.assertEqual(self.session.pending, set())
        self.assertTrue(self.session.acked.is_set())
        self.assertEqual(self.session.receipts.succeeded(self.session.unreported), (False,))

    async def test_a_windows_session_reads_inspect_time_as_completion(self):
        for platform, meaning in (("macos", "started"), ("windows", "completed")):
            session = Session(None, platform)
            self.addAsyncCleanup(session.close)
            session.channel = Mock(readyState="open")
            session.latest = screen("green", 1)
            updates = session.dispatch({"type": "inspect"}, session.latest)
            session.receive(json.dumps({"type": "computer.command.results", "held_modifiers": [],
                                        "results": [result(updates[0]["command_id"], timestamp=2.0)]}))
            self.assertEqual(session.receipts.entries[updates[0]["command_id"]].timestamp_is, meaning, platform)
            self.assertIn(f"inspect ok, {meaning} at", session.receipts.describe())

    async def test_a_failed_inspect_receipt_cancels_the_wait_for_the_detail_frame(self):
        for status, extra in (("failed", {"code": "capture_failed"}), ("cancelled", {}), ("succeeded", {"timestamp": 1.0})):
            session = Session(None, "windows")
            self.addAsyncCleanup(session.close)
            session.channel = Mock(readyState="open")
            session.latest = screen("green", 1)
            updates = session.dispatch({"type": "inspect"}, session.latest)
            self.assertEqual(session.inspect_command_id, updates[0]["command_id"])
            with patch.object(session, "interrupt"):
                session.receive(json.dumps({"type": "computer.command.results", "held_modifiers": [],
                                            "results": [result(updates[0]["command_id"], status, **extra)]}))
            self.assertEqual(session.inspect_command_id is None, status != "succeeded", status)
            self.assertTrue(session.pending_changed.is_set())

    async def test_frames_carry_capture_time_by_keyword(self):
        self.assertEqual(Frame.__dataclass_fields__["captured"].default, None)
        frame = Frame(VideoFrame.from_image(Image.new("RGB", (4, 4))), 5.0, 9, captured=4.5)
        self.assertEqual((frame.received, frame.stamp, frame.view_info, frame.captured), (5.0, 9, None, 4.5))

    async def test_pending_and_acked_keep_driving_the_wait(self):
        updates = self.session.dispatch({"type": "click", "x": 1, "y": 2}, self.session.latest)
        ids = [update["command_id"] for update in updates]
        self.assertEqual(self.session.pending, set(ids))
        self.assertFalse(self.session.acked.is_set())
        self.event("computer.command.results", results=[result(ids[0], timestamp=1.0)])
        self.assertFalse(self.session.acked.is_set())
        self.event("computer.command.results", results=[result(ids[1], timestamp=1.0)])
        self.assertTrue(self.session.acked.is_set())
        self.assertGreater(self.session.acked_at, 0)


if __name__ == "__main__":
    unittest.main()
