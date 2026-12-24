use std::panic::{AssertUnwindSafe, catch_unwind};

use crate::flight::swipe::{self, Axis, BEGAN, DockRoom, DockStep, DockSwipe, End, MAY_BEGIN, Room, Scroll, Source, Step, Swipe};

#[derive(Default)]
pub struct SkydiveSwipe {
    composer: Swipe,
    dock: DockSwipe,
    poisoned: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveSwipeStep {
    pub x: f64,
    pub y: f64,
    pub velocity_x: f64,
    pub velocity_y: f64,
    pub anchor: i32,
    pub axis: u8,
    pub end: u8,
    pub handled: bool,
    pub began: bool,
    pub follows: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveDockSwipeStep {
    pub x: f64,
    pub y: f64,
    pub velocity_x: f64,
    pub velocity_y: f64,
    pub kind: u8,
    pub released: bool,
    pub abandons: bool,
}

impl From<Step> for SkydiveSwipeStep {
    fn from(step: Step) -> Self {
        let (end, anchor) = match step.end {
            End::None => (0, 0),
            End::Cancelled => (1, 0),
            End::Placed(anchor) => (2, anchor as i32),
            End::Returned => (3, 0),
            End::Docked => (4, 0),
        };
        Self {
            x: step.x,
            y: step.y,
            velocity_x: step.velocity_x,
            velocity_y: step.velocity_y,
            anchor,
            axis: match step.axis {
                Axis::Horizontal => 0,
                Axis::Downward => 1,
                Axis::Undecided => 2,
            },
            end,
            handled: step.handled,
            began: step.began,
            follows: step.follows,
        }
    }
}

impl From<(bool, DockStep)> for SkydiveDockSwipeStep {
    fn from((abandons, step): (bool, DockStep)) -> Self {
        let plain = |kind| Self { kind, abandons, ..Self::default() };
        match step {
            DockStep::None => plain(0),
            DockStep::Compose => plain(1),
            DockStep::Open => plain(2),
            DockStep::Close => plain(3),
            DockStep::Pull { x, y, released } => {
                let (velocity_x, velocity_y) = released.unwrap_or_default();
                Self { x, y, velocity_x, velocity_y, released: released.is_some(), ..plain(4) }
            }
        }
    }
}

fn usable(event: &Scroll) -> bool {
    event.x.is_finite() && event.y.is_finite() && event.time.is_finite()
}

fn guarded<T: Default>(handle: *mut SkydiveSwipe, call: impl FnOnce(&mut SkydiveSwipe) -> T) -> T {
    let Some(handle) = (unsafe { handle.as_mut() }).filter(|handle| !handle.poisoned) else { return T::default() };
    catch_unwind(AssertUnwindSafe(|| call(handle))).unwrap_or_else(|_| {
        handle.poisoned = true;
        T::default()
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_swipe_create() -> *mut SkydiveSwipe {
    Box::into_raw(Box::default())
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_swipe_destroy(handle: *mut SkydiveSwipe) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_swipe_composer(
    handle: *mut SkydiveSwipe,
    event: *const Scroll,
    source: u8,
    room: *const Room,
) -> SkydiveSwipeStep {
    let source = match source {
        0 => Source::Scrollable,
        1 => Source::Composer,
        2 => Source::Dock,
        _ => return SkydiveSwipeStep::default(),
    };
    let (Some(event), Some(room)) = (unsafe { event.as_ref() }, unsafe { room.as_ref() }) else {
        return SkydiveSwipeStep::default();
    };
    if !usable(event) || !room.is_finite() {
        return SkydiveSwipeStep::default();
    }
    guarded(handle, |swipes| swipes.composer.scroll(event, source, room).into())
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_swipe_abandon(handle: *mut SkydiveSwipe) -> SkydiveSwipeStep {
    guarded(handle, |swipes| swipes.composer.abandon().into())
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_swipe_dock(
    handle: *mut SkydiveSwipe,
    event: *const Scroll,
    room: DockRoom,
) -> SkydiveDockSwipeStep {
    let Some(event) = unsafe { event.as_ref() }.filter(|event| usable(event)) else {
        return SkydiveDockSwipeStep::default();
    };
    guarded(handle, |swipes| {
        let (abandons, step) = swipes.dock.scroll(event, room);
        match step {
            DockStep::Compose if event.has(BEGAN | MAY_BEGIN) => (true, step).into(),
            DockStep::Compose if !swipes.composer.from_dock() => (abandons, DockStep::None).into(),
            _ => (abandons, step).into(),
        }
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_swipe_from_dock(handle: *mut SkydiveSwipe) -> bool {
    guarded(handle, |swipes| swipes.composer.from_dock())
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_swipe_docks(offset: f64, limit: f64, velocity: f64) -> bool {
    swipe::docks(offset, limit, velocity)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_swipe_lateral(room: *const Room, offset: f64) -> f64 {
    unsafe { room.as_ref() }.filter(|room| room.is_finite()).map_or(0.0, |room| room.lateral(offset))
}
