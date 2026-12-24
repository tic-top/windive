//! Session-level server events and the connection offer, shared by both
//! clients.
//!
//! Behaviour follows the original where documented
//! and the Swift client otherwise.

use serde_json::{Map, Value, json};
use unicode_segmentation::UnicodeSegmentation;

use crate::history::json::{base64url_decode, identifier, string};

/// Label length in extended grapheme clusters (Swift `Character`s).
pub const LABEL_LIMIT: usize = 120;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Failure {
    InvalidIdentifier,
}

impl Failure {
    pub fn name(self) -> &'static str {
        match self {
            Self::InvalidIdentifier => "invalidIdentifier",
        }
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

#[derive(Debug, Default)]
pub struct SessionInfo {
    last_label_id: Option<String>,
    window_index: Option<i64>,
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

    pub fn state(&self) -> Value {
        json!({
            "label": self.label,
            "windowIndex": self.window_index,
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
                return Ok(Some(json!({
                    "type": "tool.result.submit",
                    "call_id": string(event.get("call_id")).ok_or(Failure::InvalidIdentifier)?,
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
    /// Synthetic-video runs that cannot serve confirmations, inspection,
    /// previews or drawing declare none of them (and cannot resume).
    pub minimal: bool,
    /// `{history, state_checkpoint}` from the history core, or empty.
    pub resume: Map<String, Value>,
    pub context: Option<String>,
    pub reserving: bool,
}

/// The ChatGPT account a session token belongs to: the
/// `https://api.openai.com/auth` → `chatgpt_account_id` claim of the token's
/// JWT payload (base64url, RFC 7515). `None` for anything that is not such a
/// token or whose claim is not a nonempty string, so the clients send the
/// token without the `ChatGPT-Account-ID` header, as macOS did when the claim
/// was missing. Cases: `tests/fixtures/session/account.json`.
pub fn account_id(token: &str) -> Option<String> {
    auth_claim(token, "chatgpt_account_id")
}

pub fn user_id(token: &str) -> Option<String> {
    auth_claim(token, "chatgpt_user_id").or_else(|| auth_claim(token, "user_id"))
}

fn auth_claim(token: &str, name: &str) -> Option<String> {
    let claims: Value = serde_json::from_slice(&base64url_decode(token.split('.').nth(1)?)?).ok()?;
    let id = claims.get("https://api.openai.com/auth")?.get(name)?.as_str()?;
    (!id.is_empty()).then(|| id.to_owned())
}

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
    if !options.minimal {
        session.insert("frame_telemetry".into(), true.into());
        if let Some(context) = &options.context {
            session.insert("context".into(), context.clone().into());
        }
    }
    if !options.resume.is_empty() {
        let input = options.resume.get("input");
        let restored = options.resume.len() - usize::from(input.is_some());
        let valid = input.is_none_or(is_submission)
            && (restored == 0
                || restored == 2
                    && options.resume.get("history").is_some_and(Value::is_object)
                    && ["state_checkpoint", "state_snapshot"]
                        .iter()
                        .any(|key| options.resume.get(*key).is_some_and(Value::is_object)));
        if !valid || options.minimal {
            return Err("invalidCheckpoint");
        }
        for (key, value) in &options.resume {
            session.entry(key.clone()).or_insert_with(|| value.clone());
        }
    }
    let mut transport = json!({"type": "webrtc", "dcid": 0, "sdp": options.sdp});
    if options.reserving {
        transport["instant_connect"] = true.into();
    }
    Ok(json!({"session": session, "transport": transport}))
}

fn is_submission(input: &Value) -> bool {
    let named = |message: &Value| message["submission_id"].as_str().is_some_and(|id| !id.is_empty());
    input.as_array().is_some_and(|messages| matches!(messages.as_slice(), [] | [_]) && messages.iter().all(named))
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
        assert_eq!(state.observe(&call), Ok(Some(reply)));
        assert_eq!(state.observe(&event(json!({"type": "tool.call"}))), Err(Failure::InvalidIdentifier));
        assert_eq!(state.observe(&event(json!({"type": "tool.call", "call_id": 5}))), Err(Failure::InvalidIdentifier));
        state.observe(&event(json!({"type": "session.created", "session": {"window_index": 4}}))).unwrap();
        state.observe(&event(json!({"type": "computer.label.updated", "label_id": "now", "title": " Test "}))).unwrap();
        state.observe(&event(json!({"type": "computer.label.updated", "label_id": "old", "title": ""}))).unwrap();
        state.observe(&event(json!({"type": "computer.label.updated", "label_id": "now"}))).unwrap();
        assert_eq!((state.window_index(), state.label()), (Some(4), Some("Test")));
    }

    #[test]
    fn every_tool_call_fails_like_the_original() {
        let mut state = SessionInfo::new();
        let reply = |id: &str| {
            json!({"type": "tool.result.submit", "call_id": id, "status": "failed",
                "output": "Tool not declared by Skydive."})
        };
        for index in 0..=1024 {
            let id = format!("c{index}");
            assert_eq!(state.observe(&event(json!({"type": "tool.call", "call_id": id}))), Ok(Some(reply(&id))));
        }
        for id in ["c0", "c0", "c1024", "", " a ", "zero\u{200B}width", &"a".repeat(600)] {
            let call = event(json!({"type": "tool.call", "call_id": id, "name": "shell", "arguments": "{}"}));
            assert_eq!(state.observe(&call), Ok(Some(reply(id))));
        }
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
    }

    fn options(platform: Platform) -> OfferOptions {
        OfferOptions {
            platform: OfferPlatform::Desktop(platform),
            sdp: "v=0".into(),
            reasoning: "medium".into(),
            ink: true,
            minimal: false,
            resume: Map::new(),
            context: None,
            reserving: false,
        }
    }

    #[test]
    fn offers() {
        let mac = offer(&options(Platform::MacOS)).unwrap();
        assert_eq!(mac["session"]["computer"]["keyboard"]["keys"].as_array().unwrap().len(), 21);
        assert_eq!(mac["session"]["computer"]["command_extensions"], json!(["confirm", "hangup"]));
        assert_eq!(mac["session"]["frame_telemetry"], true);
        let mut minimal = options(Platform::Windows);
        minimal.minimal = true;
        let windows = offer(&minimal).unwrap();
        assert_eq!(windows["session"]["computer"]["command_extensions"], json!([]));
        assert!(windows["session"]["computer"].get("inspect").is_none());
        assert!(windows["session"].get("frame_telemetry").is_none());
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
