use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;

use SkydiveCore::ffi_cursor::{
    SkydiveCursorDot, SkydiveCursorElement, SkydiveCursorFrame, skydive_cursor_arrow, skydive_cursor_create,
    skydive_cursor_destroy, skydive_cursor_event, skydive_cursor_frame, skydive_cursor_trail,
};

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

fn play(reduced: bool) -> (u32, u32) {
    let cursor = skydive_cursor_create(100.0, 100.0, 1.0);
    let mut frame = SkydiveCursorFrame::default();
    let mut trail = [SkydiveCursorDot::default(); 64];
    let mut ripples = [SkydiveCursorDot::default(); 64];
    let mut elements = [SkydiveCursorElement::default(); 512];
    let (mut longest, mut rings) = (0, 0);
    let mut x = 100.0;
    let before = ALLOCATIONS.with(Cell::get);
    for step in 0..2000 {
        let now = 1.0 + step as f64 * 0.008;
        let kind = [0, 1, 3, 1, 3, 0, 1, 2, 2, 2, 2, 2, 2, 3][step % 14];
        if kind == 0 || kind == 2 {
            x = 100.0 + (step % 60) as f64 * 20.0;
        }
        unsafe {
            skydive_cursor_event(cursor, kind, x, 100.0, now, reduced);
            assert!(skydive_cursor_frame(cursor, now + 0.004, &mut frame, trail.as_mut_ptr(), 64, ripples.as_mut_ptr(), 64));
            skydive_cursor_arrow(&frame, 30.0, 0.0, elements.as_mut_ptr(), 512);
            skydive_cursor_trail(&frame, trail.as_ptr(), 0.0, elements.as_mut_ptr(), 512);
        }
        longest = longest.max(frame.trail);
        rings = rings.max(frame.ripples);
    }
    let after = ALLOCATIONS.with(Cell::get);
    assert_eq!(after - before, 0);
    unsafe { skydive_cursor_destroy(cursor) };
    (longest, rings)
}

#[test]
fn frames_and_events_write_into_the_buffers_of_the_caller() {
    let (longest, rings) = play(false);
    assert!(longest > 8 && rings > 1, "the loop drew {longest} trail points and {rings} rings");
}

#[test]
fn reduced_motion_restarts_in_the_same_buffers() {
    assert_eq!(play(true), (0, 0));
}
