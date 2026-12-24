use std::collections::{BTreeMap, BTreeSet};

use serde::Deserialize;
use serde_json::{Value, json};

use crate::settings::shortcut::{self, Shortcut};

const TAB: u16 = 48;
const GRAVE: u16 = 50;
const SPACE: u16 = 49;
const DRAIN: f64 = 0.15;
const WATCH: f64 = 0.25;

#[derive(Deserialize, Clone, Copy, PartialEq)]
#[serde(rename_all = "camelCase")]
pub enum Mode {
    Automatic,
    On,
    Off,
}

#[derive(Deserialize, Clone, Copy, PartialEq)]
#[serde(rename_all = "camelCase")]
pub enum InputSource {
    KeyboardLayout,
    InputMode,
    InputMethod,
    Unknown,
}

impl Mode {
    pub fn native_focus(self, source: InputSource) -> bool {
        match self {
            Mode::On => false,
            Mode::Off => true,
            Mode::Automatic => source != InputSource::KeyboardLayout,
        }
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Begin {
    mode: Mode,
    source: InputSource,
    trusted: bool,
    secure: bool,
    password: bool,
    focused: bool,
    front: Option<i64>,
    own: i64,
    #[serde(default)]
    shortcuts: Vec<Chord>,
    #[serde(default)]
    others: Value,
    #[serde(default)]
    names: BTreeMap<String, String>,
    #[serde(default)]
    assistive: bool,
    asked: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Chord {
    key_code: u16,
    modifiers: u64,
}

#[derive(Deserialize, Clone, Copy, PartialEq)]
#[serde(rename_all = "camelCase")]
enum Kind {
    Down,
    Up,
    Modifiers,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Key {
    kind: Kind,
    key_code: u16,
    modifiers: u64,
    repeated: bool,
    synthetic: bool,
    secure: bool,
    menu: bool,
    focused: bool,
    front: Option<i64>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Watch {
    mode: Mode,
    source: InputSource,
    secure: bool,
    front: Option<i64>,
    visible: bool,
    focused: bool,
    desktop: bool,
    #[serde(default)]
    assistive: bool,
    pressed: Vec<u16>,
}

#[derive(Clone, Copy)]
enum Route {
    Desktop,
    Composer,
    Both,
    Swallowed,
}

impl Route {
    fn name(self) -> &'static str {
        match self {
            Route::Desktop => "desktop",
            Route::Composer => "composer",
            Route::Both => "both",
            Route::Swallowed => "swallowed",
        }
    }
}

#[derive(Default)]
pub struct Keyboard {
    target: Option<i64>,
    held: BTreeSet<u16>,
    shortcuts: Vec<Chord>,
    others: Value,
    names: BTreeMap<String, String>,
}

impl Keyboard {
    pub fn begin(&mut self, begin: Begin) -> Value {
        self.stop();
        self.held.clear();
        let refused = if begin.focused {
            Some("focused")
        } else if begin.mode.native_focus(begin.source) {
            Some("native")
        } else if begin.assistive {
            Some("assistive")
        } else if !begin.trusted {
            Some("untrusted")
        } else if begin.secure {
            Some("secure")
        } else if begin.password {
            Some("password")
        } else if begin.front.is_none_or(|front| front == begin.own) {
            Some("noTarget")
        } else {
            None
        };
        if refused.is_none() {
            self.target = begin.front;
            self.shortcuts = begin.shortcuts;
            self.others = begin.others;
            self.names = begin.names;
        }
        let claims = refused.is_some_and(|reason| begin.asked || !matches!(reason, "secure" | "password"));
        json!({"captures": refused.is_none(), "refused": refused, "claims": claims, "watch": WATCH})
    }

    pub fn key(&mut self, key: Key) -> Value {
        if key.synthetic {
            return self.routed(Route::Desktop, None);
        }
        if key.secure {
            let ended = self.target.map(|_| "secure");
            self.stop();
            self.held.clear();
            return self.routed(Route::Desktop, ended);
        }
        if key.menu {
            return self.routed(Route::Desktop, None);
        }
        let route = match key.kind {
            Kind::Up if self.held.remove(&key.key_code) => match self.target {
                Some(_) => Route::Composer,
                None => Route::Swallowed,
            },
            Kind::Up => Route::Desktop,
            Kind::Modifiers => match self.target {
                Some(_) => Route::Both,
                None => Route::Desktop,
            },
            Kind::Down => return self.down(&key),
        };
        self.routed(route, None)
    }

    fn down(&mut self, key: &Key) -> Value {
        if key.repeated {
            match (self.held.contains(&key.key_code), self.target) {
                (false, _) => return self.routed(Route::Desktop, None),
                (true, None) => return self.routed(Route::Swallowed, None),
                (true, Some(_)) => {}
            }
        }
        self.held.remove(&key.key_code);
        let Some(target) = self.target else { return self.routed(Route::Desktop, None) };
        if key.focused || key.front != Some(target) {
            self.stop();
            return self.routed(Route::Desktop, Some(if key.focused { "focused" } else { "target" }));
        }
        let pressed = self.shortcut(key);
        if self.shortcuts.iter().any(|own| own.key_code == key.key_code && own.modifiers & shortcut::MODIFIERS == pressed.modifiers) {
            return self.routed(Route::Desktop, None);
        }
        if self.opens_elsewhere(&pressed) {
            self.stop();
            return self.routed(Route::Desktop, Some("shortcut"));
        }
        self.held.insert(key.key_code);
        self.routed(Route::Composer, None)
    }

    fn shortcut(&self, key: &Key) -> Shortcut {
        Shortcut {
            key_code: key.key_code,
            modifiers: key.modifiers & shortcut::MODIFIERS,
            key: self.names.get(&key.key_code.to_string()).cloned().unwrap_or_default(),
        }
    }

    fn opens_elsewhere(&self, pressed: &Shortcut) -> bool {
        pressed.modifiers & shortcut::COMMAND != 0 && matches!(pressed.key_code, TAB | GRAVE)
            || pressed.modifiers == shortcut::CONTROL | shortcut::COMMAND && pressed.key_code == SPACE
            || shortcut::owner(pressed, &self.others).is_some()
    }

    pub fn watch(&mut self, watch: &Watch) -> Value {
        self.held.retain(|key| watch.pressed.contains(key));
        let ended = self.target.and_then(|target| {
            if watch.secure {
                Some("secure")
            } else if !watch.desktop {
                Some("desktop")
            } else if !watch.visible {
                Some("hidden")
            } else if watch.focused {
                Some("focused")
            } else if watch.front != Some(target) {
                Some("target")
            } else if watch.mode.native_focus(watch.source) {
                Some("native")
            } else if watch.assistive {
                Some("assistive")
            } else {
                None
            }
        });
        if ended.is_some() {
            self.stop();
        }
        if watch.secure || !watch.desktop {
            self.held.clear();
        }
        self.status(ended)
    }

    pub fn end(&mut self) -> Value {
        self.stop();
        self.status(None)
    }

    fn stop(&mut self) {
        self.target = None;
        self.shortcuts.clear();
        self.others = Value::Null;
        self.names.clear();
    }

    fn status(&self, ended: Option<&str>) -> Value {
        json!({"active": self.target.is_some(), "listens": self.listens(), "ended": ended,
               "claims": matches!(ended, Some("native" | "assistive")), "watch": if self.target.is_some() { WATCH } else { DRAIN }})
    }

    fn listens(&self) -> bool {
        self.target.is_some() || !self.held.is_empty()
    }

    fn routed(&self, route: Route, ended: Option<&str>) -> Value {
        json!({"route": route.name(), "ended": ended, "listens": self.listens()})
    }
}
