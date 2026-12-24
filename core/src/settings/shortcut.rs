use serde_json::{Value, json};

use super::store::Stored;
use super::{Outcome, bad, text};
use crate::session_info::Platform;
use crate::ui::copy;

const SHIFT: u64 = 0x2_0000;
pub const CONTROL: u64 = 0x4_0000;
const OPTION: u64 = 0x8_0000;
pub const COMMAND: u64 = 0x10_0000;
pub const MODIFIERS: u64 = SHIFT | CONTROL | OPTION | COMMAND;

const CARBON: [(u64, u32); 4] = [(SHIFT, 0x200), (CONTROL, 0x1000), (OPTION, 0x800), (COMMAND, 0x100)];
const WIN32: [(u64, u32); 4] = [(SHIFT, 0x4), (CONTROL, 0x2), (OPTION, 0x1), (COMMAND, 0x8)];
const CARBON_ALREADY_REGISTERED: i64 = -9878;
const WIN32_ALREADY_REGISTERED: i64 = 1409;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Shortcut {
    pub key_code: u16,
    pub modifiers: u64,
    pub key: String,
}

#[inline(never)]
fn same_press(code: u16, modifiers: u64, other_code: u16, other_modifiers: u64) -> bool {
    code == other_code && modifiers == other_modifiers
}

impl Shortcut {
    fn new(key_code: u16, modifiers: u64, key: &str) -> Self {
        Self { key_code, modifiers, key: key.into() }
    }

    pub fn parse(value: &Value) -> Option<Self> {
        let key = value["key"].as_str().filter(|key| !key.is_empty())?;
        let key_code = value["keyCode"].as_u64()?.try_into().ok()?;
        Some(Self::new(key_code, value["modifiers"].as_u64()? & MODIFIERS, key))
    }

    pub fn stored(&self) -> Value {
        json!({"keyCode": self.key_code, "modifiers": self.modifiers, "key": self.key})
    }

    pub fn has_modifier(&self) -> bool {
        self.modifiers & (CONTROL | OPTION | COMMAND) != 0
    }

    pub fn same_keys(&self, other: &Self) -> bool {
        same_press(self.key_code, self.modifiers, other.key_code, other.modifiers)
    }

    pub fn native_modifiers(&self, platform: Platform) -> u32 {
        native(platform).iter().filter(|(flag, _)| self.modifiers & flag != 0).map(|(_, native)| native).sum()
    }

    pub fn label(&self, platform: Platform) -> String {
        let names = match platform {
            Platform::MacOS => [(CONTROL, "⌃"), (OPTION, "⌥"), (SHIFT, "⇧"), (COMMAND, "⌘")],
            Platform::Windows => [(CONTROL, "Ctrl+"), (OPTION, "Alt+"), (SHIFT, "Shift+"), (COMMAND, "Win+")],
        };
        let mut label: String =
            names.iter().filter(|(flag, _)| self.modifiers & flag != 0).map(|(_, name)| *name).collect();
        label.push_str(&self.key);
        label
    }
}

fn native(platform: Platform) -> [(u64, u32); 4] {
    match platform {
        Platform::MacOS => CARBON,
        Platform::Windows => WIN32,
    }
}

pub fn candidates(platform: Platform) -> Vec<Shortcut> {
    match platform {
        Platform::MacOS => {
            [OPTION, CONTROL, COMMAND, CONTROL | OPTION].map(|flags| Shortcut::new(0x31, flags, "Space")).into()
        }
        Platform::Windows => {
            [CONTROL | OPTION, CONTROL | SHIFT, CONTROL].map(|flags| Shortcut::new(0x20, flags, "Space")).into()
        }
    }
}

pub fn previous_default(platform: Platform) -> usize {
    match platform {
        Platform::MacOS => 1,
        Platform::Windows => 0,
    }
}

pub fn default(platform: Platform, id: &str) -> Option<Shortcut> {
    match (id, platform) {
        ("open", _) => candidates(platform).into_iter().next(),
        ("stop", Platform::MacOS) => Some(Shortcut::new(0x2f, SHIFT | COMMAND, ".")),
        ("stop", Platform::Windows) => Some(Shortcut::new(0xbe, CONTROL | SHIFT, ".")),
        _ => None,
    }
}

fn matches_accelerator(accelerator: &str, key: &str, modifiers: u64) -> bool {
    let key = key.to_lowercase();
    let mut found = 0;
    let mut pressed = false;
    for token in accelerator.to_lowercase().split(['+', '-']).filter(|token| !token.is_empty()) {
        match token {
            "cmd" | "command" => found |= COMMAND,
            "ctrl" | "control" => found |= CONTROL,
            "alt" | "option" => found |= OPTION,
            "shift" => found |= SHIFT,
            other if other == key => pressed = true,
            _ => return false,
        }
    }
    pressed && found == modifiers
}

fn system_uses(shortcut: &Shortcut, entries: &Value) -> bool {
    let mask: u32 = CARBON.iter().map(|(_, native)| native).sum();
    entries.as_array().is_some_and(|entries| {
        entries.iter().any(|entry| {
            entry["enabled"] == true
                && entry["keyCode"].as_u64() == Some(shortcut.key_code.into())
                && entry["modifiers"].as_u64().map(|flags| flags as u32 & mask)
                    == Some(shortcut.native_modifiers(Platform::MacOS))
        })
    })
}

pub fn owner(shortcut: &Shortcut, others: &Value) -> Option<&'static str> {
    let accelerator =
        |field: &str, key: &str| others[field].as_str().is_some_and(|text| matches_accelerator(text, key, shortcut.modifiers));
    if system_uses(shortcut, &others["system"]) {
        Some("shortcut.owner.macos")
    } else if accelerator("raycast", &shortcut.key_code.to_string()) {
        Some("shortcut.owner.raycast")
    } else if accelerator("claude", &shortcut.key) {
        Some("shortcut.owner.claude")
    } else {
        None
    }
}

pub fn problem(stored: &Stored, id: &str, shortcut: &Shortcut, others: &Value) -> Option<String> {
    let platform = stored.platform;
    let label = json!(shortcut.label(platform));
    let taken = |other: &str| stored.shortcut(other).is_some_and(|other| other.same_keys(shortcut));
    if id == "stop" {
        return taken("open").then(|| copy::text("shortcut.usedByLauncher", &[("label", label)]));
    }
    if taken("stop") {
        return Some(copy::text("shortcut.usedBySkydive", &[("label", label)]));
    }
    let owner = owner(shortcut, others)?;
    Some(copy::text("shortcut.usedBy", &[("label", label), ("owner", json!(copy::text(owner, &[])))]))
}

fn details(platform: Platform, shortcut: &Shortcut) -> Value {
    let mut details = shortcut.stored();
    details["label"] = json!(shortcut.label(platform));
    details["nativeModifiers"] = json!(shortcut.native_modifiers(platform));
    details
}

pub fn describe(platform: Platform, request: &Value) -> Outcome {
    let shortcut = Shortcut::parse(&request["shortcut"]).ok_or_else(|| bad("shortcut needs keyCode, modifiers and key"))?;
    Ok(details(platform, &shortcut))
}

pub fn start(platform: Platform, request: &Value) -> Outcome {
    let values = request["stored"].as_object().ok_or_else(|| bad("stored must be an object"))?;
    let stored = Stored { platform, values, documents: "" };
    let stop = stored.shortcut("stop");
    let Some(open) = stored.shortcut("open") else {
        return Ok(json!({"open": [], "problem": null, "stop": stop.map(|stop| details(platform, &stop))}));
    };
    let conflict = |shortcut: &Shortcut| problem(&stored, "open", shortcut, request);
    let (order, first) = if values.contains_key("skydive.launcherShortcut") {
        (vec![open], None)
    } else {
        let free = candidates(platform).into_iter().filter(|shortcut| conflict(shortcut).is_none()).collect();
        (free, conflict(&open))
    };
    Ok(json!({
        "open": order.iter().map(|shortcut| details(platform, shortcut)).collect::<Vec<_>>(),
        "problem": first,
        "stop": stop.map(|stop| details(platform, &stop)),
    }))
}

pub fn failure(platform: Platform, request: &Value) -> Outcome {
    let label = json!(text(request, "label")?);
    let status = request["status"].as_i64().ok_or_else(|| bad("missing status"))?;
    let taken = match platform {
        Platform::MacOS => CARBON_ALREADY_REGISTERED,
        Platform::Windows => WIN32_ALREADY_REGISTERED,
    };
    Ok(if status == taken {
        copy::text("shortcut.inUse", &[("label", label)]).into()
    } else {
        copy::text("shortcut.failed", &[("label", label), ("status", json!(status))]).into()
    })
}
