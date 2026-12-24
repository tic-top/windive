pub(crate) mod control;
mod cue;
mod protocol;
mod reconnect;
mod refusal;

pub(crate) use protocol::{TEXT_LIMIT, server_issue};

use serde::Serialize;
use serde_json::{Value, json};

use crate::{commands, commands::scope::Scope, history, session_info::SessionInfo};

const VERSION: u64 = 1;
type Reply = Result<Value, &'static str>;

#[derive(Clone, Copy, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Connection {
    #[default]
    Idle,
    Connecting,
    Ready,
    Closing,
    Waiting,
    #[serde(rename = "closing")]
    Ended,
}

#[derive(Clone, Copy, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Task {
    #[default]
    Idle,
    Submitting,
    Working,
}

#[derive(Clone, Copy, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Voice {
    #[default]
    Off,
    Starting,
    Listening,
    Muted,
}

impl Voice {
    fn joined(self) -> bool {
        matches!(self, Voice::Listening | Voice::Muted)
    }
}

#[derive(Clone, Copy, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Execution {
    #[default]
    Idle,
    Executing,
    AwaitingFrame,
}

#[derive(Clone, Copy, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Review {
    #[default]
    None,
    Pending,
    Resolved,
}

macro_rules! effects {
    ($($effect:ident),+ $(,)?) => {
        #[derive(Clone, Copy, Serialize)]
        #[serde(rename_all = "camelCase")]
        enum Effect { $($effect),+ }
        const EFFECTS: &[Effect] = &[$(Effect::$effect),+];
    };
}

use Effect::*;

effects! {
    Bind,
    Preserve,
    Observe,
    Refused,
    History,
    Ready,
    Commands,
    Safety,
    Inspect,
    Label,
    Receipt,
    Tasks,
    HistoryRequest,
    Takeover,
    Closed,
    Failure,
    Microphone,
    Disconnect,
    Wait,
    Reconnect,
    Lost,
}

#[derive(Default)]
pub struct Application {
    control: control::Control,
    generation: u64,
    operation: u64,
    connection: Connection,
    task: Task,
    voice: Voice,
    execution: Execution,
    active: Option<protocol::Policy>,
    running: Option<Scope>,
    performed: bool,
    review: Review,
    info: SessionInfo,
    commands: commands::Session,
    history: history::History,
    prepared_history: bool,
    reconnect: reconnect::Reconnect,
    submission: Option<reconnect::Submission>,
    refusals: refusal::Refusals,
    saved_error: Option<Value>,
    session_close: Option<String>,
    start_cue_pending: bool,
}

#[derive(Default)]
struct Transition {
    effects: Vec<Effect>,
    ignored: bool,
    reply: Option<Value>,
    mark_frame: bool,
    finish_task: bool,
    safety_failure: Option<&'static str>,
    safety_notice: Option<String>,
    server_failure: Option<Value>,
    refusal: Option<Value>,
    exit_kind: Option<&'static str>,
    voice_cue: Option<cue::Cue>,
    outcome: Option<reconnect::Outcome>,
    withdraws: bool,
    returned: Option<String>,
    notice: Option<&'static str>,
    exhausted: bool,
}

impl Application {
    fn snapshot(&self, transition: Transition) -> Value {
        let ending = transition.outcome.filter(|outcome| *outcome != reconnect::Outcome::Reconnect);
        let ending = ending.map(|_| json!({"keepsPending": !transition.withdraws, "returnedText": transition.returned}));
        let mut snapshot = json!({
            "version": VERSION, "generation": self.generation, "operation": self.operation,
            "connection": self.connection, "task": self.task, "voice": self.voice,
            "execution": self.execution, "review": self.review,
            "checking": self.commands.safety.checking(), "safetyFailure": transition.safety_failure,
            "safetyNotice": transition.safety_notice,
            "serverFailure": transition.server_failure, "refusal": transition.refusal, "ending": ending,
            "markFrame": transition.mark_frame, "finishTask": transition.finish_task,
            "working": matches!(self.task, Task::Submitting | Task::Working)
                || (self.connection == Connection::Connecting && self.voice == Voice::Off)
                || (self.connection == Connection::Waiting && self.typed_task()),
            "voiceOn": self.voice.joined(),
            "voiceStarting": self.voice == Voice::Starting, "muted": self.voice == Voice::Muted,
            "info": self.info.state(), "reply": transition.reply, "effects": transition.effects,
            "ignored": transition.ignored, "action": null, "returnPointer": false,
            "releaseTarget": false, "waitForChange": false, "exitKind": transition.exit_kind,
            "voiceCue": transition.voice_cue, "reconnect": self.reconnect_state(&transition),
        });
        if let Some(active) = self.active
            && let Value::Object(policy) = json!(active)
        {
            snapshot.as_object_mut().unwrap().extend(policy);
        }
        snapshot
    }

    fn reconnect_state(&self, transition: &Transition) -> Value {
        let returned = transition.outcome == Some(reconnect::Outcome::Handback);
        let submission = self.submission.as_ref().filter(|submission| !(returned && submission.approves()));
        let mut state = self.reconnect.state(self.connection == Connection::Waiting, submission);
        state["outcome"] = json!(transition.outcome);
        state["notice"] = json!(transition.notice);
        state["exhausted"] = json!(transition.exhausted);
        state
    }

    fn ignored(&self) -> Value {
        self.snapshot(Transition { ignored: true, ..Transition::default() })
    }

    fn end_execution(&mut self) {
        self.active = None;
        self.running = None;
        self.execution = Execution::Idle;
        self.review = Review::None;
    }

    fn close(&mut self) {
        self.connection = Connection::Closing;
        self.task = Task::Idle;
        self.end_execution();
    }

    fn end(&mut self) {
        self.close();
        self.connection = Connection::Ended;
    }

    fn server(&mut self, event: &Value, expected: &Value, outbox: bool, stored: Option<&str>) -> Reply {
        use protocol::Event;

        if matches!(self.connection, Connection::Idle | Connection::Closing | Connection::Waiting | Connection::Ended) {
            return Ok(self.ignored());
        }
        let fields = event.as_object().ok_or("badRequest")?;
        let kind = protocol::classify(event, expected)?;
        let mut transition = Transition::default();
        let terminal = match kind {
            Event::Mismatch => return Err("sessionMismatch"),
            Event::Created(_) => {
                if self.connection != Connection::Connecting {
                    return Err("duplicateSession");
                }
                self.connection = Connection::Ready;
                self.reconnect.failure = None;
                if self.voice == Voice::Starting {
                    self.voice = Voice::Listening;
                }
                if self.start_cue_pending && self.voice == Voice::Listening {
                    self.start_cue_pending = false;
                    transition.voice_cue = Some(cue::START);
                }
                transition.effects.push(Bind);
                Some(Ready)
            }
            Event::Closed | Event::Failure => {
                if matches!(kind, Event::Failure) {
                    let error = &event["error"];
                    let ready = self.connection == Connection::Ready;
                    let verdict = if ready {
                        let pending =
                            error["client_event_id"].as_str().is_some_and(|id| self.commands.receipts.pending(id));
                        protocol::running_error(error, self.reconnect.policy.official == Some(true), pending, stored.is_some())
                    } else {
                        protocol::Verdict::Startup
                    };
                    if verdict == protocol::Verdict::Startup || reconnect::service_busy(error) {
                        self.saved_error = Some(error.clone());
                    }
                    transition.server_failure =
                        Some(protocol::server_failure(error, verdict, ready, self.reconnect.policy.official == Some(true)));
                    if verdict == protocol::Verdict::Refused {
                        transition.effects.extend([Observe, Refused]);
                        transition.refusal = error["client_event_id"].as_str().map(|id| self.refuse(id, stored));
                        return Ok(self.snapshot(transition));
                    }
                    if verdict == protocol::Verdict::Continue {
                        transition.effects.push(Observe);
                        if outbox && error["client_event_id"].is_string() {
                            transition.effects.push(Refused);
                        }
                        return Ok(self.snapshot(transition));
                    }
                }
                if matches!(kind, Event::Closed) {
                    self.session_close = Some(event["reason"].as_str().unwrap_or_default().to_owned());
                }
                let source = if matches!(kind, Event::Failure) { "ServerFailure" } else { "SessionClosed" };
                transition.exit_kind =
                    Some(crate::diagnostics::session_exit_kind(source, event.get("reason").and_then(Value::as_str)));
                self.close();
                transition.effects.push(Preserve);
                Some(if matches!(kind, Event::Failure) { Failure } else { Closed })
            }
            _ if self.connection == Connection::Connecting => return Err("unverifiedSession"),
            Event::Commands => self
                .commands
                .queue
                .accept_batch(fields.get("batch_seq"))
                .map_err(|error| error.name())?
                .then_some(Commands),
            Event::Safety => {
                transition.safety_failure =
                    self.commands.safety.update(fields).map_err(|error| error.name())?.map(|stop| match stop {
                        commands::checks::Stop::Blocked => "failure.safetyBlocked",
                        commands::checks::Stop::Incomplete => "failure.safetyIncomplete",
                    });
                if let Some(failure) = transition.safety_failure {
                    transition.safety_notice = Some(commands::denial::notice(failure, fields));
                    self.end();
                }
                Some(Safety)
            }
            Event::Inspect => Some(Inspect),
            Event::Label => Some(Label),
            Event::Accepted if self.receipt(fields) => {
                self.task = Task::Working;
                if let Some(submission) = &mut self.submission {
                    submission.accepted = true;
                }
                Some(Receipt)
            }
            Event::Tasks => Some(Tasks),
            Event::HistoryRequest => Some(HistoryRequest),
            Event::Accepted | Event::Other => None,
        };
        transition.reply = self.info.observe(fields).map_err(|failure| failure.name())?;
        transition.effects.extend([Observe, History]);
        transition.effects.extend(terminal);
        Ok(self.snapshot(transition))
    }

    fn dispatch(&mut self, op: &str, request: &Value) -> Reply {
        let flag = |key: &str| request[key].as_bool().ok_or("badRequest");
        let mut transition = Transition::default();
        match op {
            "state" => return Ok(self.snapshot(transition)),
            "start" => {
                if self.connection != Connection::Idle {
                    return Err("alreadyStarted");
                }
                let voice = if flag("voice")? { Voice::Starting } else { Voice::Off };
                let policy = reconnect::Policy::parse(request)?;
                let submission = reconnect::Submission::parse(request)?;
                let generation = self.generation.checked_add(1).ok_or("generationLimit")?;
                let history =
                    if self.prepared_history { std::mem::take(&mut self.history) } else { Default::default() };
                let control = control::Control::start(generation);
                let reconnect = reconnect::Reconnect { policy, ..Default::default() };
                *self = Self {
                    generation,
                    connection: Connection::Connecting,
                    voice,
                    history,
                    control,
                    reconnect,
                    submission,
                    start_cue_pending: voice == Voice::Starting,
                    ..Self::default()
                };
                return Ok(self.snapshot(transition));
            }
            _ => (),
        }
        if request["generation"].as_u64().ok_or("badRequest")? != self.generation {
            return Ok(self.ignored());
        }
        match op {
            "control" => {
                let events: Vec<control::Event> = serde_json::from_value(request["events"].clone()).map_err(|_| "badRequest")?;
                let now = request["nowNs"].as_u64().ok_or("badRequest")?;
                let state = self.control_events(self.generation, now, &events).ok_or("badRequest")?;
                return Ok(json!(state));
            }
            "disconnect" => {
                if matches!(self.connection, Connection::Connecting | Connection::Ready) {
                    transition.voice_cue = cue::ending(self.voice, request["source"].as_str().unwrap_or_default());
                }
                *self =
                    Self { generation: self.generation, history: std::mem::take(&mut self.history), ..Self::default() };
            }
            "server" => {
                let outbox = request["outbox"] == true;
                let stored = request["storedText"].as_str();
                return self.server(&request["event"], &request["expectedSessionId"], outbox, stored).inspect_err(|_| self.close());
            }
            "lost" => return self.lost(request),
            "tick" => return self.tick(request),
            "stop" if self.connection == Connection::Closing => {
                self.end();
                transition.effects.push(Disconnect);
            }
            "finish" if self.connection == Connection::Closing => {
                let hangup = flag("hangup")?;
                let interrupted = flag("interrupted")?;
                self.submission = None;
                if self.voice == Voice::Off || hangup || interrupted {
                    self.end();
                    transition.effects.push(Disconnect);
                }
            }
            "stop" if self.connection == Connection::Waiting => {
                transition.voice_cue = cue::ending(self.voice, "StopButton");
                self.reconnect.reset();
                self.end();
                transition.effects.push(Disconnect);
            }
            "stop" if self.connection == Connection::Connecting => {
                transition.voice_cue = cue::ending(self.voice, "StopButton");
                self.end();
                transition.effects.push(Disconnect);
            }
            "mute" if matches!(self.connection, Connection::Ready | Connection::Waiting | Connection::Connecting) => {
                let (voice, cue) = match self.voice {
                    Voice::Listening => (Voice::Muted, cue::END),
                    Voice::Muted => (Voice::Listening, cue::START),
                    Voice::Off | Voice::Starting => return Ok(self.ignored()),
                };
                self.voice = voice;
                if self.connection == Connection::Ready {
                    transition.voice_cue = Some(cue);
                    transition.effects.push(Microphone);
                }
            }
            _ if self.connection != Connection::Ready => return Ok(self.ignored()),
            "submit" => {
                let submission = reconnect::Submission::parse(request)?;
                if let Some(id) = request.get("id") {
                    let id = id.as_str().ok_or("badRequest")?;
                    self.commands.receipts.track(id).map_err(|error| error.name())?;
                    let text = submission.as_ref().filter(|submission| !submission.approves());
                    self.refusals.sent(id, text.and_then(|submission| submission.text.as_deref()), self.task, &self.commands.receipts);
                }
                self.submission = submission;
                self.task = Task::Submitting;
            }
            "input" => {
                let activity = match request["activity"].as_str() {
                    Some(activity @ ("pointer" | "keyboard" | "click")) => activity,
                    Some(_) => return Err("badActivity"),
                    None => return Err("badRequest"),
                };
                if !self.pulse(activity) {
                    return Ok(self.ignored());
                }
                transition.effects.push(Takeover);
            }
            "stop" => {
                transition.voice_cue = cue::ending(self.voice, "StopButton");
                self.end();
                transition.effects.push(Disconnect);
            }
            "execute" => {
                let kind = request["kind"].as_str().ok_or("badRequest")?;
                if self.execution != Execution::Idle
                    || self.commands.safety.checking()
                    || !self.permits(Scope::of(kind), request["nowNs"].as_u64()) && !commands::api::allowed_without_input(kind)
                {
                    return Ok(self.ignored());
                }
                self.operation = self.operation.checked_add(1).ok_or("operationLimit")?;
                self.execution = Execution::Executing;
                self.control.reported = 0;
                let policy = protocol::command(kind);
                self.review = if policy.action == protocol::Action::Review { Review::Pending } else { Review::None };
                self.task = Task::Working;
                self.active = Some(policy);
                self.running = Some(Scope::of(kind));
                self.performed = false;
            }
            "performed" | "complete" | "interrupt" => {
                if self.execution == Execution::Idle || (op == "performed" && self.performed) {
                    return Ok(self.ignored());
                }
                if (op != "interrupt" || request.get("operation").is_some())
                    && request["operation"].as_u64().ok_or("badRequest")? != self.operation
                {
                    return Ok(self.ignored());
                }
                if op == "performed" {
                    let policy = self.active.ok_or("badRequest")?;
                    let (holding, routed, finished) = (flag("holding")?, flag("routed")?, flag("finished")?);
                    self.performed = true;
                    let empty = self.commands.queue.is_settled();
                    let typing = !empty && self.commands.queue.is_empty();
                    transition.finish_task = finished && (policy.action != protocol::Action::Task || empty);
                    transition.mark_frame = policy.wait_for_change && !holding && !routed && !finished && !typing;
                    if transition.mark_frame && empty {
                        self.execution = Execution::AwaitingFrame;
                    }
                } else {
                    if op == "complete" && request["status"] == "succeeded" {
                        self.reconnect.attempts = 0;
                    }
                    let resolved = self.review == Review::Pending && op == "complete";
                    self.end_execution();
                    if resolved {
                        self.review = Review::Resolved;
                    }
                }
            }
            "finish" => {
                let hangup = flag("hangup")?;
                let interrupted = flag("interrupted")?;
                self.commands.receipts.clear();
                self.refusals = Default::default();
                self.submission = None;
                if self.voice == Voice::Off || hangup || interrupted {
                    transition.voice_cue = cue::ending(self.voice, "TaskFinished");
                    self.end();
                    transition.effects.push(Disconnect);
                } else {
                    self.task = Task::Idle;
                    self.end_execution();
                }
            }
            _ => return Err("badRequest"),
        }
        Ok(self.snapshot(transition))
    }

    fn domain(&mut self, envelope: &Value) -> Reply {
        if envelope["generation"].as_u64().ok_or("badRequest")? != self.generation {
            return Err("staleSession");
        }
        let request = envelope.get("request").filter(|value| value.is_object()).ok_or("badRequest")?;
        match envelope["domain"].as_str() {
            Some("commands") => {
                if request["op"] == "apply" { self.control.reported = 0; }
                let open = Scope::ALL.map(|scope| self.permits(scope, None));
                let permits = |scope: Scope| open[scope as usize];
                Ok(commands::api::controlled_call(Some(&mut self.commands), request, &permits))
            }
            Some("history") => {
                let now = envelope["now"].as_f64().filter(|time| time.is_finite()).ok_or("badRequest")?;
                let reply = history::api::call(Some(&mut self.history), request, now);
                if self.connection == Connection::Idle && reply.get("ok").is_some() {
                    match request["op"].as_str() {
                        Some("open") => self.prepared_history = true,
                        Some("close") => self.prepared_history = false,
                        _ => (),
                    }
                }
                Ok(reply)
            }
            _ => Err("badRequest"),
        }
    }
}

fn route(application: Option<&mut Application>, request: &Value) -> Reply {
    if request["version"].as_u64() != Some(VERSION) {
        return Err("badVersion");
    }
    let value = match request["op"].as_str().ok_or("badRequest")? {
        "effects" => Ok(json!(EFFECTS)),
        "startup" => Ok(protocol::startup()),
        "answer" => protocol::answer(request),
        "handshake" => protocol::handshake(request),
        "eventFault" => protocol::event_fault(request),
        "text" => protocol::text(request),
        "closeMessage" => Ok(json!({"type":"session.close"})),
        "endpoint" => protocol::endpoint(request["signal"].as_str().ok_or("badRequest")?),
        "result" => protocol::result(request),
        "domain" => return application.ok_or("badRequest")?.domain(request),
        op => application.ok_or("badRequest")?.dispatch(op, request),
    }?;
    Ok(json!({"ok": value}))
}

pub fn call(application: Option<&mut Application>, request: &Value) -> Value {
    route(application, request).unwrap_or_else(|error| json!({"error": error}))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn history_events_over_64_kib_are_refused() {
        let mut app = Application::default();
        app.dispatch("start", &json!({"voice":false})).unwrap();
        let mut encode = |fill: usize| {
            let reply = json!({"type":"memory.history.page","data":"x".repeat(fill)});
            let request = json!({"op":"encodeReply","reply":reply,"eventId":"reply"});
            call(Some(&mut app), &json!({"version":1,"op":"domain","generation":1,"domain":"history","now":1,"request":request}))
        };
        let overhead = encode(0)["ok"].as_str().unwrap().len();
        assert_eq!(encode(65_536 - overhead)["ok"].as_str().unwrap().len(), 65_536);
        assert_eq!(encode(65_537 - overhead)["error"], "invalidRequest");
    }

    #[test]
    fn tool_calls_never_close_the_session() {
        let mut app = Application::default();
        app.dispatch("start", &json!({"voice":false})).unwrap();
        let created = json!({"type":"session.created","session":{"id":"test"}});
        app.dispatch("server", &json!({"generation":1,"expectedSessionId":"test","event":created})).unwrap();
        let tool = |id: String| json!({"generation":1,"event":{"type":"tool.call","call_id":id}});
        let unusual = ["", " a ", "bom\u{FEFF}"].map(str::to_owned).into_iter().chain(["a".repeat(600)]);
        for id in (0..=1024).chain([0, 0]).map(|index| index.to_string()).chain(unusual) {
            let state = app.dispatch("server", &tool(id.clone())).unwrap();
            assert_eq!(state["reply"]["call_id"], id);
            assert_eq!(state["reply"]["output"], "Tool not declared by Skydive.");
            assert_eq!(state["connection"], "ready");
        }
        let state = app.dispatch("submit", &json!({"generation":1})).unwrap();
        assert_eq!(state["connection"], "ready");
        assert_eq!(state["ignored"], false);
    }
}
