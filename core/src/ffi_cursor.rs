use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;

use crate::cursor::follow::Follower;
use crate::cursor::motion::{Frame, Node, Ripple, Sample, SampleKind, TRAIL_LIMIT};
use crate::cursor::outline::{self, Affine, Element, Look};
use crate::cursor::{List, Vector};

pub struct SkydiveCursor {
    follower: Follower,
    poisoned: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveCursorSample {
    pub x: f64,
    pub y: f64,
    pub timestamp: u64,
    pub duration: f64,
    pub kind: u8,
    pub timed: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveCursorFrame {
    pub x: f64,
    pub y: f64,
    pub opacity: f64,
    pub morph: f64,
    pub press: f64,
    pub scale: f64,
    pub stretch: f64,
    pub axis_x: f64,
    pub axis_y: f64,
    pub tucked: f64,
    pub trail: u32,
    pub ripples: u32,
    pub animating: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveCursorDot {
    pub x: f64,
    pub y: f64,
    pub value: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveCursorElement {
    pub kind: u32,
    pub points: [f64; 6],
}

impl From<Element> for SkydiveCursorElement {
    fn from(element: Element) -> Self {
        match element {
            Element::Move(point) => Self { kind: 0, points: [point.x, point.y, 0.0, 0.0, 0.0, 0.0] },
            Element::Line(point) => Self { kind: 1, points: [point.x, point.y, 0.0, 0.0, 0.0, 0.0] },
            Element::Cubic(first, second, end) => {
                Self { kind: 2, points: [first.x, first.y, second.x, second.y, end.x, end.y] }
            }
            Element::Close => Self { kind: 3, points: [0.0; 6] },
        }
    }
}

impl SkydiveCursor {
    pub(crate) fn boxed(follower: Follower) -> *mut Self {
        Box::into_raw(Box::new(Self { follower, poisoned: false }))
    }
}

impl SkydiveCursorSample {
    fn decoded(&self) -> Option<Sample> {
        Some(Sample {
            point: finite(self.x, self.y)?,
            timestamp: self.timestamp,
            kind: decoded_kind(self.kind)?,
            duration: self.timed.then_some(self.duration).filter(|duration| duration.is_finite()),
        })
    }
}

impl SkydiveCursorFrame {
    fn decoded(&self) -> Frame {
        Frame {
            position: Vector { x: self.x, y: self.y },
            opacity: self.opacity,
            is_animating: self.animating,
            morph: self.morph,
            press: self.press,
            scale: self.scale,
            stretch: self.stretch,
            axis: Vector { x: self.axis_x, y: self.axis_y },
            tucked: self.tucked,
            ..Frame::default()
        }
    }
}

fn decoded_kind(kind: u8) -> Option<SampleKind> {
    match kind {
        0 => Some(SampleKind::Move),
        1 => Some(SampleKind::Down),
        2 => Some(SampleKind::Drag),
        3 => Some(SampleKind::Up),
        _ => None,
    }
}

pub(crate) fn finite(x: f64, y: f64) -> Option<Vector> {
    (x.is_finite() && y.is_finite()).then_some(Vector { x, y })
}

pub(crate) fn guarded<T: Default>(handle: *mut SkydiveCursor, call: impl FnOnce(&mut Follower) -> T) -> T {
    let Some(handle) = (unsafe { handle.as_mut() }).filter(|handle| !handle.poisoned) else { return T::default() };
    catch_unwind(AssertUnwindSafe(|| call(&mut handle.follower))).unwrap_or_else(|_| {
        handle.poisoned = true;
        T::default()
    })
}

unsafe fn read<'a, T>(items: *const T, count: u32) -> &'a [T] {
    if items.is_null() || count == 0 { &[] } else { unsafe { slice::from_raw_parts(items, count as usize) } }
}

unsafe fn write<T: Copy, U: From<T>>(out: *mut U, capacity: u32, fill: impl FnOnce(&mut dyn FnMut(T))) -> u32 {
    let mut count = 0;
    fill(&mut |item| {
        if !out.is_null() && count < capacity {
            unsafe { *out.add(count as usize) = item.into() };
            count += 1;
        }
    });
    count
}

unsafe fn copy<T: Copy, U: From<T>>(items: &[T], out: *mut U, capacity: u32) -> u32 {
    unsafe { write(out, capacity, |put| items.iter().copied().for_each(put)) }
}

impl From<Node> for SkydiveCursorDot {
    fn from(node: Node) -> Self {
        Self { x: node.point.x, y: node.point.y, value: node.radius }
    }
}

impl From<Ripple> for SkydiveCursorDot {
    fn from(ripple: Ripple) -> Self {
        Self { x: ripple.point.x, y: ripple.point.y, value: ripple.progress }
    }
}

pub(crate) unsafe fn encoded(
    frame: &Frame,
    trail: *mut SkydiveCursorDot,
    trail_capacity: u32,
    ripples: *mut SkydiveCursorDot,
    ripple_capacity: u32,
) -> SkydiveCursorFrame {
    SkydiveCursorFrame {
        x: frame.position.x,
        y: frame.position.y,
        opacity: frame.opacity,
        morph: frame.morph,
        press: frame.press,
        scale: frame.scale,
        stretch: frame.stretch,
        axis_x: frame.axis.x,
        axis_y: frame.axis.y,
        tucked: frame.tucked,
        trail: unsafe { copy(&frame.trail, trail, trail_capacity) },
        ripples: unsafe { copy(&frame.ripples, ripples, ripple_capacity) },
        animating: frame.is_animating,
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_create(x: f64, y: f64, now: f64) -> *mut SkydiveCursor {
    let Some(point) = finite(x, y).filter(|_| now.is_finite()) else { return std::ptr::null_mut() };
    SkydiveCursor::boxed(Follower::new(point, now))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_destroy(handle: *mut SkydiveCursor) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_width(handle: *mut SkydiveCursor, width: f64) {
    if width.is_finite() {
        guarded(handle, |follower| follower.motion.set_display_width(width));
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_reduce(handle: *mut SkydiveCursor, reduced: bool, now: f64) {
    if now.is_finite() {
        guarded(handle, |follower| follower.motion.set_reduced(reduced, now));
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_update(
    handle: *mut SkydiveCursor,
    x: f64,
    y: f64,
    now: f64,
    held: bool,
    reduced: bool,
    samples: *const SkydiveCursorSample,
    count: u32,
    from: *const f64,
) -> bool {
    let Some(point) = finite(x, y).filter(|_| now.is_finite()) else { return false };
    let samples = unsafe { read(samples, count) };
    let from = unsafe { from.cast::<[f64; 2]>().as_ref() }.and_then(|[x, y]| finite(*x, *y));
    guarded(handle, |follower| {
        let samples: Vec<Sample> = samples.iter().filter_map(SkydiveCursorSample::decoded).collect();
        follower.motion.update(point, now, held, &samples, reduced, from)
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_event(
    handle: *mut SkydiveCursor,
    kind: u8,
    x: f64,
    y: f64,
    now: f64,
    reduced: bool,
) -> bool {
    let Some((kind, point)) = decoded_kind(kind).zip(finite(x, y)).filter(|_| now.is_finite()) else { return false };
    guarded(handle, |follower| follower.event(kind, point, now, reduced))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_travel(
    handle: *mut SkydiveCursor,
    from_x: f64,
    from_y: f64,
    to_x: f64,
    to_y: f64,
    duration: f64,
    now: f64,
    reduced: bool,
) -> bool {
    let Some((from, to)) = finite(from_x, from_y).zip(finite(to_x, to_y)) else { return false };
    if !now.is_finite() || !duration.is_finite() {
        return false;
    }
    guarded(handle, |follower| follower.travel(from, to, duration, now, reduced))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_frame(
    handle: *mut SkydiveCursor,
    now: f64,
    out: *mut SkydiveCursorFrame,
    trail: *mut SkydiveCursorDot,
    trail_capacity: u32,
    ripples: *mut SkydiveCursorDot,
    ripple_capacity: u32,
) -> bool {
    if out.is_null() || !now.is_finite() {
        return false;
    }
    guarded(handle, |follower| {
        let frame = follower.motion.frame(now);
        unsafe { *out = encoded(&frame, trail, trail_capacity, ripples, ripple_capacity) };
        true
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_arrow(
    frame: *const SkydiveCursorFrame,
    degrees: f64,
    inset: f64,
    out: *mut SkydiveCursorElement,
    capacity: u32,
) -> u32 {
    let Some(frame) = (unsafe { frame.as_ref() }) else { return 0 };
    unsafe { write(out, capacity, |put| outline::arrow(&frame.decoded(), degrees, inset, put)) }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_trail(
    frame: *const SkydiveCursorFrame,
    trail: *const SkydiveCursorDot,
    inset: f64,
    out: *mut SkydiveCursorElement,
    capacity: u32,
) -> u32 {
    let Some(frame) = (unsafe { frame.as_ref() }) else { return 0 };
    let nodes: List<Node, TRAIL_LIMIT> = unsafe { read(trail, frame.trail) }
        .iter()
        .map(|dot| Node { point: Vector { x: dot.x, y: dot.y }, radius: dot.value })
        .collect();
    unsafe { write(out, capacity, |put| outline::trail(&nodes, frame.scale, inset, put)) }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_ring(progress: f64) -> SkydiveCursorRing {
    let (radius, line, opacity) = outline::ring(progress);
    SkydiveCursorRing { radius, line, opacity }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveCursorRing {
    pub radius: f64,
    pub line: f64,
    pub opacity: f64,
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_look() -> Look {
    outline::LOOK
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_squash(press: f64, stretch: f64, x: f64, y: f64) -> Affine {
    outline::squash(press, stretch, Vector { x, y })
}
