import itertools
import sys
import threading
import unittest
import uuid
from pathlib import Path
from types import SimpleNamespace

from capabilities import Capabilities
import official_dsl
import sglang_session
from server import Reply



class Collector:
    def __init__(self):
        self.deltas = []
        self.actions = []

    def preview(self, action, added):
        self.deltas.append((action["type"], added))

    def add(self, action):
        self.actions.append(action)


def stream(chunks):
    listener = Collector()
    reader = sglang_session.ReplyReader(listener)
    shown = ""
    for chunk in chunks:
        shown += chunk
        reader.feed(shown)
    reader.close()
    return listener


def typed_text(listener):
    return "".join(added for _, added in listener.deltas)


def final_text(listener):
    return "".join(action["text"] for action in listener.actions if action["type"] == "text")


def texts(reply):
    return [action["text"] for action in stream([reply]).actions if action["type"] == "text"]


class LiteralTextContract(unittest.TestCase):
    def test_one_separator_then_the_text_verbatim(self):
        cases = {
            "text hello": "hello",
            "text     print(1)  ": "    print(1)  ",
            "text  ": " ",
            "text    ": "   ",
            "text a  b": "a  b",
            "  text  indented after leading blanks": " indented after leading blanks",
            "text\thello": "hello",
            "text 日本語  ": "日本語  ",
            'text   {"type":"finish"}  ': '  {"type":"finish"}  ',
            "text ${a}${b}  ": "${a}${b}  ",
        }
        for reply, expected in cases.items():
            with self.subTest(reply=reply):
                self.assertEqual(texts(reply), [expected])

    def test_the_literal_ends_at_the_line_end(self):
        cases = {
            "text a  \nclick": "a  ",
            "text a  \r\nclick": "a  ",
            "text a  \r": "a  ",
            "text a\r\r\n": "a\r",
            "\n\ntext  a \n": " a ",
        }
        for reply, expected in cases.items():
            with self.subTest(reply=reply):
                self.assertEqual(texts(reply), [expected])

    def test_an_empty_literal_is_not_an_action(self):
        for reply in ("text", "text ", "TEXT Mixed Case"):
            with self.subTest(reply=reply):
                self.assertEqual(stream([reply]).actions, [])

    def test_the_command_carries_the_exact_text(self):
        action, = stream(["text     print(1)  "]).actions
        self.assertEqual(official_dsl.wire(action, (1000, 1000)), [{"type": "computer.text", "text": "    print(1)  "}])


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
    ]
    MULTI = [
        "text     if x:  \r\nenter\ntext         pass  \r\n",
        "text  a \ntext  b \ntext   c ",
        "move1,2\nclick\ntext   tail  \n",
        "text   one  \r\ntext two  \r\nclick",
    ]

    def splits(self, reply, cuts):
        points = [0, *cuts, len(reply)]
        return [reply[start:end] for start, end in zip(points, points[1:])]

    def check(self, reply, chunks):
        listener = stream(chunks)
        with self.subTest(reply=reply, chunks=chunks):
            self.assertEqual(typed_text(listener), final_text(listener))
            self.assertTrue(final_text(listener))

    def test_every_single_cut_of_a_single_line_reply(self):
        for reply in self.REPLIES:
            for cut in range(len(reply) + 1):
                self.check(reply, self.splits(reply, [cut]))

    def test_every_pair_of_cuts_of_a_single_line_reply(self):
        for reply in self.REPLIES[:3] + self.REPLIES[4:6]:
            for cuts in itertools.combinations(range(1, len(reply)), 2):
                self.check(reply, self.splits(reply, cuts))

    def test_one_character_at_a_time(self):
        for reply in self.REPLIES:
            self.check(reply, list(reply))

    def test_each_line_of_a_reply_is_typed_exactly(self):
        for reply in self.MULTI:
            expected = final_text(stream([reply]))
            for cuts in itertools.chain([()], ((cut,) for cut in range(1, len(reply))),
                                         itertools.combinations(range(1, len(reply)), 2)):
                listener = stream(self.splits(reply, cuts))
                with self.subTest(reply=reply, cuts=cuts):
                    self.assertEqual(typed_text(listener), expected)
                    self.assertEqual(final_text(listener), expected)

    def test_blanks_arriving_last_are_still_typed(self):
        listener = stream(["text abc", "  "])
        self.assertEqual(listener.deltas, [("text", "abc"), ("text", "  ")])
        self.assertEqual([action["text"] for action in listener.actions], ["abc  "])

    def test_the_first_delta_keeps_the_indentation(self):
        listener = stream(["text ", "    ", "print(1)  "])
        self.assertEqual(listener.deltas, [("text", "    print(1)  ")])

    def test_a_carriage_return_waits_for_its_line_feed(self):
        reader = sglang_session.ReplyReader(Collector())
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
        self.updates = []
        self.capabilities = Capabilities.unrestricted()

    def outdated(self, frame):
        return False

    def screen_changed(self, frame):
        return False

    def send_batch(self, updates):
        self.updates += updates

    def drop_draft(self):
        self.draft = None

    def waiting_for(self):
        return set()

    def dispatch(self, action, frame):
        updates = []
        for command in official_dsl.wire(action, frame.size):
            command_id, self.draft = self.draft or uuid.uuid4().hex, None
            updates.append({"op": "ready", "command_id": command_id, "command": command})
        return updates


class TheClientReceivesWhatReadyCarries(unittest.TestCase):
    def run_reply(self, chunks):
        session = FakeSession()
        reply = Reply(session, SimpleNamespace(stamp=1, size=(1000, 1000)))
        reader = sglang_session.ReplyReader(reply)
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
