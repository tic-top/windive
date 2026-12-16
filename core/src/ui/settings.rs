//! The settings of both clients: rows, titles, defaults at launch and what a
//! change does.
//!
//! macOS is the baseline (`OpenSkydiveApp.swift` `showSettings` and the
//! `RunState` property defaults and `didSet` handlers). Settings live for the
//! app run, as on macOS; nothing is saved. Launch defaults come from the
//! arguments the host passes in.

use serde_json::{Value, json};

use super::copy::text;
use crate::session_info::Platform;

pub struct Launch<'a> {
    pub platform: Platform,
    pub args: Vec<&'a str>,
}

/// What a change does (`RunState` `didSet`): `nextSession` takes effect on
/// the next connection; `restartSession` ends a running session
/// (`disconnect(); expand()`); `clearWhenOff` clears prompts and history when turned off.
fn row(id: &str, kind: &str, value: Value, effect: &str) -> Value {
    let mut row = json!({"id": id, "kind": kind, "title": text(&format!("settings.{id}"), &[]), "value": value, "effect": effect});
    if let Some(help) = super::copy::lookup(&format!("settings.{id}.help")) {
        row["help"] = json!(help);
    }
    row
}

fn options(id: &str, names: &[&str]) -> Value {
    names.iter().map(|name| json!({"id": name, "title": text(&format!("settings.{id}.{name}"), &[])})).collect()
}

pub fn rows(launch: &Launch) -> Vec<Value> {
    let has = |flag: &str| launch.args.contains(&flag);
    let windows = launch.platform == Platform::Windows;
    let mut rows = Vec::new();
    // Windows opens with Ctrl+Alt+Space: Ctrl+Space switches the input method (UI-DIVERGENCES.md).
    let open = text(if windows { "windows.open.keys" } else { "settings.open.keys" }, &[]);
    rows.push(row("open", "shortcut", json!(open), "none"));
    let stop = text(if windows { "windows.stop.keys" } else { "settings.stop.keys" }, &[]);
    rows.push(row("stop", "shortcut", json!(stop), "none"));
    let mut reasoning = row("reasoning", "choice", json!("medium"), "nextSession");
    reasoning["options"] = options("reasoning", &["low", "medium", "high"]);
    rows.push(reasoning);
    rows.push(row("frameTelemetry", "toggle", json!(has("--latency-metrics")), "nextSession"));
    rows.push(row("offerInk", "toggle", json!(true), "nextSession"));
    rows.push(row("multiDisplay", "toggle", json!(has("--all-displays")), "restartSession"));
    rows.push(row("includeUI", "toggle", json!(false), "restartSession"));
    rows.push(row("compositeCursor", "toggle", json!(false), "restartSession"));
    rows.push(row("rememberPrompts", "toggle", json!(false), "clearWhenOff"));
    rows
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_follow_launch() {
        let launch = Launch { platform: Platform::MacOS, args: vec!["--all-displays"] };
        let rows = rows(&launch);
        let value = |id: &str| rows.iter().find(|row| row["id"] == id).unwrap()["value"].clone();
        assert_eq!(value("multiDisplay"), true);
        let windows = super::rows(&Launch { platform: Platform::Windows, args: vec![] });
        let ids: Vec<_> = windows.iter().map(|row| row["id"].as_str().unwrap()).collect();
        let mac: Vec<_> = rows.iter().map(|row| row["id"].as_str().unwrap()).collect();
        assert_eq!(ids, mac, "the same rows on both");
        assert_eq!(windows[0]["value"], "Ctrl+Alt+Space");
    }
}
