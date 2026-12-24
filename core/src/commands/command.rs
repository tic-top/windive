//! One `computer.*` command from a `ready` update, and what it asks the host
//! to do. See `core/tests/fixtures/commands`.

use serde_json::{Value, json};
use unicode_segmentation::UnicodeSegmentation;

use super::Failure;
use super::held;
use super::hotkeys;
use super::keymap::{self, Key};
use super::value::{Object, integer, is_space, number, string};
use crate::display::{COMMAND_LEFT_CLICK, COMMAND_MOVE, COMMAND_OTHER, COMMAND_PASS};
use crate::session_info::Platform;

/// Version of the closed set of actions [`Command::action`] returns.
pub const ACTION_VERSION: u32 = 1;
/// Every action kind, in a fixed order.
pub const ACTION_KINDS: [&str; 10] = ["move", "click", "drag", "scroll", "key", "text", "hold", "release", "wait", "finish"];

#[derive(Clone, Debug, PartialEq)]
pub struct Command {
    pub id: String,
    pub kind: String,
    pub fields: Object,
    /// A positive `input_video_capture_ntp_ms`.
    pub capture_ntp: Option<i64>,
    /// The update carried a capture stamp that is not a non-negative integer.
    pub invalid_capture: bool,
    pub partial: bool,
    pub skip_status: Option<String>,
    pub skip_code: Option<String>,
}

/// 1–512 UTF-8 bytes and not only whitespace.
pub fn valid_id(id: &str) -> bool {
    (1..=512).contains(&id.len()) && !id.chars().all(is_space)
}

impl Command {
    /// The command a `ready` update carries, if it is complete.
    pub fn from_update(update: &Object) -> Option<Command> {
        if string(update.get("op")) != Some("ready") {
            return None;
        }
        let id = string(update.get("command_id")).filter(|id| valid_id(id))?;
        let fields = update.get("command")?.as_object()?;
        let kind = string(fields.get("type")).filter(|kind| !kind.is_empty())?;
        let raw = update.get("input_video_capture_ntp_ms");
        let stamp = integer(raw);
        Some(Command {
            id: id.to_owned(),
            kind: kind.to_owned(),
            fields: fields.clone(),
            capture_ntp: stamp.filter(|stamp| *stamp > 0),
            invalid_capture: raw.is_some() && stamp.unwrap_or(-1) < 0,
            partial: false,
            skip_status: None,
            skip_code: None,
        })
    }

    pub fn opening_text(update: &Object) -> Option<Command> {
        if string(update.get("op")) != Some("begin")
            || string(update.get("command_type")) != Some("computer.text")
            || update.get("preview").is_some_and(|preview| !preview.is_null())
        {
            return None;
        }
        Command::opening(update, json!({"type": "computer.text", "text": ""}))
    }

    pub fn opening_ink(update: &Object) -> Option<Command> {
        if string(update.get("op")) != Some("begin") || string(update.get("command_type")) != Some("computer.ink") {
            return None;
        }
        let command = Command::opening(update, json!({"type": "computer.ink"}))?;
        Some(Command { partial: true, ..command })
    }

    fn opening(update: &Object, command: Value) -> Option<Command> {
        let mut ready = update.clone();
        ready.insert("op".into(), "ready".into());
        ready.insert("command".into(), command);
        Command::from_update(&ready)
    }

    pub fn typing(&self, text: &str, partial: bool) -> Command {
        let mut command = Command { partial, ..self.clone() };
        command.fields.insert("text".into(), text.into());
        command
    }

    pub fn stopped(self, status: &str, code: &str) -> Command {
        Command { skip_status: Some(status.to_owned()), skip_code: Some(code.to_owned()), ..self }
    }

    pub fn to_json(&self) -> Value {
        let mut value = json!({
            "id": self.id,
            "type": self.kind,
            "fields": self.fields,
            "captureNTP": self.capture_ntp,
            "invalidCapture": self.invalid_capture,
            "setsPointerTarget": self.sets_pointer_target(),
            "usesPointerTarget": self.uses_pointer_target(),
        });
        if self.partial {
            value["partial"] = true.into();
        }
        if let Some(status) = &self.skip_status {
            value["skipStatus"] = status.as_str().into();
        }
        if let Some(code) = &self.skip_code {
            value["skipCode"] = code.as_str().into();
        }
        value
    }

    /// Reads back what [`Command::to_json`] wrote (hosts pass commands back
    /// unchanged, or with `fields` remapped).
    pub fn from_json(value: &Value) -> Option<Command> {
        let object = value.as_object()?;
        let capture = match object.get("captureNTP") {
            None | Some(Value::Null) => None,
            stamp => Some(integer(stamp).filter(|stamp| *stamp > 0)?),
        };
        Some(Command {
            id: string(object.get("id"))?.to_owned(),
            kind: string(object.get("type"))?.to_owned(),
            fields: object.get("fields")?.as_object()?.clone(),
            capture_ntp: capture,
            invalid_capture: object.get("invalidCapture").and_then(Value::as_bool).unwrap_or(false),
            partial: object.get("partial").and_then(Value::as_bool).unwrap_or(false),
            skip_status: string(object.get("skipStatus")).map(str::to_owned),
            skip_code: string(object.get("skipCode")).map(str::to_owned),
        })
    }

    pub fn is(&self, kind: &str) -> bool {
        self.kind == kind
    }

    /// An integer field, or `fallback` when the field is absent.
    pub fn integer(&self, name: &str, fallback: Option<i64>) -> Result<i64, Failure> {
        match (self.fields.get(name), fallback) {
            (None, Some(fallback)) => Ok(fallback),
            (value, _) => integer(value).ok_or(Failure::Unsupported),
        }
    }

    /// Seconds to wait for `computer.sleep` (`ms`, capped at 5 s; fractions
    /// allowed) or `computer.wait` (`timestamp` on the
    /// caller's inspection clock `now`, at most 5 s ahead).
    pub fn delay(&self, now: f64) -> Result<f64, Failure> {
        if self.is("computer.sleep") {
            let ms = number(self.fields.get("ms")).filter(|ms| *ms >= 0.0).ok_or(Failure::Unsupported)?;
            return Ok(ms.min(5_000.0) / 1000.0);
        }
        if !self.is("computer.wait") {
            return Err(Failure::Unsupported);
        }
        let timestamp =
            number(self.fields.get("timestamp")).filter(|t| *t >= 0.0 && *t <= now + 5.0).ok_or(Failure::Unsupported)?;
        Ok((timestamp - now).max(0.0))
    }

    /// `{"absolute": n}` or `{"relative": n}` (from `origin`, which must be
    /// known, i.e. non-negative) in frame pixels.
    pub fn coordinate(&self, axis: &str, origin: i64) -> Result<i64, Failure> {
        Self::axis(self.fields.get(axis), origin).map(|(pixel, _)| pixel)
    }

    fn axis(value: Option<&Value>, origin: i64) -> Result<(i64, bool), Failure> {
        let value = value.and_then(Value::as_object).filter(|value| value.len() == 1);
        let value = value.ok_or(Failure::Unsupported)?;
        if let Some(absolute) = integer(value.get("absolute")) {
            return Ok((absolute, true));
        }
        if origin >= 0
            && let Some(relative) = integer(value.get("relative"))
            && let Some(sum) = origin.checked_add(relative)
        {
            return Ok((sum, false));
        }
        Err(Failure::Unsupported)
    }

    pub(crate) fn display_intent(fields: &Object, pointer: Option<(i64, i64)>) -> Result<Value, Failure> {
        let command = match string(fields.get("type")).ok_or(Failure::Unsupported)? {
            "computer.move" => {
                let (column, row) = pointer.unwrap_or((-1, -1));
                let (x, horizontal) = Self::axis(fields.get("x"), column)?;
                let (y, vertical) = Self::axis(fields.get("y"), row)?;
                return Ok(json!({"command": COMMAND_MOVE, "x": x, "y": y, "absolute": horizontal && vertical}));
            }
            "computer.sleep" | "computer.wait" | "computer.release" => COMMAND_PASS,
            "computer.click" if fields.get("button").is_none_or(|button| button == "left") => COMMAND_LEFT_CLICK,
            _ => COMMAND_OTHER,
        };
        Ok(json!({"command": command, "x": 0, "y": 0, "absolute": false}))
    }

    pub fn sets_pointer_target(&self) -> bool {
        if self.is("computer.confirm") {
            return true;
        }
        self.is("computer.move") && self.coordinate("x", -1).is_ok() && self.coordinate("y", -1).is_ok()
    }

    pub fn uses_pointer_target(&self) -> bool {
        match self.kind.as_str() {
            "computer.move" => !self.sets_pointer_target(),
            "computer.click" | "computer.drag" | "computer.scroll" | "computer.angle" => true,
            _ => false,
        }
    }

    /// The key a `press`, `hotkey` or `hold` names, before platform
    /// translation ([`keymap::translate`]).
    pub fn key(&self) -> Result<Key, Failure> {
        let present: Vec<&str> = ["key", "name", "character"].into_iter().filter(|n| self.fields.contains_key(*n)).collect();
        let [field] = present[..] else { return Err(Failure::Unsupported) };
        let raw = string(self.fields.get(field)).ok_or(Failure::Unsupported)?;
        if self.is("computer.hotkey") && field == "name" && let Some(hotkey) = hotkeys::find(raw) {
            return Ok(Key::Symbolic(hotkey));
        }
        if field == "character" {
            if raw.graphemes(true).count() != 1 {
                return Err(Failure::Unsupported);
            }
            return Ok(Key::Character(raw.to_owned()));
        }
        if self.is("computer.hold") || raw == "+" {
            return Ok(Key::Keys(vec![raw.to_owned()]));
        }
        let mut keys: Vec<String> = raw.split('+').map(str::to_owned).collect();
        if raw.ends_with("++") {
            keys.truncate(keys.len() - 2);
            keys.push("+".to_owned());
        }
        Ok(Key::Keys(keys))
    }

    /// What `key` presses on `platform` (`{"chords"}`, `{"character"}` or `{"symbolic"}`).
    pub fn press(&self, platform: Platform) -> Result<Value, Failure> {
        let press = keymap::translate(&self.key()?, platform)?;
        // A hold presses one chord, or (macOS) one character with the active layout.
        let holdable = match &press {
            keymap::Press::Chords(chords) => chords.len() == 1,
            keymap::Press::Character(_) => platform == Platform::MacOS,
            keymap::Press::Symbolic(_) => false,
        };
        if self.is("computer.hold") && !holdable {
            return Err(Failure::Unsupported);
        }
        Ok(press.to_json())
    }

    /// What the host's input layer should do for this command on
    /// `platform`, with coordinates in frame pixels: one of [`ACTION_KINDS`].
    /// `pointer` is the pointer's frame pixel, or `None` when it is unknown
    /// (then only absolute moves work). `key` and `hold` also carry `names`,
    /// the Mac keys they press ([`held::names`]); hosts pass every action
    /// through [`held::settle`] before performing it.
    pub fn action(&self, pointer: Option<(i64, i64)>, now: f64, platform: Platform) -> Result<Value, Failure> {
        if self.invalid_capture {
            return Err(Failure::Unsupported);
        }
        let (px, py) = pointer.unwrap_or((-1, -1));
        let button = || string(self.fields.get("button").or(Some(&json!("left")))).map(str::to_owned).ok_or(Failure::Unsupported);
        Ok(match self.kind.as_str() {
            "computer.move" => json!({"kind": "move", "x": self.coordinate("x", px)?, "y": self.coordinate("y", py)?}),
            "computer.click" => json!({"kind": "click", "button": button()?}),
            "computer.drag" => json!({"kind": "drag", "button": button()?}),
            "computer.scroll" => {
                let dx = self.integer("dx", Some(0))?;
                let dy = self.integer("dy", Some(0))?;
                if dx == 0 && dy == 0 {
                    return Err(Failure::Unsupported);
                }
                json!({"kind": "scroll", "dx": dx.clamp(-1600, 1600), "dy": dy.clamp(-1600, 1600)})
            }
            "computer.text" | "computer.type" => {
                let text = string(self.fields.get("text")).filter(|t| !t.is_empty()).ok_or(Failure::Unsupported)?;
                json!({"kind": "text", "text": text})
            }
            "computer.press" | "computer.hotkey" => {
                json!({"kind": "key", "key": self.press(platform)?, "names": held::names(&self.key()?)})
            }
            "computer.hold" => json!({"kind": "hold", "key": self.press(platform)?, "names": held::names(&self.key()?)}),
            "computer.sleep" | "computer.wait" => json!({"kind": "wait", "seconds": self.delay(now)?}),
            "computer.release" => json!({"kind": "release"}),
            "computer.stop" | "computer.hangup" | "computer.task.finish" => json!({"kind": "finish"}),
            _ => return Err(Failure::Unsupported),
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ready(fields: Value) -> Command {
        let update = json!({"op": "ready", "command_id": "c", "command": fields});
        Command::from_update(update.as_object().unwrap()).unwrap()
    }

    #[test]
    fn keys() {
        let key = |fields: Value| ready(fields).key();
        let keys = |names: &[&str]| Ok(Key::Keys(names.iter().map(|n| (*n).to_owned()).collect()));
        assert_eq!(key(json!({"type": "computer.press", "key": "ctrl+shift+t"})), keys(&["ctrl", "shift", "t"]));
        assert_eq!(key(json!({"type": "computer.press", "key": "cmd++"})), keys(&["cmd", "+"]));
        assert_eq!(key(json!({"type": "computer.press", "key": "+"})), keys(&["+"]));
        assert_eq!(key(json!({"type": "computer.hold", "key": "a+b"})), keys(&["a+b"]));
        assert_eq!(key(json!({"type": "computer.hotkey", "name": "spotlight"})), Ok(Key::Symbolic(hotkeys::find("spotlight").unwrap())));
        assert_eq!(key(json!({"type": "computer.press", "name": "spotlight"})), keys(&["spotlight"]));
        assert_eq!(key(json!({"type": "computer.press", "character": "é"})), Ok(Key::Character("é".into())));
        assert_eq!(key(json!({"type": "computer.press", "character": "ab"})), Err(Failure::Unsupported));
        assert_eq!(key(json!({"type": "computer.press", "key": "a", "name": "b"})), Err(Failure::Unsupported));
        assert_eq!(key(json!({"type": "computer.press", "key": 1})), Err(Failure::Unsupported));
    }

    #[test]
    fn coordinates_and_targets() {
        let absolute = ready(json!({"type": "computer.move", "x": {"absolute": 4}, "y": {"absolute": 5.0}}));
        assert!(absolute.sets_pointer_target() && !absolute.uses_pointer_target());
        let relative = ready(json!({"type": "computer.move", "x": {"relative": -1}, "y": {"absolute": 5}}));
        assert!(!relative.sets_pointer_target() && relative.uses_pointer_target());
        assert_eq!(relative.coordinate("x", 10), Ok(9));
        assert_eq!(relative.coordinate("x", -1), Err(Failure::Unsupported));
        let overflow = ready(json!({"type": "computer.move", "x": {"relative": i64::MAX}, "y": {"absolute": 0}}));
        assert_eq!(overflow.coordinate("x", 1), Err(Failure::Unsupported));
        let both = ready(json!({"type": "computer.move", "x": {"absolute": 1, "relative": 1}, "y": {"absolute": 0}}));
        assert_eq!(both.coordinate("x", 1), Err(Failure::Unsupported));
    }

    #[test]
    fn captures() {
        let parse = |stamp: Value| {
            let update = json!({"op": "ready", "command_id": "c", "command": {"type": "computer.click"},
                                "input_video_capture_ntp_ms": stamp});
            let command = Command::from_update(update.as_object().unwrap()).unwrap();
            (command.capture_ntp, command.invalid_capture)
        };
        assert_eq!(parse(json!(5)), (Some(5), false));
        assert_eq!(parse(json!(0)), (None, false));
        assert_eq!(parse(json!(-1)), (None, true));
        assert_eq!(parse(json!(true)), (None, true));
        assert_eq!(parse(Value::Null), (None, true));
        assert_eq!(parse(json!(1.5)), (None, true));
    }

    #[test]
    fn actions() {
        let act = |fields: Value| ready(fields).action(Some((10, 20)), 100.0, Platform::MacOS);
        assert_eq!(act(json!({"type": "computer.scroll", "dy": -120})), Ok(json!({"kind": "scroll", "dx": 0, "dy": -120})));
        assert_eq!(act(json!({"type": "computer.scroll", "dx": 9999, "dy": -9999})),
                   Ok(json!({"kind": "scroll", "dx": 1600, "dy": -1600})));
        assert_eq!(act(json!({"type": "computer.scroll"})), Err(Failure::Unsupported));
        assert_eq!(act(json!({"type": "computer.scroll", "dx": 1.5})), Err(Failure::Unsupported));
        assert_eq!(act(json!({"type": "computer.click"})), Ok(json!({"kind": "click", "button": "left"})));
        assert_eq!(act(json!({"type": "computer.click", "button": null})), Err(Failure::Unsupported));
        assert_eq!(act(json!({"type": "computer.sleep", "ms": 0.5})), Ok(json!({"kind": "wait", "seconds": 0.0005})));
        assert_eq!(act(json!({"type": "computer.sleep", "ms": 9000})), Ok(json!({"kind": "wait", "seconds": 5.0})));
        assert_eq!(act(json!({"type": "computer.wait", "timestamp": 104})), Ok(json!({"kind": "wait", "seconds": 4.0})));
        assert_eq!(act(json!({"type": "computer.wait", "timestamp": 90})), Ok(json!({"kind": "wait", "seconds": 0.0})));
        assert_eq!(act(json!({"type": "computer.wait", "timestamp": 105.5})), Err(Failure::Unsupported));
        assert_eq!(act(json!({"type": "computer.move", "x": {"relative": 5}, "y": {"relative": -5}})),
                   Ok(json!({"kind": "move", "x": 15, "y": 15})));
        assert_eq!(act(json!({"type": "computer.text", "text": ""})), Err(Failure::Unsupported));
        assert_eq!(act(json!({"type": "computer.inspect"})), Err(Failure::Unsupported));
    }
}
