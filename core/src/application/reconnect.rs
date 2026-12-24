use serde::Serialize;
use serde_json::{Value, json};

use super::{Connection, Effect, Task, Transition, Voice};

pub(super) const OFFICIAL_LIMIT: u32 = 3;
const NANOS: f64 = 1_000_000_000.0;
const SECOND: u64 = 1_000_000_000;
const LAUNCHER_RECHECK: u64 = 100_000_000;
const RECOVERABLE_REASONS: &[&str] = &["expired", "server_closed"];

#[derive(Clone, Copy, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum Outcome {
    Reconnect,
    Terminal,
    Handback,
}

#[derive(Clone, Copy, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum Failure {
    Disconnected,
    ConnectionFailed,
}

impl Failure {
    fn notice(self) -> &'static str {
        let id = match self {
            Failure::Disconnected => "notice.connectionLost",
            Failure::ConnectionFailed => "notice.connectionFailed",
        };
        crate::ui::copy::lookup(id).unwrap()
    }
}

pub(super) fn flag(request: &Value, key: &str, default: bool) -> Result<bool, &'static str> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(default),
        Some(value) => value.as_bool().ok_or("badRequest"),
    }
}

#[derive(Clone, Default)]
pub(super) struct Submission {
    pub id: Option<String>,
    pub text: Option<String>,
    pub from_voice: bool,
    pub accepted: bool,
    placeholder: bool,
}

impl Submission {
    pub(super) fn approves(&self) -> bool {
        self.id.as_deref().is_some_and(crate::ui::denial::is_approval)
    }

    pub(super) fn parse(request: &Value) -> Result<Option<Self>, &'static str> {
        let text = |key: &str| match request.get(key) {
            None | Some(Value::Null) => Ok(None),
            Some(value) => value.as_str().map(|text| Some(text.to_owned())).ok_or("badRequest"),
        };
        let id = text("submissionId")?;
        if id.as_deref().is_some_and(|id| !crate::commands::command::valid_id(id)) {
            return Err("badRequest");
        }
        let text = text("text")?;
        let from_voice = flag(request, "fromVoice", false)?;
        Ok((id.is_some() || text.is_some() || from_voice).then_some(Self { id, text, from_voice, accepted: false, placeholder: false }))
    }
}

#[derive(Clone, Default)]
pub(super) struct Policy {
    pub official: Option<bool>,
    pub reasons: Vec<String>,
    pub resend_text: bool,
}

impl Policy {
    pub(super) fn parse(request: &Value) -> Result<Self, &'static str> {
        let official = match request.get("official") {
            None | Some(Value::Null) => None,
            Some(value) => Some(value.as_bool().ok_or("badRequest")?),
        };
        let reasons = match request.get("reconnectReasons") {
            None | Some(Value::Null) => Vec::new(),
            Some(Value::Array(items)) => items
                .iter()
                .map(|item| item.as_str().map(str::to_owned).ok_or("badRequest"))
                .collect::<Result<_, _>>()?,
            Some(_) => return Err("badRequest"),
        };
        Ok(Self { official, reasons, resend_text: flag(request, "resendText", false)? })
    }

    fn limit(&self) -> Option<u32> {
        (self.official == Some(true)).then_some(OFFICIAL_LIMIT)
    }
}

#[derive(Default)]
pub(super) struct Reconnect {
    pub policy: Policy,
    pub attempts: u32,
    pub close_reason: Option<String>,
    pub failure: Option<Failure>,
    pub delay: Option<f64>,
    pub deadline_ns: u64,
    pub now_ns: u64,
    pub launcher: bool,
    pub replaying: bool,
}

#[inline(never)]
pub(super) fn base_delay(attempt: u32) -> f64 {
    match attempt {
        0 => 1.0,
        1..=4 => f64::from(1u32 << (attempt - 1)),
        _ => 10.0,
    }
}

pub(super) fn delay(attempt: u32, official: bool, jitter: f64) -> f64 {
    let base = base_delay(attempt);
    if official { base + base * jitter } else { base }
}

impl Reconnect {
    pub(super) fn reset(&mut self) {
        self.attempts = 0;
        self.close_reason = None;
        self.delay = None;
        self.launcher = false;
    }

    pub(super) fn can_schedule(&self) -> bool {
        self.policy.limit().is_none_or(|limit| self.attempts < limit)
    }

    pub(super) fn schedule(&mut self, jitter: f64, now_ns: u64) {
        self.attempts = self.attempts.saturating_add(1);
        let seconds = delay(self.attempts, self.policy.official == Some(true), jitter);
        self.delay = Some(seconds);
        self.now_ns = now_ns;
        self.deadline_ns = now_ns.saturating_add((seconds * NANOS).round() as u64);
        self.launcher = false;
    }

    pub(super) fn due(&self) -> bool {
        self.now_ns >= self.deadline_ns
    }

    fn countdown(&self) -> u64 {
        self.deadline_ns.saturating_sub(self.now_ns).div_ceil(SECOND).max(1)
    }

    fn next_tick(&self) -> u64 {
        if self.launcher {
            self.now_ns.saturating_add(LAUNCHER_RECHECK)
        } else {
            self.deadline_ns.saturating_sub((self.countdown() - 1).saturating_mul(SECOND)).max(self.now_ns)
        }
    }

    pub(super) fn exhausted_notice(&self) -> &'static str {
        self.failure.unwrap_or(Failure::Disconnected).notice()
    }

    pub(super) fn state(&self, waiting: bool, submission: Option<&Submission>) -> Value {
        let countdown = waiting.then(|| self.countdown());
        let note = if !waiting {
            None
        } else if self.launcher {
            crate::ui::copy::lookup("reconnect.launcher").map(str::to_owned)
        } else {
            Some(crate::ui::copy::text("reconnect.countdown", &[("seconds", json!(countdown))]))
        };
        let replay = submission.map(|submission| {
            json!({
                "submissionId": submission.id, "text": submission.text, "fromVoice": submission.from_voice,
                "placeholder": submission.placeholder,
                "resendText": self.policy.resend_text && submission.text.is_some(),
            })
        });
        json!({
            "attempts": self.attempts, "limit": self.policy.limit(), "delay": if waiting { self.delay } else { None },
            "countdown": countdown, "launcher": waiting && self.launcher, "note": note,
            "deadlineNs": waiting.then_some(self.deadline_ns), "nextTickNs": waiting.then(|| self.next_tick()),
            "closeReason": self.close_reason, "failure": self.failure, "replaying": self.replaying,
            "replay": replay,
        })
    }
}

impl super::Application {
    fn end_connection(&mut self, voice: Voice) {
        self.end();
        self.reconnect.close_reason = None;
        self.voice = voice;
        self.start_cue_pending &= voice != Voice::Off;
    }

    pub(super) fn has_task(&self) -> bool {
        self.submission.as_ref().is_some_and(|submission| !submission.placeholder)
    }

    pub(super) fn typed_task(&self) -> bool {
        self.submission.as_ref().is_some_and(|submission| !submission.placeholder && !submission.from_voice)
    }

    fn give_up(&mut self, transition: &mut Transition) {
        let from_voice = !self.typed_task();
        transition.outcome = Some(if from_voice { Outcome::Terminal } else { Outcome::Handback });
        transition.notice = Some(self.reconnect.exhausted_notice());
        transition.exhausted = true;
        self.end_connection(Voice::Off);
        transition.effects.push(Effect::Lost);
    }

    fn stop_preparing(&mut self, transition: &mut Transition) {
        transition.outcome = Some(Outcome::Terminal);
        transition.notice = Some(self.reconnect.exhausted_notice());
        self.end_connection(Voice::Off);
        transition.effects.push(Effect::Lost);
    }

    fn wait(&mut self, jitter: f64, now: u64, transition: &mut Transition) {
        self.reconnect.schedule(jitter, now);
        self.end_execution();
        self.connection = Connection::Waiting;
        self.task = Task::Idle;
        self.commands = Default::default();
        self.info = Default::default();
        transition.outcome = Some(Outcome::Reconnect);
        transition.effects.push(Effect::Wait);
    }

    pub(super) fn lost(&mut self, request: &Value) -> super::Reply {
        if !matches!(self.connection, Connection::Connecting | Connection::Ready | Connection::Closing) {
            return Ok(self.ignored());
        }
        let cause = Cause::parse(&request["cause"])?;
        let now = request["nowNs"].as_u64().ok_or("badRequest")?;
        let editing = flag(request, "editing", false)?;
        let preparing = flag(request, "preparing", false)?;
        let official = self.reconnect.policy.official.ok_or("unknownEndpoint")?;
        let jitter = match request.get("jitter") {
            None | Some(Value::Null) if !official => 0.0,
            value => value.and_then(Value::as_f64).filter(|jitter| (0.0..=1.0).contains(jitter)).ok_or("badJitter")?,
        };
        let limited = official
            && cause.kind != "local"
            && self.saved_error.as_ref().is_some_and(|error| error["code"] == super::protocol::USAGE_LIMITED);
        let cancelled = cause.kind == "local" && cause.fields["category"] == "cancelled";
        let returned = self
            .submission
            .as_ref()
            .filter(|submission| limited && !submission.accepted && !submission.from_voice && !submission.approves())
            .and_then(|submission| submission.text.clone());
        let mut transition = Transition { withdraws: limited || cancelled, returned, ..Transition::default() };
        if preparing && !self.reconnect.replaying {
            transition.outcome = Some(Outcome::Terminal);
            self.end_connection(Voice::Off);
            transition.effects.push(Effect::Lost);
            return Ok(self.snapshot(transition));
        }
        if preparing {
            self.reconnect.failure = Some(Failure::ConnectionFailed);
            if cause.is_transient_authorization() && self.reconnect.can_schedule() {
                self.wait(jitter, now, &mut transition);
            } else {
                self.stop_preparing(&mut transition);
            }
            return Ok(self.snapshot(transition));
        }
        let context = Context {
            saved_error: self.saved_error.as_ref(),
            session_close: self.session_close.as_deref(),
            close_reason: self.reconnect.close_reason.as_deref(),
            reasons: &self.reconnect.policy.reasons,
            official,
            typed_task: self.typed_task(),
        };
        let outcome = classify(&cause, &context);
        let recorded = recorded_close_reason(&cause, &context);
        let resumable = self.has_task() || self.voice != Voice::Off && !editing;
        if outcome != Outcome::Reconnect || !resumable {
            if outcome == Outcome::Reconnect {
                transition.notice = Some(self.reconnect.exhausted_notice());
            }
            transition.outcome = Some(if outcome == Outcome::Reconnect { Outcome::Terminal } else { outcome });
            self.end_connection(Voice::Off);
            transition.effects.push(Effect::Lost);
            return Ok(self.snapshot(transition));
        }
        if !self.has_task() {
            self.submission = Some(Submission { from_voice: true, placeholder: true, ..Submission::default() });
        }
        if !self.reconnect.can_schedule() {
            self.give_up(&mut transition);
            return Ok(self.snapshot(transition));
        }
        if recorded.is_some() {
            self.reconnect.close_reason = recorded;
        }
        self.wait(jitter, now, &mut transition);
        Ok(self.snapshot(transition))
    }

    pub(super) fn tick(&mut self, request: &Value) -> super::Reply {
        if self.connection != Connection::Waiting {
            return Ok(self.ignored());
        }
        let now = request["nowNs"].as_u64().ok_or("badRequest")?;
        let editing = flag(request, "editing", false)?;
        self.reconnect.now_ns = self.reconnect.now_ns.max(now);
        let mut transition = Transition::default();
        if !self.reconnect.due() {
            return Ok(self.snapshot(transition));
        }
        if editing {
            self.reconnect.launcher = true;
            return Ok(self.snapshot(transition));
        }
        let policy = &self.reconnect.policy;
        if self.reconnect.close_reason.as_ref().is_some_and(|reason| !policy.reasons.contains(reason)) {
            self.give_up(&mut transition);
            return Ok(self.snapshot(transition));
        }
        let generation = self.generation.checked_add(1).ok_or("generationLimit")?;
        let mut reconnect = std::mem::take(&mut self.reconnect);
        reconnect.replaying = true;
        reconnect.launcher = false;
        reconnect.delay = None;
        let typed = self.submission.as_ref().is_some_and(|submission| submission.text.is_some());
        let task = if typed { Task::Submitting } else { Task::Idle };
        *self = Self {
            generation,
            connection: Connection::Connecting,
            task,
            voice: self.voice,
            history: std::mem::take(&mut self.history),
            prepared_history: self.prepared_history,
            control: super::control::Control::start(generation),
            reconnect,
            submission: self.submission.take(),
            start_cue_pending: self.start_cue_pending,
            ..Self::default()
        };
        transition.effects.push(Effect::Reconnect);
        Ok(self.snapshot(transition))
    }
}

pub(super) struct Cause<'a> {
    kind: &'a str,
    fields: &'a Value,
}

impl<'a> Cause<'a> {
    pub(super) fn parse(value: &'a Value) -> Result<Self, &'static str> {
        let kind = value["kind"].as_str().ok_or("badRequest")?;
        if !matches!(kind, "transport" | "local") {
            return Err("badCause");
        }
        Ok(Self { kind, fields: value })
    }

    pub(super) fn is_transient_authorization(&self) -> bool {
        self.kind == "local" && matches!(self.fields["category"].as_str(), Some("credentials" | "authUnavailable"))
    }
}

pub(super) struct Context<'a> {
    pub saved_error: Option<&'a Value>,
    pub session_close: Option<&'a str>,
    pub close_reason: Option<&'a str>,
    pub reasons: &'a [String],
    pub official: bool,
    pub typed_task: bool,
}

pub(super) fn service_busy(error: &Value) -> bool {
    error["type"] == "service_unavailable_error"
        && matches!(error["code"].as_str(), Some("internal_error" | "model_busy"))
}

pub(super) fn model_stuck(error: &Value) -> bool {
    error["code"] == "gateway_error" && error["type"] == "model_stuck"
}

pub(super) fn server_error(error: &Value, context: &Context) -> Outcome {
    match error["code"].as_str() {
        Some("forbidden") => Outcome::Handback,
        _ if service_busy(error) || model_stuck(error) => Outcome::Handback,
        Some(super::protocol::USAGE_LIMITED) if context.official || context.close_reason.is_some() => Outcome::Terminal,
        Some("invalid_session" | "main_dot_unavailable") if context.close_reason == Some("expired") => {
            Outcome::Terminal
        }
        Some(
            "history_unavailable"
            | "model_not_found"
            | "state_resync_required"
            | "history_already_started"
            | "history_writer_fenced"
            | "history_checkpoint_failed",
        ) => Outcome::Terminal,
        _ => Outcome::Reconnect,
    }
}

fn local(category: Option<&str>, context: &Context) -> Outcome {
    match category {
        Some(
            "cancelled" | "localDisplay" | "commandSetup" | "inputRelease" | "capturePermission" | "screenshotScale"
            | "authorization",
        ) => Outcome::Terminal,
        Some("authUnavailable" | "credentials" | "channelAuth") => Outcome::Handback,
        Some("microphoneStart") if !context.typed_task => Outcome::Terminal,
        _ => Outcome::Reconnect,
    }
}

fn closed(reason: &str, context: &Context) -> Outcome {
    if reason == "protocol_error" {
        return Outcome::Reconnect;
    }
    let listed = context.reasons.iter().any(|allowed| allowed == reason);
    if RECOVERABLE_REASONS.contains(&reason) && listed { Outcome::Reconnect } else { Outcome::Terminal }
}

pub(super) fn classify(cause: &Cause, context: &Context) -> Outcome {
    if cause.kind == "local" {
        return local(cause.fields["category"].as_str(), context);
    }
    match (context.saved_error, context.session_close) {
        (Some(error), _) => server_error(error, context),
        (None, Some(reason)) => closed(reason, context),
        (None, None) => Outcome::Reconnect,
    }
}

pub(super) fn recorded_close_reason(cause: &Cause, context: &Context) -> Option<String> {
    let reason = context.session_close.filter(|_| cause.kind == "transport" && context.saved_error.is_none())?;
    (reason != "protocol_error").then(|| reason.to_owned())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn context<'a>(reasons: &'a [String], close_reason: Option<&'a str>, official: bool) -> Context<'a> {
        Context { saved_error: None, session_close: None, close_reason, reasons, official, typed_task: false }
    }

    #[test]
    fn nothing_from_the_old_connection_reaches_the_new_one() {
        use crate::application::{Application, call};
        let mut app = Application::default();
        let send = |app: &mut Application, request: Value| call(Some(app), &request);
        send(&mut app, json!({"version":1,"op":"start","voice":false,"official":true}));
        let created = |generation: u64| {
            json!({"version":1,"op":"server","generation":generation,"expectedSessionId":"s",
                "event":{"type":"session.created","session":{"id":"s"}}})
        };
        send(&mut app, created(1));
        send(&mut app, json!({"version":1,"op":"submit","generation":1,"id":"e1","text":"Hi","submissionId":"s1"}));
        send(
            &mut app,
            json!({"version":1,"op":"server","generation":1,"event":{"type":"computer.commands","batch_seq":4}}),
        );
        let apply = json!({"version":1,"op":"domain","domain":"commands","generation":1,"request":{
            "op":"apply","nowNtp":3_000_000_000_000_i64,"gate":{"input":true,"frame":true,"stale":[]},
            "updates":[{"op":"begin","command_id":"first","command_type":"computer.text"},
                {"op":"delta","command_id":"first","field":"text","append":"x"},
                {"op":"ready","command_id":"first","command":{"type":"computer.text","text":"x"}}]}});
        send(&mut app, apply);
        send(&mut app, json!({"version":1,"op":"execute","generation":1,"kind":"computer.confirm"}));
        assert!(!app.commands.queue.is_empty() || app.commands.queue.active().is_some());
        assert!(app.review == super::super::Review::Pending);
        send(
            &mut app,
            json!({"version":1,"op":"lost","generation":1,"nowNs":0,"cause":{"kind":"transport"},"jitter":0}),
        );
        let state = send(&mut app, json!({"version":1,"op":"tick","generation":1,"nowNs":1_000_000_000}));
        assert_eq!(state["ok"]["effects"], json!(["reconnect"]));
        assert!(app.commands.queue.is_empty() && app.commands.queue.active().is_none());
        assert!(!app.commands.safety.checking());
        assert!(app.active.is_none() && app.saved_error.is_none());
        assert!(app.review == super::super::Review::None);
        assert!(app.execution == super::super::Execution::Idle);
        assert_eq!(app.operation, 0);
        let batch = send(
            &mut app,
            json!({"version":1,"op":"server","generation":2,"event":{"type":"computer.commands","batch_seq":4}}),
        );
        assert_eq!(batch["error"], "unverifiedSession");
        let mut app = Application::default();
        send(&mut app, json!({"version":1,"op":"start","voice":false,"official":true}));
        send(&mut app, created(1));
        send(&mut app, json!({"version":1,"op":"submit","generation":1,"id":"e1","text":"Hi","submissionId":"s1"}));
        send(
            &mut app,
            json!({"version":1,"op":"lost","generation":1,"nowNs":0,"cause":{"kind":"transport"},"jitter":0}),
        );
        send(&mut app, json!({"version":1,"op":"tick","generation":1,"nowNs":1_000_000_000}));
        send(&mut app, created(2));
        let receipt = json!({"version":1,"op":"server","generation":2,"event":{
            "type":"input.accepted","delivery":"inference_transport","client_event_id":"e1","submission_id":"s1"}});
        let state = send(&mut app, receipt);
        assert_eq!(state["ok"]["effects"], json!(["observe", "history"]));
        assert_eq!(state["ok"]["task"], "submitting");
        assert_eq!(state["ok"]["info"], json!({"label": null, "windowIndex": null}));
        let batch = send(
            &mut app,
            json!({"version":1,"op":"server","generation":2,"event":{"type":"computer.commands","batch_seq":1}}),
        );
        assert_eq!(batch["ok"]["effects"], json!(["observe", "history", "commands"]));
    }

    #[test]
    fn text_still_arriving_when_the_connection_drops_is_never_typed_later() {
        let mut app = official(false, json!({}));
        let batch = |generation: u64, sequence: u64| server(generation, json!({"type":"computer.commands","batch_seq":sequence}));
        let apply = |generation: u64, updates: Value| {
            json!({"op":"domain","domain":"commands","generation":generation,"request":{
                "op":"apply","nowNtp":3_000_000_000_000_i64,"gate":{"input":true,"frame":true,"stale":[]},"updates":updates}})
        };
        let more = |text: &str| json!({"op":"delta","command_id":"typed","field":"text","append":text});
        let begin = json!({"op":"begin","command_id":"typed","command_type":"computer.text"});
        send(&mut app, batch(1, 1));
        send(&mut app, apply(1, json!([begin, more("half a sent")])));
        assert!(!app.commands.queue.is_empty());
        assert_eq!(send(&mut app, transport(1))["ok"]["effects"], json!(["wait"]));
        assert!(app.commands.queue.is_empty());
        send(&mut app, tick_at(1, 1_000_000_000));
        send(&mut app, created_on(2));
        send(&mut app, batch(2, 1));
        send(&mut app, apply(1, json!([more("ence")])));
        send(&mut app, apply(2, json!([more("ence")])));
        assert!(app.commands.queue.is_empty() && app.commands.queue.active().is_none());
        send(&mut app, apply(2, json!([begin, more("new")])));
        assert!(!app.commands.queue.is_empty());
    }

    fn send(app: &mut crate::application::Application, request: Value) -> Value {
        let mut request = request;
        request["version"] = json!(1);
        crate::application::call(Some(app), &request)
    }

    fn connected(voice: bool, extra: Value) -> crate::application::Application {
        let mut app = crate::application::Application::default();
        let mut start = json!({"op":"start","voice":voice,"official":true});
        start.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
        send(&mut app, start);
        let created = json!({"op":"server","generation":1,"expectedSessionId":"s",
            "event":{"type":"session.created","session":{"id":"s"}}});
        send(&mut app, created);
        app
    }

    fn transport(generation: u64) -> Value {
        json!({"op":"lost","generation":generation,"nowNs":0,"cause":{"kind":"transport"},"jitter":0})
    }

    #[test]
    fn local_endings_never_reconnect() {
        let typed = json!({"op":"submit","generation":1,"id":"e1","text":"Hi","submissionId":"s1"});
        let mut stopped = connected(false, json!({}));
        send(&mut stopped, typed.clone());
        assert_eq!(send(&mut stopped, json!({"op":"stop","generation":1}))["ok"]["connection"], "closing");
        assert_eq!(send(&mut stopped, transport(1))["ok"]["ignored"], true);

        let mut connecting = crate::application::Application::default();
        send(&mut connecting, json!({"op":"start","voice":true,"official":true}));
        send(&mut connecting, json!({"op":"stop","generation":1}));
        assert_eq!(send(&mut connecting, transport(1))["ok"]["ignored"], true);

        let mut hangup = connected(true, json!({}));
        send(&mut hangup, typed.clone());
        send(&mut hangup, json!({"op":"finish","generation":1,"hangup":true,"interrupted":false}));
        assert_eq!(send(&mut hangup, transport(1))["ok"]["ignored"], true);

        let mut blocked = connected(false, json!({}));
        send(&mut blocked, typed);
        let safety = |event: Value| json!({"op":"server","generation":1,"event":event});
        send(&mut blocked, safety(json!({"type":"computer.safety.started","check_id":"one"})));
        let finished = json!({"type":"computer.safety.finished","check_id":"one","outcome":"blocked"});
        assert_eq!(send(&mut blocked, safety(finished))["ok"]["safetyFailure"], "failure.safetyBlocked");
        assert_eq!(send(&mut blocked, transport(1))["ok"]["ignored"], true);
    }

    #[test]
    fn a_saved_server_error_decides_a_later_transport_loss() {
        let mut app = connected(false, json!({}));
        send(&mut app, json!({"op":"submit","generation":1,"id":"e1","text":"Hi","submissionId":"s1"}));
        send(&mut app, json!({"op":"server","generation":1,"event":{"type":"error","error":{"code":"forbidden"}}}));
        let state = send(&mut app, transport(1));
        assert_eq!(state["ok"]["effects"], json!(["lost"]));
        assert_eq!(state["ok"]["reconnect"]["outcome"], "handback");
        let mut cancelled = connected(false, json!({}));
        send(&mut cancelled, json!({"op":"submit","generation":1,"id":"e1","text":"Hi"}));
        send(
            &mut cancelled,
            json!({"op":"server","generation":1,"event":{"type":"error","error":{"code":"server_error"}}}),
        );
        let local =
            json!({"op":"lost","generation":1,"nowNs":0,"cause":{"kind":"local","category":"cancelled"},"jitter":0});
        assert_eq!(send(&mut cancelled, local)["ok"]["reconnect"]["outcome"], "terminal");
    }

    #[test]
    fn only_a_deciding_close_reason_is_recorded() {
        let mut app = connected(false, json!({}));
        send(&mut app, json!({"op":"submit","generation":1,"id":"e1","text":"Hi"}));
        send(&mut app, json!({"op":"server","generation":1,"event":{"type":"error","error":{"code":"server_error"}}}));
        let state = send(&mut app, transport(1));
        assert_eq!(state["ok"]["effects"], json!(["wait"]));
        assert_eq!(state["ok"]["reconnect"]["closeReason"], Value::Null);
        let state = send(&mut app, json!({"op":"tick","generation":1,"nowNs":2_000_000_000_u64}));
        assert_eq!(state["ok"]["effects"], json!(["reconnect"]));
    }

    #[test]
    fn protocol_errors_without_a_saved_error_follow_the_default() {
        let mut app = connected(false, json!({}));
        send(&mut app, json!({"op":"submit","generation":1,"id":"e1","text":"Hi"}));
        send(&mut app, server(1, json!({"type":"session.closed","reason":"protocol_error"})));
        let state = send(&mut app, transport(1));
        assert_eq!(state["ok"]["effects"], json!(["wait"]));
        assert_eq!(state["ok"]["reconnect"]["closeReason"], Value::Null);
    }

    #[test]
    fn submit_always_replaces_the_submission() {
        let mut app = connected(false, json!({}));
        send(&mut app, json!({"op":"submit","generation":1,"id":"e1","text":"Old","submissionId":"s1"}));
        let state = send(&mut app, json!({"op":"submit","generation":1,"id":"e2"}));
        assert_eq!(state["ok"]["reconnect"]["replay"], Value::Null);
    }

    #[test]
    fn a_ready_session_clears_the_recorded_failure() {
        let mut app = connected(false, json!({}));
        send(&mut app, json!({"op":"submit","generation":1,"id":"e1","text":"Hi"}));
        send(&mut app, transport(1));
        send(&mut app, json!({"op":"tick","generation":1,"nowNs":1_000_000_000_u64}));
        let credentials = json!({"op":"lost","generation":2,"nowNs":1_000_000_000_u64,"jitter":0,"preparing":true,
            "cause":{"kind":"local","category":"credentials"}});
        assert_eq!(send(&mut app, credentials)["ok"]["reconnect"]["failure"], "connectionFailed");
        send(&mut app, json!({"op":"tick","generation":2,"nowNs":4_000_000_000_u64}));
        let created = json!({"op":"server","generation":3,"expectedSessionId":"t",
            "event":{"type":"session.created","session":{"id":"t"}}});
        assert_eq!(send(&mut app, created)["ok"]["reconnect"]["failure"], Value::Null);
        send(&mut app, transport(3));
        send(&mut app, json!({"op":"tick","generation":3,"nowNs":9_000_000_000_u64}));
        let created = json!({"op":"server","generation":4,"expectedSessionId":"u",
            "event":{"type":"session.created","session":{"id":"u"}}});
        send(&mut app, created);
        let state = send(&mut app, transport(4));
        assert_eq!(state["ok"]["reconnect"]["notice"], "Connection lost");
    }

    #[test]
    fn a_typed_task_keeps_working_while_waiting() {
        let mut app = connected(false, json!({}));
        send(&mut app, json!({"op":"submit","generation":1,"id":"e1","text":"Hi"}));
        let state = send(&mut app, transport(1));
        assert_eq!(state["ok"]["connection"], "waiting");
        assert_eq!(state["ok"]["working"], true);
        let mut voice = connected(true, json!({}));
        assert_eq!(send(&mut voice, transport(1))["ok"]["working"], false);
    }

    #[test]
    fn nothing_left_to_continue_still_explains_the_loss() {
        let mut app = connected(false, json!({}));
        let state = send(&mut app, transport(1));
        assert_eq!(state["ok"]["reconnect"]["outcome"], "terminal");
        assert_eq!(state["ok"]["reconnect"]["notice"], "Connection lost");
    }

    #[test]
    fn startup_errors_on_a_replayed_connection_are_classified() {
        let mut app = connected(false, json!({"reconnectReasons":["expired"]}));
        send(&mut app, json!({"op":"submit","generation":1,"id":"e1","text":"Hi","submissionId":"s1"}));
        send(&mut app, transport(1));
        send(&mut app, json!({"op":"tick","generation":1,"nowNs":1_000_000_000_u64}));
        let startup = |app: &mut crate::application::Application, generation: u64, code: &str| {
            send(app, server(generation, json!({"type":"error","error":{"code":code}})));
            send(app, transport(generation))
        };
        let state = startup(&mut app, 2, "history_store_unavailable");
        assert_eq!(state["ok"]["effects"], json!(["wait"]));
        assert_eq!(state["ok"]["reconnect"]["failure"], Value::Null);
        send(&mut app, json!({"op":"tick","generation":2,"nowNs":4_000_000_000_u64}));
        let state = startup(&mut app, 3, "model_not_found");
        assert_eq!(state["ok"]["reconnect"]["outcome"], "terminal");
        assert_eq!(state["ok"]["reconnect"]["notice"], Value::Null);
    }

    #[test]
    fn only_preparation_failures_use_the_preparation_rule() {
        let preparing = |generation: u64, category: &str| {
            json!({"op":"lost","generation":generation,"nowNs":0,"jitter":0,"preparing":true,
                "cause":{"kind":"local","category":category}})
        };
        let mut first = crate::application::Application::default();
        send(&mut first, json!({"op":"start","voice":false,"official":true,"text":"Hi","submissionId":"s1"}));
        let state = send(&mut first, preparing(1, "credentials"));
        assert_eq!(state["ok"]["effects"], json!(["lost"]));
        assert_eq!(state["ok"]["reconnect"]["outcome"], "terminal");

        let mut replay = connected(false, json!({}));
        send(&mut replay, json!({"op":"submit","generation":1,"id":"e1","text":"Hi"}));
        send(&mut replay, transport(1));
        send(&mut replay, json!({"op":"tick","generation":1,"nowNs":1_000_000_000_u64}));
        let state = send(&mut replay, preparing(2, "credentials"));
        assert_eq!(state["ok"]["effects"], json!(["wait"]));
        assert_eq!(state["ok"]["reconnect"]["failure"], "connectionFailed");
        send(&mut replay, json!({"op":"tick","generation":2,"nowNs":9_000_000_000_u64}));
        let state = send(&mut replay, preparing(3, "authorization"));
        assert_eq!(state["ok"]["effects"], json!(["lost"]));
        assert_eq!(state["ok"]["reconnect"]["notice"], "Couldn’t connect to Skydive");
    }

    #[test]
    fn the_first_connection_carries_its_submission() {
        let mut app = crate::application::Application::default();
        let start = json!({"op":"start","voice":false,"official":true,"text":"Hi","submissionId":"s1"});
        let state = send(&mut app, start);
        let replay = json!({"submissionId":"s1","text":"Hi","fromVoice":false,"placeholder":false,"resendText":false});
        assert_eq!(state["ok"]["reconnect"]["replay"], replay);
        let failure = json!({"op":"server","generation":1,
            "event":{"type":"error","error":{"code":"history_store_unavailable"}}});
        send(&mut app, failure);
        let state = send(&mut app, transport(1));
        assert_eq!(state["ok"]["effects"], json!(["wait"]));
        let mut voice = crate::application::Application::default();
        let state = send(&mut voice, json!({"op":"start","voice":true,"fromVoice":true}));
        assert_eq!(state["ok"]["reconnect"]["replay"]["fromVoice"], true);
        let bad = json!({"op":"start","voice":false,"submissionId":" "});
        assert_eq!(send(&mut crate::application::Application::default(), bad)["error"], "badRequest");
    }

    fn ok(state: &Value) -> &Value {
        &state["ok"]
    }

    fn official(voice: bool, extra: Value) -> crate::application::Application {
        let mut fields = json!({"official":true,"reconnectReasons":["expired"],"text":"Hi","submissionId":"s1"});
        fields.as_object_mut().unwrap().extend(extra.as_object().unwrap().clone());
        connected(voice, fields)
    }

    fn server(generation: u64, event: Value) -> Value {
        json!({"op":"server","generation":generation,"event":event})
    }

    fn created_on(generation: u64) -> Value {
        json!({"op":"server","generation":generation,"expectedSessionId":"s",
            "event":{"type":"session.created","session":{"id":"s"}}})
    }

    fn tick_at(generation: u64, now: u64) -> Value {
        json!({"op":"tick","generation":generation,"nowNs":now})
    }

    #[test]
    fn local_endings_hold_in_every_connection_state() {
        let states = ["connecting", "ready", "closingAfterClose", "closingAfterError", "waiting"];
        let actions = [
            ("stop", json!({"op":"stop","generation":1})),
            ("finish", json!({"op":"finish","generation":1,"hangup":true,"interrupted":false})),
            ("disconnect", json!({"op":"disconnect","generation":1})),
        ];
        for state in states {
            for (name, action) in &actions {
                if *name == "finish" && matches!(state, "connecting" | "waiting") {
                    continue;
                }
                let mut app = crate::application::Application::default();
                let start = json!({"op":"start","voice":false,"official":true,"reconnectReasons":["expired"],
                    "text":"Hi","submissionId":"s1"});
                send(&mut app, start);
                if state != "connecting" {
                    send(&mut app, created_on(1));
                }
                match state {
                    "closingAfterClose" => {
                        send(&mut app, server(1, json!({"type":"session.closed","reason":"expired"})));
                    }
                    "closingAfterError" => {
                        send(&mut app, server(1, json!({"type":"error","error":{"code":"server_error"}})));
                    }
                    "waiting" => {
                        assert_eq!(ok(&send(&mut app, transport(1)))["connection"], "waiting");
                    }
                    _ => (),
                }
                let acted = send(&mut app, action.clone());
                assert_eq!(ok(&acted)["ignored"], false, "{state} {name}: {acted}");
                let lost = send(&mut app, transport(1));
                assert_eq!(ok(&lost)["ignored"], true, "{state} {name}: {lost}");
                let tick = send(&mut app, tick_at(1, 60_000_000_000));
                assert_eq!(ok(&tick)["ignored"], true, "{state} {name}: {tick}");
            }
        }
    }

    #[test]
    fn a_disconnect_without_a_close_reason_keeps_the_previous_one() {
        let mut app = official(false, json!({}));
        send(&mut app, server(1, json!({"type":"session.closed","reason":"expired"})));
        assert_eq!(ok(&send(&mut app, transport(1)))["reconnect"]["closeReason"], "expired");
        send(&mut app, tick_at(1, 2_000_000_000));
        send(&mut app, created_on(2));
        assert_eq!(ok(&send(&mut app, transport(2)))["reconnect"]["closeReason"], "expired");
        send(&mut app, tick_at(2, 9_000_000_000));
        send(&mut app, server(3, json!({"type":"error","error":{"code":"invalid_session"}})));
        let state = send(&mut app, transport(3));
        assert_eq!(ok(&state)["effects"], json!(["lost"]));
        assert_eq!(ok(&state)["reconnect"]["closeReason"], Value::Null);
    }

    #[test]
    fn exhaustion_is_reported_apart_from_the_classification() {
        let mut app = official(false, json!({}));
        let mut generation = 1;
        for attempt in 1..=3_u64 {
            let state = send(&mut app, transport(generation));
            assert_eq!(ok(&state)["reconnect"]["exhausted"], false);
            send(&mut app, tick_at(generation, attempt * 20_000_000_000));
            generation += 1;
            send(&mut app, created_on(generation));
        }
        let state = send(&mut app, transport(generation));
        assert_eq!(ok(&state)["reconnect"]["outcome"], "handback");
        assert_eq!(ok(&state)["reconnect"]["exhausted"], true);
        assert_eq!(ok(&state)["reconnect"]["closeReason"], Value::Null);
        let mut forbidden = official(false, json!({}));
        send(&mut forbidden, server(1, json!({"type":"error","error":{"code":"forbidden"}})));
        let state = send(&mut forbidden, transport(1));
        assert_eq!(ok(&state)["reconnect"]["outcome"], "handback");
        assert_eq!(ok(&state)["reconnect"]["exhausted"], false);
    }

    #[test]
    fn a_preparation_stop_is_not_an_exhaustion() {
        let mut app = official(false, json!({}));
        send(&mut app, transport(1));
        send(&mut app, tick_at(1, 2_000_000_000));
        let preparing = json!({"op":"lost","generation":2,"nowNs":2_000_000_000_u64,"jitter":0,"preparing":true,
            "cause":{"kind":"local","category":"authorization"}});
        let state = send(&mut app, preparing);
        assert_eq!(ok(&state)["reconnect"]["outcome"], "terminal");
        assert_eq!(ok(&state)["reconnect"]["exhausted"], false);
        assert_eq!(ok(&state)["reconnect"]["notice"], "Couldn’t connect to Skydive");
    }

    #[test]
    fn a_voice_placeholder_still_counts_as_voice_only() {
        let mut app = connected(true, json!({"official":true}));
        assert_eq!(ok(&send(&mut app, transport(1)))["effects"], json!(["wait"]));
        send(&mut app, tick_at(1, 2_000_000_000));
        send(&mut app, created_on(2));
        let editing =
            json!({"op":"lost","generation":2,"nowNs":0,"cause":{"kind":"transport"},"jitter":0,"editing":true});
        let state = send(&mut app, editing);
        assert_eq!(ok(&state)["effects"], json!(["lost"]), "{state}");
    }

    #[test]
    fn waiting_tells_the_host_when_to_tick() {
        let mut app = official(false, json!({}));
        let lost = json!({"op":"lost","generation":1,"nowNs":0,"cause":{"kind":"transport"},"jitter":0.37});
        let state = send(&mut app, lost);
        assert_eq!(ok(&state)["reconnect"]["deadlineNs"], 1_370_000_000_u64);
        assert_eq!(ok(&state)["reconnect"]["nextTickNs"], 370_000_000_u64);
        let state = send(&mut app, tick_at(1, 370_000_000));
        assert_eq!(ok(&state)["reconnect"]["countdown"], 1);
        assert_eq!(ok(&state)["reconnect"]["nextTickNs"], 1_370_000_000_u64);
        assert_eq!(ok(&send(&mut app, tick_at(1, 1_370_000_000)))["effects"], json!(["reconnect"]));
    }

    #[test]
    fn the_core_remembers_how_the_server_ended() {
        let mut closed = official(false, json!({}));
        send(&mut closed, server(1, json!({"type":"session.closed","reason":"expired"})));
        let state = send(&mut closed, transport(1));
        assert_eq!(ok(&state)["effects"], json!(["wait"]));
        assert_eq!(ok(&state)["reconnect"]["closeReason"], "expired");
        let mut unlisted = official(false, json!({}));
        send(&mut unlisted, server(1, json!({"type":"session.closed","reason":"server_closed"})));
        assert_eq!(ok(&send(&mut unlisted, transport(1)))["effects"], json!(["lost"]));
        let old = json!({"op":"lost","generation":1,"nowNs":0,"jitter":0,"cause":{"kind":"sessionClosed","reason":"expired"}});
        assert_eq!(send(&mut official(false, json!({})), old)["error"], "badCause");
    }

    #[test]
    fn lost_needs_an_explicit_endpoint_kind() {
        let mut app = crate::application::Application::default();
        send(&mut app, json!({"op":"start","voice":false,"text":"Hi"}));
        send(&mut app, created_on(1));
        assert_eq!(send(&mut app, transport(1))["error"], "unknownEndpoint");
        assert_eq!(ok(&send(&mut app, json!({"op":"state"})))["connection"], "ready");
        let mut custom = connected(false, json!({"official":false,"text":"Hi"}));
        let lost = json!({"op":"lost","generation":1,"nowNs":0,"cause":{"kind":"transport"}});
        assert_eq!(ok(&send(&mut custom, lost))["effects"], json!(["wait"]));
    }

    #[test]
    fn muted_voice_stays_muted_across_a_reconnect() {
        let mut app = connected(true, json!({"official":true}));
        send(&mut app, json!({"op":"mute","generation":1}));
        send(&mut app, transport(1));
        let stop = send(&mut app, json!({"op":"stop","generation":1}));
        assert_eq!(ok(&stop)["voiceCue"]["sound"], "end");
        let mut app = connected(true, json!({"official":true}));
        send(&mut app, json!({"op":"mute","generation":1}));
        send(&mut app, transport(1));
        send(&mut app, tick_at(1, 2_000_000_000));
        let state = send(&mut app, created_on(2));
        assert_eq!(ok(&state)["voice"], "muted");
        assert_eq!(ok(&state)["task"], "idle");
    }

    #[test]
    fn mute_while_the_connection_is_down_holds_on_the_next_one() {
        let mute = |generation: u64| json!({"op":"mute","generation":generation});
        let microphone = |app: &mut crate::application::Application| {
            let control = json!({"op":"control","generation":2,"nowNs":3_000_000_000_u64,"events":[]});
            ok(&send(app, control))["microphone"].clone()
        };
        for replaying in [false, true] {
            let mut app = connected(true, json!({"official":true}));
            send(&mut app, transport(1));
            if replaying {
                send(&mut app, tick_at(1, 2_000_000_000));
            }
            let generation = if replaying { 2 } else { 1 };
            let muted = send(&mut app, mute(generation));
            assert_eq!(ok(&muted)["voice"], "muted");
            assert_eq!(ok(&muted)["voiceCue"], Value::Null);
            assert_eq!(ok(&muted)["effects"], json!([]));
            if !replaying {
                send(&mut app, tick_at(1, 2_000_000_000));
            }
            let ready = send(&mut app, created_on(2));
            assert_eq!(ok(&ready)["voice"], "muted");
            assert_eq!(microphone(&mut app), 0);
            assert_eq!(ok(&send(&mut app, mute(2)))["effects"], json!(["microphone"]));
            assert_eq!(microphone(&mut app), 1);
        }
    }

    #[test]
    fn waiting_drops_pending_safety_checks() {
        let mut app = official(false, json!({}));
        send(&mut app, server(1, json!({"type":"computer.safety.started","check_id":"one"})));
        assert_eq!(ok(&send(&mut app, json!({"op":"state"})))["checking"], true);
        let state = send(&mut app, transport(1));
        assert_eq!(ok(&state)["connection"], "waiting");
        assert_eq!(ok(&state)["checking"], false);
        let mut labelled = official(false, json!({}));
        let label = json!({"type":"computer.label.updated","label_id":"title","title":"Checking"});
        assert_eq!(ok(&send(&mut labelled, server(1, label)))["info"]["label"], "Checking");
        assert_eq!(ok(&send(&mut labelled, transport(1)))["info"]["label"], Value::Null);
    }

    #[test]
    fn a_connection_is_classified_only_once() {
        let firsts = ["terminal", "handback", "exhausted", "preparationStop", "userStop"];
        let local = |generation: u64, category: &str| json!({"op":"lost","generation":generation,"nowNs":0,"jitter":0,"cause":{"kind":"local","category":category}});
        let seconds = |generation: u64| {
            [
                ("transport", transport(generation)),
                ("local", local(generation, "network")),
                ("stop", json!({"op":"stop","generation":generation})),
                ("finish", json!({"op":"finish","generation":generation,"hangup":true,"interrupted":false})),
                ("tick", tick_at(generation, 600_000_000_000)),
                ("server", server(generation, json!({"type":"session.closed","reason":"expired"}))),
            ]
        };
        for first in firsts {
            for index in 0..seconds(1).len() {
                let mut app = official(first != "userStop", json!({}));
                let mut generation = 1;
                let ended = match first {
                    "terminal" => send(&mut app, local(1, "capturePermission")),
                    "handback" => {
                        send(&mut app, server(1, json!({"type":"error","error":{"code":"forbidden"}})));
                        send(&mut app, transport(1))
                    }
                    "exhausted" => {
                        for attempt in 1..=3_u64 {
                            send(&mut app, transport(generation));
                            send(&mut app, tick_at(generation, attempt * 20_000_000_000));
                            generation += 1;
                            send(&mut app, created_on(generation));
                        }
                        send(&mut app, transport(generation))
                    }
                    "preparationStop" => {
                        send(&mut app, transport(1));
                        send(&mut app, tick_at(1, 2_000_000_000));
                        generation = 2;
                        let preparing = json!({"op":"lost","generation":2,"nowNs":2_000_000_000_u64,"jitter":0,
                            "preparing":true,"cause":{"kind":"local","category":"authorization"}});
                        send(&mut app, preparing)
                    }
                    _ => send(&mut app, json!({"op":"stop","generation":1})),
                };
                assert_eq!(ok(&ended)["connection"], "closing", "{first}: {ended}");
                let (name, second) = seconds(generation).into_iter().nth(index).unwrap();
                let state = send(&mut app, second);
                assert_eq!(ok(&state)["ignored"], true, "{first} then {name}: {state}");
                assert_eq!(ok(&state)["effects"], json!([]), "{first} then {name}: {state}");
                assert_eq!(ok(&state)["connection"], "closing", "{first} then {name}: {state}");
                let reset = send(&mut app, json!({"op":"disconnect","generation":generation}));
                assert_eq!(ok(&reset)["connection"], "idle", "{first} then {name}: {reset}");
            }
        }
    }

    #[test]
    fn cancelling_a_wait_clears_the_close_reason() {
        let mut app = official(false, json!({}));
        send(&mut app, server(1, json!({"type":"session.closed","reason":"expired"})));
        assert_eq!(ok(&send(&mut app, transport(1)))["reconnect"]["closeReason"], "expired");
        let state = send(&mut app, json!({"op":"stop","generation":1}));
        assert_eq!(ok(&state)["reconnect"]["closeReason"], Value::Null);
        assert_eq!(ok(&state)["reconnect"]["attempts"], 0);
    }

    #[test]
    fn a_finish_that_keeps_voice_is_not_a_local_end() {
        let mut app = official(true, json!({}));
        send(&mut app, server(1, json!({"type":"error","error":{"code":"server_error"}})));
        let finish = json!({"op":"finish","generation":1,"hangup":false,"interrupted":false});
        assert_eq!(ok(&send(&mut app, finish))["effects"], json!([]));
        let state = send(&mut app, transport(1));
        assert_eq!(ok(&state)["effects"], json!(["wait"]), "{state}");
    }

    #[test]
    fn replay_tells_a_placeholder_from_a_voice_submission() {
        let mut app = connected(true, json!({"official":true}));
        let state = send(&mut app, transport(1));
        assert_eq!(ok(&state)["reconnect"]["replay"]["placeholder"], true);
        let mut spoken = official(true, json!({"fromVoice":true,"text":null}));
        let state = send(&mut spoken, transport(1));
        assert_eq!(ok(&state)["reconnect"]["replay"]["fromVoice"], true);
        assert_eq!(ok(&state)["reconnect"]["replay"]["placeholder"], false);
    }

    #[test]
    fn delays_follow_the_original_schedule() {
        let bases: Vec<f64> = (1..=7).map(base_delay).collect();
        assert_eq!(bases, [1.0, 2.0, 4.0, 8.0, 10.0, 10.0, 10.0]);
        assert_eq!(delay(1, true, 0.0), 1.0);
        assert_eq!(delay(1, true, 1.0), 2.0);
        assert_eq!(delay(3, true, 0.5), 6.0);
        assert_eq!(delay(3, false, 1.0), 4.0);
        assert_eq!(base_delay(u32::MAX), 10.0);
    }

    #[test]
    fn official_attempts_stop_after_three() {
        let mut state = Reconnect::default();
        state.policy.official = Some(true);
        for _ in 0..3 {
            assert!(state.can_schedule());
            state.schedule(0.0, 0);
        }
        assert!(!state.can_schedule());
        state.policy.official = Some(false);
        for _ in 0..20 {
            assert!(state.can_schedule());
            state.schedule(0.5, 0);
        }
        assert_eq!(state.delay, Some(10.0));
    }

    #[test]
    fn countdown_rounds_up_and_stops_at_one() {
        let mut state = Reconnect::default();
        state.policy.official = Some(true);
        state.schedule(0.5, 1_000);
        assert_eq!(state.countdown(), 2);
        state.now_ns = 1_000 + 1_000_000_000;
        assert_eq!(state.countdown(), 1);
        state.now_ns = state.deadline_ns;
        assert_eq!(state.countdown(), 1);
        assert!(state.due());
    }

    #[test]
    fn startup_errors_default_to_reconnect() {
        let none: Vec<String> = Vec::new();
        let plain = context(&none, None, false);
        let expired = context(&none, Some("expired"), false);
        let official = context(&none, None, true);
        let error = |code: &str, kind: Option<&str>| json!({"code": code, "type": kind});
        for (code, kind, context, outcome) in [
            ("forbidden", None, &plain, Outcome::Handback),
            ("internal_error", Some("service_unavailable_error"), &plain, Outcome::Handback),
            ("model_busy", Some("service_unavailable_error"), &plain, Outcome::Handback),
            ("internal_error", Some("server_error"), &plain, Outcome::Reconnect),
            ("rate_limit_exceeded", None, &official, Outcome::Terminal),
            ("rate_limit_exceeded", None, &plain, Outcome::Reconnect),
            ("rate_limit_exceeded", None, &expired, Outcome::Terminal),
            ("invalid_session", None, &plain, Outcome::Reconnect),
            ("invalid_session", None, &expired, Outcome::Terminal),
            ("main_dot_unavailable", None, &expired, Outcome::Terminal),
            ("history_unavailable", None, &plain, Outcome::Terminal),
            ("model_not_found", None, &plain, Outcome::Terminal),
            ("state_resync_required", None, &plain, Outcome::Terminal),
            ("history_already_started", None, &plain, Outcome::Terminal),
            ("history_writer_fenced", None, &plain, Outcome::Terminal),
            ("history_checkpoint_failed", None, &plain, Outcome::Terminal),
            ("history_store_unavailable", None, &plain, Outcome::Reconnect),
            ("anything_else", None, &plain, Outcome::Reconnect),
        ] {
            assert_eq!(server_error(&error(code, kind), context), outcome, "{code} {kind:?}");
        }
        assert_eq!(server_error(&json!({}), &plain), Outcome::Reconnect);
    }

    #[test]
    fn closed_sessions_need_a_listed_recoverable_reason() {
        let listed = vec!["expired".to_owned(), "client_closed".to_owned(), "unknown".to_owned()];
        let event = json!({"kind": "transport"});
        let cause = Cause::parse(&event).unwrap();
        for (reason, outcome) in [
            ("expired", Outcome::Reconnect),
            ("server_closed", Outcome::Terminal),
            ("client_closed", Outcome::Terminal),
            ("unknown", Outcome::Terminal),
            ("protocol_error", Outcome::Reconnect),
        ] {
            let with = Context { session_close: Some(reason), ..context(&listed, None, true) };
            assert_eq!(classify(&cause, &with), outcome, "{reason}");
            let without = Context { session_close: Some(reason), ..context(&[], None, true) };
            let expected = if reason == "protocol_error" { Outcome::Reconnect } else { Outcome::Terminal };
            assert_eq!(classify(&cause, &without), expected, "{reason}");
        }
        let closed = vec!["server_closed".to_owned()];
        let listed_close = Context { session_close: Some("server_closed"), ..context(&closed, None, true) };
        assert_eq!(classify(&cause, &listed_close), Outcome::Reconnect);
        let saved = json!({"code": "forbidden"});
        let with_error =
            Context { saved_error: Some(&saved), session_close: Some("protocol_error"), ..context(&[], None, true) };
        assert_eq!(classify(&cause, &with_error), Outcome::Handback);
        assert_eq!(recorded_close_reason(&cause, &with_error), None);
        let plain = Context { session_close: Some("protocol_error"), ..context(&[], None, true) };
        assert_eq!(recorded_close_reason(&cause, &plain), None);
        let expired = Context { session_close: Some("expired"), ..context(&listed, None, true) };
        assert_eq!(recorded_close_reason(&cause, &expired).as_deref(), Some("expired"));
    }

    #[test]
    fn local_causes_list_only_exceptions() {
        let none: Vec<String> = Vec::new();
        let typed = Context { typed_task: true, ..context(&none, None, true) };
        let voice = context(&none, None, true);
        let local = |category: &str| json!({"kind": "local", "category": category});
        for (category, outcome) in [
            ("cancelled", Outcome::Terminal),
            ("localDisplay", Outcome::Terminal),
            ("commandSetup", Outcome::Terminal),
            ("inputRelease", Outcome::Terminal),
            ("capturePermission", Outcome::Terminal),
            ("screenshotScale", Outcome::Terminal),
            ("authorization", Outcome::Terminal),
            ("authUnavailable", Outcome::Handback),
            ("credentials", Outcome::Handback),
            ("channelAuth", Outcome::Handback),
            ("capture", Outcome::Reconnect),
            ("network", Outcome::Reconnect),
            ("microphoneStart", Outcome::Reconnect),
        ] {
            let event = local(category);
            assert_eq!(classify(&Cause::parse(&event).unwrap(), &typed), outcome, "{category}");
        }
        let event = local("microphoneStart");
        assert_eq!(classify(&Cause::parse(&event).unwrap(), &voice), Outcome::Terminal);
        let event = json!({"kind": "transport"});
        assert_eq!(classify(&Cause::parse(&event).unwrap(), &voice), Outcome::Reconnect);
        assert!(Cause::parse(&json!({"kind": "weather"})).is_err());
    }
}
