use std::panic::{AssertUnwindSafe, catch_unwind};

use crate::annotations::Step;
use crate::annotations::windows::Window;
use crate::ffi_annotations::SkydiveAnnotations;
use crate::inspection::geometry::Rect;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkProgress {
    pub key: u64,
    pub drawn: f64,
    pub length: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkStep {
    pub from: u32,
    pub until: u32,
    pub rebuild: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkPlan {
    pub shapes: SkydiveInkStep,
    pub ink: SkydiveInkStep,
    pub dirty: Rect,
    pub live: bool,
}

impl From<Step> for SkydiveInkStep {
    fn from(step: Step) -> Self {
        SkydiveInkStep { from: step.from, until: step.until, rebuild: step.rebuild }
    }
}

pub(crate) fn guarded<T: Default>(
    handle: *mut SkydiveAnnotations,
    call: impl FnOnce(&mut SkydiveAnnotations) -> T,
) -> T {
    let Some(handle) = (unsafe { handle.as_mut() }).filter(|handle| !handle.poisoned) else { return T::default() };
    catch_unwind(AssertUnwindSafe(|| call(handle))).unwrap_or_else(|_| {
        handle.poisoned = true;
        T::default()
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_plan(
    handle: *mut SkydiveAnnotations,
    surface: u64,
    fresh: bool,
    out: *mut SkydiveInkPlan,
) -> bool {
    if out.is_null() {
        return false;
    }
    let plan = guarded(handle, |handle| handle.board.plan((surface != 0).then_some(surface), fresh));
    let found = plan.is_some();
    let plan = plan.map_or_else(SkydiveInkPlan::default, |plan| SkydiveInkPlan {
        shapes: plan.shapes.into(),
        ink: plan.ink.into(),
        dirty: plan.dirty,
        live: plan.live,
    });
    unsafe { *out = plan };
    found
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_path(
    handle: *mut SkydiveAnnotations,
    surface: u64,
    key: u64,
    out: *mut f64,
    capacity: u32,
) -> u32 {
    if out.is_null() {
        return 0;
    }
    guarded(handle, |handle| {
        let mut count = 0;
        handle.board.path((surface != 0).then_some(surface), key, |x, y| {
            if count < capacity {
                unsafe {
                    *out.add(2 * count as usize) = x;
                    *out.add(2 * count as usize + 1) = y;
                }
                count += 1;
            }
        });
        count
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_frame(
    handle: *mut SkydiveAnnotations,
    surface: u64,
    now: f64,
    out: *mut SkydiveInkProgress,
    capacity: u32,
    playing: *mut bool,
) -> u32 {
    if playing.is_null() {
        return 0;
    }
    unsafe { *playing = false };
    if out.is_null() || !now.is_finite() {
        return 0;
    }
    let (count, more) = guarded(handle, |handle| {
        let mut count = 0;
        let more = handle.board.play((surface != 0).then_some(surface), now, |key, drawn, length| {
            if count >= capacity {
                return false;
            }
            unsafe { *out.add(count as usize) = SkydiveInkProgress { key, drawn, length } };
            count += 1;
            true
        });
        (count, handle.board.cursors((surface != 0).then_some(surface)).is_some_and(|all| all.alive(now)) || more)
    });
    unsafe { *playing = more };
    count
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkWindow {
    pub id: u64,
    pub rect: Rect,
    pub normal: bool,
    pub covers: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkHit {
    pub window: u32,
    pub x: f64,
    pub y: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkFollow {
    pub redraw: bool,
    pub regrouped: bool,
    pub wait: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkRegion {
    pub id: u64,
    pub dx: f64,
    pub dy: f64,
    pub hidden: bool,
}

const IDLE: f64 = -1.0;

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_watch(handle: *mut SkydiveAnnotations, now: f64, starting: bool) -> f64 {
    guarded(handle, |handle| handle.board.watch(now, starting)).unwrap_or(IDLE)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_extent(handle: *mut SkydiveAnnotations, key: u64, rect: Rect) {
    guarded(handle, |handle| handle.board.extent(key, rect));
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_windows(
    handle: *mut SkydiveAnnotations,
    windows: *const SkydiveInkWindow,
    count: u32,
    now: f64,
    frame: f64,
    hits: *mut SkydiveInkHit,
    capacity: u32,
) -> u32 {
    if (windows.is_null() && count > 0) || hits.is_null() || !now.is_finite() || !frame.is_finite() {
        return 0;
    }
    let windows = if count == 0 { &[] } else { unsafe { std::slice::from_raw_parts(windows, count as usize) } };
    let windows = windows.iter().map(|window| Window {
        id: window.id,
        rect: window.rect,
        normal: window.normal,
        covers: window.covers,
    });
    guarded(handle, |handle| {
        let mut asked = 0;
        handle.board.windows(windows, now, frame, |window, x, y| {
            if asked < capacity {
                unsafe { *hits.add(asked as usize) = SkydiveInkHit { window: window as u32, x, y } };
                asked += 1;
            }
        });
        asked
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_follow(
    handle: *mut SkydiveAnnotations,
    hits: *const bool,
    count: u32,
    now: f64,
) -> SkydiveInkFollow {
    let hits =
        if hits.is_null() || count == 0 { &[] } else { unsafe { std::slice::from_raw_parts(hits, count as usize) } };
    let follow = guarded(handle, |handle| {
        let mut hits = hits.iter().copied();
        Some(handle.board.follow(now, || hits.next().unwrap_or(true)))
    });
    follow.map_or(SkydiveInkFollow { wait: IDLE, ..Default::default() }, |follow| SkydiveInkFollow {
        redraw: follow.redraw,
        regrouped: follow.regrouped,
        wait: follow.wait.unwrap_or(IDLE),
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_region(
    handle: *mut SkydiveAnnotations,
    index: u32,
    out: *mut SkydiveInkRegion,
    covers: *mut Rect,
    capacity: u32,
) -> u32 {
    if out.is_null() || (covers.is_null() && capacity > 0) {
        return 0;
    }
    guarded(handle, |handle| {
        let Some(region) = handle.board.regions().get(index as usize) else { return 0 };
        let (dx, dy) = region.offset;
        unsafe { *out = SkydiveInkRegion { id: region.id, dx, dy, hidden: region.hidden } };
        for (slot, cover) in region.covers.iter().take(capacity as usize).enumerate() {
            unsafe { *covers.add(slot) = *cover };
        }
        region.covers.len() as u32
    })
}
