use std::collections::VecDeque;
use std::sync::LazyLock;

use regex::{Captures, Regex};
use serde_json::{Map, Value, json};

use crate::commands::denial::without_reason;
use crate::ui::copy;

pub const ENDPOINT: &str = "https://openskydive-diagnostics.openskydive.workers.dev/v1/reports";
pub const SCHEMA: u64 = 1;
pub const MAX_BYTES: usize = 256 * 1024;
const MIN_BYTES: usize = 512;
const RING: usize = 200;
const SAMPLES: usize = 10;
const MESSAGE_CHARS: usize = 1000;
const FIELD_CHARS: usize = 120;
const GPUS: usize = 8;
const DISPLAYS: usize = 16;
const MAP_KEYS: usize = 40;
const SERVER_NAME_BYTES: usize = 64;
const STATUS_DIGITS: usize = 3;

const ACTIONS: &[&str] = &["stop", "hangup", "task", "release", "review", "cancelReview", "inspect", "input"];
const SOURCES: &[&str] = &[
    "SessionClosed",
    "ServerFailure",
    "ServerEventError",
    "TaskFinished",
    "StopButton",
    "VoiceDisconnect",
    "StopShortcut",
    "TrayStop",
    "WindowClose",
    "Quit",
    "SettingsChange",
    "DisplayChanged",
    "ReviewCancelled",
    "VideoClosed",
    "VideoStalled",
    "NoFirstFrame",
    "PeerFailure",
    "SessionError",
    "ControlError",
    "Cancelled",
    "ProbeTimeout",
    "ProbeComplete",
];
const ABNORMAL: &[&str] = &[
    "ServerFailure",
    "ServerEventError",
    "VideoClosed",
    "VideoStalled",
    "NoFirstFrame",
    "PeerFailure",
    "SessionError",
    "ControlError",
    "ProbeTimeout",
];
const REASONS: &[&str] = &["client_closed", "expired", "protocol_error", "server_closed"];
const EXPECTED: &[&str] = &[
    "notice.textTooLong",
    "notice.draftInvalid",
    "notice.resumeInvalid",
    "notice.screenChanged",
    "notice.loginHelperMissing",
    "notice.apiKey",
    "notice.signedOut",
    "notice.usageLimit",
    "notice.targetChanged",
    "notice.confirmationInterrupted",
    "notice.cancelledAfterConfirmation",
    "notice.confirmationInvalid",
    "notice.confirmationTimedOut",
    "notice.notApproved",
    "notice.screenChangedBeforeConfirmation",
    "notice.displaySwitchFailed",
    "setup.microphone.denied",
    "windows.microphone.denied",
    "windows.signal",
];
pub(crate) fn session_exit_kind(source: &str, reason: Option<&str>) -> &'static str {
    if ABNORMAL.contains(&source) {
        return "unexpectedExit";
    }
    if source == "SessionClosed" {
        return match reason {
            None | Some("client_closed") | Some("expired") | Some("server_closed") => "appQuit",
            _ => "unexpectedExit",
        };
    }
    "appQuit"
}

const PLATFORMS: &[&str] = &["macos", "windows"];
const INSTALLS: &[&str] = &["installed", "portable", "development"];

type Pick = fn(&Value) -> Option<Value>;

#[derive(Default)]
pub struct Diagnostics {
    start: Option<(u64, Value)>,
    stop: Option<(u64, Value)>,
    ring: VecDeque<(u64, Value)>,
    next: u64,
    omitted: u64,
    rejected: u64,
    message: Option<String>,
}

fn bad(message: impl Into<String>) -> Value {
    json!({"error": "badRequest", "message": message.into()})
}

fn exit_kind_reply(request: &Value) -> Value {
    let source = request.get("source").and_then(Value::as_str).unwrap_or("");
    let reason = match request.get("reason") {
        None | Some(Value::Null) => None,
        Some(Value::String(text)) => Some(text.as_str()),
        Some(_) => return bad("reason must be a string"),
    };
    json!({"ok": session_exit_kind(source, reason)})
}

fn flag(value: &Value) -> Option<Value> {
    value.is_boolean().then(|| value.clone())
}

fn number(value: &Value) -> Option<Value> {
    value.is_number().then(|| value.clone())
}

fn count(value: &Value) -> Option<Value> {
    value.as_u64().map(Value::from)
}

fn integer(value: &Value) -> Option<Value> {
    value.as_i64().map(Value::from)
}

fn word(text: &str, max: usize, extra: &str) -> bool {
    !text.is_empty()
        && text.len() <= max
        && text.starts_with(|c: char| c.is_ascii_alphabetic())
        && text.chars().all(|c| c.is_ascii_alphanumeric() || extra.contains(c))
}

fn type_name(value: &Value) -> Option<Value> {
    value.as_str().filter(|text| word(text, 80, "_.")).map(Value::from)
}

pub(crate) fn server_name(text: &str) -> bool {
    text.len() <= SERVER_NAME_BYTES
        && text.starts_with(|c: char| c.is_ascii_lowercase())
        && text.split(['_', '.']).all(|part| {
            !part.is_empty() && part.bytes().all(|byte| byte.is_ascii_lowercase())
                || !part.is_empty() && part.len() <= STATUS_DIGITS && part.bytes().all(|byte| byte.is_ascii_digit())
        })
}

fn server_word(value: &Value) -> Option<Value> {
    value.as_str().filter(|text| server_name(text)).map(Value::from)
}

fn site(value: &Value) -> Option<Value> {
    value.as_str().filter(|text| word(text, 64, "_.:-")).map(Value::from)
}

fn hresult(value: &Value) -> Option<Value> {
    value.as_str().filter(|text| text.len() == 8 && text.chars().all(|c| c.is_ascii_hexdigit())).map(Value::from)
}

fn listed(value: &Value, names: &[&str], other: &str) -> Value {
    let text = value.as_str().unwrap_or("");
    names
        .iter()
        .find(|name| name.eq_ignore_ascii_case(text))
        .map_or_else(|| Value::from(other), |name| Value::from(*name))
}

fn pick(data: &Value, keep: &[(&str, Pick)]) -> Map<String, Value> {
    keep.iter()
        .filter_map(|(key, rule)| data.get(*key).and_then(rule).map(|value| ((*key).to_owned(), value)))
        .collect()
}

fn table(data: &Value, rule: Pick, extra: &str) -> Map<String, Value> {
    let Some(fields) = data.as_object() else { return Map::new() };
    fields
        .iter()
        .filter(|(key, _)| word(key, MAP_KEYS, extra))
        .filter_map(|(key, value)| rule(value).map(|value| (key.clone(), value)))
        .take(MAP_KEYS)
        .collect()
}

fn measure(value: &Value) -> Option<Value> {
    match value {
        Value::Number(_) | Value::Bool(_) | Value::Null => Some(value.clone()),
        _ => None,
    }
}

fn video(value: &Value) -> Option<Value> {
    value.as_object()?;
    let mut kept = pick(
        value,
        &[
            ("site", site),
            ("hresult", hresult),
            ("exitCode", integer),
            ("width", count),
            ("height", count),
            ("frames", count),
            ("single", flag),
            ("compositeCursor", flag),
            ("displays", count),
        ],
    );
    if let Some(values) = value.get("values") {
        kept.insert("values".into(), table(values, integer, "_").into());
    }
    Some(kept.into())
}

fn stop_data(data: &Value) -> Map<String, Value> {
    let mut kept = pick(
        data,
        &[
            ("success", flag),
            ("interrupted", flag),
            ("voice", flag),
            ("errorType", type_name),
            ("serverCode", server_word),
            ("serverType", server_word),
            ("video", video),
        ],
    );
    kept.insert("source".into(), listed(&data["source"], SOURCES, "other"));
    if let Some(reason) = data.get("reason").filter(|reason| !reason.is_null()) {
        kept.insert("reason".into(), listed(reason, REASONS, "unknown"));
    }
    kept
}

fn sanitize(line: &Value) -> Option<(String, Value)> {
    let kind = line.get("kind")?.as_str()?;
    let data = line.get("data").unwrap_or(&Value::Null);
    let kept = match kind {
        "start" => pick(
            data,
            &[("synthetic", flag), ("voice", flag), ("failureOnly", flag), ("version", count), ("osBuild", count)],
        ),
        "serverError" => pick(data, &[("serverCode", server_word), ("serverType", server_word)]),
        "gate" => pick(data, &[("voicePaused", flag), ("composerFocused", flag)]),
        "pointerInterruption" => Map::from_iter([("count".to_owned(), Value::from(1))]),
        "action" => {
            let mut kept = pick(data, &[("queueMs", number), ("executeMs", number), ("frameWaitMs", number)]);
            if let Some(action) = data.get("action").filter(|action| !action.is_null()) {
                kept.insert("action".into(), listed(action, ACTIONS, "other"));
            }
            kept
        }
        "stop" => stop_data(data),
        "sample" | "end" => table(data, measure, ""),
        "framesSkipped" => table(data, count, "_"),
        "cleanup" => pick(data, &[("cleanupMs", number)]),
        _ => return None,
    };
    let mut record = Map::new();
    record.insert("kind".into(), kind.into());
    if let Some(elapsed) = line.get("elapsedMs").and_then(number) {
        record.insert("elapsedMs".into(), elapsed);
    }
    if let Some(dropped) = line.get("dropped").and_then(count).filter(|dropped| dropped != &Value::from(0)) {
        record.insert("dropped".into(), dropped);
    }
    record.insert("data".into(), kept.into());
    Some((kind.to_owned(), record.into()))
}

fn private_terms(request: &Value) -> Result<Vec<String>, Value> {
    match request.get("private") {
        None | Some(Value::Null) => Ok(Vec::new()),
        Some(Value::Array(items)) => items
            .iter()
            .map(|item| item.as_str().map(str::to_owned).ok_or_else(|| bad("private must be an array of strings")))
            .filter(|item| {
                item.as_ref().map_or(true, |text| {
                    let text = text.trim();
                    text.chars().count() >= if text.is_ascii() { 3 } else { 2 }
                })
            })
            .collect::<Result<Vec<_>, _>>()
            .map(|mut terms| {
                terms.sort_by_key(|term| std::cmp::Reverse(term.trim().len()));
                terms
            }),
        Some(_) => Err(bad("private must be an array of strings")),
    }
}

fn hide_literal(text: &str, term: &str) -> String {
    let term = term.trim();
    let lower = text.to_ascii_lowercase();
    let needle = term.to_ascii_lowercase();
    if needle.is_empty() {
        return text.to_owned();
    }
    let mut out = String::with_capacity(text.len());
    let mut from = 0;
    while let Some(found) = lower[from..].find(&needle) {
        out.push_str(&text[from..from + found]);
        out.push_str("<redacted>");
        from += found + needle.len();
    }
    out.push_str(&text[from..]);
    out
}

static PATTERNS: LazyLock<Vec<(Regex, &'static str)>> = LazyLock::new(|| {
    [
        (r#"([A-Za-z]:[\\/]+[Uu][Ss][Ee][Rr][Ss][\\/]+)[^\\/\s"'<>]+"#, "${1}~"),
        (r#"(/(?:Users|home)/)[^/\s"'<>]+"#, "${1}~"),
        (r#"(https?://[^\s?#"'<>]+)[?#][^\s"'<>]*"#, "${1}"),
        (r"eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?:\.[A-Za-z0-9_-]+)?", "<token>"),
        (r#"([Bb]earer\s+)[^\s"'<>]+"#, "${1}<token>"),
        (r"\bsk-[A-Za-z0-9_-]{8,}", "<token>"),
        (r"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", "<email>"),
        (r"\b[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\b", "<id>"),
    ]
    .into_iter()
    .map(|(pattern, replacement)| (Regex::new(pattern).expect("diagnostics pattern"), replacement))
    .collect()
});

static LONG: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"[A-Za-z0-9_+=-]{24,}").expect("long token pattern"));

pub fn scrub(text: &str, private: &[String], limit: usize) -> String {
    let mut text = text.to_owned();
    for (pattern, replacement) in PATTERNS.iter() {
        text = pattern.replace_all(&text, *replacement).into_owned();
    }
    text = LONG
        .replace_all(&text, |found: &Captures| {
            let token = &found[0];
            if token.chars().any(|c| c.is_ascii_digit()) && token.chars().any(|c| c.is_ascii_alphabetic()) {
                "<token>".to_owned()
            } else {
                token.to_owned()
            }
        })
        .into_owned();
    for term in private {
        text = hide_literal(&text, term);
    }
    copy::prefix(&text, limit)
}

fn short(value: &Value, private: &[String]) -> Option<Value> {
    value.as_str().map(|text| Value::from(scrub(text, private, FIELD_CHARS)))
}

fn object(request: &Value, key: &str) -> Result<Value, Value> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(json!({})),
        Some(value @ Value::Object(_)) => Ok(value.clone()),
        Some(_) => Err(bad(format!("{key} must be an object"))),
    }
}

fn texts(value: &Value, keys: &[&str], private: &[String]) -> Map<String, Value> {
    keys.iter()
        .filter_map(|key| value.get(*key).and_then(|v| short(v, private)).map(|v| ((*key).to_owned(), v)))
        .collect()
}

fn device(value: &Value, private: &[String]) -> Value {
    let mut kept = Map::new();
    if let Some(platform) = value.get("platform").and_then(Value::as_str).filter(|name| PLATFORMS.contains(name)) {
        kept.insert("platform".into(), platform.into());
    }
    if let Some(os) = value.get("os").filter(|os| os.is_object()) {
        kept.insert("os".into(), texts(os, &["version", "build"], private).into());
    }
    if let Some(cpu) = value.get("cpu").filter(|cpu| cpu.is_object()) {
        let mut fields = texts(cpu, &["arch", "model"], private);
        if let Some(cores) = cpu.get("cores").and_then(count) {
            fields.insert("cores".into(), cores);
        }
        kept.insert("cpu".into(), fields.into());
    }
    if let Some(memory) = value.get("memoryBytes").and_then(count) {
        kept.insert("memoryBytes".into(), memory);
    }
    if let Some(gpus) = value.get("gpus").and_then(Value::as_array) {
        let gpus: Vec<Value> = gpus
            .iter()
            .filter(|gpu| gpu.is_object())
            .take(GPUS)
            .map(|gpu| texts(gpu, &["name", "driver"], private).into())
            .collect();
        kept.insert("gpus".into(), gpus.into());
    }
    if let Some(displays) = value.get("displays").and_then(Value::as_array) {
        let displays: Vec<Value> = displays
            .iter()
            .filter(|display| display.is_object())
            .take(DISPLAYS)
            .map(|display| {
                pick(
                    display,
                    &[("width", count), ("height", count), ("refreshHz", number), ("scale", number), ("primary", flag)],
                )
                .into()
            })
            .collect();
        kept.insert("displays".into(), displays.into());
    }
    kept.into()
}

fn app(value: &Value, private: &[String]) -> Value {
    let mut kept = texts(value, &["version"], private);
    if value.get("install").is_some() {
        kept.insert("install".into(), listed(&value["install"], INSTALLS, "unknown"));
    }
    kept.into()
}

fn expected(message: &str) -> bool {
    EXPECTED.iter().filter_map(|id| copy::lookup(id)).any(|text| text == message)
}

impl Diagnostics {
    pub fn record(&mut self, line: &Value) {
        let Some((kind, record)) = sanitize(line) else {
            self.rejected += 1;
            return;
        };
        let seq = self.next;
        self.next += 1;
        match kind.as_str() {
            "start" if self.start.is_none() => self.start = Some((seq, record)),
            "stop" if self.stop.is_none() => self.stop = Some((seq, record)),
            "start" | "stop" => self.rejected += 1,
            "pointerInterruption"
                if self.ring.back().is_some_and(|(_, last)| last["kind"] == "pointerInterruption") =>
            {
                let (_, last) = self.ring.back_mut().expect("last record");
                let total = last["data"]["count"].as_u64().unwrap_or(1) + 1;
                last["data"]["count"] = total.into();
                if let Some(elapsed) = record.get("elapsedMs").cloned() {
                    last["data"]["lastMs"] = elapsed;
                }
            }
            _ => {
                if matches!(kind.as_str(), "sample" | "end") {
                    let samples =
                        self.ring.iter().filter(|(_, r)| matches!(r["kind"].as_str(), Some("sample" | "end")));
                    if samples.count() >= SAMPLES
                        && let Some(oldest) =
                            self.ring.iter().position(|(_, r)| matches!(r["kind"].as_str(), Some("sample" | "end")))
                    {
                        self.ring.remove(oldest);
                        self.omitted += 1;
                    }
                }
                self.ring.push_back((seq, record));
                if self.ring.len() > RING {
                    self.ring.pop_front();
                    self.omitted += 1;
                }
            }
        }
    }

    fn abnormal(&self) -> bool {
        let Some((_, stop)) = &self.stop else { return false };
        let data = &stop["data"];
        data["success"] != true
            && session_exit_kind(data["source"].as_str().unwrap_or(""), data["reason"].as_str()) == "unexpectedExit"
            && !self.message.as_deref().is_some_and(expected)
    }

    pub fn outcome(&mut self, message: Option<&str>) -> Value {
        self.message = message.map(str::to_owned).filter(|text| !text.trim().is_empty());
        if !self.abnormal() {
            return json!({"abnormal": false, "notice": null});
        }
        let notice = match &self.message {
            Some(message) => copy::text("diagnostics.abnormalDetail", &[("message", message.clone().into())]),
            None => copy::text("diagnostics.abnormal", &[]),
        };
        json!({"abnormal": true, "notice": notice})
    }

    fn records(&self) -> Vec<(bool, Value)> {
        let mut all: Vec<(u64, bool, Value)> = self.ring.iter().map(|(seq, r)| (*seq, false, r.clone())).collect();
        for (seq, record) in self.start.iter().chain(self.stop.iter()) {
            all.push((*seq, true, record.clone()));
        }
        all.sort_by_key(|(seq, _, _)| *seq);
        all.into_iter().map(|(_, kept, record)| (kept, record)).collect()
    }

    pub fn report(&self, request: &Value) -> Result<Value, Value> {
        let created =
            request.get("createdMs").and_then(Value::as_u64).ok_or_else(|| bad("createdMs must be an integer"))?;
        let limit = match request.get("maxBytes") {
            None | Some(Value::Null) => MAX_BYTES,
            Some(value) => value
                .as_u64()
                .and_then(|value| usize::try_from(value).ok())
                .filter(|value| (MIN_BYTES..=MAX_BYTES).contains(value))
                .ok_or_else(|| bad(format!("maxBytes must be {MIN_BYTES} to {MAX_BYTES}")))?,
        };
        let private = private_terms(request)?;
        let device = device(&object(request, "device")?, &private);
        let app = app(&object(request, "app")?, &private);
        let server = self.stop.as_ref().is_some_and(|(_, stop)| stop["data"]["source"] == "ServerFailure");
        let error = self
            .message
            .as_deref()
            .filter(|_| !server)
            .map(|message| scrub(without_reason(message).unwrap_or(message), &private, MESSAGE_CHARS));
        let records: Vec<(bool, usize, Value)> =
            self.records().into_iter().map(|(always, record)| (always, record.to_string().len(), record)).collect();
        let droppable = records.iter().filter(|(always, _, _)| !always).count();
        let body = |dropped: usize, kept: Vec<Value>| {
            json!({
                "schema": SCHEMA,
                "createdMs": created,
                "abnormal": self.abnormal(),
                "app": app,
                "device": device,
                "error": error,
                "records": kept,
                "omitted": self.omitted + dropped as u64,
                "rejected": self.rejected,
                "truncated": dropped > 0,
            })
            .to_string()
        };
        for dropped in 0..=droppable {
            let mut skipped = 0;
            let kept: Vec<&(bool, usize, Value)> = records
                .iter()
                .filter(|(always, _, _)| {
                    let drop = !*always && skipped < dropped;
                    skipped += usize::from(drop);
                    !drop
                })
                .collect();
            let size = body(dropped, Vec::new()).len()
                + kept.iter().map(|(_, length, _)| length).sum::<usize>()
                + kept.len().saturating_sub(1);
            if size <= limit {
                let text = body(dropped, kept.into_iter().map(|(_, _, record)| record.clone()).collect());
                return Ok(json!({"ok": {"body": text}}));
            }
        }
        Ok(json!({"error": "tooLarge"}))
    }
}

fn response(request: &Value) -> Value {
    let status = request.get("status").and_then(Value::as_u64);
    let id = request
        .get("body")
        .and_then(Value::as_str)
        .and_then(|body| serde_json::from_str::<Value>(body).ok())
        .and_then(|reply| reply.get("id").and_then(Value::as_str).map(str::to_owned))
        .filter(|id| {
            !id.is_empty() && id.len() <= 64 && id.chars().all(|c| c.is_ascii_alphanumeric() || "_-".contains(c))
        });
    let (reason, notice) = match (status, id) {
        (Some(201), Some(id)) => {
            return json!({"ok": {"id": id, "notice": copy::text("diagnostics.sent", &[("id", id.clone().into())])}});
        }
        (None, _) => ("network", copy::text("diagnostics.failed.network", &[])),
        (Some(201), None) => ("invalidReply", copy::text("diagnostics.failed.invalidReply", &[])),
        (Some(413), _) => ("tooLarge", copy::text("diagnostics.failed.tooLarge", &[])),
        (Some(415), _) => ("unsupportedType", copy::text("diagnostics.failed.rejected", &[])),
        (Some(422), _) => ("unsupportedSchema", copy::text("diagnostics.failed.rejected", &[])),
        (Some(429), _) => ("rateLimited", copy::text("diagnostics.failed.rateLimited", &[])),
        (Some(503), _) => ("quotaExhausted", copy::text("diagnostics.failed.quotaExhausted", &[])),
        (Some(status), _) => ("status", copy::text("diagnostics.failed.status", &[("status", status.into())])),
    };
    let retry = !matches!(reason, "tooLarge" | "unsupportedType" | "unsupportedSchema");
    json!({"error": "uploadFailed", "reason": reason, "retry": retry, "notice": notice})
}

pub fn call(handle: Option<&mut Diagnostics>, request: &Value) -> Value {
    let op = request.get("op").and_then(Value::as_str).unwrap_or("");
    let Some(diagnostics) = handle else {
        return match op {
            "endpoint" => json!({"ok": ENDPOINT}),
            "response" => response(request),
            "exitKind" => exit_kind_reply(request),
            _ => bad(format!("unknown stateless op {op:?}")),
        };
    };
    match op {
        "record" => match request.get("line").and_then(Value::as_str) {
            Some(line) => {
                match serde_json::from_str::<Value>(line) {
                    Ok(value) => diagnostics.record(&value),
                    Err(_) => diagnostics.rejected += 1,
                }
                json!({"ok": null})
            }
            None => bad("line must be a string"),
        },
        "outcome" => match request.get("message") {
            None | Some(Value::Null) => json!({"ok": diagnostics.outcome(None)}),
            Some(Value::String(message)) => json!({"ok": diagnostics.outcome(Some(message))}),
            Some(_) => bad("message must be a string or null"),
        },
        "report" => diagnostics.report(request).unwrap_or_else(|error| error),
        "endpoint" => json!({"ok": ENDPOINT}),
        "response" => response(request),
        "exitKind" => exit_kind_reply(request),
        _ => bad(format!("unknown op {op:?}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ring_keeps_start_stop_and_latest() {
        let mut diagnostics = Diagnostics::default();
        diagnostics.record(&json!({"kind": "start", "elapsedMs": 0, "data": {}}));
        for index in 0..300 {
            diagnostics.record(&json!({"kind": "action", "elapsedMs": index, "data": {"action": "input"}}));
        }
        diagnostics.record(&json!({"kind": "stop", "elapsedMs": 400, "data": {"source": "PeerFailure"}}));
        let records = diagnostics.records();
        assert_eq!(records.len(), RING + 2);
        assert_eq!(records[0].1["kind"], "start");
        assert_eq!(records[1].1["elapsedMs"], 100);
        assert_eq!(records[RING + 1].1["kind"], "stop");
        assert_eq!(diagnostics.omitted, 100);
    }

    #[test]
    fn report_stays_under_the_limit() {
        let mut diagnostics = Diagnostics::default();
        diagnostics.record(&json!({"kind": "start", "elapsedMs": 0, "data": {}}));
        let wide: Map<String, Value> = (0..MAP_KEYS).map(|index| (format!("metric{index}"), json!(1.5e300))).collect();
        for index in 0..RING {
            let kind = if index % 2 == 0 { "sample" } else { "framesSkipped" };
            diagnostics.record(&json!({"kind": kind, "elapsedMs": index, "data": wide}));
        }
        diagnostics.record(&json!({"kind": "stop", "elapsedMs": 400, "data": {"source": "PeerFailure"}}));
        diagnostics.outcome(Some(&"x".repeat(5000)));
        let reply = diagnostics.report(&json!({"createdMs": 1})).unwrap();
        let body = reply["ok"]["body"].as_str().unwrap();
        assert!(body.len() <= MAX_BYTES);
        let report: Value = serde_json::from_str(body).unwrap();
        assert_eq!(report["error"].as_str().unwrap().chars().count(), MESSAGE_CHARS);
        assert_eq!(report["records"][0]["kind"], "start");
    }
}
