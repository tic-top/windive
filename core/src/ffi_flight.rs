use std::panic::{AssertUnwindSafe, catch_unwind};

use crate::flight::anchor::{Anchor, Edge};
use crate::flight::clock::Release;
use crate::flight::composer::{Flight, Frame, Outcome, Plan, Tile};
use crate::ffi_cursor::finite;
use crate::flight::{Rect, Vector, tile};

pub struct SkydiveFlight {
    flight: Flight,
    poisoned: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveFlightAnchor {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub artwork: f64,
    pub kind: u8,
    pub edge: u8,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveFlightPlan {
    pub resting: Rect,
    pub screen: Rect,
    pub anchor: SkydiveFlightAnchor,
    pub opening: bool,
    pub focused: bool,
    pub shows_pill: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveFlightThrow {
    pub time: f64,
    pub offset_x: f64,
    pub offset_y: f64,
    pub velocity_x: f64,
    pub velocity_y: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveFlightFrame {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub roundness: f64,
    pub content: f64,
    pub progress: f64,
    pub tile: f64,
    pub velocity_x: f64,
    pub velocity_y: f64,
    pub opacity: f64,
    pub landing: f64,
    pub glass: f64,
    pub stretch_x: f64,
    pub stretch_y: f64,
    pub shown: f64,
    pub focus: f64,
    pub tile_opacity: f64,
    pub surface_scale_x: f64,
    pub surface_scale_y: f64,
    pub surface_opacity: f64,
    pub tile_state: u8,
    pub outcome: u8,
    pub button: bool,
    pub pill: bool,
}

impl SkydiveFlightAnchor {
    fn decoded(&self) -> Option<Anchor> {
        let tile = Rect { x: self.x, y: self.y, width: self.width, height: self.height };
        if !tile.finite() || !self.artwork.is_finite() || self.edge > 2 {
            return None;
        }
        let edge = Edge::from_code(self.edge);
        let point = Vector { x: self.x, y: self.y };
        match self.kind {
            0 => Some(Anchor::Tile { tile, artwork: self.artwork, edge }),
            1 => Some(Anchor::ScreenEdge { point, edge }),
            2 => Some(Anchor::Button { center: point, diameter: self.width }),
            3 => Some(Anchor::Materialize { center: point }),
            _ => None,
        }
    }
}

impl From<Anchor> for SkydiveFlightAnchor {
    fn from(anchor: Anchor) -> Self {
        match anchor {
            Anchor::Tile { tile, artwork, edge } => {
                Self { x: tile.x, y: tile.y, width: tile.width, height: tile.height, artwork, kind: 0, edge: edge as u8 }
            }
            Anchor::ScreenEdge { point, edge } => Self { x: point.x, y: point.y, kind: 1, edge: edge as u8, ..Self::default() },
            Anchor::Button { center, diameter } => Self { x: center.x, y: center.y, width: diameter, kind: 2, ..Self::default() },
            Anchor::Materialize { center } => Self { x: center.x, y: center.y, kind: 3, ..Self::default() },
        }
    }
}

impl SkydiveFlightPlan {
    fn decoded(&self) -> Option<Plan> {
        (self.resting.finite() && self.screen.finite()).then_some(())?;
        Some(Plan {
            resting: self.resting,
            screen: self.screen,
            anchor: self.anchor.decoded()?,
            opening: self.opening,
            focused: self.focused,
            shows_pill: self.shows_pill,
        })
    }
}

impl SkydiveFlightThrow {
    fn decoded(&self) -> Option<Release> {
        Some(Release {
            time: Some(self.time).filter(|time| time.is_finite())?,
            offset: finite(self.offset_x, self.offset_y)?,
            velocity: finite(self.velocity_x, self.velocity_y)?,
            tracking: None,
            dock_clearance: None,
            room: f64::INFINITY,
        })
    }
}

impl From<Frame> for SkydiveFlightFrame {
    fn from(frame: Frame) -> Self {
        let pose = frame.pose;
        let (tile_state, tile_opacity) = match frame.tile {
            None => (0, 0.0),
            Some(Tile::Landing(opacity)) => (1, opacity),
            Some(Tile::Seated) => (2, 0.0),
            Some(Tile::Away) => (3, 0.0),
        };
        Self {
            x: pose.center.x,
            y: pose.center.y,
            width: pose.width,
            height: pose.height,
            roundness: pose.roundness,
            content: pose.content,
            progress: pose.progress,
            tile: pose.tile,
            velocity_x: pose.velocity.x,
            velocity_y: pose.velocity.y,
            opacity: pose.opacity,
            landing: pose.landing,
            glass: pose.glass,
            stretch_x: frame.stretch.x,
            stretch_y: frame.stretch.y,
            shown: frame.opacity,
            focus: frame.focus,
            tile_opacity,
            surface_scale_x: frame.surface.scale.x,
            surface_scale_y: frame.surface.scale.y,
            surface_opacity: frame.surface.opacity,
            tile_state,
            outcome: match frame.outcome {
                Outcome::Flying => 0,
                Outcome::Opened => 1,
                Outcome::Docked => 2,
            },
            button: pose.button,
            pill: frame.pill,
        }
    }
}


fn guarded<T: Default>(handle: *mut SkydiveFlight, call: impl FnOnce(&mut Flight) -> T) -> T {
    let Some(handle) = (unsafe { handle.as_mut() }).filter(|handle| !handle.poisoned) else { return T::default() };
    catch_unwind(AssertUnwindSafe(|| call(&mut handle.flight))).unwrap_or_else(|_| {
        handle.poisoned = true;
        T::default()
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_create(
    plan: *const SkydiveFlightPlan,
    thrown: *const SkydiveFlightThrow,
) -> *mut SkydiveFlight {
    let Some(plan) = unsafe { plan.as_ref() }.and_then(SkydiveFlightPlan::decoded) else {
        return std::ptr::null_mut();
    };
    let release = unsafe { thrown.as_ref() }.and_then(SkydiveFlightThrow::decoded);
    catch_unwind(|| Flight::new(&plan, release.as_ref())).map_or(std::ptr::null_mut(), |flight| {
        Box::into_raw(Box::new(SkydiveFlight { flight, poisoned: false }))
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_destroy(handle: *mut SkydiveFlight) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

unsafe fn show(
    handle: *mut SkydiveFlight,
    out: *mut SkydiveFlightFrame,
    times: [f64; 2],
    draw: impl FnOnce(&mut Flight) -> Option<Frame>,
) -> bool {
    let Some(out) = unsafe { out.as_mut() }.filter(|_| times.iter().all(|time| time.is_finite())) else {
        return false;
    };
    guarded(handle, |flight| draw(flight).map(|frame| *out = frame.into()).is_some())
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_begin(
    handle: *mut SkydiveFlight,
    now: f64,
    seconds: f64,
    shapes_tile: bool,
    out: *mut SkydiveFlightFrame,
) -> bool {
    unsafe { show(handle, out, [now, seconds], |flight| Some(flight.begin(now, seconds, shapes_tile))) }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_advance(
    handle: *mut SkydiveFlight,
    now: f64,
    seconds: f64,
    shapes_tile: bool,
    dock: *const SkydiveFlightAnchor,
    out: *mut SkydiveFlightFrame,
) -> bool {
    let dock = unsafe { dock.as_ref() }.and_then(SkydiveFlightAnchor::decoded);
    unsafe { show(handle, out, [now, seconds], |flight| Some(flight.advance(now, seconds, shapes_tile, dock))) }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_toggle(handle: *mut SkydiveFlight, opening: bool, focus: i8, now: f64) {
    if now.is_finite() {
        guarded(handle, |flight| flight.toggle(opening, (focus >= 0).then_some(focus > 0), now));
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_opens(handle: *mut SkydiveFlight) -> bool {
    guarded(handle, |flight| flight.opens())
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_drag(handle: *mut SkydiveFlight, x: f64, y: f64, now: f64) {
    if let Some(moved) = finite(x, y).filter(|_| now.is_finite()) {
        guarded(handle, |flight| flight.drag(moved, now));
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_swipe(handle: *mut SkydiveFlight, x: f64, y: f64, limit: f64, now: f64) {
    if let Some(moved) = finite(x, y).filter(|_| now.is_finite() && limit.is_finite()) {
        guarded(handle, |flight| flight.swipe(moved, limit, now));
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_pull_out(handle: *mut SkydiveFlight, x: f64, y: f64, time: f64, now: f64) {
    if let Some(moved) = finite(x, y).filter(|_| now.is_finite() && time.is_finite()) {
        guarded(handle, |flight| flight.pull_out(moved, time, now));
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_release(
    handle: *mut SkydiveFlight,
    x: f64,
    y: f64,
    now: f64,
    cancelled: bool,
) -> bool {
    let Some(velocity) = finite(x, y).filter(|_| now.is_finite()) else { return false };
    guarded(handle, |flight| flight.release(velocity, now, cancelled))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_fly(
    handle: *mut SkydiveFlight,
    now: f64,
    opening: bool,
    velocity: *const SkydiveFlightThrow,
) {
    let thrown = unsafe { velocity.as_ref() }.and_then(|thrown| finite(thrown.velocity_x, thrown.velocity_y));
    if now.is_finite() {
        guarded(handle, |flight| flight.fly(now, opening, thrown));
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_retarget(
    handle: *mut SkydiveFlight,
    anchor: *const SkydiveFlightAnchor,
    now: f64,
    seconds: f64,
    shapes_tile: bool,
    out: *mut SkydiveFlightFrame,
) -> bool {
    let anchor = unsafe { anchor.as_ref() }.and_then(SkydiveFlightAnchor::decoded);
    unsafe { show(handle, out, [now, seconds], |flight| flight.retarget(anchor, now, seconds, shapes_tile)) }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_follows_dock(handle: *mut SkydiveFlight) -> bool {
    guarded(handle, |flight| flight.follows_dock())
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_flight_anchor_rect(anchor: *const SkydiveFlightAnchor) -> Rect {
    unsafe { anchor.as_ref() }.and_then(SkydiveFlightAnchor::decoded).map_or(Rect::default(), Anchor::rect)
}

unsafe fn places(
    screens: *const Rect,
    count: usize,
    out: *mut SkydiveFlightAnchor,
    find: impl FnOnce(&[Rect]) -> Option<Anchor>,
) -> bool {
    if screens.is_null() {
        return false;
    }
    let screens = unsafe { std::slice::from_raw_parts(screens, count) };
    let Some(out) = unsafe { out.as_mut() }.filter(|_| screens.iter().all(|screen| screen.finite())) else {
        return false;
    };
    find(screens).map(|anchor| *out = anchor.into()).is_some()
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_dock_tile_found(
    screens: *const Rect,
    count: usize,
    tile: *const Rect,
    list: *const Rect,
    horizontal: bool,
    out: *mut SkydiveFlightAnchor,
) -> bool {
    let (tile, list) = unsafe { (tile.as_ref().copied(), list.as_ref().copied()) };
    unsafe { places(screens, count, out, |screens| tile::found(screens, tile?, list, horizontal)) }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_dock_tile_followed(
    screens: *const Rect,
    count: usize,
    last: *const SkydiveFlightAnchor,
    tile: *const Rect,
    out: *mut SkydiveFlightAnchor,
) -> bool {
    let last = unsafe { last.as_ref() }.and_then(SkydiveFlightAnchor::decoded);
    let tile = unsafe { tile.as_ref().copied() };
    unsafe { places(screens, count, out, |screens| tile::followed(screens, last?, tile)) }
}
