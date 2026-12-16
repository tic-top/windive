//! Generates the cross-platform equivalence fixtures
//! (tests/fixtures/equivalence/seed-*.json): seeded random `computer.*`
//! command sequences plus a screen geometry, which both hosts run through their
//! input adapters in dry-run mode (`OpenSkydive --equivalence-probe`,
//! `Tests/WindowsEquivalence`). `scripts/equivalence-check.mjs` compares the traces.
//!
//! The committed files must equal what this generator writes; regenerate with
//! `SKYDIVE_REGENERATE=1 cargo test --test equivalence_fixtures`. Every
//! command must also parse in the core, so a fixture never tests a typo.

use std::fs;
use std::path::Path;

use SkydiveCore::commands::api::call;
use serde_json::{Value, json};

/// xorshift64*, deterministic across platforms.
struct Rng(u64);

impl Rng {
    fn next(&mut self) -> u64 {
        self.0 ^= self.0 >> 12;
        self.0 ^= self.0 << 25;
        self.0 ^= self.0 >> 27;
        self.0.wrapping_mul(0x2545_f491_4f6c_dd1d)
    }
    fn below(&mut self, n: u64) -> i64 {
        (self.next() % n) as i64
    }
    fn pick<T: Clone>(&mut self, items: &[T]) -> T {
        items[self.below(items.len() as u64) as usize].clone()
    }
    fn chance(&mut self, percent: u64) -> bool {
        self.below(100) < percent as i64
    }
}

/// Display origin and size in points, backing scale, video frame size.
type Geometry = ([i64; 2], [i64; 2], f64, [i64; 2]);
const GEOMETRIES: [Geometry; 4] = [
    ([0, 0], [1512, 982], 2.0, [1024, 664]),
    ([0, 0], [1920, 1080], 1.0, [1600, 900]),
    ([-1280, 0], [1280, 800], 2.0, [1280, 800]),
    ([0, 0], [1600, 1000], 1.5, [1600, 1000]),
];

const PRESSES: [&str; 18] = [
    "enter", "tab", "shift+tab", "escape", "pagedown", "f13", "help", "cmd+c", "cmd+v", "cmd+a", "cmd+tab",
    "cmd+left", "option+left", "cmd+backspace", "ctrl+a", "cmd+shift+t", "option+backspace", "cmd",
];
const HOLDS: [&str; 4] = ["shift", "cmd", "option", "ctrl"];
const CHARACTERS: [&str; 3] = ["a", "A", "7"];
const TEXTS: [&str; 4] = ["hello", "héllo 你好", "a+b", "line one"];

fn axis(rng: &mut Rng, extent: i64) -> Value {
    if rng.chance(30) {
        json!({"relative": rng.below(81) - 40})
    } else if rng.chance(4) {
        json!({"absolute": extent + rng.below(20)})
    } else {
        json!({"absolute": rng.below(extent as u64)})
    }
}

fn steps(rng: &mut Rng, frame: [i64; 2], count: usize) -> Vec<Value> {
    let mut steps = Vec::new();
    let mut dragging = false;
    // Start located so relative moves have an origin.
    steps.push(json!({"type": "computer.move", "x": {"absolute": rng.below(frame[0] as u64)},
                      "y": {"absolute": rng.below(frame[1] as u64)}}));
    while steps.len() < count {
        let roll = rng.below(100);
        let command = if dragging {
            if roll < 70 {
                json!({"type": "computer.move", "x": axis(rng, frame[0]), "y": axis(rng, frame[1])})
            } else {
                dragging = false;
                json!({"type": "computer.release"})
            }
        } else {
            match roll {
                0..=24 => json!({"type": "computer.move", "x": axis(rng, frame[0]), "y": axis(rng, frame[1])}),
                25..=36 => json!({"type": "computer.click", "button": rng.pick(&["left", "left", "right", "middle"])}),
                37..=41 => {
                    dragging = true;
                    json!({"type": "computer.drag", "button": rng.pick(&["left", "right"])})
                }
                42..=51 => json!({"type": "computer.scroll", "dx": (rng.below(31) - 15) * 40,
                                  "dy": (rng.below(31) - 15) * 40 + if rng.chance(50) { 0 } else { 120 }}),
                52..=67 => json!({"type": "computer.press", "key": rng.pick(&PRESSES)}),
                68..=71 => json!({"type": "computer.press", "character": rng.pick(&CHARACTERS)}),
                72..=78 => json!({"type": "computer.text", "text": rng.pick(&TEXTS)}),
                79..=84 => json!({"type": "computer.hold", "key": rng.pick(&HOLDS)}),
                85..=91 => json!({"type": "computer.release"}),
                _ => json!({"type": "computer.sleep", "ms": rng.below(31)}),
            }
        };
        steps.push(command);
    }
    if dragging {
        steps.push(json!({"type": "computer.release"}));
    }
    steps.push(json!({"type": "computer.release"}));
    steps
}

fn fixture(seed: u64) -> Value {
    let mut rng = Rng(seed.wrapping_mul(0x9e37_79b9_7f4a_7c15) | 1);
    let (origin, points, scale, frame) = GEOMETRIES[(seed as usize) % GEOMETRIES.len()];
    let commands = steps(&mut rng, frame, 40);
    json!({
        "seed": seed,
        "geometry": {"origin": origin, "points": points, "scale": scale, "frame": frame},
        "steps": commands.into_iter().map(|command| json!({"command": command})).collect::<Vec<_>>(),
    })
}

const SEEDS: [u64; 8] = [1, 2, 3, 4, 5, 6, 7, 8];

/// Hand-picked steps for the held-input rules (core/src/commands/held.rs),
/// which the random seeds reach only by chance: `rules-held.json`.
fn held_rules() -> Value {
    let press = |key: &str| json!({"type": "computer.press", "key": key});
    let hotkey = |key: &str| json!({"type": "computer.hotkey", "key": key});
    let hold = |key: &str| json!({"type": "computer.hold", "key": key});
    let release = json!({"type": "computer.release"});
    // A refused command releases everything held (macOS `RealtimeInput.reset`), so holds are repeated.
    let commands = vec![
        json!({"type": "computer.move", "x": {"absolute": 400}, "y": {"absolute": 300}}),
        hold("cmd"),
        press("cmd"),                                      // its own key is held: refused
        hold("cmd"),
        hold("cmd"),                                       // refused
        hold("cmd"),
        press("ctrl"),                                     // accepted; on Windows ctrl is down already
        press("cmd+c"),                                    // cmd stays down
        json!({"type": "computer.text", "text": "hi"}),    // text while a key is held: refused
        hold("shift"),
        hotkey("cmd+v"),                                   // hotkey while holding: refused
        hold("shift"),
        press("!"),                                        // shift stays down
        json!({"type": "computer.press", "character": "A"}),
        press("shift+tab"),
        release.clone(),
        json!({"type": "computer.drag", "button": "left"}),
        press("cmd+c"),                                    // a press while dragging is fine
        json!({"type": "computer.text", "text": "ok"}),    // and so is text
        hotkey("cmd+c"),                                   // hotkey while dragging: refused
        hotkey("cmd+a"),                                   // nothing held: accepted
        hold("a"),
        press("cmd+a"),                                    // its key is held: refused
        hold("option"),
        press("option+left"),
        release,
    ];
    json!({
        "seed": "held",
        "geometry": {"origin": [0, 0], "points": [1920, 1080], "scale": 1.0, "frame": [1600, 900]},
        "steps": commands.into_iter().map(|command| json!({"command": command})).collect::<Vec<_>>(),
    })
}

#[test]
fn fixtures_are_current_and_parse() {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/equivalence");
    let regenerate = std::env::var_os("SKYDIVE_REGENERATE").is_some();
    let fixtures = SEEDS.iter().map(|&seed| (format!("seed-{seed}.json"), fixture(seed)));
    for (file, fixture) in fixtures.chain([("rules-held.json".to_owned(), held_rules())]) {
        let seed = &file;
        for (index, step) in fixture["steps"].as_array().unwrap().iter().enumerate() {
            let update = json!({"op": "ready", "command_id": format!("s{index}"), "command": step["command"]});
            let parsed = call(None, &json!({"op": "parse", "update": update}));
            assert!(parsed.get("ok").is_some_and(|ok| !ok.is_null()), "seed {seed} step {index}: {parsed}");
        }
        let path = directory.join(&file);
        let text = serde_json::to_string_pretty(&fixture).unwrap() + "\n";
        if regenerate {
            fs::create_dir_all(&directory).unwrap();
            fs::write(&path, &text).unwrap();
        } else {
            let committed = fs::read_to_string(&path)
                .unwrap_or_else(|_| panic!("{} missing; run SKYDIVE_REGENERATE=1 cargo test", path.display()));
            assert_eq!(committed, text, "{} is stale; run SKYDIVE_REGENERATE=1 cargo test", path.display());
        }
    }
}
