import itertools
import sys
import threading
import unittest
import uuid
from pathlib import Path
from types import SimpleNamespace

from capabilities import Capabilities
import sglang_session
import terra
from server import Reply



def identity(action):
    return action


class Collector:
    def __init__(self):
        self.deltas = []
        self.actions = []

    def preview(self, action, added):
        self.deltas.append((action["type"], added))

    def add(self, action):
        self.actions.append(action)


def stream(chunks, multiple):
    listener = Collector()
    reader = sglang_session.ReplyReader(multiple, identity, listener)
    shown = ""
    for chunk in chunks:
        shown += chunk
        reader.feed(shown)
    reader.close()
    return listener


def typed_text(listener):
    return "".join(added for _, added in listener.deltas)


def final_text(listener):
    return "".join(action["text"] for action in listener.actions if action["type"] in ("text", "say", "label"))


class LiteralTextContract(unittest.TestCase):
    def test_one_separator_space_then_the_text_verbatim(self):
        cases = {
            "text hello": "hello",
            "text     print(1)  ": "    print(1)  ",
            "text  ": " ",
            "text    ": "   ",
            "text a  b": "a  b",
            "TEXT Mixed Case ": "Mixed Case ",
            "  text  indented after leading blanks": " indented after leading blanks",
            "text 日本語  ": "日本語  ",
        }
        for reply, expected in cases.items():
            for parse in (sglang_session.parse_model_reply, sglang_session.parse_compact_action):
                with self.subTest(reply=reply, parse=parse.__name__):
                    self.assertEqual(parse(reply), {"type": "text", "text": expected})

    def test_the_literal_ends_at_the_line_end(self):
        cases = {
            "text a  \nclick 1 2": "a  ",
            "text a  \r\nclick 1 2": "a  ",
            "text a  \r": "a  ",
            "text a\r\r\n": "a\r",
            "\n\ntext  a \n": " a ",
        }
        for reply, expected in cases.items():
            with self.subTest(reply=reply):
                self.assertEqual(sglang_session.parse_model_reply(reply), {"type": "text", "text": expected})

    def test_a_fenced_reply_keeps_its_spaces(self):
        self.assertEqual(sglang_session.parse_model_reply("```\ntext   x  \n```"), {"type": "text", "text": "  x  "})

    def test_braces_and_json_stay_literal_or_structured(self):
        self.assertEqual(sglang_session.parse_model_reply('text   {"type":"finish"}  '),
                         {"type": "text", "text": '  {"type":"finish"}  '})
        self.assertEqual(sglang_session.parse_model_reply("text ${a}${b}  "), {"type": "text", "text": "${a}${b}  "})
        self.assertEqual(sglang_session.parse_model_reply('{"type":"text","text":"  x  "}'), {"type": "text", "text": "  x  "})
        self.assertEqual(sglang_session.parse_model_reply(' {"type":"wait"} \n'), {"type": "wait"})

    def test_say_and_label_follow_the_same_contract(self):
        self.assertEqual(sglang_session.parse_model_reply("say   hi  "), {"type": "say", "text": "  hi  "})
        self.assertEqual(sglang_session.parse_model_reply("label 100  200   hi  "),
                         {"type": "label", "x": 100, "y": 200, "text": "  hi  "})
        self.assertEqual(sglang_session.parse_model_reply("label 100 200 a b\r\n"),
                         {"type": "label", "x": 100, "y": 200, "text": "a b"})

    def test_an_empty_literal_is_not_an_action(self):
        for reply in ("text", "text ", "say ", "say   ", "label 1 2 ", "label 1 2   ", "text\tx"):
            with self.subTest(reply=reply):
                self.assertIsNone(sglang_session.parse_compact_action(reply))
                with self.assertRaises(ValueError):
                    sglang_session.parse_model_reply(reply)

    def test_other_actions_still_ignore_surrounding_blanks(self):
        self.assertEqual(sglang_session.parse_model_reply("  click  1   2  \r\n"),
                         {"type": "click", "x": 1, "y": 2, "button": "left"})
        self.assertEqual(sglang_session.parse_model_reply("press  ENTER  "), {"type": "press", "key": "ENTER"})
        self.assertEqual(sglang_session.parse_model_reply(" wait \n"), {"type": "wait"})

    def test_the_command_carries_the_exact_text(self):
        action = sglang_session.parse_model_reply("text     print(1)  ")
        self.assertEqual(terra.commands(action, (1000, 1000)), [{"type": "computer.text", "text": "    print(1)  "}])


class StreamedDeltasMatchTheFinalText(unittest.TestCase):
    REPLIES = [
        "text     print(1)  ",
        "text     print(1)  \n",
        "text  \n",
        "text  x",
        "text a  b  \r\n",
        "text a\r",
        "text {\"type\":\"finish\"}  ",
        "text 日本語  末尾  ",
        "label 10 20   hello  ",
    ]
    MULTI = [
        "text     if x:  \r\npress ENTER\ntext         pass  \r\n",
        "text  a \ntext  b \ntext   c ",
        "click 1 2\ntext   tail  \nwait",
        "text   one  \r\ntext two  \r\nclick 3 4",
    ]

    def splits(self, reply, cuts):
        points = [0, *cuts, len(reply)]
        return [reply[start:end] for start, end in zip(points, points[1:])]

    def check(self, reply, multiple, chunks):
        listener = stream(chunks, multiple)
        with self.subTest(reply=reply, multiple=multiple, chunks=chunks):
            self.assertEqual(typed_text(listener), final_text(listener))
            self.assertTrue(final_text(listener))

    def test_every_single_cut_of_a_single_line_reply(self):
        for reply in self.REPLIES:
            for multiple in (False, True):
                for cut in range(len(reply) + 1):
                    self.check(reply, multiple, self.splits(reply, [cut]))

    def test_every_pair_of_cuts_of_a_single_line_reply(self):
        for reply in self.REPLIES[:3] + self.REPLIES[4:6]:
            for multiple in (False, True):
                for cuts in itertools.combinations(range(1, len(reply)), 2):
                    self.check(reply, multiple, self.splits(reply, cuts))

    def test_one_character_at_a_time(self):
        for reply in self.REPLIES:
            for multiple in (False, True):
                self.check(reply, multiple, list(reply))

    def test_each_line_of_an_extended_reply_is_typed_exactly(self):
        for reply in self.MULTI:
            expected = final_text(stream([reply], True))
            for cuts in itertools.chain([()], ((cut,) for cut in range(1, len(reply))),
                                         itertools.combinations(range(1, len(reply)), 2)):
                listener = stream(self.splits(reply, cuts), True)
                with self.subTest(reply=reply, cuts=cuts):
                    self.assertEqual(typed_text(listener), expected)
                    self.assertEqual(final_text(listener), expected)

    def test_blanks_arriving_last_are_still_typed(self):
        listener = stream(["text abc", "  "], True)
        self.assertEqual(listener.deltas, [("text", "abc"), ("text", "  ")])
        self.assertEqual(listener.actions, [{"type": "text", "text": "abc  "}])

    def test_the_first_delta_keeps_the_indentation(self):
        listener = stream(["text ", "    ", "print(1)  "], False)
        self.assertEqual(listener.deltas, [("text", "    print(1)  ")])

    def test_a_carriage_return_waits_for_its_line_feed(self):
        reader = sglang_session.ReplyReader(True, identity, Collector())
        reader.feed("text abc\r")
        self.assertEqual(reader.listener.deltas, [("text", "abc")])
        reader.feed("text abc\r\ntext d")
        reader.close()
        self.assertEqual(typed_text(reader.listener), "abcd")


class FakeSession:
    def __init__(self):
        self.confirmed = threading.Event()
        self.confirmed.set()
        self.draft = None
        self.history = []
        self.updates = []
        self.capabilities = Capabilities.unrestricted()

    def screen_changed(self, frame):
        return False

    def judge(self, action, frame):
        return "run"

    def send_batch(self, updates):
        self.updates += updates

    def drop_draft(self):
        self.draft = None

    def dispatch(self, action, frame):
        updates = []
        for command in terra.commands(action, frame.size):
            command_id, self.draft = self.draft or uuid.uuid4().hex, None
            updates.append({"op": "ready", "command_id": command_id, "command": command})
        return updates


class TheClientReceivesWhatReadyCarries(unittest.TestCase):
    def run_reply(self, chunks):
        session = FakeSession()
        reply = Reply(session, SimpleNamespace(stamp=1, size=(1000, 1000)))
        reader = sglang_session.ReplyReader(True, identity, reply)
        shown = ""
        for chunk in chunks:
            shown += chunk
            reader.feed(shown)
        reader.close()
        reply.flush()
        return session.updates

    def test_the_deltas_add_up_to_the_ready_text(self):
        reply = "text     print(1)  \r\n"
        for cut in range(len(reply) + 1):
            with self.subTest(cut=cut):
                updates = self.run_reply([reply[:cut], reply[cut:]])
                appended = "".join(update["append"] for update in updates if update["op"] == "delta")
                ready, = (update for update in updates if update["op"] == "ready")
                self.assertEqual(ready["command"], {"type": "computer.text", "text": "    print(1)  "})
                self.assertEqual(appended, "    print(1)  ")
                self.assertEqual([update["op"] for update in updates][::len(updates) - 1], ["begin", "ready"])


class BlankTextIsNotARepeat(unittest.TestCase):
    def test_spaces_after_other_text_are_typed(self):
        session = SimpleNamespace(history=[{"type": "text", "text": "foo"}])
        reply = Reply(session, None)
        self.assertFalse(reply.may_repeat({"type": "text", "text": "   "}))
        self.assertFalse(reply.may_repeat({"type": "text", "text": "foo "}))
        self.assertTrue(reply.may_repeat({"type": "text", "text": "fo"}))


class InterruptedSummaryKeepsWhatWasTyped(unittest.TestCase):
    def summary(self, typed, draft=True):
        reply = Reply(SimpleNamespace(draft=draft), None)
        reply.typed = typed
        return reply.stop()

    def test_the_tail_includes_blanks(self):
        self.assertEqual(self.summary("    print(1) "), 'Commands sent: 0. The text being written stopped after "    print(1)"')
        self.assertEqual(self.summary("Every  "), 'Commands sent: 0. The text being written stopped after "Every "')

    def test_blank_text_is_not_reported(self):
        self.assertEqual(self.summary("     "), "Commands sent: 0.")
        self.assertEqual(self.summary("a"), "Commands sent: 0.")

    def test_nothing_is_reported_without_a_draft(self):
        self.assertEqual(self.summary("abc", draft=False), "Commands sent: 0.")


if __name__ == "__main__":
    unittest.main()
