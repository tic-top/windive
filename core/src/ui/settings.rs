//! The settings of both clients: rows, titles, defaults at launch and what a
//! change does.

use std::ops::RangeInclusive;

use serde_json::{Value, json};

use super::copy::text;
use crate::annotations::tuning::{SMOOTHINGS, SPEEDS, TOOLS};
use crate::recording::{ROTATION_MAXIMUM, TRAILING_MAXIMUM};
use crate::session_info::Platform;
use crate::settings::store::{KEYBOARD_FOCUS, MOUSE_SPEEDS, REASONING, RECORDING, Stored};

const CURSOR_ORDER: [&str; 5] = ["skydive", "cua", "system", "black", "clickEffects"];

pub struct Launch<'a> {
    pub stored: Stored<'a>,
    pub args: Vec<&'a str>,
    pub recording_busy: bool,
}

/// What a change does (`RunState` `didSet`): `nextSession` takes effect on
/// the next connection; `restartSession` ends a running session
/// (`disconnect(); expand()`); `clearWhenOff` clears prompts and history when turned off.
pub(super) fn row(id: &str, kind: &str, value: Value, effect: &str) -> Value {
    let mut row = json!({"id": id, "kind": kind, "title": text(&format!("settings.{id}"), &[]), "value": value, "effect": effect});
    if let Some(help) = super::copy::lookup(&format!("settings.{id}.help")) {
        row["help"] = json!(help);
    }
    row
}

fn options(id: &str, names: &[&str]) -> Value {
    names.iter().map(|name| json!({"id": name, "title": text(&format!("settings.{id}.{name}"), &[])})).collect()
}

pub(super) fn number(id: &str, value: f64, minimum: f64, maximum: f64) -> Value {
    ranged(id, "number", value, minimum..=maximum, "nextSession")
}

fn ranged(id: &str, kind: &str, value: f64, range: RangeInclusive<f64>, effect: &str) -> Value {
    let mut row = row(id, kind, json!(value), effect);
    row["minimum"] = json!(range.start());
    row["maximum"] = json!(range.end());
    row
}

pub fn rows(launch: &Launch) -> Vec<Value> {
    let has = |flag: &str| launch.args.contains(&flag);
    let stored = &launch.stored;
    let mut rows = Vec::new();
    for id in ["open", "stop"] {
        let label = stored.shortcut(id).map(|shortcut| shortcut.label(stored.platform));
        rows.push(row(id, "shortcut", json!(label.unwrap_or_else(|| text("shortcut.none", &[]))), "none"));
    }
    if stored.platform == Platform::MacOS {
        let chosen = stored.keyboard_focus();
        let mut focus = row("keyboardFocus", "choice", json!(chosen), "none");
        focus["options"] = options("keyboardFocus", &KEYBOARD_FOCUS);
        focus["help"] = json!(text(&format!("settings.keyboardFocus.{chosen}.help"), &[]));
        rows.push(focus);
    }
    rows.push(row("customInstructions", "text", json!(stored.instructions()), "nextSession"));
    rows.push(row("saveFolder", "folder", json!(stored.save_folder()), "nextSession"));
    let mut speed = row("mouseSpeed", "choice", json!(stored.mouse_speed()), "nextSession");
    speed["options"] = options("mouseSpeed", &MOUSE_SPEEDS);
    rows.push(speed);
    let mut cursor = row("localCursor", "choice", json!(stored.local_cursor()), "nextSession");
    cursor["options"] = options("localCursor", &CURSOR_ORDER);
    rows.push(cursor);
    let mut reasoning = row("reasoning", "choice", json!(stored.reasoning()), "nextSession");
    reasoning["options"] = options("reasoning", &REASONING);
    rows.push(reasoning);
    rows.push(row("offerInk", "toggle", json!(stored.flag("offerInk", true)), "nextSession"));
    let tuning = stored.tuning();
    let mut tools = row("inkTools", "set", json!(tuning.tools), "ink");
    tools["options"] = options("inkTools", &TOOLS);
    rows.push(tools);
    rows.push(ranged("inkSmoothing", "slider", tuning.smoothing, SMOOTHINGS, "ink"));
    rows.push(ranged("inkSpeed", "slider", tuning.speed, SPEEDS, "ink"));
    rows.push(row("multiDisplay", "toggle", json!(has("--all-displays")), "restartSession"));
    rows.push(row("includeUI", "toggle", json!(false), "restartSession"));
    rows.push(row("compositeCursor", "toggle", json!(stored.flag("compositeCursor", false)), "restartSession"));
    rows.push(row("rememberPrompts", "toggle", json!(true), "clearWhenOff"));
    rows.push(row("rememberTasks", "toggle", json!(stored.flag("rememberTasks", false)), "forgetTasksWhenOff"));
    rows.push(row("saveVideo", "toggle", json!(stored.flag("saveVideo", false)), "nextSession"));
    rows.push(row("saveVoiceAudio", "toggle", json!(stored.flag("saveVoiceAudio", true)), "nextSession"));
    let mut folder = row("videoFolder", "folder", json!(stored.video_folder()), "nextSession");
    if stored.platform == Platform::Windows {
        folder["help"] = json!(text("windows.settings.videoFolder.help", &[]));
    }
    rows.push(folder);
    rows.push(ranged(
        "recordingTrailing",
        "number",
        stored.recording_trailing(),
        0.0..=TRAILING_MAXIMUM,
        "nextSession",
    ));
    rows.push(row("rotateVideoFiles", "toggle", json!(stored.flag("rotateVideoFiles", false)), "nextSession"));
    rows.push(ranged(
        "recordingRotation",
        "number",
        stored.recording_rotation(),
        1.0..=ROTATION_MAXIMUM,
        "nextSession",
    ));
    if launch.recording_busy {
        for row in rows.iter_mut().filter(|row| row["id"].as_str().is_some_and(|id| RECORDING.contains(&id))) {
            row["locked"] = json!(text("settings.recording.locked", &[]));
        }
    }
    rows
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::Map;

    #[test]
    fn defaults_follow_launch() {
        let values = Map::new();
        let stored = |platform| Stored { platform, values: &values, documents: "" };
        let rows =
            rows(&Launch { stored: stored(Platform::MacOS), args: vec!["--all-displays"], recording_busy: false });
        let value = |id: &str| rows.iter().find(|row| row["id"] == id).unwrap()["value"].clone();
        assert_eq!(value("multiDisplay"), true);
        let windows = super::rows(&Launch { stored: stored(Platform::Windows), args: vec![], recording_busy: false });
        let ids: Vec<_> = windows.iter().map(|row| row["id"].as_str().unwrap()).collect();
        let mac: Vec<_> = rows.iter().map(|row| row["id"].as_str().unwrap()).filter(|id| *id != "keyboardFocus").collect();
        assert_eq!(ids, mac, "the same rows on both, and one more on macOS");
        assert_eq!(windows[0]["value"], "Ctrl+Alt+Space");
    }
}
