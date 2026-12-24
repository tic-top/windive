//! What the composer shows in each session state, and its menu.
//!
//! macOS is the baseline (`Composer.swift`: `expandedControls`,
//! `compactControls`, `caption`, `contextMenu`; `RunState.canResume`). The
//! host passes its state flags; the core answers which controls exist, their
//! labels and the menu entries. Layout, glass and animation stay native.

use serde_json::{json, Value};

use super::copy::{prefix, text};

/// The session flags of `RunState` the composer reads.
#[derive(Clone, Default)]
pub struct State {
    pub voice_coach: bool,
    pub voice_starting: bool,
    pub voice_on: bool,
    pub working: bool,
    pub muted: bool,
    pub has_input: bool,
    pub activity_label: Option<String>,
    pub preview_label: Option<String>,
    pub reconnecting: bool,
    pub stop_shortcut: Option<String>,
}

pub fn view(state: &State) -> Value {
    let caption = if state.voice_on {
        "composer.caption.voice"
    } else if state.voice_starting {
        "composer.caption.starting"
    } else {
        "composer.caption"
    };
    let mut trailing = Vec::new();
    if state.voice_starting {
        trailing.extend(["progress", "cancelVoice"]);
    } else {
        if state.has_input {
            trailing.push("send");
        }
        if state.voice_on {
            trailing.push(if state.muted { "unmute" } else { "waveform" });
            trailing.push("stop");
        } else {
            trailing.push(if state.working { "stop" } else { "speak" });
        }
    }
    let stop = text("composer.stopTip", &[]);
    let stop = state.stop_shortcut.as_ref().map_or_else(|| stop.clone(), |shortcut| format!("{stop} {shortcut}"));
    let titled = (state.activity_label.is_some() || state.preview_label.is_some()) && state.working;
    let compact_stop = state.working || state.voice_starting;
    json!({
        "caption": text(caption, &[]),
        "trailing": trailing,
        "labels": {
            "instructions": text("composer.instructions", &[]),
            "send": text("composer.send", &[]),
            "speak": text("composer.speak", &[]),
            "cancelVoice": text("composer.cancelVoice", &[]),
            "waveform": text("composer.mute", &[]),
            "unmute": text("composer.unmute", &[]),
            "stop": text("composer.stop", &[]),
            "orb": text(if state.voice_on { "composer.orb.voice" } else { "composer.orb" }, &[]),
            "dismissNotice": text("composer.dismissNotice", &[]),
            "dismiss": text("composer.dismiss", &[]),
        },
        "stop": {
            "tip": stop,
            "reconnecting": state.reconnecting && state.has_input && !state.voice_starting,
        },
        "voiceTip": state.voice_coach.then(|| json!({
            "title": text("composer.voiceTip", &[]),
            "detail": text("composer.voiceTip.detail", &[]),
        })),
        "dismiss": !state.voice_coach,
        "compact": {
            "leading": state.working,
            "active": state.working && !state.voice_starting,
            "wide": titled,
            "stop": compact_stop,
        },
    })
}

/// A saved checkpoint (`RealtimeHistory.Continuation`).
#[derive(Clone, Copy)]
pub struct Saved {
    pub can_resume_remotely: bool,
    pub has_task_notes: bool,
    pub history_item_count: i64,
    pub exit_kind: Option<&'static str>,
}

pub struct Canvas {
    pub title: String,
    pub open: bool,
    pub retained: bool,
}

pub struct Task {
    pub title: String,
    pub state: String,
}

/// What the composer menu reads from `RunState`.
pub struct MenuState {
    pub connected: bool,
    pub remember_prompts: bool,
    pub remember_tasks: bool,
    pub saved: Option<Saved>,
    pub resume_next: bool,
    pub canvases: Vec<Canvas>,
    pub previous_tasks: Vec<Task>,
    pub tasks: Vec<Task>,
    pub recent_prompts: Vec<String>,
}

/// `RunState.canResume` (OpenSkydiveApp.swift:29-33).
pub fn can_resume(state: &MenuState) -> bool {
    let Some(saved) = state.saved else { return false };
    !state.connected && state.remember_prompts && (saved.can_resume_remotely || saved.has_task_notes)
}

/// The composer's context menu, in order (Composer.swift:81-130). Entries
/// refer to canvases, tasks and prompts by their index in the request.
pub fn menu(state: &MenuState) -> Value {
    let mut items = Vec::new();
    let resumable = can_resume(state);
    if let (true, Some(saved)) = (resumable, state.saved) {
        let title = if saved.can_resume_remotely { "menu.resumeCheckpoint" } else { "menu.resumeNotes" };
        items.push(json!({"kind": "toggle", "id": "resumeNext", "title": text(title, &[]), "on": state.resume_next}));
        if saved.exit_kind == Some("unexpectedExit") {
            items.push(json!({"kind": "text", "title": text("menu.resumeUnexpected", &[])}));
        }
        if saved.history_item_count > 0 {
            items.push(json!({"kind": "text", "title": text("menu.resumeShares", &[("count", json!(saved.history_item_count))])}));
        }
    }
    if !state.canvases.is_empty() {
        let canvases: Vec<Value> = state
            .canvases
            .iter()
            .enumerate()
            .map(|(index, canvas)| {
                let title = prefix(&canvas.title, 64);
                let title =
                    if canvas.retained { text("menu.canvas.retained", &[("title", json!(title))]) } else { title };
                let mut actions = vec![json!({
                    "id": "show",
                    "title": text(if canvas.open { "menu.canvas.front" } else { "menu.canvas.reopen" }, &[]),
                })];
                if canvas.open {
                    actions.push(json!({"id": "close", "title": text("menu.canvas.close", &[])}));
                }
                actions.push(json!({"id": "remove", "title": text("menu.canvas.remove", &[]), "destructive": true}));
                json!({"index": index, "title": title, "actions": actions})
            })
            .collect();
        items.push(json!({
            "kind": "canvases",
            "title": text("menu.canvases", &[]),
            "canvases": canvases,
            "clear": text("menu.canvas.clear", &[]),
        }));
    }
    let tasks = |list: &[Task]| -> Vec<Value> {
        list.iter()
            .map(|task| {
                json!(text("menu.task", &[("state", json!(task.state)), ("title", json!(prefix(&task.title, 80)))]))
            })
            .collect()
    };
    if !state.previous_tasks.is_empty() {
        let title = if state.remember_tasks { "menu.previousTasks.stored" } else { "menu.previousTasks" };
        items.push(json!({"kind": "list", "id": "previousTasks", "title": text(title, &[]),
                          "entries": tasks(&state.previous_tasks)}));
    }
    if !state.tasks.is_empty() {
        items.push(json!({"kind": "list", "id": "sessionTasks", "title": text("menu.sessionTasks", &[]),
                          "entries": tasks(&state.tasks)}));
    }
    if state.remember_prompts && !state.recent_prompts.is_empty() {
        let prompts: Vec<Value> = state.recent_prompts.iter().map(|prompt| json!(prefix(prompt, 64))).collect();
        items.push(json!({"kind": "prompts", "id": "recentPrompts", "title": text("menu.recentPrompts", &[]), "entries": prompts}));
    }
    if state.remember_prompts
        && !state.connected
        && state.previous_tasks.is_empty()
        && state.tasks.is_empty()
        && state.recent_prompts.is_empty()
        && !resumable
    {
        items.push(json!({"kind": "text", "title": text("menu.noRecentTasks", &[])}));
    }
    if state.remember_prompts || state.remember_tasks {
        items.push(json!({"kind": "button", "id": "clearPrompts", "title": text("menu.clearPrompts", &[])}));
    }
    items.push(json!({"kind": "button", "id": "settings", "title": text("menu.settings", &[])}));
    json!({"canResume": resumable, "items": items})
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn idle_working_and_voice() {
        let idle = view(&State::default());
        assert_eq!(idle["trailing"], json!(["speak"]));
        let working =
            view(&State { working: true, has_input: true, activity_label: Some("Typing".into()), ..State::default() });
        assert_eq!(working["trailing"], json!(["send", "stop"]));
        assert_eq!(working["compact"]["wide"], true);
        assert_eq!((&working["compact"]["active"], &idle["compact"]["active"]), (&json!(true), &json!(false)));
        let listening = view(&State { voice_on: true, ..State::default() });
        assert_eq!(listening["trailing"], json!(["waveform", "stop"]));
        let muted = view(&State { voice_on: true, muted: true, ..State::default() });
        assert_eq!(muted["trailing"], json!(["unmute", "stop"]));
        assert_eq!((&idle["dismiss"], &working["dismiss"]), (&json!(true), &json!(true)));
        assert_eq!(view(&State { voice_coach: true, ..State::default() })["dismiss"], false);
    }
}
