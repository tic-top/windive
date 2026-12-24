use std::ffi::{CStr, CString};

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

const WIDTH: u32 = 400;
const HEIGHT: u32 = 300;

struct Board(*mut SkydiveAnnotations);

impl Drop for Board {
    fn drop(&mut self) {
        unsafe { skydive_annotations_free(self.0) };
    }
}

impl Board {
    fn new() -> Board {
        Board(skydive_annotations_new())
    }

    fn call(&self, request: Value) -> Value {
        let request = CString::new(request.to_string()).unwrap();
        unsafe {
            let raw = skydive_annotations_call(self.0, request.as_ptr());
            let reply = serde_json::from_str(CStr::from_ptr(raw).to_str().unwrap()).unwrap();
            skydive_string_free(raw);
            reply
        }
    }

    fn ink(&self, mut fields: Value) -> Mark {
        fields["type"] = json!("computer.ink");
        let reply = self.call(json!({
            "op": "perform", "command": {"type": "computer.ink", "fields": fields},
            "frame": {"width": WIDTH, "height": HEIGHT, "bounds": [0, 0, WIDTH, HEIGHT]},
        }));
        let effects = reply["ok"]["effects"].as_array().unwrap_or_else(|| panic!("{reply}"));
        let key = effects.iter().find_map(|effect| effect["add"]["key"].as_u64()).unwrap_or(0);
        Mark { stroke: unsafe { skydive_ink_stroke(self.0, 0, key) } }
    }

    fn play(&self, now: f64) -> bool {
        let (mut progress, mut playing) = ([SkydiveInkProgress::default(); 8], false);
        unsafe { skydive_ink_frame(self.0, 0, now, progress.as_mut_ptr(), 8, &mut playing) };
        playing
    }

    fn drain(&self, mut now: f64) -> f64 {
        while self.play(now) {
            now += 1.0 / 60.0;
        }
        now
    }
}

struct Mark {
    stroke: *const SkydiveInkStroke,
}

impl Drop for Mark {
    fn drop(&mut self) {
        unsafe { skydive_ink_stroke_free(self.stroke) };
    }
}

struct Sheet {
    patch: SkydiveInkPatch,
    cells: Vec<u8>,
}

impl Mark {
    fn sheet(&self, scale: f64) -> Sheet {
        let mut patch = SkydiveInkPatch::default();
        let area = Rect::new(0.0, 0.0, f64::from(WIDTH), f64::from(HEIGHT));
        assert!(unsafe { skydive_ink_patch(self.stroke, area, scale, &mut patch) });
        Sheet { patch, cells: vec![0; patch.bytes()] }
    }

    fn brush(&self, sheet: &mut Sheet, whole: bool) -> bool {
        let Sheet { patch, cells } = sheet;
        unsafe { skydive_ink_brush(self.stroke, whole, patch, cells.as_mut_ptr(), cells.len()) }
    }

    fn painted(&self, whole: bool) -> Vec<u8> {
        let mut sheet = self.sheet(1.0);
        self.brush(&mut sheet, whole);
        let mut page = vec![0; (WIDTH * HEIGHT * 4) as usize];
        sheet.lay(&mut page, false);
        page
    }
}

impl Sheet {
    fn lay(&self, page: &mut [u8], erase: bool) {
        let into = SkydiveInkPixels {
            pixels: page.as_mut_ptr(),
            stride: WIDTH as usize * 4,
            x: 0,
            y: 0,
            width: WIDTH,
            height: HEIGHT,
        };
        unsafe { skydive_ink_lay(&self.patch, self.cells.as_ptr(), self.cells.len(), into, erase) };
    }
}

fn alpha(page: &[u8], x: u32, y: u32) -> u8 {
    page[((y * WIDTH + x) * 4 + 3) as usize]
}

fn wave() -> Value {
    json!((0..12).map(|index| format!("{},{}", 20 + index * 30, 60 + index % 2 * 160)).collect::<Vec<_>>())
}

#[test]
fn a_stroke_painted_frame_by_frame_equals_one_painted_at_once() {
    for (tool, color, cell) in [("pen", "black", 1), ("bg", "#ff0000", 8), ("eraser", "black", 2)] {
        let board = Board::new();
        let mark = if tool == "bg" {
            board.ink(json!({"tool": "bg", "gesture": "move", "points": ["5,5"]}));
            board.ink(json!({"tool": "bg", "gesture": "down", "points": []}));
            board.ink(json!({"tool": "bg", "gesture": "move", "points": wave()}))
        } else {
            board.ink(json!({"tool": tool, "color": color, "size": 14, "points": wave()}))
        };
        let mut kept = mark.sheet(2.0);
        assert_eq!(kept.patch.cell, cell);
        let (mut now, mut frames, mut open) = (1.0, 0, true);
        while board.play(now) {
            assert!(open);
            now += 1.0 / 60.0;
            open = mark.brush(&mut kept, false);
            frames += 1;
            let mut fresh = mark.sheet(2.0);
            mark.brush(&mut fresh, false);
            assert!(fresh.cells == kept.cells, "{tool} frame {frames}");
        }
        assert!(!mark.brush(&mut kept, false));
        let mut whole = mark.sheet(2.0);
        assert!(!mark.brush(&mut whole, true));
        assert!(whole.cells == kept.cells && kept.cells.iter().any(|cell| *cell != 0) && frames > 8, "{tool}");
    }
}

#[test]
fn a_held_pen_spreads_until_the_ink_is_saturated_or_it_is_lifted() {
    let board = Board::new();
    let mark = board.ink(json!({"tool": "pen", "gesture": "hold", "size": 40, "points": ["50,50"]}));
    assert!(mark.painted(false).iter().all(|value| *value == 0));
    board.play(1.0);
    board.play(1.0 + 1.0 / 60.0);
    let early = mark.painted(false);
    let rested = board.drain(1.0 + 2.0 / 60.0);
    let late = mark.painted(false);
    assert!((2.0..2.6).contains(&rested), "{rested}");
    let seen = [&early, &late].map(|page| [50, 56, 58, 60, 62, 64, 66, 68].map(|x| alpha(page, x, 50)));
    assert!(seen[0][0] < 240 && seen[1][0] >= 250, "{seen:?}");
    assert!(seen[0][4] == 0 && seen[1][4] > 0, "{seen:?}");

    let lifted = Board::new();
    lifted.ink(json!({"tool": "pen", "gesture": "hold", "points": ["50,50", "60,50"]}));
    lifted.play(1.0);
    lifted.play(1.05);
    lifted.play(1.1);
    assert!(lifted.play(1.15));
    lifted.ink(json!({"tool": "pen", "gesture": "lift", "points": []}));
    assert!(!lifted.play(1.2));
}

#[test]
fn a_held_stroke_continues_without_a_gap_or_a_dark_joint() {
    for (joint, lightest) in [("100.5,100", 153), ("100,100", 128)] {
        let board = Board::new();
        board.ink(json!({"tool": "bg", "gesture": "move", "points": ["20,100"]}));
        board.ink(json!({"tool": "bg", "gesture": "down", "points": []}));
        let first = board.ink(json!({"tool": "bg", "gesture": "move", "points": [joint]}));
        let second = board.ink(json!({"tool": "bg", "gesture": "move", "points": ["180,100"]}));
        board.drain(1.0);
        let mut page = vec![0; (WIDTH * HEIGHT * 4) as usize];
        for mark in [&first, &second] {
            let mut sheet = mark.sheet(1.0);
            mark.brush(&mut sheet, false);
            sheet.lay(&mut page, false);
        }
        assert!((22..178).filter(|x| *x != 100).all(|x| alpha(&page, x, 100) == 153), "{joint}");
        assert!((lightest..=153).contains(&alpha(&page, 100, 100)), "{joint}");
    }

    let pen = Board::new();
    let marks = [
        pen.ink(json!({"tool": "pen", "gesture": "hold", "size": 60, "points": ["20,100", "100,100"]})),
        pen.ink(json!({"tool": "pen", "gesture": "lift", "points": ["180,100"]})),
    ];
    pen.drain(1.0);
    let pages = marks.each_ref().map(|mark| mark.painted(false));
    let strongest = |x| pages.iter().map(|page| alpha(page, x, 100)).max().unwrap_or(0);
    assert!((22..170).all(|x| strongest(x) > 200));
}

#[test]
fn a_stopped_stroke_is_cut_where_it_was_and_an_unplayed_one_is_drawn_whole_for_a_copy() {
    let board = Board::new();
    let mark = board.ink(json!({"tool": "pen", "size": 40, "points": ["20,100", "380,100"]}));
    let whole = mark.painted(true);
    assert!(alpha(&whole, 30, 100) > 200 && alpha(&whole, 360, 100) > 0);
    for frame in 0..6 {
        board.play(1.0 + f64::from(frame) / 60.0);
    }
    let shown = mark.painted(false);
    assert!(alpha(&shown, 100, 100) > 200 && alpha(&shown, 300, 100) == 0);
    board.call(json!({"op": "pause"}));
    assert!(mark.painted(true) == shown);

    let finished = Board::new();
    let mark = finished.ink(json!({"tool": "pen", "size": 40, "points": ["20,100", "380,100"]}));
    finished.play(1.0);
    finished.play(1.02);
    finished.call(json!({"op": "completeTask"}));
    assert!(alpha(&mark.painted(false), 340, 100) > 0);
}

#[test]
fn an_eraser_clears_what_its_flat_edge_covers() {
    let board = Board::new();
    let mark = board.ink(json!({"tool": "eraser", "size": 20, "points": ["100,100", "200,100"]}));
    board.drain(1.0);
    let mut sheet = mark.sheet(1.0);
    mark.brush(&mut sheet, false);
    let mut page = vec![255; (WIDTH * HEIGHT * 4) as usize];
    sheet.lay(&mut page, true);
    assert_eq!([alpha(&page, 150, 100), alpha(&page, 150, 91), alpha(&page, 150, 88)], [0, 0, 255]);
    assert_eq!([alpha(&page, 97, 100), alpha(&page, 202, 100)], [255, 255]);
}
