//! Keys the model names with Mac semantics, turned into what each platform
//! should press. The model is trained on the original Mac client
//! (macOS baseline: `press`/`hotkey`/`hold` read `key`, `name` or
//! `character`; symbolic hotkeys resolve through the system shortcut table),
//! so on Windows the same intent needs other keys: ⌘C is Ctrl+C, ⌘Tab is
//! Alt+Tab, ⌘← is Home. Every row is in `core/KEYMAP.md` and in
//! `tests/fixtures/commands/keymap.json`.
//!
//! Output, per platform: `{"chords": [[name, …], …]}` (pressed in order, each
//! chord modifiers first), `{"character": c}` (type the character with the
//! active layout) or, on macOS only, `{"symbolic": name}` (look it up in the
//! system shortcut table). Names are the closed sets below; hosts only map
//! them to their key codes.

use crate::session_info::Platform;

use super::Failure;

/// The key a command names, before translation (see `Command::key`).
#[derive(Clone, Debug, PartialEq)]
pub enum Key {
    Keys(Vec<String>),
    Character(String),
    Symbolic(String),
}

/// What the platform presses.
#[derive(Clone, Debug, PartialEq)]
pub enum Press {
    Chords(Vec<Vec<&'static str>>),
    Character(String),
    Symbolic(&'static str),
}

/// Keys both platforms name the same way.
const COMMON: [&str; 56] = [
    "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l", "m", "n", "o", "p", "q", "r", "s", "t", "u", "v", "w",
    "x", "y", "z", "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "-", "=", "[", "]", "\\", ";", "'", ",", ".", "/",
    "`", "enter", "tab", "space", "escape", "backspace", "delete", "up", "down", "left",
];
const COMMON_REST: [&str; 5] = ["right", "home", "end", "pageup", "pagedown"];
const F_KEYS: [&str; 24] = [
    "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12", "f13", "f14", "f15", "f16", "f17",
    "f18", "f19", "f20", "f21", "f22", "f23", "f24",
];

/// Symbols typed with Shift, as (symbol, unshifted key).
const SHIFTED: [(&str, &str); 21] = [
    ("~", "`"), ("!", "1"), ("@", "2"), ("#", "3"), ("$", "4"), ("%", "5"), ("^", "6"), ("&", "7"), ("*", "8"),
    ("(", "9"), (")", "0"), ("_", "-"), ("+", "="), ("{", "["), ("}", "]"), ("|", "\\"), (":", ";"), ("\"", "'"),
    ("<", ","), (">", "."), ("?", "/"),
];

/// Canonical key names on `platform`: `(modifier?, name)`; `None` for an
/// unknown key, `Some(None)` for `fn`, which is dropped (Windows) or refused
/// (macOS has no synthetic fn).
fn canonical(raw: &str, platform: Platform) -> Option<Option<(bool, &'static str)>> {
    let trimmed = if raw == " " { raw } else { raw.trim() };
    let lower = trimmed.to_lowercase();
    let name = if lower.chars().count() == 1 { lower } else { lower.replace('_', "") };
    let find = |table: &[&'static str]| table.iter().copied().find(|key| *key == name);
    let modifier = match name.as_str() {
        "cmd" | "command" | "meta" | "super" => Some("cmd"),
        "ctrl" | "control" => Some("ctrl"),
        "option" | "alt" | "opt" => Some("option"),
        "shift" => Some("shift"),
        "win" | "windows" if platform == Platform::Windows => Some("win"),
        _ => None,
    };
    if let Some(modifier) = modifier {
        return Some(Some((true, modifier)));
    }
    if name == "fn" {
        return if platform == Platform::Windows { Some(None) } else { None };
    }
    let alias = match name.as_str() {
        "return" => "enter",
        "esc" => "escape",
        " " => "space",
        "arrowup" => "up",
        "arrowdown" => "down",
        "arrowleft" => "left",
        "arrowright" => "right",
        _ => "",
    };
    let key = if alias.is_empty() { find(&COMMON).or_else(|| find(&COMMON_REST)) } else { Some(alias) };
    let key = key.or_else(|| match platform {
        Platform::MacOS => find(&F_KEYS[..20]).or_else(|| (name == "help").then_some("help")),
        Platform::Windows => find(&F_KEYS).or_else(|| find(&["help", "insert"])),
    })?;
    Some(Some((false, key)))
}

/// A chord in canonical names: modifiers (no repeats) then at most one key.
/// Shifted symbols add `shift`. `cmd`/`option` stay Mac names here.
fn chord(keys: &[String], platform: Platform) -> Result<(Vec<&'static str>, Option<&'static str>), Failure> {
    let mut modifiers = Vec::new();
    let mut main = None;
    for raw in keys {
        let trimmed = if raw == " " { raw.as_str() } else { raw.trim() };
        let (shift, raw) = match SHIFTED.iter().find(|(symbol, _)| *symbol == trimmed) {
            Some((_, base)) => (true, *base),
            None => (false, trimmed),
        };
        let Some(found) = canonical(raw, platform).ok_or(Failure::Unsupported)? else { continue };
        if shift {
            if modifiers.contains(&"shift") {
                return Err(Failure::Unsupported);
            }
            modifiers.push("shift");
        }
        match found {
            (true, modifier) if keys.len() > 1 => {
                if modifiers.contains(&modifier) {
                    return Err(Failure::Unsupported);
                }
                modifiers.push(modifier);
            }
            (_, key) => {
                if main.replace(key).is_some() {
                    return Err(Failure::Unsupported);
                }
            }
        }
    }
    if main.is_none() && modifiers.is_empty() {
        return Err(Failure::Unsupported);
    }
    Ok((modifiers, main))
}

fn has(modifiers: &[&str], wanted: &[&str]) -> bool {
    modifiers.len() == wanted.len() && wanted.iter().all(|m| modifiers.contains(m))
}

/// Mac shortcuts whose Windows equivalent is not the generic ⌘→Ctrl rule.
fn windows_override(modifiers: &[&str], key: Option<&str>) -> Option<Vec<Vec<&'static str>>> {
    let key = key?;
    let rows: Vec<Vec<&'static str>> = match (key, modifiers) {
        ("tab", m) if has(m, &["cmd"]) => vec![vec!["alt", "tab"]],
        ("q", m) if has(m, &["cmd"]) => vec![vec!["alt", "f4"]],
        ("space", m) if has(m, &["cmd"]) => vec![vec!["win", "s"]],
        ("left", m) if has(m, &["cmd"]) => vec![vec!["home"]],
        ("right", m) if has(m, &["cmd"]) => vec![vec!["end"]],
        ("up", m) if has(m, &["cmd"]) => vec![vec!["ctrl", "home"]],
        ("down", m) if has(m, &["cmd"]) => vec![vec!["ctrl", "end"]],
        ("left", m) if has(m, &["option"]) => vec![vec!["ctrl", "left"]],
        ("right", m) if has(m, &["option"]) => vec![vec!["ctrl", "right"]],
        ("backspace", m) if has(m, &["option"]) => vec![vec!["ctrl", "backspace"]],
        ("backspace", m) if has(m, &["cmd"]) => vec![vec!["shift", "home"], vec!["delete"]],
        ("3" | "4" | "5", m) if has(m, &["cmd", "shift"]) => vec![vec!["win", "shift", "s"]],
        ("h" | "m", m) if has(m, &["cmd"]) => vec![vec!["win", "down"]],
        ("up", m) if has(m, &["ctrl"]) => vec![vec!["win", "tab"]],
        _ => return None,
    };
    Some(rows)
}

/// The generic rule: ⌘ and Ctrl are Ctrl, ⌥ is Alt, Help is Insert.
fn windows_name(name: &'static str) -> &'static str {
    match name {
        "cmd" | "ctrl" => "ctrl",
        "option" => "alt",
        "help" => "insert",
        other => other,
    }
}

/// The key that types `character` without Shift, in canonical names where
/// there is one (`A` is `a`, `!` is `1`); other characters stay as they are.
pub fn unshifted(character: &str) -> String {
    let base = SHIFTED.iter().find(|(symbol, _)| *symbol == character).map_or(character, |(_, base)| base);
    match canonical(base, Platform::MacOS) {
        Some(Some((_, name))) if base.chars().count() == 1 => name.to_owned(),
        _ => base.to_owned(),
    }
}

/// The keys `key` presses on `platform`.
pub fn translate(key: &Key, platform: Platform) -> Result<Press, Failure> {
    match (key, platform) {
        (Key::Symbolic(name), Platform::MacOS) => {
            super::command::SYMBOLIC_HOTKEYS.iter().copied().find(|n| n == name).map(Press::Symbolic).ok_or(Failure::Unsupported)
        }
        (Key::Symbolic(name), Platform::Windows) => Ok(Press::Chords(vec![match name.as_str() {
            "spotlight" => vec!["win", "s"],
            "space_left" => vec!["win", "ctrl", "left"],
            "space_right" => vec!["win", "ctrl", "right"],
            _ => return Err(Failure::Unsupported),
        }])),
        (Key::Character(character), Platform::MacOS) => Ok(Press::Character(character.clone())),
        (Key::Character(character), Platform::Windows) => {
            let mut chars = character.chars();
            match (chars.next(), chars.next()) {
                (Some(c), None) if c.is_ascii_alphanumeric() => {
                    let lower = c.to_ascii_lowercase().to_string();
                    let name = canonical(&lower, platform).flatten().map(|(_, n)| n).ok_or(Failure::Unsupported)?;
                    Ok(Press::Chords(vec![if c.is_ascii_uppercase() { vec!["shift", name] } else { vec![name] }]))
                }
                _ => Ok(Press::Character(character.clone())),
            }
        }
        (Key::Keys(keys), Platform::MacOS) => {
            let (mut modifiers, main) = chord(keys, platform)?;
            modifiers.extend(main);
            Ok(Press::Chords(vec![modifiers]))
        }
        (Key::Keys(keys), Platform::Windows) => {
            let (modifiers, main) = chord(keys, platform)?;
            if let Some(rows) = windows_override(&modifiers, main) {
                return Ok(Press::Chords(rows));
            }
            let mut mapped: Vec<&'static str> = Vec::new();
            for modifier in modifiers {
                let name = windows_name(modifier);
                if mapped.contains(&name) {
                    return Err(Failure::Unsupported);
                }
                mapped.push(name);
            }
            mapped.extend(main.map(windows_name));
            Ok(Press::Chords(vec![mapped]))
        }
    }
}

impl Press {
    pub fn to_json(&self) -> serde_json::Value {
        match self {
            Self::Chords(chords) => serde_json::json!({"chords": chords}),
            Self::Character(character) => serde_json::json!({"character": character}),
            Self::Symbolic(name) => serde_json::json!({"symbolic": name}),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn keys(names: &[&str]) -> Key {
        Key::Keys(names.iter().map(|n| (*n).to_owned()).collect())
    }

    fn windows(names: &[&str]) -> Result<Press, Failure> {
        translate(&keys(names), Platform::Windows)
    }

    #[test]
    fn generic_and_overrides() {
        assert_eq!(windows(&["cmd", "c"]), Ok(Press::Chords(vec![vec!["ctrl", "c"]])));
        assert_eq!(windows(&["cmd", "ctrl", "c"]), Err(Failure::Unsupported));
        assert_eq!(windows(&["cmd", "backspace"]), Ok(Press::Chords(vec![vec!["shift", "home"], vec!["delete"]])));
        assert_eq!(windows(&["fn", "delete"]), Ok(Press::Chords(vec![vec!["delete"]])));
        assert_eq!(windows(&["help"]), Ok(Press::Chords(vec![vec!["insert"]])));
        assert_eq!(windows(&["!"]), Ok(Press::Chords(vec![vec!["shift", "1"]])));
        assert_eq!(translate(&keys(&["fn", "delete"]), Platform::MacOS), Err(Failure::Unsupported));
        assert_eq!(translate(&keys(&["f21"]), Platform::MacOS), Err(Failure::Unsupported));
        assert_eq!(windows(&["f21"]), Ok(Press::Chords(vec![vec!["f21"]])));
        assert_eq!(windows(&["shift"]), Ok(Press::Chords(vec![vec!["shift"]])));
        assert_eq!(windows(&["cmd"]), Ok(Press::Chords(vec![vec!["ctrl"]])));
        assert_eq!(windows(&["option"]), Ok(Press::Chords(vec![vec!["alt"]])));
        assert_eq!(windows(&["a", "b"]), Err(Failure::Unsupported));
    }
}
