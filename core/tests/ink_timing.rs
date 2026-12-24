use std::ffi::{CStr, CString};
use std::time::Instant;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_annotations::{
    SkydiveAnnotations, skydive_annotations_call, skydive_annotations_free, skydive_annotations_new,
};
use SkydiveCore::ffi_ink::{SkydiveInkProgress, skydive_ink_frame};
use SkydiveCore::ffi_ink_brush::{
    SkydiveInkPatch, SkydiveInkPixels, SkydiveInkStroke, skydive_ink_brush, skydive_ink_lay, skydive_ink_patch,
    skydive_ink_stroke, skydive_ink_stroke_free,
};
use SkydiveCore::inspection::geometry::Rect;
use serde_json::{Value, json};

const SCREEN: (u32, u32) = (2560, 1600);
const FRAME: f64 = 1.0 / 60.0;

struct Board(*mut SkydiveAnnotations);

impl Drop for Board {
    fn drop(&mut self) {
        unsafe { skydive_annotations_free(self.0) };
    }
}

struct Stroke(*const SkydiveInkStroke);

impl Drop for Stroke {
    fn drop(&mut self) {
        unsafe { skydive_ink_stroke_free(self.0) };
    }
}

struct Sheet {
    patch: SkydiveInkPatch,
    cells: Vec<u8>,
}

impl Board {
    fn call(&self, request: Value) -> Value {
        let request = CString::new(request.to_string()).unwrap();
        unsafe {
            let raw = skydive_annotations_call(self.0, request.as_ptr());
            let reply = serde_json::from_str(CStr::from_ptr(raw).to_str().unwrap()).unwrap();
            skydive_string_free(raw);
            reply
        }
    }

    fn draw(&self, kind: &str, fields: Value) -> Option<u64> {
        let reply = self.call(json!({
            "op": "perform", "command": {"type": kind, "fields": fields},
            "frame": {"width": 640, "height": 480, "bounds": [0, 0, SCREEN.0, SCREEN.1]},
        }));
        let effects = reply["ok"]["effects"].as_array().unwrap_or_else(|| panic!("{reply}"));
        effects.iter().find_map(|effect| effect["add"]["key"].as_u64())
    }

    fn play(&self, now: f64) -> bool {
        let (mut progress, mut playing) = ([SkydiveInkProgress::default(); 8], false);
        unsafe { skydive_ink_frame(self.0, 0, now, progress.as_mut_ptr(), 8, &mut playing) };
        playing
    }

    fn drain(&self, mut now: f64) -> f64 {
        while self.play(now) {
            now += FRAME;
        }
        now
    }

    fn dirty(&self) -> (i32, i32, i32, i32) {
        let plan = self.call(json!({"op": "plan", "surface": null, "fresh": false}));
        let side = |index: usize| plan["ok"]["dirty"][index].as_f64().unwrap() as i32;
        (side(0), side(1), side(2), side(3))
    }

    fn stroke(&self, key: u64) -> Option<Stroke> {
        let stroke = unsafe { skydive_ink_stroke(self.0, 0, key) };
        (!stroke.is_null()).then_some(Stroke(stroke))
    }

    fn busy(&self, count: usize) -> (Vec<u64>, f64) {
        let mut keys = Vec::new();
        for index in 0..count - 1 {
            let (x, y) = (index * 37 % 520, index * 53 % 420);
            let key = match index % 4 {
                0 => self.draw(
                    "computer.ink",
                    json!({"tool": "text1", "points": [format!("{x},{y}")], "size": 9,
                                                      "text": format!("Note {index} keeps a few words on the screen")}),
                ),
                1 => self.draw(
                    "computer.rect",
                    json!({"from": [x, y], "to": [x + 60, y + 30],
                                                       "drawing_id": format!("rect{index}")}),
                ),
                _ => {
                    let tool = if index == ((count / 2) | 2) { "eraser" } else { "pen" };
                    let points: Vec<String> = (0..16).map(|i| format!("{},{}", x + i * 6, y + i % 2 * 18)).collect();
                    self.draw("computer.ink", json!({"tool": tool, "size": 3, "points": points}))
                }
            };
            keys.extend(key);
        }
        let now = self.drain(1.0);
        let points: Vec<String> =
            (0..9).map(|i| format!("{},{}", 20 + i * 70, if i % 2 == 0 { 60 } else { 400 })).collect();
        keys.extend(self.draw("computer.ink", json!({"tool": "eraser", "size": 20, "points": points})));
        (keys, now)
    }
}

impl Stroke {
    fn sheet(&self) -> Option<Sheet> {
        let mut patch = SkydiveInkPatch::default();
        let area = Rect::new(0.0, 0.0, f64::from(SCREEN.0), f64::from(SCREEN.1));
        unsafe { skydive_ink_patch(self.0, area, 1.0, &mut patch) }
            .then(|| Sheet { patch, cells: vec![0; patch.bytes()] })
    }

    fn brush(&self, sheet: &mut Sheet, whole: bool) -> bool {
        unsafe { skydive_ink_brush(self.0, whole, &mut sheet.patch, sheet.cells.as_mut_ptr(), sheet.cells.len()) }
    }
}

impl Sheet {
    fn lay(&self, page: &mut [u8], stride: usize, at: (i32, i32, i32, i32), erase: bool) {
        let into = SkydiveInkPixels {
            pixels: page.as_mut_ptr(),
            stride,
            x: at.0,
            y: at.1,
            width: at.2 as u32,
            height: at.3 as u32,
        };
        unsafe { skydive_ink_lay(&self.patch, self.cells.as_ptr(), self.cells.len(), into, erase) };
    }

    fn shown(&self, dirty: (i32, i32, i32, i32)) -> Option<(i32, i32, i32, i32)> {
        let patch = &self.patch;
        let left = dirty.0.max(patch.x);
        let top = dirty.1.max(patch.y);
        let right = (dirty.0 + dirty.2).min(patch.x + patch.width as i32);
        let bottom = (dirty.1 + dirty.3).min(patch.y + patch.height as i32);
        (left < right && top < bottom).then_some((left, top, right - left, bottom - top))
    }
}

fn milliseconds(times: &mut [f64]) -> String {
    times.sort_by(f64::total_cmp);
    let at = |part: usize| times[(times.len() * part / 100).min(times.len() - 1)];
    format!(
        "best {:.2} ms, median {:.2} ms, p95 {:.2} ms, worst {:.2} ms, {} frames",
        at(0),
        at(50),
        at(95),
        at(100),
        times.len()
    )
}

fn hash(bytes: &[u8]) -> u64 {
    bytes.iter().fold(0xcbf2_9ce4_8422_2325, |hash, byte| (hash ^ u64::from(*byte)).wrapping_mul(0x0100_0000_01b3))
}

fn long_stroke(tool: &str, step: usize) -> (u64, [Vec<f64>; 3], (u32, u32)) {
    let board = Board(skydive_annotations_new());
    let (_, mut now) = board.busy(1024);
    now = board.drain(now);
    if tool == "bg" {
        board.draw("computer.ink", json!({"tool": tool, "gesture": "move", "points": ["2,2"]}));
        board.draw("computer.ink", json!({"tool": tool, "gesture": "down", "size": 12, "points": []}));
    } else {
        board.draw("computer.ink", json!({"tool": tool, "size": 12, "points": ["2,2"]}));
    }
    now = board.drain(now);
    let points: Vec<String> =
        (0..2048).map(|i| format!("{},{}", 8 + i % 128 * step % 620, 8 + i * 460 / 2048)).collect();
    let gesture = if tool == "bg" { "move" } else { "stroke" };
    let key = board.draw("computer.ink", json!({"tool": tool, "gesture": gesture, "points": points})).unwrap();
    let stroke = board.stroke(key).unwrap();
    let mut sheet = stroke.sheet().unwrap();
    let stride = SCREEN.0 as usize * 4;
    let mut page = vec![0u8; stride * SCREEN.1 as usize];
    board.dirty();
    let (mut totals, mut paints, mut lays) = (Vec::new(), Vec::new(), Vec::new());
    let mut playing = true;
    while playing {
        let started = Instant::now();
        playing = board.play(now);
        let dirty = board.dirty();
        let painting = Instant::now();
        stroke.brush(&mut sheet, false);
        let laying = Instant::now();
        if let Some(shown) = sheet.shown(dirty) {
            if tool == "eraser" {
                sheet.lay(&mut page[shown.1 as usize * stride + shown.0 as usize * 4..], stride, shown, true);
            } else {
                let mut image = vec![0u8; shown.2 as usize * shown.3 as usize * 4];
                sheet.lay(&mut image, shown.2 as usize * 4, shown, false);
                page[0] ^= image[0];
            }
        }
        let done = Instant::now();
        totals.push((done - started).as_secs_f64() * 1000.0);
        paints.push((laying - painting).as_secs_f64() * 1000.0);
        lays.push((done - laying).as_secs_f64() * 1000.0);
        now += FRAME;
    }
    (hash(&sheet.cells), [totals, paints, lays], (sheet.patch.width, sheet.patch.height))
}

fn fastest(best: &mut [f64], times: Vec<f64>) {
    best.iter_mut().zip(times).for_each(|(best, time)| *best = best.min(time));
}

fn runs() -> usize {
    std::env::var("INK_RUNS").ok().and_then(|runs| runs.parse().ok()).unwrap_or(5)
}

#[test]
#[ignore]
fn long_strokes() {
    let mut hashes = Vec::new();
    let only = std::env::var("INK_ONLY").ok();
    for tool in ["pen", "bg", "eraser"] {
        for step in [4, 77] {
            if only.as_ref().is_some_and(|only| *only != format!("{tool}/{step}")) {
                continue;
            }
            let (cells, mut best, size) = long_stroke(tool, step);
            hashes.push(format!("{tool}/{step} {cells:016x}"));
            for _ in 1..runs() {
                let (_, times, _) = long_stroke(tool, step);
                best.iter_mut().zip(times).for_each(|(best, times)| fastest(best, times));
            }
            let [totals, paints, lays] = &mut best;
            println!(
                "INFO core ink frame 2048-point {tool}, step {step}, patch {}x{}: {}",
                size.0,
                size.1,
                milliseconds(totals)
            );
            println!("INFO   paint {}", milliseconds(paints));
            println!("INFO   lay   {}", milliseconds(lays));
        }
    }
    println!("INFO cells {}", hashes.join(", "));
}

#[test]
#[ignore]
fn full_redraw() {
    let board = Board(skydive_annotations_new());
    let (keys, now) = board.busy(1024);
    board.drain(now);
    let strokes: Vec<Stroke> = keys.iter().filter_map(|key| board.stroke(*key)).collect();
    let stride = SCREEN.0 as usize * 4;
    let mut page = vec![0u8; stride * SCREEN.1 as usize];
    let mut times = Vec::new();
    for _ in 0..runs() * 4 {
        page.fill(0);
        let started = Instant::now();
        for stroke in &strokes {
            let Some(mut sheet) = stroke.sheet() else { continue };
            stroke.brush(&mut sheet, true);
            if let Some(shown) = sheet.shown((0, 0, SCREEN.0 as i32, SCREEN.1 as i32)) {
                sheet.lay(&mut page[shown.1 as usize * stride + shown.0 as usize * 4..], stride, shown, false);
            }
        }
        times.push(started.elapsed().as_secs_f64() * 1000.0);
    }
    println!("INFO core redraw of {} strokes: {}", strokes.len(), milliseconds(&mut times));
    println!("INFO page {:016x}", hash(&page));
}
