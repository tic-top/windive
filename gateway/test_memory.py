import asyncio
import json
import unittest
from unittest.mock import patch

from aiohttp import web
from aiohttp.test_utils import TestClient, TestServer
from aiortc import RTCConfiguration, RTCPeerConnection, RTCSessionDescription

import magpie
from harness import ENDED_CHARS, ENDED_ITEMS, Harness
from memory import KEPT_SESSIONS, Memory
from server import MEMORY, PEERS, forget, offer, resources, rtc_addresses
from test_gateway import screen

HOST = {"Host": "127.0.0.1:8790"}


class ReconnectTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        for change in (patch("aioice.ice.get_host_addresses", rtc_addresses), patch.object(magpie.MagpieSession, "ask", self.ask)):
            change.start()
            self.addCleanup(change.stop)
        self.replies, self.asked = [], []
        self.app = web.Application()
        self.app.cleanup_ctx.append(resources)
        self.app.router.add_post("/realtime/sd", offer)
        self.app.router.add_delete("/realtime/sd/memory", forget)
        self.http = TestClient(TestServer(self.app))
        await self.http.start_server()
        self.addAsyncCleanup(self.http.close)

    async def ask(self, talk, limit, reader):
        self.asked.append([part["text"] for message in talk for part in message["content"] if part["type"] == "text"])
        reader.feed(self.replies.pop(0) if self.replies else "")
        return {}

    async def until(self, ready):
        async with asyncio.timeout(10):
            while not ready():
                await asyncio.sleep(0.001)

    async def connect(self):
        before = set(self.app[PEERS])
        client = RTCPeerConnection(RTCConfiguration(iceServers=[]))
        self.addAsyncCleanup(client.close)
        channel = client.createDataChannel("", negotiated=True, id=0)

        def answer(data):
            ready = [update["command_id"] for update in json.loads(data).get("updates", ()) if update["op"] == "ready"]
            if ready:
                channel.send(json.dumps({"type": "computer.command.results",
                                         "results": [{"command_id": name, "status": "succeeded"} for name in ready]}))

        channel.on("message", answer)
        await client.setLocalDescription(await client.createOffer())
        response = await self.http.post("/realtime/sd", headers=HOST, json={
            "session": {"type": "skydive", "computer": {"platform": "macos"}},
            "transport": {"type": "webrtc", "dcid": 0, "sdp": client.localDescription.sdp}})
        self.assertEqual(response.status, 200)
        await client.setRemoteDescription(RTCSessionDescription((await response.json())["transport"]["sdp"], "answer"))
        await self.until(lambda: channel.readyState == "open")
        session, = self.app[PEERS] - before
        session.latest = screen("green", 1)
        return client, channel, session

    async def disconnect(self, client, session):
        await client.close()
        await self.until(lambda: session not in self.app[PEERS])

    def type(self, channel, text):
        channel.send(json.dumps({"type": "input.text.append", "event_id": text, "text": text}))

    async def first_turn(self, channel, text):
        asked = len(self.asked)
        self.type(channel, text)
        await self.until(lambda: len(self.asked) > asked)
        return self.asked[asked][0]

    async def test_the_next_connection_is_told_what_was_done(self):
        client, channel, session = await self.connect()
        self.replies = ["move5,6\nclick\nstop task1 success"]
        first = await self.first_turn(channel, "Open Notes")
        self.assertNotIn("earlier sessions", first)
        self.assertFalse(session.voice)
        await self.until(lambda: not session.pending and not session.book.open_tasks())
        await self.disconnect(client, session)

        _, channel, _ = await self.connect()
        told = await self.first_turn(channel, "What did you just do?")
        self.assertIn("task1 done success: Open Notes", told)
        self.assertIn("Done: move5,6\nDone: click", told)
        self.assertIn("User (task2): What did you just do?", told)

    async def test_an_interrupted_task_is_paused_and_does_not_resume_by_itself(self):
        client, channel, session = await self.connect()
        self.replies = ["move5,6"]
        await self.first_turn(channel, "Send the mail")
        await self.disconnect(client, session)

        _, channel, session = await self.connect()
        told = await self.first_turn(channel, "Open Notes")
        self.assertIn("task1 paused: Send the mail", told)
        self.assertIn("Do not continue or repeat it unless the user asks.", told)
        self.assertEqual([task.id for task in session.book.open_tasks()], [2])

    async def test_a_reply_cut_by_a_model_failure_still_reports_what_was_done(self):
        client, channel, session = await self.connect()

        async def fail(talk, limit, reader):
            reader.feed("move5,6\ntext hello")
            await self.until(lambda: session.receipts.confirmed_actions())
            raise RuntimeError("lost")

        session.stream.ask = fail
        self.type(channel, "Open Notes")
        await self.until(lambda: session.finished)
        await self.disconnect(client, session)
        _, channel, _ = await self.connect()
        self.assertIn("Done: move5,6", await self.first_turn(channel, "What did you just do?"))

    async def test_a_reply_still_being_written_keeps_its_task(self):
        client, channel, session = await self.connect()
        started, gate = asyncio.Event(), asyncio.Event()

        async def slow(payload, reader):
            started.set()
            await gate.wait()
            reader.text = "move5,6"
            return {"text": reader.text}

        session.stream.generate_until = lambda stopped, payload, reader: slow(payload, reader)
        self.type(channel, "Open Notes")
        await started.wait()
        await client.close()
        await self.until(lambda: session not in self.app[PEERS])
        gate.set()
        await self.until(lambda: session.stream.harness.ended and any(item.kind == "reply" for item in session.stream.harness.items))
        reply, = [item for item in session.stream.harness.items if item.kind == "reply"]
        self.assertEqual(reply.task, "task1")

    async def test_clearing_needs_every_session_stopped(self):
        client, channel, session = await self.connect()
        await self.first_turn(channel, "Open Notes")
        self.assertEqual((await self.http.delete("/realtime/sd/memory", headers=HOST)).status, 409)
        await self.disconnect(client, session)
        self.assertEqual((await self.http.delete("/realtime/sd/memory", headers=HOST | {"Origin": "http://evil"})).status, 403)
        self.assertEqual(len(self.app[MEMORY].sessions), 1)
        self.assertEqual((await self.http.delete("/realtime/sd/memory", headers=HOST)).status, 204)

        _, channel, _ = await self.connect()
        told = await self.first_turn(channel, "What did you just do?")
        self.assertNotIn("Open Notes", told)
        self.assertIn("User (task1): What did you just do?", told)


class MemoryTests(unittest.TestCase):
    def setUp(self):
        self.memory = Memory()

    def session(self, text=None):
        session = Harness(memory=self.memory)
        if text:
            session.book.submit(text)
            session.record("user", "text", text)
        return session

    def test_history_reaches_earlier_sessions(self):
        self.session("Open Notes").end()
        second = self.session("Open Mail")
        self.assertEqual(second.execute("history windows"),
                         "session2/window0 items 000001-000001 (current)\nsession1/window0 items 000001-000001")
        self.assertEqual(second.execute("history item session1/window0/item000001 text"),
                         "session1/window0/item000001 user/text task1\nOpen Notes")
        self.assertIn("Open Mail", second.execute("history item item000001 text"))
        self.assertIn("Open Notes", second.execute("history items session1"))
        self.assertNotIn("Open Mail", second.execute("history items session1"))
        self.assertIn("no item", second.execute("history item session9/window0/item000001 text"))
        page = second.execute("history items type text limit 1 cursor session2/window0/item000001")
        self.assertEqual(page, "session1/window0/item000001 user/text task1: Open Notes")

    def test_an_earlier_task_can_be_reopened_or_dropped(self):
        first = self.session("Open Notes")
        first.execute("stop task1 success")
        first.book.submit("Send the mail")
        first.end()
        second = self.session()
        self.assertEqual(second.book.open_tasks(), [])
        self.assertIn("task2 done", second.execute("stop task2"))
        self.assertIn("task1 active", second.execute("activate task1"))
        self.assertNotIn("task1", second.earlier_body())
        second.execute("stop task1")
        second.record("user", "text", "again")
        second.end()
        self.assertIn("task1 done: Open Notes", self.session().earlier_body())

    def test_sessions_open_together_never_share_a_task_number(self):
        first, second = self.session("Open Notes"), self.session("Open Mail")
        first.book.submit("Open Maps")
        self.assertEqual((sorted(first.book.tasks), first.session, second.session), ([1, 3], 1, 2))
        second.end()
        first.end()
        self.assertEqual({id: task.request for id, task in self.session().book.tasks.items()},
                         {1: "Open Notes", 2: "Open Mail", 3: "Open Maps"})

    def test_a_new_window_still_knows_the_earlier_sessions(self):
        self.session("Open Notes").end()
        second = self.session("Open Mail")
        second.new_window()
        self.assertIn("task1 paused: Open Notes", second.window_reset_body([]))

    def test_ended_sessions_stay_small_and_keep_no_pictures_or_sound(self):
        for index in range(KEPT_SESSIONS + 3):
            session = self.session(f"Task {index}")
            session.record("user", "screen", "640x480 frame 1")
            session.record("user", "audio", "80 ms of audio")
            session.execute("write notes.md secret")
            for _ in range(ENDED_ITEMS * 2):
                session.record("assistant", "reply", "x" * 5000)
            session.end()
            self.assertLessEqual(len(session.items), ENDED_ITEMS)
            self.assertLessEqual(sum(len(item.text) for item in session.items), ENDED_CHARS)
            self.assertFalse({"screen", "audio"} & {item.kind for item in session.items})
            self.assertEqual((session.files, session.earlier), ({}, []))
        self.assertEqual(len(self.session().earlier), KEPT_SESSIONS)

    def test_a_long_silence_does_not_push_out_what_was_done(self):
        session = self.session("Open Notes")
        for _ in range(ENDED_ITEMS):
            session.record("user", "audio", "80 ms of audio")
        session.end()
        self.assertIn("task1 paused: Open Notes", self.session().earlier_body())

    def test_a_session_open_alongside_does_not_undo_a_finished_task(self):
        first = self.session("Open Notes")
        second = self.session("Open Mail")
        first.execute("stop task1 success")
        first.end()
        second.end()
        self.assertEqual(self.session().execute("tasks"), "task1 done success: Open Notes\ntask2 paused: Open Mail")

    def test_connections_that_never_open_do_not_push_out_memory(self):
        self.session("Open Notes").end()
        for _ in range(KEPT_SESSIONS + 3):
            self.session()
        self.assertIn("Open Notes", self.session().earlier_body())

    def test_paused_tasks_can_be_listed(self):
        self.session("Open Notes").end()
        self.assertEqual(self.session().execute("tasks paused"), "task1 paused: Open Notes")

    def test_a_connection_that_did_nothing_is_not_remembered(self):
        self.session("Open Notes").end()
        idle = self.session()
        idle.record("user", "screen", "640x480 frame 1")
        idle.end()
        self.assertEqual([source.session for source in self.session().earlier], [1])


if __name__ == "__main__":
    unittest.main()
