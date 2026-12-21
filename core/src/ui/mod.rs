//! The user-facing flow and copy of both clients: one string catalog, the
//! first-run setup steps, the composer's controls per session state, its
//! menu, the settings with their launch defaults, and the notices for
//! session ends and command failures.
//!
//! See `core/UI-DIVERGENCES.md` for the macOS baseline and Windows mapping.
//! Swift `UICore.swift` and C# `UICore.cs` are thin
//! wrappers; windows, controls and layout stay native.
//!
//! JSON protocol behind `skydive_ui_call` (`{"op": name, ...}` →
//! `{"ok": value}` or `{"error": code, "message"}`):
//!
//! | op | handle | fields | ok |
//! |---|---|---|---|
//! | `text` | no | `id`, `args`? | the text, `{name}` filled from `args` |
//! | `catalog` | no | | `{id: text}` for every id |
//! | `failure` | no | `name` (commands failure), `type`? | the notice; `unsupported` names `type` |
//! | `closed` | no | `reason`? (`session.closed`) | the notice, or null for an ordinary close |
//! | `settings` | no | `platform`, `args` [string] | rows `{id, kind, title, help?, value, options?, effect}` |
//! | `composer` | no | `voiceCoach`, `voiceStarting`, `voiceOn`, `working`, `suppressCommands`, `hasInput` (bools), `activityLabel`?, `previewLabel`? | controls and labels, see [`composer::view`] |
//! | `escape` | no | `at` (seconds, host clock), `previous`? (the last reply's `previous`) | `{stop, previous}`: the second Esc within [`ESCAPE_WINDOW`] stops |
//! | `menu` | no | `connected`, `rememberPrompts`, `resumeNext` (bools), `saved`? {`canResumeRemotely`, `hasTaskNotes`, `historyItemCount`}, `totals`? {`input`, `output`}, `canvases` [{`title`, `open`, `retained`}], `previousTasks`, `tasks` [{`title`, `state`}], `recentPrompts` [string] | `{canResume, items}` |
//! | `open` | yes | `platform`, `step`? (saved), `requiresAccount`? (default true) | setup view |
//! | `facts` | yes | `capture`, `control`, `checkingAccount`, `microphoneDenied` | setup view |
//! | `event` | yes | `name` (see [`setup::Event`]) | setup view; `changed` beside `ok` |
//! | `view` | yes | | setup view |
//! | `fixtureTranscript` | no | `fixture` | transcript, see `tests/fixtures/ui/README.md` |
//!
//! Error codes: `badRequest`, `unknownText`, `notOpen`, `unknownEvent`, `fixture`.

pub mod composer;
pub mod copy;
pub mod settings;
pub mod setup;

use serde_json::{json, Map, Value};

use crate::commands::fixture::{contains, expand};
use crate::session_info::Platform;

/// The state behind one `SkydiveUI` handle: the setup of one app run.
#[derive(Default)]
pub struct Ui {
    setup: Option<setup::Setup>,
}

struct Error {
    code: &'static str,
    message: String,
}

fn bad(message: impl Into<String>) -> Error {
    Error { code: "badRequest", message: message.into() }
}

fn string<'a>(request: &'a Value, key: &str) -> Result<&'a str, Error> {
    request.get(key).and_then(Value::as_str).ok_or_else(|| bad(format!("missing {key}")))
}

fn optional<'a>(request: &'a Value, key: &str) -> Result<Option<&'a str>, Error> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(text)) => Ok(Some(text)),
        Some(_) => Err(bad(format!("{key} must be a string"))),
    }
}

fn flag(request: &Value, key: &str) -> Result<bool, Error> {
    match request.get(key) {
        None => Ok(false),
        Some(Value::Bool(value)) => Ok(*value),
        Some(_) => Err(bad(format!("{key} must be a boolean"))),
    }
}

fn platform(request: &Value) -> Result<Platform, Error> {
    Platform::parse(string(request, "platform")?).ok_or_else(|| bad("platform must be macos or windows"))
}

fn list<'a>(request: &'a Value, key: &str) -> Result<&'a [Value], Error> {
    match request.get(key) {
        None => Ok(&[]),
        Some(Value::Array(items)) => Ok(items),
        Some(_) => Err(bad(format!("{key} must be an array"))),
    }
}

fn number(value: &Value, key: &str) -> Result<i64, Error> {
    value.get(key).and_then(Value::as_i64).ok_or_else(|| bad(format!("missing {key}")))
}

/// Two presses of Esc this close together stop Skydive
/// (OpenSkydiveApp.swift `handleEscape`: `timeIntervalSince(lastEscape) < 1`).
pub const ESCAPE_WINDOW: f64 = 1.0;

/// One physical, non-repeated Esc press (the host filters repeats and its own
/// injected input). The host keeps `previous` between calls.
fn escape(request: &Value) -> Result<Value, Error> {
    let at = request.get("at").and_then(Value::as_f64).filter(|at| at.is_finite()).ok_or_else(|| bad("missing at"))?;
    let previous = match request.get("previous") {
        None | Some(Value::Null) => None,
        Some(value) => {
            Some(value.as_f64().filter(|value| value.is_finite()).ok_or_else(|| bad("previous must be a number"))?)
        }
    };
    let stop = previous.is_some_and(|previous| at - previous < ESCAPE_WINDOW && at >= previous);
    Ok(json!({"stop": stop, "previous": if stop { Value::Null } else { json!(at) }}))
}

fn text_op(request: &Value) -> Result<Value, Error> {
    let id = string(request, "id")?;
    let template = copy::lookup(id).ok_or_else(|| Error { code: "unknownText", message: format!("no text {id}") })?;
    let args = match request.get("args") {
        None => Map::new(),
        Some(Value::Object(args)) => args.clone(),
        Some(_) => return Err(bad("args must be an object")),
    };
    Ok(json!(copy::fill(template, &args)))
}

/// The notice for a commands-core failure name (CommandCore.swift `failure`).
fn failure(request: &Value) -> Result<Value, Error> {
    let name = string(request, "name")?;
    if name == "unsupported"
        && let Some(kind) = optional(request, "type")?
    {
        return Ok(json!(copy::text("failure.unsupported", &[("type", json!(kind))])));
    }
    let key = format!("failure.{name}");
    Ok(json!(match copy::lookup(&key) {
        Some(text) if name != "unsupported" && name != "other" => text.to_owned(),
        _ => copy::text("failure.other", &[("name", json!(name))]),
    }))
}

/// `session.closed` reason → notice (OpenSkydiveApp.swift:510-520).
fn closed(request: &Value) -> Result<Value, Error> {
    Ok(match optional(request, "reason")? {
        Some("expired") => json!(copy::text("notice.expired", &[])),
        Some("protocol_error") => json!(copy::text("notice.protocolError", &[])),
        Some("server_closed") => json!(copy::text("notice.serverClosed", &[])),
        _ => Value::Null,
    })
}

fn settings_op(request: &Value) -> Result<Value, Error> {
    let args: Vec<&str> = list(request, "args")?
        .iter()
        .map(|arg| arg.as_str().ok_or_else(|| bad("args must be strings")))
        .collect::<Result<_, _>>()?;
    let launch = settings::Launch { platform: platform(request)?, args };
    Ok(Value::Array(settings::rows(&launch)))
}

fn composer_op(request: &Value) -> Result<Value, Error> {
    Ok(composer::view(&composer::State {
        voice_coach: flag(request, "voiceCoach")?,
        voice_starting: flag(request, "voiceStarting")?,
        voice_buffered: flag(request, "voiceBuffered")?,
        voice_on: flag(request, "voiceOn")?,
        working: flag(request, "working")?,
        suppress_commands: flag(request, "suppressCommands")?,
        has_input: flag(request, "hasInput")?,
        activity_label: optional(request, "activityLabel")?.map(str::to_owned),
        preview_label: optional(request, "previewLabel")?.map(str::to_owned),
    }))
}

fn menu_op(request: &Value) -> Result<Value, Error> {
    let tasks = |key: &str| -> Result<Vec<composer::Task>, Error> {
        list(request, key)?
            .iter()
            .map(|task| {
                Ok(composer::Task {
                    title: string(task, "title")?.to_owned(),
                    state: string(task, "state")?.to_owned(),
                })
            })
            .collect()
    };
    let saved = match request.get("saved") {
        None | Some(Value::Null) => None,
        Some(saved) => Some(composer::Saved {
            can_resume_remotely: flag(saved, "canResumeRemotely")?,
            has_task_notes: flag(saved, "hasTaskNotes")?,
            history_item_count: number(saved, "historyItemCount")?,
            exit_kind: crate::history::parse_exit_kind(optional(saved, "exitKind")?)
                .map_err(|_| bad("exitKind must be appQuit or unexpectedExit"))?,
        }),
    };
    let totals = match request.get("totals") {
        None | Some(Value::Null) => None,
        Some(totals) => Some((number(totals, "input")?, number(totals, "output")?)),
    };
    let canvases = list(request, "canvases")?
        .iter()
        .map(|canvas| {
            Ok(composer::Canvas {
                title: string(canvas, "title")?.to_owned(),
                open: flag(canvas, "open")?,
                retained: flag(canvas, "retained")?,
            })
        })
        .collect::<Result<_, Error>>()?;
    let recent_prompts = list(request, "recentPrompts")?
        .iter()
        .map(|prompt| prompt.as_str().map(str::to_owned).ok_or_else(|| bad("recentPrompts must be strings")))
        .collect::<Result<_, _>>()?;
    Ok(composer::menu(&composer::MenuState {
        connected: flag(request, "connected")?,
        remember_prompts: flag(request, "rememberPrompts")?,
        saved,
        resume_next: flag(request, "resumeNext")?,
        totals,
        canvases,
        previous_tasks: tasks("previousTasks")?,
        tasks: tasks("tasks")?,
        recent_prompts,
    }))
}

/// Runs one JSON request. `ui` is `None` for stateless ops.
pub fn call(ui: Option<&mut Ui>, request: &Value) -> Value {
    let op = request.get("op").and_then(Value::as_str).unwrap_or("");
    let stateless = match op {
        "text" => Some(text_op(request)),
        "catalog" => {
            Some(Ok(copy::COPY.iter().map(|(id, text)| ((*id).to_owned(), json!(text))).collect::<Map<_, _>>().into()))
        }
        "failure" => Some(failure(request)),
        "closed" => Some(closed(request)),
        "settings" => Some(settings_op(request)),
        "composer" => Some(composer_op(request)),
        "menu" => Some(menu_op(request)),
        "escape" => Some(escape(request)),
        "fixtureTranscript" => Some(match request.get("fixture") {
            Some(fixture) => transcript(fixture).map(Value::from).map_err(|message| Error { code: "fixture", message }),
            None => Err(bad("missing fixture")),
        }),
        _ => None,
    };
    if let Some(result) = stateless {
        return match result {
            Ok(value) => json!({"ok": value}),
            Err(Error { code, message }) => json!({"error": code, "message": message}),
        };
    }
    let Some(ui) = ui else { return json!({"error": "badRequest", "message": format!("{op} needs a handle")}) };
    let mut changed = None;
    let result = (|| -> Result<Value, Error> {
        match op {
            "open" => {
                let requires_account = request.get("requiresAccount").is_none() || flag(request, "requiresAccount")?;
                ui.setup = Some(setup::Setup::open(platform(request)?, optional(request, "step")?, requires_account));
            }
            "facts" | "event" | "view" => {
                let setup = ui.setup.as_mut().ok_or(Error { code: "notOpen", message: "send open first".into() })?;
                if op == "facts" {
                    setup.facts = setup::Facts {
                        capture: flag(request, "capture")?,
                        control: flag(request, "control")?,
                        checking_account: flag(request, "checkingAccount")?,
                        microphone_denied: flag(request, "microphoneDenied")?,
                    };
                } else if op == "event" {
                    let name = string(request, "name")?;
                    let event = setup::Event::parse(name)
                        .ok_or_else(|| Error { code: "unknownEvent", message: format!("no setup event {name}") })?;
                    changed = Some(setup.apply(event));
                }
            }
            _ => return Err(bad(format!("unknown op {op}"))),
        }
        Ok(ui.setup.as_ref().expect("opened").view())
    })();
    match (result, changed) {
        (Ok(view), Some(changed)) => json!({"ok": view, "changed": changed}),
        (Ok(view), None) => json!({"ok": view}),
        (Err(Error { code, message }), _) => json!({"error": code, "message": message}),
    }
}

/// Replays one fixture (`tests/fixtures/ui`): `steps` of `{on?, request,
/// expect?}`, the format of the commands fixtures, and returns
/// `[{session, request, response}]` for hosts to replay.
pub fn transcript(fixture: &Value) -> Result<Vec<Value>, String> {
    use std::collections::HashMap;
    let name = fixture.get("name").and_then(Value::as_str).unwrap_or("fixture");
    let steps = fixture.get("steps").and_then(Value::as_array).ok_or_else(|| format!("{name}: missing steps"))?;
    let mut handles: HashMap<String, Ui> = HashMap::new();
    let mut calls = Vec::new();
    for (number, step) in steps.iter().enumerate() {
        let fail = |message: String| format!("{name} step {number}: {message}");
        let on = step.get("on").and_then(Value::as_str).map(str::to_owned);
        let request = expand(step.get("request").ok_or_else(|| fail("missing request".into()))?).map_err(fail)?;
        if request.get("op").and_then(Value::as_str) == Some("fixtureTranscript") {
            return Err(fail("fixtures cannot nest".into()));
        }
        let expected = step.get("expect").map(expand).transpose().map_err(fail)?;
        let ui = on.as_ref().map(|name| handles.entry(name.clone()).or_default());
        let response = call(ui, &request);
        if let Some(expected) = &expected
            && !contains(expected, &response)
        {
            return Err(fail(format!("expected {expected} got {response}")));
        }
        if response.get("error").and_then(Value::as_str) == Some("badRequest") && expected.is_none() {
            return Err(fail(format!("bad request {response}")));
        }
        calls.push(json!({"session": on, "request": request, "response": response}));
    }
    Ok(calls)
}
