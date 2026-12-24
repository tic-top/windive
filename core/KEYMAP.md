# Keymap: Mac-semantics keys on each platform

Input commands use Mac key names
(macOS baseline: `press`, `hotkey` and `hold` read `key`, `name` or
`character`; `hotkey name` may be a symbolic hotkey). `src/commands/keymap.rs`
turns that into what the platform presses. Hosts map only the resulting neutral
names to key codes (Swift `Desktop.shortcut`, C# `Desktop.Key`).

Every row below is in `tests/fixtures/commands/keymap.json`. Each row's `codes`
are the key codes the host must produce. cargo replays the file, and so do
`OpenSkydive --commands-probe` (it checks CGKeyCode and key-down flags) and
`tests/NativeCommands` (it checks the virtual-key sequence).

The macOS column is the Swift behaviour (`Desktop.swift` shortcut).

## Output

| Form | Meaning |
|---|---|
| `{"chords": [[name, …], …]}` | Press each chord in order: modifiers down, key, then release in reverse |
| `{"character": c}` | Type `c`. macOS uses the active layout; Windows sends a Unicode keystroke |
| `{"symbolic": name, "id": n}` | macOS only: press what the system shortcut table assigns to `n` ([Symbolic hotkeys](#symbolic-hotkeys)) |

Neutral names:
- Modifiers: `cmd`, `ctrl`, `option`, `shift` on macOS; `ctrl`, `alt`, `shift`, `win` on Windows.
- Letters, digits and `` - = [ ] \ ; ' , . / ` ``.
- `enter tab space escape backspace delete up down left right home end pageup pagedown`.
- `f1`–`f20` and `help` on macOS; `f1`–`f24` and `insert` on Windows.

## Parsing (both platforms)

- Names are trimmed and case-folded, and `_` is dropped, so `page_down` is `pagedown`.
- Aliases: `return`→`enter`, `esc`→`escape`, `" "`→`space`, `arrowup`…→`up`….
- Shifted symbols (`!`, `+`, `~`…) become `shift` plus the base key, so `cmd++` is ⌘⇧=.
- A chord has at most one main key and no repeated modifier.
- `hold` takes one chord. On macOS it may also take a character; on Windows it may not.

## Generic rule (Windows)

| Mac | Windows |
|---|---|
| `cmd` / `command` / `meta` / `super` | `ctrl` (`cmd+c`→Ctrl+C, `cmd+w`→Ctrl+W) |
| `option` / `alt` | `alt` |
| `ctrl` | `ctrl`; a chord with both ⌘ and Ctrl is refused (`cmd+ctrl+f`) |
| `fn` | dropped (`fn+delete`→Delete). macOS refuses it, because there is no synthetic fn |
| `help` | `insert` |
| `f13`–`f20` | VK_F13–VK_F20. Windows also accepts `f21`–`f24` |
| `win` | accepted on Windows only |

## Overrides (Windows; these win over the generic rule)

| Mac | Windows | Why |
|---|---|---|
| ⌘Tab | Alt+Tab | app switcher |
| ⌘Q | Alt+F4 | quit |
| ⌘Space, `hotkey spotlight` | Win+S | search |
| ⌘← / ⌘→ | Home / End | line start / end |
| ⌘↑ / ⌘↓ | Ctrl+Home / Ctrl+End | document start / end |
| ⌥← / ⌥→ | Ctrl+← / Ctrl+→ | word left / right |
| ⌥⌫ | Ctrl+Backspace | delete word |
| ⌘⌫ | Shift+Home, then Delete | delete to line start |
| ⌘⇧3 / ⌘⇧4 / ⌘⇧5 | Win+Shift+S | screenshot |
| ⌘H, ⌘M | Win+↓ | hide / minimize |
| Ctrl+↑ | Win+Tab | Mission Control → Task View |
| `hotkey space_left` / `space_right` | Win+Ctrl+← / → | Spaces → virtual desktops |

## Symbolic hotkeys

`hotkey name` takes the original's 34 names  and looks each up
under its system shortcut number . The table is
`src/commands/hotkeys.rs`. A shortcut the user turned off or removed is refused.
Windows presses the closest system shortcut and refuses names that have none.

| Name | macOS number | Windows |
|---|---|---|
| `focus_menu_bar` | 7 | F10 |
| `focus_dock` | 8 | Win+T |
| `focus_next_window` | 9 | Alt+Escape |
| `focus_toolbar` | 10 | refused |
| `focus_floating_window` | 11 | refused |
| `toggle_full_keyboard_access` | 12 | refused |
| `focus_next_control` | 13 | refused |
| `toggle_zoom` | 15 | refused |
| `zoom_in` | 17 | Win+= |
| `zoom_out` | 19 | Win+- |
| `invert_screen` | 21 | refused |
| `toggle_zoom_smoothing` | 23 | refused |
| `increase_contrast` | 25 | refused |
| `decrease_contrast` | 26 | refused |
| `focus_application_window` | 27 | Alt+Escape |
| `screenshot` | 28 | Win+Shift+S |
| `screenshot_to_clipboard` | 29 | Win+Shift+S |
| `screenshot_region` | 30 | Win+Shift+S |
| `screenshot_region_to_clipboard` | 31 | Win+Shift+S |
| `mission_control` | 32 | Win+Tab |
| `application_windows` | 33 | refused |
| `show_desktop` | 36 | Win+D |
| `character_viewer` | 50 | Win+. |
| `toggle_dock_autohide` | 52 | refused |
| `focus_status_items` | 57 | Win+B |
| `toggle_voice_over` | 59 | Win+Ctrl+Enter |
| `previous_input_source` | 60 | Win+Shift+Space |
| `next_input_source` | 61 | Win+Space |
| `spotlight` | 64 | Win+S |
| `spotlight_window` | 65 | Win+E |
| `look_up_word` | 70 | refused |
| `space_left` | 79 | Win+Ctrl+Left |
| `space_right` | 81 | Win+Ctrl+Right |
| `help` | 98 | F1 |

## Characters (Windows)

An ASCII letter or digit is pressed as its key, with Shift for capitals, so held
modifiers combine with it. Any other character is typed as Unicode.

## Offer

Both platforms declare `keyboard.keys` f1–f20 and `help`, and `symbolic_hotkeys`
`space_left` and `space_right` (`session_info.rs`). Windows presses the
equivalents above.
