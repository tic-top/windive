use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;
use std::ffi::CString;

use SkydiveCore::annotations::closing::Pointer;
use SkydiveCore::annotations::cursor::Sprite;
use SkydiveCore::annotations::platter::{Layout as Placed, Row};
use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_annotations::{
    SkydiveAnnotations, skydive_annotations_call, skydive_annotations_free, skydive_annotations_new,
};
use SkydiveCore::ffi_ink::{
    SkydiveInkHit, SkydiveInkPlan, SkydiveInkProgress, SkydiveInkWindow, skydive_ink_follow, skydive_ink_frame,
    skydive_ink_plan, skydive_ink_windows,
};
use SkydiveCore::ffi_ink_close::{skydive_ink_button_fade, skydive_ink_hover, skydive_ink_probed};
use SkydiveCore::ffi_ink_cursor::{
    SkydiveInkNote, SkydiveInkText, skydive_ink_cursor, skydive_ink_layout, skydive_ink_note, skydive_ink_rows,
};
use SkydiveCore::inspection::geometry::Rect;
use serde_json::{Value, json};

thread_local! {
    static ALLOCATIONS: Cell<usize> = const { Cell::new(0) };
}

struct Counting;

unsafe impl GlobalAlloc for Counting {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        let _ = ALLOCATIONS.try_with(|count| count.set(count.get() + 1));
        unsafe { System.alloc(layout) }
    }

    unsafe fn dealloc(&self, pointer: *mut u8, layout: Layout) {
        unsafe { System.dealloc(pointer, layout) }
    }
}

#[global_allocator]
static ALLOCATOR: Counting = Counting;

fn counted<T>(work: impl FnOnce() -> T) -> (usize, T) {
    let before = ALLOCATIONS.with(Cell::get);
    let result = work();
    (ALLOCATIONS.with(Cell::get) - before, result)
}

fn perform(handle: *mut SkydiveAnnotations, kind: &str, fields: Value) {
    let frame = json!({"width": 1280, "height": 720, "bounds": [0, 0, 1280, 720]});
    let request = json!({"op": "perform", "command": {"type": kind, "fields": fields}, "frame": frame}).to_string();
    unsafe { skydive_string_free(skydive_annotations_call(handle, CString::new(request).unwrap().as_ptr())) };
}

fn play(handle: *mut SkydiveAnnotations, frames: std::ops::Range<u32>) -> (usize, usize) {
    let mut progress = [SkydiveInkProgress::default(); 64];
    let mut playing = false;
    counted(|| {
        let mut lasted = 0;
        for frame in frames {
            let now = 1.0 + f64::from(frame) / 120.0;
            unsafe { skydive_ink_frame(handle, 0, now, progress.as_mut_ptr(), 64, &mut playing) };
            lasted += usize::from(playing);
        }
        lasted
    })
}

#[test]
fn strokes_play_in_reserved_memory() {
    let handle = skydive_annotations_new();
    for (row, gesture) in ["stroke", "stroke", "hold"].into_iter().enumerate() {
        let points: Vec<String> =
            (0..40).map(|x| format!("{},{}", 20 + x * 30, 100 + row * 40 + x % 2 * 200)).collect();
        perform(handle, "computer.ink", json!({"tool": "pen", "gesture": gesture, "points": points, "size": 6}));
    }
    let (allocations, lasted) = play(handle, 0..1200);
    assert!(lasted > 150, "{lasted} frames");
    assert_eq!(allocations, 0);
    unsafe { skydive_annotations_free(handle) };
}

#[test]
fn labels_are_written_and_laid_out_in_the_buffers_of_the_caller() {
    let handle = skydive_annotations_new();
    let mut keys = Vec::new();
    for row in 0..5 {
        let at = format!("200,{}", 60 + row * 120);
        perform(handle, "computer.ink", json!({"tool": "text1", "points": [at], "text": "written slowly", "size": 20}));
        keys.push(row + 1);
    }
    let (mut progress, mut playing) = ([SkydiveInkProgress::default(); 64], false);
    let (mut sprite, mut layout, mut plan) = (Sprite::default(), Placed::default(), SkydiveInkPlan::default());
    let (allocations, seen) = counted(|| {
        let mut seen = 0;
        for frame in 0..600 {
            let now = 1.0 + f64::from(frame) / 120.0;
            for key in &keys {
                let y = 60.0 + (*key as f64 - 1.0) * 120.0;
                let text = SkydiveInkText {
                    size: 20.0,
                    ascent: 19.0,
                    descent: 5.0,
                    line: 21.6,
                    x: 200.0,
                    y,
                    width: 1280.0,
                    height: 720.0,
                    platter: true,
                };
                let row =
                    |line: f64| Row { x: 200.0, baseline: y + 19.0 + line * 21.6, width: 130.0, ..Row::default() };
                let mut rows = [row(0.0), row(1.0), row(2.0)];
                unsafe {
                    let count = skydive_ink_rows(&text, rows.as_mut_ptr(), 3);
                    assert!(skydive_ink_layout(&text, rows.as_ptr(), count, 1, 40.0, 0.0, &mut layout));
                    let note = SkydiveInkNote { key: *key, text, layout, whole: layout.body, ..Default::default() };
                    skydive_ink_note(handle, 0, &note, now);
                }
            }
            unsafe {
                skydive_ink_frame(handle, 0, now, progress.as_mut_ptr(), 64, &mut playing);
                for index in 0..2 {
                    seen += usize::from(skydive_ink_cursor(handle, 0, index, now, &mut sprite));
                }
                skydive_ink_plan(handle, 0, false, &mut plan);
            }
        }
        seen
    });
    assert!(seen > 100, "{seen} cursors");
    assert_eq!(allocations, 0);
    unsafe { skydive_annotations_free(handle) };
}

#[test]
fn the_close_button_follows_the_pointer_without_allocating() {
    let handle = skydive_annotations_new();
    perform(handle, "computer.ink", json!({"tool": "pen", "points": ["600,400", "700,400"], "size": 8}));
    for x in [100, 400] {
        perform(handle, "computer.platter", json!({"from": [x, 100], "to": [x + 200, 200], "radius": 20}));
    }
    play(handle, 0..240);
    let windows = [SkydiveInkWindow { id: 7, rect: Rect::new(0.0, 0.0, 1280.0, 720.0), normal: true, covers: true }];
    let mut hits = [SkydiveInkHit::default(); 16];
    let asked = unsafe { skydive_ink_windows(handle, windows.as_ptr(), 1, 4.0, 0.0078125, hits.as_mut_ptr(), 16) };
    let answers = [true; 16];
    unsafe { skydive_ink_follow(handle, answers.as_ptr(), asked, 4.0) };
    let obstacles = [Rect::new(80.0, 80.0, 40.0, 40.0), Rect::new(580.0, 370.0, 30.0, 40.0)];
    let alpha = [255; 48 * 48];
    let mut shown = [0; 4];
    let mut sweep = |start: f64| {
        for step in 0..640 {
            let (now, x) = (start + f64::from(step) / 60.0, f64::from(step % 160) * 5.0);
            let y = if step % 320 < 160 { 150.0 } else { 400.0 };
            let visible = Rect::new(0.0, 25.0, 1280.0, 695.0);
            let pointer = Pointer { x, y, scale: 1.0, now, visible, ..Pointer::default() };
            let mut closer = unsafe { skydive_ink_hover(handle, pointer, obstacles.as_ptr(), 2) };
            if closer.probe != 0 {
                closer = unsafe { skydive_ink_probed(handle, alpha.as_ptr(), closer.columns * closer.rows) };
            }
            shown[closer.kind as usize] += usize::from(closer.visible);
            skydive_ink_button_fade(0.5, closer.visible, false, 0.05);
        }
    };
    sweep(5.0);
    let (allocations, ()) = counted(|| sweep(20.0));
    assert!(shown[1] + shown[2] > 0 && shown[3] > 0, "{shown:?}");
    assert_eq!(allocations, 0);
    unsafe { skydive_annotations_free(handle) };
}
