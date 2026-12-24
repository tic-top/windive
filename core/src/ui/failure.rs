use serde_json::{Value, json};

use crate::application::{TEXT_LIMIT, server_issue};

use super::activity::Source;
use super::issues::{self, Content};
use super::{Error, Ui, bad, flag, optional, string};

pub struct Failed {
    text: Option<String>,
    held: bool,
    voice: bool,
}

fn same(left: &str, right: &str) -> bool {
    left.trim() == right.trim()
}

fn present(draft: &str, text: &str) -> bool {
    same(draft, text)
        || draft.strip_prefix(text).is_some_and(|rest| rest.starts_with(['\n', '\r']))
        || draft.strip_suffix(text).is_some_and(|rest| rest.ends_with(['\n', '\r']))
}

fn restore(draft: &str, text: &str) -> String {
    if draft.trim().is_empty() {
        text.to_owned()
    } else if present(draft, text) {
        draft.to_owned()
    } else {
        format!("{text}\n{draft}")
    }
}

fn local_issue(category: &str) -> Option<&'static str> {
    Some(match category {
        "microphoneStart" => "voiceFailed",
        "capturePermission" => "screenCaptureDenied",
        "capture" | "noFirstFrame" | "videoStalled" | "videoClosed" => "captureFailed",
        "screenshotScale" => "captureScale",
        "commandSetup" => "inputMonitor",
        "credentials" => "credentialsUnavailable",
        "authUnavailable" => "accessUnavailable",
        "channelAuth" => "transceiverCredentials",
        "taskNotStarted" => "taskNotStarted",
        "textTooLong" => "requestTooLong",
        _ => return None,
    })
}

fn issue(request: &Value) -> Result<Option<&'static str>, Error> {
    if let Some(code) = optional(request, "serverCode")? {
        return Ok(server_issue(code, optional(request, "serverType")?));
    }
    match optional(request, "category")? {
        Some("transport") => Ok(Some(if flag(request, "connected")? { "disconnected" } else { "connectionFailed" })),
        Some(category) => Ok(local_issue(category)),
        None => Ok(None),
    }
}

fn card(request: &Value) -> Result<Option<Content>, Error> {
    let message = optional(request, "message")?;
    let title = optional(request, "title")?;
    let Some(shown) = title.or(message) else { return Ok(None) };
    let Some(mut content) = issue(request)?.and_then(issues::content) else {
        return Ok(Some(Content::message(shown)));
    };
    content.dismissible = true;
    match title {
        Some(title) => content.title = title.to_owned(),
        None => content.detail = message.filter(|message| *message != content.title).map(str::to_owned),
    }
    Ok(Some(content))
}

fn sends_again(content: &Content) -> bool {
    content.button.as_ref().is_some_and(|button| matches!(button.name, "retry" | "switchModelAndRetry" | "edit"))
}

impl Failed {
    fn held(self) -> Option<String> {
        self.text.filter(|_| self.held)
    }
}

fn failed(ui: &mut Ui, request: &Value, draft: &str) -> Result<Value, Error> {
    let text = optional(request, "text")?.filter(|text| !text.trim().is_empty());
    let voice = flag(request, "voice")?;
    let mut card = card(request)?;
    let overwrites = text.is_some() && optional(request, "category")? != Some("textTooLong");
    let earlier = ui.failed.take().and_then(Failed::held).filter(|earlier| !overwrites && text.is_none_or(|text| !same(earlier, text)));
    let mut draft = earlier.map_or_else(|| draft.to_owned(), |earlier| restore(draft, &earlier));
    if let Some(content) = &mut card
        && text.is_none()
        && !voice
        && sends_again(content)
    {
        content.button = None;
    }
    let mut held = false;
    if let Some(text) = text {
        held = !draft.trim().is_empty() && !present(&draft, text) && card.as_ref().is_some_and(sends_again);
        if !held {
            draft = restore(&draft, text);
        }
    }
    if card.is_some() {
        ui.failed = Some(Failed { text: text.map(str::to_owned), held, voice });
    }
    ui.bar.composing |= overwrites;
    ui.bar.notices.set(Source::Work, card);
    Ok(json!({"draft": draft}))
}

fn retry(failed: Option<&Failed>, draft: &str) -> Value {
    let typed = (!draft.trim().is_empty()).then(|| draft.trim());
    let (send, voice) = match failed {
        Some(Failed { text: Some(text), held, .. }) => (Some(typed.filter(|_| !held).unwrap_or(text.trim())), false),
        Some(Failed { voice: true, .. }) => (None, true),
        _ => (typed, typed.is_none()),
    };
    json!({"send": send, "voice": voice})
}

pub(super) fn call(ui: &mut Ui, op: &str, request: &Value) -> Result<Value, Error> {
    let draft = string(request, "draft")?;
    match op {
        "failed" => failed(ui, request, draft),
        "retry" => Ok(retry(ui.failed.as_ref(), draft)),
        "sent" => {
            let text = string(request, "text")?;
            ui.failed = None;
            ui.bar.composing = false;
            Ok(json!({"draft": if same(draft, text) { "" } else { draft }}))
        }
        "edit" => {
            let held = ui.failed.as_mut().filter(|failed| failed.held).and_then(|failed| {
                failed.held = false;
                failed.text.as_deref()
            });
            Ok(json!({"draft": held.map_or_else(|| draft.to_owned(), |text| restore(draft, text))}))
        }
        "restore" => Ok(json!({"draft": restore(draft, string(request, "text")?)})),
        "release" => {
            let held = ui.failed.take().and_then(Failed::held);
            let texts = held.as_deref().into_iter().chain(optional(request, "text")?);
            Ok(json!({"draft": texts.fold(draft.to_owned(), |draft, text| restore(&draft, text))}))
        }
        _ => Err(bad(format!("unknown op {op}"))),
    }
}

pub(super) fn fits(request: &Value) -> Result<Value, Error> {
    Ok(json!(string(request, "text")?.trim().len() <= TEXT_LIMIT))
}
