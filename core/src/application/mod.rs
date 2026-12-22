pub(crate) mod control;
mod cue;
mod protocol;

use serde::Serialize;
use serde_json::{Value, json};

use crate::{commands, history, session_info::SessionInfo};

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
}

#[derive(Clone, Copy, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Task {
    #[default]
    Idle,
    Submitting,
    Working,
    Paused,
}

#[derive(Clone, Copy, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
enum Voice {
    #[default]
    Off,
    Starting,
    Listening,
    Paused,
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
    Pause,
    Resume,
    Disconnect,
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
    performed: bool,
    review: Review,
    info: SessionInfo,
    commands: commands::Session,
    history: history::History,
    prepared_history: bool,
}

#[derive(Default)]
struct Transition {
    effects: Vec<Effect>,
    ignored: bool,
    reply: Option<Value>,
    mark_frame: bool,
    finish_task: bool,
    safety_failure: Option<&'static str>,
    server_failure: Option<Value>,
    exit_kind: Option<&'static str>,
    voice_cue: Option<cue::Cue>,
}

impl Application {
    fn snapshot(&self, transition: Transition) -> Value {
        let mut snapshot = json!({
            "version": VERSION, "generation": self.generation, "operation": self.operation,
            "connection": self.connection, "task": self.task, "voice": self.voice,
            "execution": self.execution, "review": self.review,
            "checking": self.commands.safety.checking(), "safetyFailure": transition.safety_failure,
            "serverFailure": transition.server_failure,
            "markFrame": transition.mark_frame, "finishTask": transition.finish_task,
            "working": matches!(self.task, Task::Submitting | Task::Working)
                || (self.connection == Connection::Connecting && self.voice == Voice::Off),
            "voiceOn": matches!(self.voice, Voice::Listening | Voice::Paused),
            "voiceStarting": self.voice == Voice::Starting, "suppressCommands": self.voice == Voice::Paused,
            "info": self.info.state(), "reply": transition.reply, "effects": transition.effects,
            "ignored": transition.ignored, "action": null, "returnPointer": false,
            "releaseTarget": false, "waitForChange": false, "exitKind": transition.exit_kind,
            "voiceCue": transition.voice_cue,
        });
        if let Some(active) = self.active
            && let Value::Object(policy) = json!(active)
        {
            snapshot.as_object_mut().unwrap().extend(policy);
        }
        snapshot
    }

    fn ignored(&self) -> Value {
        self.snapshot(Transition { ignored: true, ..Transition::default() })
    }

    fn end_execution(&mut self) {
        self.active = None;
        self.execution = Execution::Idle;
        self.review = Review::None;
    }

    fn close(&mut self) {
        self.connection = Connection::Closing;
        self.task = Task::Idle;
        self.end_execution();
    }

    fn server(&mut self, event: &Value, expected: &Value) -> Reply {
        use protocol::Event;

        if matches!(self.connection, Connection::Idle | Connection::Closing) {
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
                if self.voice == Voice::Starting {
                    self.voice = Voice::Listening;
                    transition.voice_cue = Some(cue::START);
                }
                transition.effects.push(Bind);
                Some(Ready)
            }
            Event::Closed | Event::Failure => {
                if matches!(kind, Event::Failure) {
                    transition.server_failure = Some(protocol::server_failure(
                        event,
                        self.connection == Connection::Ready && self.voice == Voice::Listening,
                    ));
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
                if transition.safety_failure.is_some() {
                    self.close();
                }
                Some(Safety)
            }
            Event::Inspect => Some(Inspect),
            Event::Label => Some(Label),
            Event::Accepted if self.voice != Voice::Paused && self.commands.receipts.accept(fields, true) => {
                self.task = Task::Working;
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
                let generation = self.generation.checked_add(1).ok_or("generationLimit")?;
                let history =
                    if self.prepared_history { std::mem::take(&mut self.history) } else { Default::default() };
                let control = control::Control::start(generation);
                *self = Self { generation, connection: Connection::Connecting, voice, history, control, ..Self::default() };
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
                return self.server(&request["event"], &request["expectedSessionId"]).inspect_err(|_| self.close());
            }
            "stop" if self.connection == Connection::Connecting => {
                transition.voice_cue = cue::ending(self.voice, "StopButton");
                self.close();
                transition.effects.push(Disconnect);
            }
            _ if self.connection != Connection::Ready => return Ok(self.ignored()),
            "submit" | "resume" => {
                if op == "submit"
                    && let Some(id) = request.get("id")
                {
                    self.commands.receipts.track(id.as_str().ok_or("badRequest")?).map_err(|error| error.name())?;
                }
                if self.voice == Voice::Paused {
                    self.voice = Voice::Listening;
                    transition.voice_cue = Some(cue::START);
                    transition.effects.push(Resume);
                } else if op == "resume" {
                    return Ok(self.ignored());
                }
                self.task = if op == "submit" { Task::Submitting } else { Task::Idle };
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
                if self.voice == Voice::Off {
                    self.close();
                    transition.effects.push(Disconnect);
                } else if self.voice == Voice::Listening {
                    self.commands.receipts.clear();
                    transition.voice_cue = Some(cue::END);
                    self.voice = Voice::Paused;
                    self.control.invalidate();
                    self.task = Task::Paused;
                    self.end_execution();
                    transition.effects.push(Pause);
                } else {
                    return Ok(self.ignored());
                }
            }
            "execute" => {
                let kind = request["kind"].as_str().ok_or("badRequest")?;
                if self.execution != Execution::Idle
                    || self.commands.safety.checking()
                    || !self.accepts_input(request["nowNs"].as_u64()) && !commands::api::allowed_without_input(kind)
                {
                    return Ok(self.ignored());
                }
                self.operation = self.operation.checked_add(1).ok_or("operationLimit")?;
                self.execution = Execution::Executing;
                self.control.cleared = false;
                let policy = protocol::command(kind);
                self.review = if policy.action == protocol::Action::Review { Review::Pending } else { Review::None };
                if self.voice != Voice::Paused {
                    self.task = Task::Working;
                }
                self.active = Some(policy);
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
                    let empty = self.commands.queue.is_empty();
                    transition.finish_task = finished && (policy.action != protocol::Action::Task || empty);
                    transition.mark_frame = policy.wait_for_change && !holding && !routed && !finished;
                    if transition.mark_frame && empty {
                        self.execution = Execution::AwaitingFrame;
                    }
                } else {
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
                if self.voice == Voice::Off || hangup || interrupted {
                    transition.voice_cue = cue::ending(self.voice, "TaskFinished");
                    self.close();
                    transition.effects.push(Disconnect);
                } else {
                    self.task = if self.voice == Voice::Paused { Task::Paused } else { Task::Idle };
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
                if request["op"] == "apply" { self.control.cleared = false; }
                let allowed = self.accepts_input(None);
                Ok(commands::api::controlled_call(Some(&mut self.commands), request, allowed))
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
        "handshake" => protocol::handshake(request),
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
