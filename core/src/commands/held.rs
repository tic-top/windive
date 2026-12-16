//! What a key or text action may do while the agent holds keys or a mouse
//! button, decided once for both hosts. The rules are the Mac client's
//! (`RealtimeInput.execute`, Sources/OpenSkydive/RealtimeCommands.swift),
//! checked in Mac key names before the keymap, so the same command is accepted
//! or refused on both platforms:
//!
//! - text is refused while any key is held;
//! - a `computer.hotkey` is refused while anything is held, including a drag;
//! - a key or hold whose own key (see [`names`]) is already held is refused.
//!
//! An accepted key or hold then drops the platform keys that are already down
//! from its chords: pressing and releasing a held key again would end the hold.
//! On macOS that changes nothing (held modifiers are flags on every event); on
//! Windows, where held keys are physically down, it is what keeps them down.
//! Keys that differ in Mac names but share a platform key (⌘ and Ctrl are both
//! Ctrl on Windows) are accepted on both platforms; Windows then presses only
//! what is not down yet, possibly nothing.
//!
//! Hosts keep the hold actions they performed (as returned here, opaque) and
//! pass them back as `held` until they release.

use serde_json::{Value, json};

use super::Failure;
use super::keymap::{self, Key, Press};
use crate::session_info::Platform;

/// Seconds after the last command that input still held (keys or a mouse
/// button) is released and the queued commands are skipped; the session goes
/// on. macOS `releaseTimeout` (`OpenSkydiveApp.runCommands`): hosts start it
/// after each command while anything is held and cancel it on the next one.
pub const RELEASE_AFTER_SECONDS: f64 = 5.0;

/// The Mac keys `key` presses, one per chord: the chord's main key, or the
/// modifier itself for a modifier-only chord. A character counts as the key
/// that types it without Shift (`A` and `!` are `a` and `1`). Symbolic
/// hotkeys name none (they are refused while anything is held).
pub fn names(key: &Key) -> Vec<String> {
    match keymap::translate(key, Platform::MacOS) {
        Ok(Press::Chords(chords)) => chords.iter().filter_map(|chord| chord.last()).map(|n| (*n).to_owned()).collect(),
        Ok(Press::Character(character)) => vec![keymap::unshifted(&character)],
        Ok(Press::Symbolic(_)) | Err(_) => Vec::new(),
    }
}

fn strings(value: Option<&Value>) -> impl Iterator<Item = &str> {
    value.and_then(Value::as_array).into_iter().flatten().filter_map(Value::as_str)
}

/// `action` given the hold actions in `held` and whether a mouse button is
/// held (`dragging`); `hotkey` is true for a `computer.hotkey`.
pub fn settle(action: &Value, held: &[Value], dragging: bool, hotkey: bool) -> Result<Value, Failure> {
    let kind = action.get("kind").and_then(Value::as_str).ok_or(Failure::Unsupported)?;
    match kind {
        "text" if !held.is_empty() => return Err(Failure::Unsupported),
        "key" | "hold" => {}
        _ => return Ok(action.clone()),
    }
    if hotkey && (dragging || !held.is_empty()) {
        return Err(Failure::Unsupported);
    }
    let held_names: Vec<&str> = held.iter().flat_map(|hold| strings(hold.get("names"))).collect();
    if strings(action.get("names")).any(|name| held_names.contains(&name)) {
        return Err(Failure::Unsupported);
    }
    let chords_of = |value: &'_ Value| value.pointer("/key/chords").and_then(Value::as_array).cloned().unwrap_or_default();
    let down: Vec<String> =
        held.iter().flat_map(chords_of).flat_map(|chord| strings(Some(&chord)).map(str::to_owned).collect::<Vec<_>>()).collect();
    let Some(chords) = action.pointer("/key/chords").and_then(Value::as_array) else { return Ok(action.clone()) };
    let rest = chords.iter().map(|chord| strings(Some(chord)).filter(|key| !down.iter().any(|d| d == key)).collect::<Vec<_>>());
    // A key action drops chords that are all down; a hold keeps its one chord, possibly empty.
    let rest: Vec<Vec<&str>> = rest.filter(|chord| kind == "hold" || !chord.is_empty()).collect();
    let mut settled = action.clone();
    settled["key"] = json!({"chords": rest});
    Ok(settled)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn keys(names: &[&str]) -> Key {
        Key::Keys(names.iter().map(|n| (*n).to_owned()).collect())
    }

    fn hold(platform: Platform, key: &[&str]) -> Value {
        let key = keys(key);
        json!({"kind": "hold", "key": keymap::translate(&key, platform).unwrap().to_json(), "names": names(&key)})
    }

    fn press(platform: Platform, key: &[&str]) -> Value {
        let key = keys(key);
        json!({"kind": "key", "key": keymap::translate(&key, platform).unwrap().to_json(), "names": names(&key)})
    }

    #[test]
    fn names_are_mac_keys() {
        assert_eq!(names(&keys(&["cmd", "c"])), ["c"]);
        assert_eq!(names(&keys(&["cmd"])), ["cmd"]);
        assert_eq!(names(&keys(&["!"])), ["1"]);
        assert_eq!(names(&Key::Character("A".into())), ["a"]);
        assert_eq!(names(&Key::Character("é".into())), ["é"]);
        assert!(names(&Key::Symbolic("spotlight".into())).is_empty());
    }

    #[test]
    fn same_decision_on_both_platforms() {
        for platform in [Platform::MacOS, Platform::Windows] {
            let cmd = [hold(platform, &["cmd"])];
            let text = json!({"kind": "text", "text": "a"});
            assert_eq!(settle(&text, &cmd, false, false), Err(Failure::Unsupported));
            assert_eq!(settle(&text, &[], true, false), Ok(text.clone()));
            assert_eq!(settle(&press(platform, &["cmd"]), &cmd, false, false), Err(Failure::Unsupported));
            assert_eq!(settle(&hold(platform, &["cmd"]), &cmd, false, false), Err(Failure::Unsupported));
            assert!(settle(&press(platform, &["ctrl"]), &cmd, false, false).is_ok());
            assert!(settle(&press(platform, &["cmd", "c"]), &cmd, false, false).is_ok());
            assert_eq!(settle(&press(platform, &["cmd", "c"]), &cmd, false, true), Err(Failure::Unsupported));
            assert_eq!(settle(&press(platform, &["cmd", "c"]), &[], true, true), Err(Failure::Unsupported));
            assert!(settle(&press(platform, &["cmd", "c"]), &[], true, false).is_ok());
            let a = [hold(platform, &["a"])];
            assert_eq!(settle(&press(platform, &["cmd", "a"]), &a, false, false), Err(Failure::Unsupported));
        }
    }

    #[test]
    fn held_platform_keys_stay_down() {
        let cmd = [hold(Platform::Windows, &["cmd"])];
        let settled = |key: &[&str]| settle(&press(Platform::Windows, key), &cmd, false, false).unwrap()["key"].clone();
        assert_eq!(settled(&["cmd", "c"]), json!({"chords": [["c"]]}));
        assert_eq!(settled(&["ctrl"]), json!({"chords": []}));
        let shift = [hold(Platform::Windows, &["shift"])];
        let settled = settle(&press(Platform::Windows, &["cmd", "backspace"]), &shift, false, false).unwrap();
        assert_eq!(settled["key"], json!({"chords": [["home"], ["delete"]]}));
        let settled = settle(&hold(Platform::Windows, &["ctrl"]), &cmd, false, false).unwrap();
        assert_eq!(settled["key"], json!({"chords": [[]]}));
        let mac = [hold(Platform::MacOS, &["cmd"])];
        let settled = settle(&press(Platform::MacOS, &["cmd", "c"]), &mac, false, false).unwrap();
        assert_eq!(settled["key"], json!({"chords": [["c"]]}));
        let character = json!({"kind": "key", "key": {"character": "é"}, "names": ["é"]});
        assert_eq!(settle(&character, &mac, false, false), Ok(character.clone()));
    }
}
