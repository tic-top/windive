use serde_json::{Value, json};

use super::copy::text;

pub struct State {
    pub setup_complete: bool,
    pub visible: bool,
    pub active: bool,
    pub keep_session: bool,
    pub quitting: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Composer {
    ContinueSetup,
    Show,
    Hide,
    StopAndHide,
}

impl Composer {
    pub fn of(state: &State) -> Composer {
        match state {
            State { setup_complete: false, .. } => Composer::ContinueSetup,
            State { visible: false, .. } => Composer::Show,
            State { active: true, keep_session: false, .. } => Composer::StopAndHide,
            _ => Composer::Hide,
        }
    }

    pub const fn name(self) -> &'static str {
        match self {
            Composer::ContinueSetup => "continueSetup",
            Composer::Show => "show",
            Composer::Hide => "hide",
            Composer::StopAndHide => "stopAndHide",
        }
    }
}

pub fn view(state: &State) -> Value {
    let composer = Composer::of(state).name();
    let item = |id: &str, enabled: bool| json!({"title": text(&format!("status.{id}"), &[]), "enabled": enabled && !state.quitting});
    let mut toggle = item(&format!("composer.{composer}"), true);
    toggle["action"] = json!(composer);
    json!({
        "composer": toggle,
        "stop": item("stop", state.active),
        "settings": item("settings", true),
        "about": item("about", true),
        "quit": item("quit", true),
    })
}

pub fn about(version: Option<&str>, build: Option<&str>) -> Value {
    let filled = |value: Option<&str>, missing: &str| value.filter(|value| !value.is_empty()).unwrap_or(missing).to_owned();
    json!({"version": filled(version, "Development"), "build": filled(build, "Unversioned")})
}
