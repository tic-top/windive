import ctypes
import json
import time

FRAME = {"width": 640, "height": 480, "bounds": [0, 0, 640, 480]}
MOUSE, FOCUS, CLICK = 1, 8, 13


class CoreClient:
    def __init__(self, library, session, voice, blocked=()):
        self.core = ctypes.CDLL(str(library))
        self.core.skydive_application_new.restype = ctypes.c_void_p
        self.core.skydive_annotations_new.restype = ctypes.c_void_p
        for name in ("application", "annotations"):
            call = getattr(self.core, f"skydive_{name}_call")
            call.argtypes, call.restype = [ctypes.c_void_p, ctypes.c_char_p], ctypes.c_void_p
            getattr(self.core, f"skydive_{name}_free").argtypes = [ctypes.c_void_p]
        self.core.skydive_string_free.argtypes = [ctypes.c_void_p]
        self.handle = self.core.skydive_application_new()
        self.board = self.core.skydive_annotations_new()
        self.session, self.now, self.ran, self.skipped = session, 1, [], []
        self.disconnected = False
        self.blocked, self.failing, self.grabbed = set(blocked), set(), set()
        self.generation = self.dispatch("start", voice=voice, official=False, reconnectReasons=[])["generation"]
        self.domain("history", op="open", mode="owner", account=None, target="http://127.0.0.1:8790/realtime/sd", retain=True)
        self.receive({"type": "session.created", "event_id": "c", "session": {"id": session.id}})

    def close(self):
        self.core.skydive_application_free(self.handle)
        self.core.skydive_annotations_free(self.board)

    def call(self, name, handle, request):
        reply = getattr(self.core, f"skydive_{name}_call")(handle, json.dumps(request).encode())
        try:
            answer = json.loads(ctypes.string_at(reply))
        finally:
            self.core.skydive_string_free(reply)
        if "ok" not in answer:
            raise AssertionError((request, answer))
        return answer["ok"]

    def dispatch(self, op, **fields):
        state = self.call("application", self.handle, {
            "version": 1, "op": op, "generation": getattr(self, "generation", 0), **fields})
        if "working" in state:
            self.state = state
            self.disconnected |= "disconnect" in state["effects"]
        return state

    def domain(self, domain, **request):
        return self.call("application", self.handle, {
            "version": 1, "op": "domain", "generation": self.generation, "domain": domain, "now": time.time(), "request": request})

    def draw(self, **request):
        return self.call("annotations", self.board, request)

    def control(self, *kinds):
        self.now += 10 ** 9
        return self.dispatch("control", nowNs=self.now, events=[
            {"kind": kind, "device": 0, "code": 0, "nowNtp": self.session.latest.stamp, "quietMs": 0} for kind in kinds])

    def working(self):
        return self.dispatch("state")["working"]

    def submit(self, text):
        name = "".join(filter(str.isalnum, text))
        self.dispatch("submit", id=name, submissionId=name, text=text, fromVoice=False)
        self.session.receive(json.dumps({"type": "input.text.append", "event_id": name, "text": text}))

    def receive(self, event):
        if self.disconnected:
            return
        effects = self.dispatch("server", event=event, expectedSessionId=self.session.id)["effects"]
        if "history" in effects:
            self.domain("history", op="receive", event=event)
        if "commands" in effects:
            submit = self.control()["submit"]
            change = self.domain("commands", op="apply", updates=event["updates"], nowNtp=2 ** 60,
                                 gate={"input": bool(submit), "frame": True, "stale": []})
            for command in change["skipped"]:
                self.reply(command, "skipped", "stale_context")

    def reply(self, command, status, code=None):
        if status != "succeeded":
            self.skipped.append(command["type"])
        result = {"command_id": command["id"], "status": status} | ({"code": code} if code else {})
        self.session.receive(json.dumps({"type": "computer.command.results", "results": [result]}))

    def fail(self, command):
        settled = self.domain("commands", op="fail", command=command, reason="execution", reviewed=False, nowNtp=self.session.latest.stamp)
        self.domain("commands", op="endActive")
        self.reply(command, settled["status"], settled["code"])
        for entry in settled["skipped"]:
            self.reply(entry["command"], entry["status"], entry["code"])

    def grab(self, command):
        self.control(MOUSE)
        dropped = self.domain("commands", op="yield", activity=MOUSE, code="stale_context")["skipped"]
        self.domain("commands", op="endActive")
        self.session.receive(json.dumps({"type": "computer.input.nack", "nack": "NACK user-input scope=pointer since=1.0 latest=1.0"}))
        self.reply(command, "interrupted", "user_input")
        for other in dropped:
            self.reply(other, "skipped", "stale_context")

    def pump(self):
        while not self.disconnected and (command := self.domain("commands", op="startNext")):
            if command["type"] in self.blocked:
                self.blocked.discard(command["type"])
                self.domain("commands", op="endActive")
                self.reply(command, "skipped", "stale_context")
                continue
            if command["type"] in self.failing | self.grabbed:
                (self.fail if command["type"] in self.failing else self.grab)(command)
                self.failing.discard(command["type"])
                self.grabbed.discard(command["type"])
                continue
            started = self.dispatch("execute", kind=command["type"], nowNs=self.now)
            if started["ignored"]:
                self.domain("commands", op="endActive")
                self.reply(command, "skipped", "stale_context")
                continue
            if command["type"] == "computer.ink":
                self.draw(op="perform", command={"id": command["id"], "type": command["type"], "fields": command["fields"]}, frame=FRAME)
            self.ran.append(command["type"].removeprefix("computer."))
            self.reply(command, "succeeded")
            hangup = started["action"] == "hangup"
            ends = hangup or started["action"] == "stop"
            if ends:
                for other in self.domain("commands", op="drain", code="unsupported"):
                    self.reply(other, "skipped", "unsupported")
            done = ends or self.dispatch("performed", operation=started["operation"], holding=False, routed=False, finished=False)["finishTask"]
            if done:
                self.draw(op="completeTask")
                self.dispatch("finish", hangup=hangup, interrupted=False)
                if self.disconnected:
                    self.draw(op="disconnect")
                    return
            self.domain("commands", op="endActive")
            self.dispatch("complete", operation=started["operation"], status="succeeded")
