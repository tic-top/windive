#[derive(Debug, PartialEq)]
pub struct Hotkey {
    pub name: &'static str,
    pub system_id: u32,
    pub windows: &'static [&'static str],
}

static HOTKEYS: [Hotkey; 34] = [
    Hotkey { name: "focus_menu_bar", system_id: 7, windows: &["f10"] },
    Hotkey { name: "focus_dock", system_id: 8, windows: &["win", "t"] },
    Hotkey { name: "focus_next_window", system_id: 9, windows: &["alt", "escape"] },
    Hotkey { name: "focus_toolbar", system_id: 10, windows: &[] },
    Hotkey { name: "focus_floating_window", system_id: 11, windows: &[] },
    Hotkey { name: "toggle_full_keyboard_access", system_id: 12, windows: &[] },
    Hotkey { name: "focus_next_control", system_id: 13, windows: &[] },
    Hotkey { name: "toggle_zoom", system_id: 15, windows: &[] },
    Hotkey { name: "zoom_in", system_id: 17, windows: &["win", "="] },
    Hotkey { name: "zoom_out", system_id: 19, windows: &["win", "-"] },
    Hotkey { name: "invert_screen", system_id: 21, windows: &[] },
    Hotkey { name: "toggle_zoom_smoothing", system_id: 23, windows: &[] },
    Hotkey { name: "increase_contrast", system_id: 25, windows: &[] },
    Hotkey { name: "decrease_contrast", system_id: 26, windows: &[] },
    Hotkey { name: "focus_application_window", system_id: 27, windows: &["alt", "escape"] },
    Hotkey { name: "screenshot", system_id: 28, windows: &["win", "shift", "s"] },
    Hotkey { name: "screenshot_to_clipboard", system_id: 29, windows: &["win", "shift", "s"] },
    Hotkey { name: "screenshot_region", system_id: 30, windows: &["win", "shift", "s"] },
    Hotkey { name: "screenshot_region_to_clipboard", system_id: 31, windows: &["win", "shift", "s"] },
    Hotkey { name: "mission_control", system_id: 32, windows: &["win", "tab"] },
    Hotkey { name: "application_windows", system_id: 33, windows: &[] },
    Hotkey { name: "show_desktop", system_id: 36, windows: &["win", "d"] },
    Hotkey { name: "character_viewer", system_id: 50, windows: &["win", "."] },
    Hotkey { name: "toggle_dock_autohide", system_id: 52, windows: &[] },
    Hotkey { name: "focus_status_items", system_id: 57, windows: &["win", "b"] },
    Hotkey { name: "toggle_voice_over", system_id: 59, windows: &["win", "ctrl", "enter"] },
    Hotkey { name: "previous_input_source", system_id: 60, windows: &["win", "shift", "space"] },
    Hotkey { name: "next_input_source", system_id: 61, windows: &["win", "space"] },
    Hotkey { name: "spotlight", system_id: 64, windows: &["win", "s"] },
    Hotkey { name: "spotlight_window", system_id: 65, windows: &["win", "e"] },
    Hotkey { name: "look_up_word", system_id: 70, windows: &[] },
    Hotkey { name: "space_left", system_id: 79, windows: &["win", "ctrl", "left"] },
    Hotkey { name: "space_right", system_id: 81, windows: &["win", "ctrl", "right"] },
    Hotkey { name: "help", system_id: 98, windows: &["f1"] },
];

pub fn find(name: &str) -> Option<&'static Hotkey> {
    HOTKEYS.iter().find(|hotkey| hotkey.name == name)
}
