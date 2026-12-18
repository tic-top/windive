//! Session-level server events and the connection offer, shared by both
//! clients.
//!
//! [`SessionInfo`] follows `session.created`, `tool.call`,
//! `computer.label.updated`, `telemetry.frame` and `session.closed`: it keeps
//! the activity label, the window index and the token totals, and answers
//! undeclared tool calls. [`offer`] builds the `POST /realtime/sd` body.
//!
//! Behaviour follows the original where documented
//! and the Swift client otherwise; see SESSION-DIVERGENCES.md.

use std::collections::HashSet;

use serde_json::{Map, Value, json};
use unicode_segmentation::UnicodeSegmentation;

use crate::history::json::{base64url_decode, identifier};

/// Distinct `tool.call` ids answered per connection.
pub const TOOL_CALL_LIMIT: usize = 1024;
/// Label length in extended grapheme clusters (Swift `Character`s).
pub const LABEL_LIMIT: usize = 120;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Totals {
    pub input: u64,
    pub output: u64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Failure {
    /// `call_id` / `label_id` missing, not a string, empty, over 512 UTF-8
    /// bytes, or containing whitespace, control or format characters.
    InvalidIdentifier,
    /// More than [`TOOL_CALL_LIMIT`] distinct tool calls.
    TooManyTools,
}

impl Failure {
    pub fn name(self) -> &'static str {
        match self {
            Self::InvalidIdentifier => "invalidIdentifier",
            Self::TooManyTools => "tooManyTools",
        }
    }
}

/// A token count: a JSON integer ≥ 0 (no booleans, no floats).
fn count(value: Option<&Value>) -> Option<u64> {
    match value {
        Some(Value::Number(number)) if !number.is_f64() => number.as_u64(),
        _ => None,
    }
}

impl Totals {
    /// `frame_token_totals`: an object with integer `input_tokens` and
    /// `output_tokens`.
    pub fn parse(value: Option<&Value>) -> Option<Self> {
        let fields = value?.as_object()?;
        Some(Self { input: count(fields.get("input_tokens"))?, output: count(fields.get("output_tokens"))? })
    }

    pub fn to_json(self) -> Value {
        json!({"input": self.input, "output": self.output})
    }
}

/// An integer, or a float with an exactly integral value (Foundation's
/// `NSNumber as? Int` / `as? UInt64` bridging), never a boolean.
fn exact_i64(value: Option<&Value>) -> Option<i64> {
    let Some(Value::Number(number)) = value else { return None };
    if let Some(value) = number.as_i64() {
        return Some(value);
    }
    let float = number.as_f64()?;
    (float.fract() == 0.0 && (-9_223_372_036_854_775_808.0..9_223_372_036_854_775_808.0).contains(&float))
        .then_some(float as i64)
}

fn exact_u64(value: Option<&Value>) -> Option<u64> {
    let Some(Value::Number(number)) = value else { return None };
    if let Some(value) = number.as_u64() {
        return Some(value);
    }
    if number.is_i64() {
        return None;
    }
    let float = number.as_f64()?;
    (float.fract() == 0.0 && (0.0..18_446_744_073_709_551_616.0).contains(&float)).then_some(float as u64)
}

#[derive(Debug, Default)]
pub struct SessionInfo {
    tool_ids: HashSet<String>,
    last_label_id: Option<String>,
    frame: Option<u64>,
    window_index: Option<i64>,
    totals: Option<Totals>,
    label: Option<String>,
}

impl SessionInfo {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn label(&self) -> Option<&str> {
        self.label.as_deref()
    }

    pub fn window_index(&self) -> Option<i64> {
        self.window_index
    }

    pub fn totals(&self) -> Option<Totals> {
        self.totals
    }

    pub fn state(&self) -> Value {
        json!({
            "label": self.label,
            "windowIndex": self.window_index,
            "totals": self.totals.map(Totals::to_json),
        })
    }

    /// Observes one server event; returns the reply to send, if any.
    pub fn observe(&mut self, event: &Map<String, Value>) -> Result<Option<Value>, Failure> {
        let id = |key: &str| identifier(event.get(key)).map(str::to_owned).ok_or(Failure::InvalidIdentifier);
        match event.get("type").and_then(Value::as_str) {
            Some("session.created") => {
                if let Some(index) =
                    event.get("session").and_then(Value::as_object).and_then(|s| exact_i64(s.get("window_index")))
                    && index >= 0
                {
                    self.window_index = Some(index);
                }
            }
            Some("tool.call") => {
                let id = id("call_id")?;
                if self.tool_ids.contains(&id) {
                    return Ok(None);
                }
                if self.tool_ids.len() >= TOOL_CALL_LIMIT {
                    return Err(Failure::TooManyTools);
                }
                self.tool_ids.insert(id.clone());
                return Ok(Some(json!({
                    "type": "tool.result.submit",
                    "call_id": id,
                    "status": "failed",
                    "output": "Tool not declared by Skydive.",
                })));
            }
            Some("computer.label.updated") => {
                let id = id("label_id")?;
                // A missing or non-string title leaves the label alone
                // (macOS baseline: absent is not the empty string).
                if let Some(title) = event.get("title").and_then(Value::as_str) {
                    let trimmed = title.trim();
                    if trimmed.is_empty() && self.last_label_id.as_deref() != Some(id.as_str()) {
                        return Ok(None);
                    }
                    self.last_label_id = Some(id);
                    self.label = (!trimmed.is_empty()).then(|| trimmed.graphemes(true).take(LABEL_LIMIT).collect());
                }
            }
            Some("telemetry.frame") => {
                let Some(index) = exact_u64(event.get("frame_id")) else { return Ok(None) };
                if self.frame.is_some_and(|frame| index <= frame) || !event.get("metrics").is_some_and(Value::is_object)
                {
                    return Ok(None);
                }
                self.frame = Some(index);
                if let Some(totals) = Totals::parse(event.get("frame_token_totals")) {
                    self.totals = Some(totals);
                }
            }
            Some("session.closed") => {
                if let Some(totals) = Totals::parse(event.get("frame_token_totals")) {
                    self.totals = Some(totals);
                }
            }
            _ => {}
        }
        Ok(None)
    }
}

/// Client platform, which fixes `computer.platform` and the keyboard
/// capabilities the client can actually type.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Platform {
    MacOS,
    Windows,
}

impl Platform {
    pub fn parse(name: &str) -> Option<Self> {
        match name {
            "macos" => Some(Self::MacOS),
            "windows" => Some(Self::Windows),
            _ => None,
        }
    }

    fn name(self) -> &'static str {
        match self {
            Self::MacOS => "macos",
            Self::Windows => "windows",
        }
    }

    /// The same on both platforms: Windows presses each key's equivalent
    /// (`commands::keymap`, core/KEYMAP.md; `help` is Insert, Spaces are
    /// virtual desktops).
    fn keyboard(self) -> Value {
        let mut keys: Vec<String> = (1..=20).map(|n| format!("f{n}")).collect();
        keys.push("help".into());
        json!({"keys": keys, "symbolic_hotkeys": ["space_left", "space_right"]})
    }
}

#[derive(Clone, Copy, Debug)]
pub enum OfferPlatform {
    Desktop(Platform),
    LinuxView,
}

#[derive(Clone, Debug)]
pub struct OfferOptions {
    pub platform: OfferPlatform,
    pub sdp: String,
    pub reasoning: String,
    pub ink: bool,
    pub telemetry: bool,
    /// Synthetic-video runs that cannot serve confirmations, inspection,
    /// previews or drawing declare none of them (and cannot resume).
    pub minimal: bool,
    /// `{history, state_checkpoint}` from the history core, or empty.
    pub resume: Map<String, Value>,
}

/// The ChatGPT account a session token belongs to: the
/// `https://api.openai.com/auth` → `chatgpt_account_id` claim of the token's
/// JWT payload (base64url, RFC 7515). `None` for anything that is not such a
/// token or whose claim is not a nonempty string, so the clients send the
/// token without the `ChatGPT-Account-ID` header, as macOS did when the claim
/// was missing. Cases: `tests/fixtures/session/account.json`.
pub fn account_id(token: &str) -> Option<String> {
    let claims: Value = serde_json::from_slice(&base64url_decode(token.split('.').nth(1)?)?).ok()?;
    let id = claims.get("https://api.openai.com/auth")?.get("chatgpt_account_id")?.as_str()?;
    (!id.is_empty()).then(|| id.to_owned())
}

/// The `POST /realtime/sd` body. Fails when `resume` is not exactly
/// `{history: {...}, state_checkpoint: {...}}` (or is given to a minimal offer).
pub fn offer(options: &OfferOptions) -> Result<Value, &'static str> {
    let (platform, keyboard) = match options.platform {
        OfferPlatform::Desktop(platform) => (platform.name(), platform.keyboard()),
        OfferPlatform::LinuxView if options.minimal => ("linux", json!({"keys": [], "symbolic_hotkeys": []})),
        OfferPlatform::LinuxView => return Err("linuxRequiresMinimal"),
    };
    let mut computer = Map::new();
    computer.insert("platform".into(), platform.into());
    computer.insert("reasoning_effort".into(), options.reasoning.clone().into());
    let extensions: &[&str] = if options.minimal { &[] } else { &["confirm", "hangup"] };
    computer.insert("command_extensions".into(), json!(extensions));
    computer.insert("keyboard".into(), keyboard);
    computer.insert(
        "timing".into(),
        json!({"sleep_mode": "relative", "client_monotonic": true, "client_action_freshness": true}),
    );
    if !options.minimal {
        computer.insert("inspect".into(), true.into());
        computer.insert("previews".into(), json!(["label_text"]));
        let mut supported = vec!["canvas", "canvas.list"];
        if options.ink {
            supported.extend(["ink", "annotations.clear"]);
        }
        computer.insert("drawing".into(), json!({"supported": supported}));
    }
    let mut session = Map::new();
    session.insert("type".into(), "skydive".into());
    session.insert("computer".into(), computer.into());
    if options.telemetry {
        session.insert("frame_telemetry".into(), true.into());
    }
    if !options.resume.is_empty() {
        let valid = options.resume.len() == 2
            && options.resume.get("history").is_some_and(Value::is_object)
            && options.resume.get("state_checkpoint").is_some_and(Value::is_object);
        if !valid || options.minimal {
            return Err("invalidCheckpoint");
        }
        for (key, value) in &options.resume {
            session.entry(key.clone()).or_insert_with(|| value.clone());
        }
    }
    Ok(json!({
        "session": session,
        "transport": {"type": "webrtc", "dcid": 0, "sdp": options.sdp},
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn event(value: Value) -> Map<String, Value> {
        value.as_object().unwrap().clone()
    }

    #[test]
    fn swift_probe() {
        let mut state = SessionInfo::new();
        let call = event(json!({"type": "tool.call", "call_id": "example"}));
        let reply = state.observe(&call).unwrap().unwrap();
        assert_eq!(reply["type"], "tool.result.submit");
        assert_eq!(reply["call_id"], "example");
        assert_eq!(reply["status"], "failed");
        assert_eq!(state.observe(&call), Ok(None));
        assert_eq!(state.observe(&event(json!({"type": "tool.call"}))), Err(Failure::InvalidIdentifier));
        state.observe(&event(json!({"type": "session.created", "session": {"window_index": 4}}))).unwrap();
        state.observe(&event(json!({"type": "computer.label.updated", "label_id": "now", "title": " Test "}))).unwrap();
        state.observe(&event(json!({"type": "computer.label.updated", "label_id": "old", "title": ""}))).unwrap();
        state.observe(&event(json!({"type": "computer.label.updated", "label_id": "now"}))).unwrap();
        assert_eq!((state.window_index(), state.label()), (Some(4), Some("Test")));
        for index in [12, 11] {
            state
                .observe(&event(json!({"type": "telemetry.frame", "frame_id": index, "metrics": {},
                    "frame_token_totals": {"input_tokens": index, "output_tokens": 1}})))
                .unwrap();
        }
        assert_eq!(state.totals(), Some(Totals { input: 12, output: 1 }));
        assert_eq!(Totals::parse(Some(&json!({"input_tokens": true, "output_tokens": 0}))), None);
        state
            .observe(&event(
                json!({"type": "session.closed", "frame_token_totals": {"input_tokens": 14, "output_tokens": 2}}),
            ))
            .unwrap();
        assert_eq!(state.totals(), Some(Totals { input: 14, output: 2 }));
    }

    #[test]
    fn tool_call_limit() {
        let mut state = SessionInfo::new();
        for index in 0..TOOL_CALL_LIMIT {
            assert!(
                state.observe(&event(json!({"type": "tool.call", "call_id": format!("c{index}")}))).unwrap().is_some()
            );
        }
        assert_eq!(state.observe(&event(json!({"type": "tool.call", "call_id": "c0"}))), Ok(None));
        assert_eq!(state.observe(&event(json!({"type": "tool.call", "call_id": "extra"}))), Err(Failure::TooManyTools));
    }

    #[test]
    fn labels_count_graphemes() {
        let mut state = SessionInfo::new();
        let family = "👨‍👩‍👧";
        let title = family.repeat(130);
        state.observe(&event(json!({"type": "computer.label.updated", "label_id": "a", "title": title}))).unwrap();
        assert_eq!(state.label().unwrap(), family.repeat(120));
    }

    #[test]
    fn numbers() {
        assert_eq!(exact_i64(Some(&json!(2.0))), Some(2));
        assert_eq!(exact_i64(Some(&json!(2.5))), None);
        assert_eq!(exact_i64(Some(&json!(true))), None);
        assert_eq!(exact_u64(Some(&json!(-1))), None);
        assert_eq!(exact_u64(Some(&json!(7.0))), Some(7));
        assert_eq!(count(Some(&json!(7.0))), None);
        assert_eq!(count(Some(&json!(u64::MAX))), Some(u64::MAX));
    }

    fn options(platform: Platform) -> OfferOptions {
        OfferOptions {
            platform: OfferPlatform::Desktop(platform),
            sdp: "v=0".into(),
            reasoning: "medium".into(),
            ink: true,
            telemetry: false,
            minimal: false,
            resume: Map::new(),
        }
    }

    #[test]
    fn offers() {
        let mac = offer(&options(Platform::MacOS)).unwrap();
        assert_eq!(mac["session"]["computer"]["keyboard"]["keys"].as_array().unwrap().len(), 21);
        assert_eq!(mac["session"]["computer"]["command_extensions"], json!(["confirm", "hangup"]));
        assert!(mac["session"].get("frame_telemetry").is_none());
        let mut minimal = options(Platform::Windows);
        minimal.minimal = true;
        let windows = offer(&minimal).unwrap();
        assert_eq!(windows["session"]["computer"]["command_extensions"], json!([]));
        assert!(windows["session"]["computer"].get("inspect").is_none());
        assert_eq!(windows["session"]["computer"]["keyboard"], mac["session"]["computer"]["keyboard"]);
        minimal.resume = json!({"history": {}, "state_checkpoint": {}}).as_object().unwrap().clone();
        assert_eq!(offer(&minimal), Err("invalidCheckpoint"));
        let mut resumed = options(Platform::MacOS);
        resumed.resume =
            json!({"history": {"number": 1}, "state_checkpoint": {"revision": 4}}).as_object().unwrap().clone();
        assert_eq!(offer(&resumed).unwrap()["session"]["state_checkpoint"]["revision"], 4);
        resumed.resume = json!({"computer": {"inspect": false}}).as_object().unwrap().clone();
        assert_eq!(offer(&resumed), Err("invalidCheckpoint"));
    }
}
