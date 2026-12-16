# Keymap: Mac-semantics keys on each platform

The model is trained on the original Mac client and names keys the Mac way
(macOS baseline: `press`, `hotkey` and `hold` read `key`, `name` or
`character`; `hotkey name` may be a symbolic hotkey). `src/commands/keymap.rs`
turns that into what the platform presses. Hosts map only the resulting neutral
names to key codes (Swift `Desktop.shortcut`, C# `Desktop.Key`).

Every row below is in `tests/fixtures/commands/keymap.json`. Each row's `codes`
are the key codes the host must produce. cargo replays the file, and so do
`OpenSkydive --commands-probe` (it checks CGKeyCode and key-down flags) and
`tests/NativeCommands` (it checks the virtual-key sequence).

The source of these rows is the coordinator's baseline for Windows. None of the
evidence covers Windows, because the original client is
Mac-only. The macOS column is the Swift behaviour (`Desktop.swift` shortcut).

## Output

| Form | Meaning |
|---|---|
| `{"chords": [[name, …], …]}` | Press each chord in order: modifiers down, key, then release in reverse |
| `{"character": c}` | Type `c`. macOS uses the active layout; Windows sends a Unicode keystroke |
| `{"symbolic": name}` | macOS only: press what the system shortcut table assigns (`spotlight` 64, `space_left` 79, `space_right` 81) |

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

## Characters (Windows)

An ASCII letter or digit is pressed as its key, with Shift for capitals, so held
modifiers combine with it. Any other character is typed as Unicode.

## Offer

Both platforms declare `keyboard.keys` f1–f20 and `help`, and `symbolic_hotkeys`
`space_left` and `space_right` (`session_info.rs`). Windows presses the
equivalents above.
