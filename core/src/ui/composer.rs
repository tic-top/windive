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
    pub voice_buffered: bool,
    pub voice_on: bool,
    pub working: bool,
    pub suppress_commands: bool,
    pub has_input: bool,
    pub activity_label: Option<String>,
    pub preview_label: Option<String>,
}

/// The expanded composer's trailing controls, in order
/// (Composer.swift:170-185), its caption, what its hover × does (`dismiss`:
/// `collapse`, `hide` or null) and the compact pill (Composer.swift:206-243).
pub fn view(state: &State) -> Value {
    let listening = state.voice_starting && state.voice_buffered && !state.suppress_commands;
    let caption = if listening {
        "composer.state.listening"
    } else if state.voice_on {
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
            trailing.push("waveform");
            trailing.push(if state.suppress_commands {
                "resumeVoice"
            } else if state.working {
                "stop"
            } else {
                "spacer"
            });
        } else {
            trailing.push(if state.working { "stop" } else { "speak" });
        }
    }
    let label = if listening {
        text("composer.state.listening", &[])
    } else if state.voice_starting {
        text("composer.state.starting", &[])
    } else if state.suppress_commands {
        text("composer.state.paused", &[])
    } else if state.working {
        state
            .preview_label
            .clone()
            .or_else(|| state.activity_label.clone())
            .unwrap_or_else(|| text("composer.state.working", &[]))
    } else {
        text("composer.state.listening", &[])
    };
    let titled = (state.activity_label.is_some() || state.preview_label.is_some()) && state.working;
    let compact_stop = state.working || state.voice_starting;
    // The hover × (the original's `composer-dismiss`): a session collapses to the pill, an idle
    // composer hides; neither ends a session. The voice coach beside the setup has none.
    let collapse = state.voice_on || state.working || state.voice_starting;
    let dismiss = (!state.voice_coach).then_some(if collapse { "collapse" } else { "hide" });
    json!({
        "caption": text(caption, &[]),
        "trailing": trailing,
        "labels": {
            "instructions": text("composer.instructions", &[]),
            "send": text("composer.send", &[]),
            "speak": text("composer.speak", &[]),
            "cancelVoice": text("composer.cancelVoice", &[]),
            "resumeVoice": text("composer.resumeVoice", &[]),
            "waveform": text("composer.disconnectVoice", &[]),
            "stop": text(if state.voice_on { "composer.stop.voice" } else { "composer.stop" }, &[]),
            "stopHelp": text("composer.stop", &[]),
            "orb": text(if state.voice_on { "composer.orb.voice" } else { "composer.orb" }, &[]),
            "dismissNotice": text("composer.dismissNotice", &[]),
            "dismiss": text(if collapse { "composer.dismiss.collapse" } else { "composer.dismiss" }, &[]),
            "allowCapture": text("composer.allowCapture", &[]),
            "allowControl": text("composer.allowControl", &[]),
        },
        "voiceTip": state.voice_coach.then(|| json!({
            "title": text("composer.voiceTip", &[]),
            "detail": text("composer.voiceTip.detail", &[]),
        })),
        "dismiss": dismiss,
        "compact": {
            "label": label,
            "leading": state.working,
            // Stop and Resume together leave an 88 pt pill no room for "Paused".
            "wide": titled || (compact_stop && state.suppress_commands),
            "stop": compact_stop,
            "resumeVoice": state.suppress_commands,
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
    pub saved: Option<Saved>,
    pub resume_next: bool,
    pub totals: Option<(i64, i64)>,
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
    if let Some((input, output)) = state.totals {
        items.push(json!({"kind": "text", "title": text("menu.frameTokens", &[("input", json!(input)), ("output", json!(output))])}));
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
        items.push(json!({"kind": "list", "id": "previousTasks", "title": text("menu.previousTasks", &[]),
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
    if state.remember_prompts {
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
        assert_eq!(idle["compact"]["label"], "Listening");
        let working =
            view(&State { working: true, has_input: true, activity_label: Some("Typing".into()), ..State::default() });
        assert_eq!(working["trailing"], json!(["send", "stop"]));
        assert_eq!(working["compact"]["label"], "Typing");
        assert_eq!(working["compact"]["wide"], true);
        let paused = view(&State { voice_on: true, suppress_commands: true, ..State::default() });
        assert_eq!(paused["trailing"], json!(["waveform", "resumeVoice"]));
        assert_eq!(paused["labels"]["stop"], "Stop the current action and stay connected");
        assert_eq!(idle["dismiss"], "hide");
        assert_eq!(working["dismiss"], "collapse");
        assert_eq!(view(&State { voice_coach: true, ..State::default() })["dismiss"], Value::Null);
        let stopped = view(&State { voice_on: true, working: true, suppress_commands: true, ..State::default() });
        assert_eq!(stopped["compact"]["wide"], true);
    }
}
