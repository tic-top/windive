//! The user-facing flow and copy of both clients: one string catalog, the
//! first-run setup steps, the composer's controls per session state, its
//! menu, the settings with their launch defaults, and the notices for
//! session ends and command failures.
//!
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
//! | `open` | yes | `platform`, `step`? (saved), `requiresAccount`? (default true) | setup view |
//! | `event` | yes | `name` (see [`setup::Event`]) | setup view; `changed` beside `ok` |
//! | `view` | yes | | setup view |
//! | `fixtureTranscript` | no | `fixture` | transcript, see `tests/fixtures/ui/README.md` |
//!
//! Error codes: `badRequest`, `unknownText`, `notOpen`, `unknownEvent`, `fixture`.

pub mod activity;
pub mod bar;
pub mod composer;
pub mod copy;
pub mod denial;
pub mod developer;
pub mod failure;
pub mod form;
pub mod issues;
pub mod keyboard;
pub mod pill;
pub mod practice;
pub mod prompts;
pub mod settings;
pub mod setup;
pub mod sidebar;
pub mod status_menu;

use crate::submit::Animation;
use serde_json::{json, Map, Value};

use crate::commands::fixture::{contains, expand};
use crate::inspection::geometry::{Size, valid_sizes};
use crate::session_info::Platform;
use crate::settings::store::Stored;

/// The state behind one `SkydiveUI` handle: the setup of one app run.
#[derive(Default)]
pub struct Ui {
    setup: Option<setup::Setup>,
    bar: bar::Bar,
    failed: Option<failure::Failed>,
    keyboard: keyboard::Keyboard,
    prompts: prompts::Prompts,
    sidebar: Option<sidebar::Sidebar>,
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

fn parsed<T: serde::de::DeserializeOwned>(request: &Value, key: &str) -> Result<T, Error> {
    let value = request.get(key).cloned().unwrap_or_default();
    serde_json::from_value(value).map_err(|error| bad(format!("{key}: {error}")))
}

fn keyboard_op(keyboard: &mut keyboard::Keyboard, op: &str, request: &Value) -> Result<Value, Error> {
    Ok(match op {
        "keyboardBegin" => keyboard.begin(parsed(request, "begin")?),
        "keyboardKey" => keyboard.key(parsed(request, "key")?),
        "keyboardWatch" => keyboard.watch(&parsed(request, "watch")?),
        _ => keyboard.end(),
    })
}

pub const ESCAPE_WINDOW: f64 = 1.0;

fn escape(request: &Value) -> Result<Value, Error> {
    let at = request.get("at").and_then(Value::as_f64).filter(|at| at.is_finite()).ok_or_else(|| bad("missing at"))?;
    let previous = match request.get("previous") {
        None | Some(Value::Null) => None,
        Some(value) => {
            Some(value.as_f64().filter(|value| value.is_finite()).ok_or_else(|| bad("previous must be a number"))?)
        }
    };
    let (active, drawings, typing) = (flag(request, "active")?, flag(request, "drawings")?, flag(request, "typing")?);
    if !(active || drawings) || typing || flag(request, "composing")? {
        return Ok(json!({"stop": false, "previous": null}));
    }
    let stop = previous.is_some_and(|previous| at - previous <= ESCAPE_WINDOW && at >= previous);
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

fn stored<'a>(request: &'a Value, empty: &'a Map<String, Value>) -> Result<Stored<'a>, Error> {
    Ok(Stored {
        platform: platform(request)?,
        values: request.get("stored").and_then(Value::as_object).unwrap_or(empty),
        documents: optional(request, "documents")?.unwrap_or(""),
    })
}

fn status_menu_op(request: &Value) -> Result<Value, Error> {
    Ok(status_menu::view(&status_menu::State {
        setup_complete: flag(request, "setupComplete")?,
        visible: flag(request, "visible")?,
        active: flag(request, "active")?,
        keep_session: flag(request, "keepSession")?,
        quitting: flag(request, "quitting")?,
    }))
}

fn denial_op(request: &Value) -> Result<Value, Error> {
    let ended = match request.get("ended") {
        None | Some(Value::Null) => false,
        Some(ended) if ended.is_object() => flag(ended, "canResumeRemotely")?,
        Some(_) => return Err(bad("ended must be an object")),
    };
    let explanation = optional(request, "explanation")?.unwrap_or_default();
    Ok(denial::notice(explanation, flag(request, "rememberPrompts")?, ended))
}

fn settings_op(request: &Value) -> Result<Value, Error> {
    let args: Vec<&str> = list(request, "args")?
        .iter()
        .map(|arg| arg.as_str().ok_or_else(|| bad("args must be strings")))
        .collect::<Result<_, _>>()?;
    let empty = Map::new();
    let stored = stored(request, &empty)?;
    let recording_busy = request.get("recordingBusy") == Some(&Value::Bool(true));
    let launch = settings::Launch { stored, args, recording_busy };
    Ok(Value::Array(settings::rows(&launch)))
}

fn developer_op(request: &Value) -> Result<Value, Error> {
    let native = request["native"].as_array().and_then(|size| match size.as_slice() {
        [width, height] => Some(Size::new(width.as_f64()?, height.as_f64()?)).filter(|size| valid_sizes(*size, *size)),
        _ => None,
    });
    let fps = request["displayFrameRate"].as_f64().filter(|fps| *fps >= 1.0);
    Ok(developer::page(&stored(request, &Map::new())?, developer::Screen { native, fps, recording_busy: flag(request, "recordingBusy")? }))
}

fn composer_op(request: &Value) -> Result<Value, Error> {
    Ok(composer::view(&composer::State {
        voice_coach: flag(request, "voiceCoach")?,
        voice_starting: flag(request, "voiceStarting")?,
        voice_on: flag(request, "voiceOn")?,
        working: flag(request, "working")?,
        muted: flag(request, "muted")?,
        has_input: flag(request, "hasInput")?,
        activity_label: optional(request, "activityLabel")?.map(str::to_owned),
        preview_label: optional(request, "previewLabel")?.map(str::to_owned),
        reconnecting: flag(request, "reconnecting")?,
        stop_shortcut: optional(request, "stopShortcut")?.map(str::to_owned),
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
        remember_tasks: flag(request, "rememberTasks")?,
        saved,
        resume_next: flag(request, "resumeNext")?,
        canvases,
        previous_tasks: tasks("previousTasks")?,
        tasks: tasks("tasks")?,
        recent_prompts,
    }))
}

fn named<T>(request: &Value, key: &str, parse: impl Fn(&str) -> Option<T>) -> Result<T, Error> {
    let name = string(request, key)?;
    parse(name).ok_or_else(|| bad(format!("unknown {key} {name}")))
}

fn seconds(request: &Value, key: &str) -> Result<f64, Error> {
    request.get(key).and_then(Value::as_f64).filter(|at| at.is_finite()).ok_or_else(|| bad(format!("missing {key}")))
}

fn length(value: &Value, key: &str) -> Result<f64, Error> {
    match value.get(key) {
        None => Ok(0.0),
        Some(length) => {
            length.as_f64().filter(|length| *length >= 0.0).ok_or_else(|| bad(format!("{key} must be a length")))
        }
    }
}

fn form_op(request: &Value) -> Result<Value, Error> {
    let inputs = form::Inputs {
        expands_text: flag(request, "expandsText")?,
        can_fold_voice: flag(request, "canFoldVoice")?,
        holds_expanded_text: flag(request, "holdsExpandedText")?,
        keeps_voice_orb: flag(request, "keepsVoiceOrb")?,
    };
    let form = named(request, "form", form::Form::parse)?;
    Ok(json!(form::next(form, named(request, "event", form::Event::parse)?, inputs).name()))
}

fn pill_op(request: &Value) -> Result<Value, Error> {
    let field = |key: &str| request.get(key).cloned().unwrap_or_default();
    let pill: pill::Pill = serde_json::from_value(field("pill")).map_err(|error| bad(error.to_string()))?;
    let activity: pill::Activity = serde_json::from_value(field("activity")).map_err(|error| bad(error.to_string()))?;
    let pill = pill.next(&activity, seconds(request, "at")?);
    Ok(json!({"pill": pill, "deadline": pill.deadline(&activity)}))
}

fn issue_op(request: &Value) -> Result<Value, Error> {
    Ok(named(request, "name", issues::content)?.json())
}

fn notice(request: &Value) -> Result<Option<issues::Content>, Error> {
    let text = |key: &str| optional(request, key).map(|text| text.map(str::to_owned));
    let issue = match optional(request, "issue")? {
        Some(_) => Some(named(request, "issue", issues::content)?),
        None => None,
    };
    let Some(mut content) = issue.or(optional(request, "message")?.map(issues::Content::message)) else {
        return Ok(None);
    };
    content.title = text("message")?.unwrap_or(content.title);
    content.detail = text("detail")?;
    content.link = text("link")?.filter(|link| {
        link.split_once("://").is_some_and(|(scheme, rest)| scheme.eq_ignore_ascii_case("https") && !rest.is_empty())
    });
    content.approval = text("approval")?;
    content.button = text("actionTitle")?.map(|title| issues::Button { name: "source", title }).or(content.button);
    if request.get("dismissible").is_some() {
        content.dismissible = flag(request, "dismissible")?;
    }
    Ok(Some(content))
}

fn bar_facts(facts: &Value) -> Result<bar::Facts, Error> {
    let replacing = flag(facts, "replacing")?;
    let reconnecting = flag(facts, "interrupted")? || (replacing && flag(facts, "serverClosed")?);
    Ok(bar::Facts {
        text: string(facts, "text")?.to_owned(),
        fits_one_line: flag(facts, "fitsOneLine")?,
        text_height: length(facts, "textHeight")?,
        voice: form::Voice::of(
            flag(facts, "voiceOn")?,
            flag(facts, "voiceStarting")?,
            flag(facts, "muted")?,
            replacing,
        ),
        session: optional(facts, "session")?.map(str::to_owned),
        working: flag(facts, "working")?,
        paused: flag(facts, "paused")?,
        task: optional(facts, "task")?.map(str::to_owned),
        reconnecting,
        checking_safety: flag(facts, "checkingSafety")?,
        menu_open: flag(facts, "menuOpen")?,
    })
}

fn bar_op(ui: &mut Ui, op: &str, request: &Value) -> Result<Value, Error> {
    let Ui { bar, failed, .. } = ui;
    match op {
        "notice" => {
            let source = named(request, "source", activity::Source::parse)?;
            bar.notices.set(source, notice(request)?);
            Ok(Value::Null)
        }
        "dismissNotice" => {
            let source = named(request, "source", activity::Source::parse)?;
            let dismissed = bar.notices.dismiss(source);
            if dismissed && source == activity::Source::Work {
                *failed = None;
            }
            Ok(json!(dismissed))
        }
        "nextAnimation" => Ok(json!(bar.next_animation().map(Animation::name))),
        "submitted" => {
            let animation = optional(request, "animation")?
                .map(|name| Animation::parse(name).ok_or_else(|| bad("unknown animation")))
                .transpose()?;
            bar.submit(animation, seconds(request, "at")?);
            Ok(Value::Null)
        }
        _ => {
            let event = named(request, "event", form::Event::parse)?;
            let facts = bar_facts(request.get("facts").ok_or_else(|| bad("missing facts"))?)?;
            Ok(bar.update(event, &facts, seconds(request, "at")?))
        }
    }
}

fn prompts_op(prompts: &mut prompts::Prompts, op: &str, request: &Value) -> Result<Value, Error> {
    match op {
        "promptsOpen" => {
            let items = list(request, "items")?
                .iter()
                .map(|item| item.as_str().map(str::to_owned).ok_or_else(|| bad("items must be strings")))
                .collect::<Result<_, _>>()?;
            *prompts = prompts::Prompts::open(items);
        }
        "promptsRecord" => prompts.record(string(request, "text")?),
        "promptsClear" => {
            let clears_text = prompts.clear(string(request, "text")?);
            let mut view = prompts.view();
            view["clearsText"] = json!(clears_text);
            return Ok(view);
        }
        _ => {
            let (up, text, first_line) = (flag(request, "up")?, string(request, "text")?, flag(request, "firstLine")?);
            let sending = flag(request, "sending")?;
            return Ok(json!((!sending).then(|| prompts.recall(up, text, first_line)).flatten()));
        }
    }
    Ok(prompts.view())
}

fn sidebar_op(slot: &mut Option<sidebar::Sidebar>, op: &str, request: &Value) -> Result<Value, Error> {
    if op == "sidebarOpen" {
        let application = string(request, "application")?.to_owned();
        *slot = Some(sidebar::Sidebar::new(parsed(request, "permission")?, application, flag(request, "touchID")?));
        return Ok(Value::Null);
    }
    let sidebar = slot.as_mut().ok_or(Error { code: "notOpen", message: "send sidebarOpen first".into() })?;
    Ok(match op {
        "sidebarTick" => sidebar.tick(&parsed(request, "tick")?),
        "sidebarPreflight" => {
            sidebar.answer(parsed(request, "check")?, parsed(request, "result")?);
            Value::Null
        }
        "sidebarClick" => {
            sidebar.click(parsed(request, "point")?);
            Value::Null
        }
        "sidebarWidth" => json!(sidebar.width(parsed(request, "visible")?, seconds(request, "primaryHeight")?)),
        _ => json!(sidebar.place(
            parsed(request, "visible")?,
            seconds(request, "primaryHeight")?,
            seconds(request, "fitting")?,
        )),
    })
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
        "denial" => Some(denial_op(request)),
        "settings" => Some(settings_op(request)),
        "developer" => Some(developer_op(request)),
        "sessionId" => Some((|| Ok(developer::session_id(optional(request, "id")?, flag(request, "copied")?)))()),
        "statusMenu" => Some(status_menu_op(request)),
        "about" => Some((|| Ok(status_menu::about(optional(request, "version")?, optional(request, "build")?)))()),
        "composer" => Some(composer_op(request)),
        "menu" => Some(menu_op(request)),
        "escape" => Some(escape(request)),
        "form" => Some(form_op(request)),
        "pill" => Some(pill_op(request)),
        "issue" => Some(issue_op(request)),
        "fits" => Some(failure::fits(request)),
        "scroll" => Some(practice::scroll(request).map_err(bad)),
        "recording" => Some(Ok(practice::recording())),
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
    if matches!(op, "bar" | "notice" | "dismissNotice" | "nextAnimation" | "submitted") {
        return match bar_op(ui, op, request) {
            Ok(value) => json!({"ok": value}),
            Err(Error { code, message }) => json!({"error": code, "message": message}),
        };
    }
    if matches!(op, "failed" | "retry" | "sent" | "edit" | "restore" | "release") {
        return match failure::call(ui, op, request) {
            Ok(value) => json!({"ok": value}),
            Err(Error { code, message }) => json!({"error": code, "message": message}),
        };
    }
    if matches!(op, "keyboardBegin" | "keyboardKey" | "keyboardWatch" | "keyboardEnd") {
        return match keyboard_op(&mut ui.keyboard, op, request) {
            Ok(value) => json!({"ok": value}),
            Err(Error { code, message }) => json!({"error": code, "message": message}),
        };
    }
    if matches!(op, "promptsOpen" | "promptsRecord" | "promptsClear" | "promptsRecall") {
        return match prompts_op(&mut ui.prompts, op, request) {
            Ok(value) => json!({"ok": value}),
            Err(Error { code, message }) => json!({"error": code, "message": message}),
        };
    }
    if matches!(op, "sidebarOpen" | "sidebarTick" | "sidebarPreflight" | "sidebarClick" | "sidebarWidth" | "sidebarPlace") {
        return match sidebar_op(&mut ui.sidebar, op, request) {
            Ok(value) => json!({"ok": value}),
            Err(Error { code, message }) => json!({"error": code, "message": message}),
        };
    }
    let mut changed = None;
    let result = (|| -> Result<Value, Error> {
        match op {
            "open" => {
                let requires_account = request.get("requiresAccount").is_none() || flag(request, "requiresAccount")?;
                let practice = request.get("practice").and_then(practice::Practice::configured);
                let mut opened =
                    setup::Setup::open(platform(request)?, optional(request, "step")?, requires_account, practice);
                opened.system_major = request.get("systemMajor").and_then(Value::as_i64);
                ui.setup = Some(opened);
            }
            "facts" | "event" | "practice" | "view" => {
                let setup = ui.setup.as_mut().ok_or(Error { code: "notOpen", message: "send open first".into() })?;
                if op == "facts" {
                    setup.facts = setup::Facts {
                        capture: flag(request, "capture")?,
                        control: flag(request, "control")?,
                        control_limited: flag(request, "controlLimited")?,
                        checking_account: flag(request, "checkingAccount")?,
                        microphone_denied: flag(request, "microphoneDenied")?,
                        requesting: optional(request, "requesting")?.map(|name| {
                            setup::Permission::parse(name).ok_or_else(|| bad(format!("no permission {name}")))
                        }).transpose()?,
                        shortcut: held(request, "shortcut")?,
                        stop_shortcut: held(request, "stopShortcut")?,
                        running: flag(request, "running")?,
                        composer_hidden: flag(request, "composerHidden")?,
                        account_notice: optional(request, "accountNotice")?.map(str::to_owned),
                    };
                } else if op == "event" {
                    let name = string(request, "name")?;
                    let event = setup::Event::parse(name)
                        .ok_or_else(|| Error { code: "unknownEvent", message: format!("no setup event {name}") })?;
                    changed = Some(setup.apply(event));
                } else if op == "practice" {
                    setup.practise(request).map_err(bad)?;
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

fn held(request: &Value, key: &str) -> Result<setup::OpenShortcut, Error> {
    Ok(match optional(request, key)? {
        Some(label) => setup::OpenShortcut::Held(label.to_owned()),
        None if request.get(key).is_some() => setup::OpenShortcut::Unavailable,
        None => setup::OpenShortcut::Unknown,
    })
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
