use serde_json::{Map, Value, json};

use super::shortcut::{self, Shortcut};
use super::{Outcome, bad, text};
use crate::annotations::tuning::{TOOLS, Tuning};
use crate::application::control::valid_quiet;
use crate::commands::stroke::TEXT_EVENT_MS;
use crate::cursor::treatment::{DEFAULT_TREATMENT, TREATMENTS};
use crate::inspection::geometry::Size;
use crate::inspection::scale::Scale;
use crate::motion::Preset;
use crate::recording::{rotation_minutes, trailing_seconds};
use crate::session_info::Platform;
use crate::ui::copy;

pub const REASONING: [&str; 5] = ["low", "medium", "high", "xhigh", "max"];
pub const DEFAULT_REASONING: &str = "xhigh";
const PREVIOUS_REASONING: &str = "medium";
pub const KEYBOARD_FOCUS: [&str; 3] = ["automatic", "on", "off"];
pub const MOUSE_SPEEDS: [&str; 3] = ["deliberate", "balanced", "fast"];

pub const RECORDING: [&str; 6] =
    ["saveVideo", "saveVoiceAudio", "videoFolder", "recordingTrailing", "rotateVideoFiles", "recordingRotation"];

pub const QUIET_PERIODS: [&str; 3] = ["pointerQuietPeriod", "keyboardQuietPeriod", "clickQuietPeriod"];
const TOP_OFFSET: f64 = 12.0;
pub const TOP_OFFSET_MAXIMUM: f64 = 120.0;
pub const QUALITY: (f64, f64) = (0.1, 4.0);
pub const FRAME_RATE: (f64, f64) = (1.0, 1000.0);
const DEFAULT_FRAME_RATE: f64 = 60.0;
pub const FRAME_RATES: [&str; 2] = ["display", "fixed"];

const RESET_REASONING: &str = "skydive.didResetReasoning";
const RETIRED: [&str; 11] = [
    "skydive.startWithChatGPT",
    "skydive.opensWithVoice",
    "skydive.nativeMicShortcut",
    "skydive.displayUUID",
    "skydive.singleDisplay",
    "skydive.sendSystemAudio",
    "skydive.systemAudioVolume",
    "skydive.saveSystemAudio",
    "skydive.lastVideo",
    "skydive.modelName",
    "skydive.taskRetentionDays",
];

pub fn key(id: &str) -> Option<&'static str> {
    Some(match id {
        "open" => "skydive.launcherShortcut",
        "stop" => "skydive.stopShortcut",
        "customInstructions" => "skydive.systemPrompt",
        "saveFolder" => "skydive.saveFolder",
        "mouseSpeed" => "skydive.cursorSpeed",
        "localCursor" => "skydive.localCursor",
        "reasoning" => "skydive.reasoning",
        "offerInk" => "skydive.offerInk",
        "inkTools" => "skydive.disabledInkTools",
        "inkSmoothing" => "skydive.rasterSmoothingAmount",
        "inkSpeed" => "skydive.rasterSpeedMultiplier",
        "compositeCursor" => "skydive.compositeVideoCursor",
        "rememberTasks" => "skydive.rememberTasks",
        "keyboardFocus" => "skydive.virtualKeyboardInput",
        "saveVideo" => "skydive.saveVideo",
        "saveVoiceAudio" => "skydive.saveVoiceAudio",
        "videoFolder" => "skydive.videoFolder",
        "recordingTrailing" => "skydive.recordingTrailingSeconds",
        "rotateVideoFiles" => "skydive.rotateVideoFiles",
        "recordingRotation" => "skydive.recordingRotationMinutes",
        "showDeveloper" => "skydive.showDeveloperSettings",
        "keepSession" => "skydive.keepSessionWhenComposerHidden",
        "composerTopOffset" => "skydive.composerTopOffset",
        "pointerQuietPeriod" => "skydive.pointerQuietPeriodMilliseconds",
        "keyboardQuietPeriod" => "skydive.keyboardQuietPeriodMilliseconds",
        "clickQuietPeriod" => "skydive.clickQuietPeriodMilliseconds",
        "textEventDelay" => "skydive.textEventMilliseconds",
        "inputStatus" => "skydive.showInputStatusHUD",
        "notesOnTop" => "skydive.notesAlwaysOnTop",
        "videoScale" => "skydive.scale",
        "videoQuality" => "skydive.remoteQuality",
        "frameRate" => "skydive.displayFrameRate",
        "fixedFrameRate" => "skydive.fps",
        _ => return None,
    })
}

fn top_offset(points: f64) -> f64 {
    if points.is_finite() { points.round().clamp(0.0, TOP_OFFSET_MAXIMUM) } else { TOP_OFFSET }
}

fn quality(factor: f64) -> f64 {
    if factor.is_finite() { factor.clamp(QUALITY.0, QUALITY.1) } else { 1.0 }
}

fn frame_rate(fps: f64) -> f64 {
    if fps.is_finite() { fps.clamp(FRAME_RATE.0, FRAME_RATE.1) } else { DEFAULT_FRAME_RATE }
}

fn quiet_period(milliseconds: f64) -> f64 {
    if valid_quiet(milliseconds) { milliseconds } else { 0.0 }
}

pub struct Stored<'a> {
    pub platform: Platform,
    pub values: &'a Map<String, Value>,
    pub documents: &'a str,
}

impl Stored<'_> {
    fn raw(&self, id: &str) -> Option<&Value> {
        key(id).and_then(|key| self.values.get(key))
    }

    fn named(&self, id: &str, allowed: &[&'static str], default: &'static str) -> &'static str {
        let stored = self.raw(id).and_then(Value::as_str);
        allowed.iter().copied().find(|name| Some(*name) == stored).unwrap_or(default)
    }

    pub fn flag(&self, id: &str, default: bool) -> bool {
        self.raw(id).and_then(Value::as_bool).unwrap_or(default)
    }

    pub fn reasoning(&self) -> &'static str {
        self.named("reasoning", &REASONING, DEFAULT_REASONING)
    }

    pub fn mouse_speed(&self) -> &'static str {
        self.named("mouseSpeed", &MOUSE_SPEEDS, "balanced")
    }

    pub fn keyboard_focus(&self) -> &'static str {
        self.named("keyboardFocus", &KEYBOARD_FOCUS, "off")
    }

    pub fn local_cursor(&self) -> &'static str {
        self.named("localCursor", &TREATMENTS, DEFAULT_TREATMENT)
    }

    pub fn instructions(&self) -> &str {
        self.raw("customInstructions").and_then(Value::as_str).unwrap_or("")
    }

    fn number(&self, id: &str) -> f64 {
        self.raw(id).and_then(Value::as_f64).unwrap_or(f64::NAN)
    }

    pub fn recording_trailing(&self) -> f64 {
        trailing_seconds(self.number("recordingTrailing"))
    }

    pub fn recording_rotation(&self) -> f64 {
        rotation_minutes(self.number("recordingRotation"))
    }

    pub fn composer_top_offset(&self) -> f64 {
        top_offset(self.number("composerTopOffset"))
    }

    pub fn text_event_delay(&self) -> f64 {
        self.raw("textEventDelay").and_then(Value::as_f64).filter(|ms| valid_quiet(*ms)).unwrap_or(TEXT_EVENT_MS)
    }

    pub fn quiet_period(&self, id: &str) -> f64 {
        quiet_period(self.number(id))
    }

    pub fn video_scale(&self, native: Option<Size>) -> Scale {
        Scale::chosen(self.raw("videoScale").and_then(Value::as_str), native)
    }

    pub fn video_quality(&self) -> f64 {
        quality(self.number("videoQuality"))
    }

    pub fn fixed_frame_rate(&self) -> f64 {
        frame_rate(self.number("fixedFrameRate"))
    }

    pub fn video_folder(&self) -> &str {
        self.raw("videoFolder").and_then(Value::as_str).filter(|path| absolute(self.platform, path)).unwrap_or("")
    }

    pub fn save_folder(&self) -> String {
        match self.raw("saveFolder").and_then(Value::as_str) {
            Some(folder) => folder.to_owned(),
            None if self.platform == Platform::Windows => format!("{}\\Skydive", self.documents.trim_end_matches('\\')),
            None => format!("{}/Skydive", self.documents.trim_end_matches('/')),
        }
    }

    pub fn tuning(&self) -> Tuning {
        let number = |id: &str| self.raw(id).and_then(Value::as_f64);
        let mut tuning = Tuning::default();
        tuning.set(number("inkSpeed"), number("inkSmoothing"));
        let disabled = self.raw("inkTools").and_then(names).unwrap_or_default();
        tuning.enable(&all_but(&disabled));
        tuning
    }

    pub fn shortcut(&self, id: &str) -> Option<Shortcut> {
        let default = || shortcut::default(self.platform, id);
        match self.raw(id) {
            None => default(),
            Some(Value::Null) => None,
            Some(value) => Shortcut::parse(value).or_else(default),
        }
    }
}

fn names(value: &Value) -> Option<Vec<&str>> {
    value.as_array()?.iter().map(Value::as_str).collect()
}

fn all_but(names: &[&str]) -> Vec<&'static str> {
    TOOLS.into_iter().filter(|tool| !names.contains(tool)).collect()
}

fn stored(request: &Value) -> Result<&Map<String, Value>, (&'static str, String)> {
    request["stored"].as_object().ok_or_else(|| bad("stored must be an object"))
}

pub fn load(platform: Platform, request: &Value) -> Outcome {
    let values = stored(request)?;
    let mut set = Map::new();
    let mut remove: Vec<_> = RETIRED.into_iter().filter(|key| values.contains_key(*key)).collect();
    if values.get(RESET_REASONING) != Some(&Value::Bool(true)) {
        let previous_open = request["previousOpen"].as_u64();
        let existing = request["existing"] == true || previous_open.is_some();
        if values.contains_key("skydive.reasoning") {
            remove.push("skydive.reasoning");
        } else if existing {
            set.insert("skydive.reasoning".into(), PREVIOUS_REASONING.into());
        }
        set.insert(RESET_REASONING.into(), true.into());
        let index = previous_open.map_or(shortcut::previous_default(platform), |index| index as usize);
        if existing
            && !values.contains_key("skydive.launcherShortcut")
            && let Some(shortcut) = shortcut::candidates(platform).get(index)
        {
            set.insert("skydive.launcherShortcut".into(), shortcut.stored());
        }
    }
    Ok(json!({"set": set, "remove": remove}))
}

pub fn change(platform: Platform, request: &Value) -> Outcome {
    let id = text(request, "id")?;
    let documents = "";
    let current = Stored { platform, values: stored(request)?, documents };
    let value = &request["value"];
    let rejected = || ("rejected", copy::text("settings.rejected", &[]));
    if RECORDING.contains(&id) && request["recordingBusy"] == true {
        return Err(("locked", copy::text("settings.recording.locked", &[])));
    }
    let accepted = match id {
        "open" | "stop" if value.is_null() => value.clone(),
        "open" | "stop" => {
            let shortcut = Shortcut::parse(value).filter(Shortcut::has_modifier).ok_or_else(rejected)?;
            if let Some(problem) = shortcut::problem(&current, id, &shortcut, request) {
                return Err(("shortcutTaken", problem));
            }
            shortcut.stored()
        }
        "customInstructions" => value.as_str().ok_or_else(rejected)?.into(),
        "saveFolder" | "videoFolder" if value.is_null() => return Ok(json!({"key": key(id), "remove": true})),
        "saveFolder" | "videoFolder" => {
            value.as_str().filter(|path| absolute(platform, path)).ok_or_else(rejected)?.into()
        }
        "mouseSpeed" => value.as_str().filter(|name| Preset::named(name).is_some()).ok_or_else(rejected)?.into(),
        "keyboardFocus" => value.as_str().filter(|name| KEYBOARD_FOCUS.contains(name)).ok_or_else(rejected)?.into(),
        "localCursor" => value.as_str().filter(|name| TREATMENTS.contains(name)).ok_or_else(rejected)?.into(),
        "reasoning" => value.as_str().filter(|name| REASONING.contains(name)).ok_or_else(rejected)?.into(),
        "inkTools" => json!(all_but(&names(value).ok_or_else(rejected)?)),
        "inkSmoothing" | "inkSpeed" => {
            let number = Some(value.as_f64().ok_or_else(rejected)?);
            let mut tuning = Tuning::default();
            if id == "inkSpeed" {
                tuning.set(number, None);
                tuning.speed.into()
            } else {
                tuning.set(None, number);
                tuning.smoothing.into()
            }
        }
        "recordingTrailing" => json!(trailing_seconds(value.as_f64().ok_or_else(rejected)?)),
        "recordingRotation" => json!(rotation_minutes(value.as_f64().ok_or_else(rejected)?)),
        "composerTopOffset" => json!(top_offset(value.as_f64().ok_or_else(rejected)?)),
        "videoScale" => value.as_str().filter(|id| Scale::parse(id).is_some()).ok_or_else(rejected)?.into(),
        "videoQuality" => json!(quality(value.as_f64().ok_or_else(rejected)?)),
        "fixedFrameRate" => json!(frame_rate(value.as_f64().ok_or_else(rejected)?)),
        "frameRate" => json!(value.as_str().filter(|rate| FRAME_RATES.contains(rate)).ok_or_else(rejected)? == "display"),
        id if id == "textEventDelay" || QUIET_PERIODS.contains(&id) => json!(value.as_f64().filter(|value| valid_quiet(*value)).ok_or_else(rejected)?),
        "offerInk" | "compositeCursor" | "saveVideo" | "saveVoiceAudio" | "rotateVideoFiles" | "multiDisplay" | "includeUI" | "rememberPrompts" | "rememberTasks" | "keepSession" | "inputStatus" | "notesOnTop" => {
            Value::Bool(value.as_bool().ok_or_else(rejected)?)
        }
        _ => return Err(bad(format!("no setting {id}"))),
    };
    Ok(match key(id) {
        Some(key) => json!({"key": key, "value": accepted}),
        None => json!({}),
    })
}

fn absolute(platform: Platform, path: &str) -> bool {
    let bytes = path.as_bytes();
    match platform {
        Platform::MacOS => path.starts_with('/'),
        Platform::Windows => {
            path.starts_with("\\\\")
                || bytes.len() > 2
                    && bytes[0].is_ascii_alphabetic()
                    && bytes[1] == b':'
                    && matches!(bytes[2], b'\\' | b'/')
        }
    }
}
