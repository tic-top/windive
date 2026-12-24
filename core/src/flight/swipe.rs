use crate::composer_placement::{self, Anchor, ComposerDrag, Placement};

pub const BEGAN: u32 = 0x1;
pub const ENDED: u32 = 0x8;
pub const CANCELLED: u32 = 0x10;
pub const MAY_BEGIN: u32 = 0x20;
const IDLE_SECONDS: f64 = 0.08;
const LEAST_CROSSING: f64 = 2.0;
const LEAST_PULL: f64 = 3.0;
const LEAST_TURN: f64 = 12.0;
const LEAST_DROP: f64 = -10.0;
const SLOW_SHARE: f64 = 0.55;
const FAST: f64 = 600.0;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Stroke {
    pub velocity: f64,
    pub translation: f64,
    pub time: f64,
    pub moved: f64,
}

impl Stroke {
    fn at(time: f64) -> Self {
        Self { velocity: 0.0, translation: 0.0, time, moved: time }
    }

    fn blended(self, translation: f64, time: f64) -> Self {
        let last = ComposerDrag { translation: self.translation, velocity: self.velocity, time: self.time };
        let moved = if translation == self.translation { self.moved } else { time };
        Self { velocity: composer_placement::drag(last, translation, time).velocity, translation, time, moved }
    }

    fn moved(self, translation: f64, time: f64, ended: bool) -> Self {
        let next = self.blended(translation, time);
        let velocity = if time - next.moved >= IDLE_SECONDS {
            0.0
        } else if ended && translation == self.translation {
            self.velocity
        } else {
            next.velocity
        };
        Self { velocity, ..next }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Scroll {
    pub x: f64,
    pub y: f64,
    pub time: f64,
    pub phase: u32,
    pub momentum: u32,
    pub inverted: bool,
}

impl Scroll {
    pub fn has(&self, phase: u32) -> bool {
        self.phase & phase != 0
    }

    fn moved(&self) -> (f64, f64) {
        let sign = if self.inverted { 1.0 } else { -1.0 };
        (sign * self.x, -(sign * self.y))
    }
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Axis {
    Horizontal = 0,
    Downward = 1,
    #[default]
    Undecided = 2,
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Source {
    #[default]
    Scrollable = 0,
    Composer = 1,
    Dock = 2,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Room {
    pub placement: Placement,
    pub anchor: i32,
    pub x: f64,
    pub y: f64,
    pub lowest: f64,
    pub floor: f64,
}

impl Room {
    pub fn is_finite(&self) -> bool {
        let Placement { offset_x, y, width, height, drag_min, drag_max, left, center, right } = self.placement;
        [offset_x, y, width, height, drag_min, drag_max, left, center, right, self.x, self.y, self.lowest, self.floor]
            .into_iter()
            .all(f64::is_finite)
    }

    fn anchor(&self) -> Anchor {
        Anchor::from_raw(self.anchor).unwrap_or(Anchor::Center)
    }

    fn resting(&self) -> f64 {
        let Placement { left, center, right, .. } = self.placement;
        self.within([left, center, right][self.anchor() as usize])
    }

    fn within(&self, x: f64) -> f64 {
        let Placement { drag_min, drag_max, .. } = self.placement;
        let x = if x <= drag_min { drag_min } else { x };
        if drag_max < x { drag_max } else { x }
    }

    pub fn lateral(&self, offset: f64) -> f64 {
        let Placement { offset_x, width, .. } = self.placement;
        let base = (offset_x + self.resting()).round() + width * 0.5;
        let middle = offset_x + self.within(offset + base) + width * 0.5;
        middle - base
    }

    fn settled(&self, stroke: Stroke) -> Anchor {
        let drag = ComposerDrag { translation: stroke.translation, velocity: stroke.velocity, time: stroke.time };
        let Placement { offset_x, width, .. } = self.placement;
        let middle = offset_x + self.resting() + width * 0.5;
        composer_placement::settle(self.anchor(), self.placement, middle, composer_placement::thrown(drag))
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub enum End {
    #[default]
    None,
    Cancelled,
    Placed(Anchor),
    Returned,
    Docked,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Step {
    pub handled: bool,
    pub began: bool,
    pub follows: bool,
    pub axis: Axis,
    pub x: f64,
    pub y: f64,
    pub velocity_x: f64,
    pub velocity_y: f64,
    pub end: End,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Swipe {
    drag: Option<Stroke>,
    lateral: Option<Stroke>,
    lateral_offset: f64,
    source: Source,
    pending: (f64, f64),
    axis: Axis,
    offset: f64,
}

pub fn docks(offset: f64, limit: f64, velocity: f64) -> bool {
    let pulled = if offset <= 0.0 { -offset } else { 0.0 };
    let left = pulled / limit.max(1.0) / -SLOW_SHARE + 1.0;
    let needed = if left >= 0.0 { left * FAST } else { 0.0 };
    offset <= LEAST_DROP && needed <= -velocity
}

impl Swipe {
    fn step(&self, handled: bool) -> Step {
        Step { handled, axis: self.axis, x: self.lateral_offset, y: self.offset, ..Step::default() }
    }

    fn forget(&mut self, handled: bool) -> Step {
        *self = Self::default();
        self.step(handled)
    }

    fn idle(&self) -> bool {
        self.axis == Axis::Undecided || self.drag.is_none()
    }

    fn cancelled(&mut self, handled: bool) -> Step {
        let before = std::mem::take(self);
        if before.idle() { self.step(handled) } else { Step { end: End::Cancelled, ..before.step(handled) } }
    }

    pub fn abandon(&mut self) -> Step {
        self.cancelled(false)
    }

    pub fn from_dock(&self) -> bool {
        self.source == Source::Dock
    }

    pub fn scroll(&mut self, event: &Scroll, source: Source, room: &Room) -> Step {
        let before = *self;
        if event.momentum != 0 {
            let handled = self.axis != Axis::Undecided;
            return match (event.momentum & ENDED != 0, event.has(CANCELLED)) {
                (true, true) => self.cancelled(handled),
                (true, false) => self.forget(handled),
                (false, _) => self.step(handled),
            };
        }
        if event.has(BEGAN) || (source != Source::Scrollable && event.has(MAY_BEGIN)) {
            let stroke = Stroke::at(event.time);
            let lateral = (source != Source::Scrollable).then_some(stroke);
            *self = Self { drag: Some(stroke), lateral, source, ..Self::default() };
        }
        let Some(drag) = self.drag.filter(|_| event.phase != 0) else { return self.step(false) };
        let idle = before.idle();
        let from_composer = self.source != Source::Scrollable;
        if event.has(CANCELLED) {
            let handled = self.axis != Axis::Undecided || from_composer;
            *self = before;
            return self.cancelled(handled);
        }
        let ended = event.has(ENDED);
        let mut moved = event.moved();
        if self.axis == Axis::Undecided {
            self.pending = (moved.0 + self.pending.0, moved.1 + self.pending.1);
            moved = self.pending;
            let (across, along) = (moved.0.abs(), moved.1.abs());
            let larger = if across <= along { along } else { across };
            if moved == (0.0, 0.0) || (from_composer && (larger < LEAST_CROSSING || across == along)) {
                return if ended { self.forget(from_composer) } else { self.step(from_composer) };
            }
            if across > along && self.source != Source::Dock {
                self.axis = Axis::Horizontal;
                self.offset = room.lateral(room.x);
            } else if from_composer && across < along && moved.1 < 0.0 {
                self.axis = Axis::Downward;
                self.lateral_offset = room.lateral(room.x);
                self.offset = (if room.floor <= room.y { room.y } else { room.floor }).min(0.0);
            } else {
                return self.forget(false);
            }
        }
        let drag = match self.axis {
            Axis::Downward => self.downward(drag, moved, event.time, ended, room),
            Axis::Horizontal | Axis::Undecided => {
                self.offset = room.lateral(moved.0 + self.offset);
                drag.blended(drag.translation + moved.0, event.time)
            }
        };
        self.drag = (!ended).then_some(drag);
        let step = Step { began: idle && !ended, follows: self.axis == Axis::Downward, ..self.step(true) };
        if ended { self.released(step, drag, room) } else { step }
    }

    fn downward(&mut self, drag: Stroke, moved: (f64, f64), time: f64, ended: bool, room: &Room) -> Stroke {
        let across = room.lateral(moved.0 + self.lateral_offset);
        self.lateral = self
            .lateral
            .map(|lateral| lateral.moved(across + lateral.translation - self.lateral_offset, time, ended));
        self.lateral_offset = across;
        let along = moved.1 + self.offset;
        let along = (if room.floor <= along { along } else { room.floor }).min(0.0);
        let translation = drag.translation + (along - self.offset);
        self.offset = along;
        drag.moved(translation, time, ended)
    }

    fn released(&self, step: Step, drag: Stroke, room: &Room) -> Step {
        if self.axis != Axis::Downward {
            return Step { velocity_x: drag.velocity, end: End::Placed(room.settled(drag)), ..step };
        }
        let docks = docks(self.offset, -room.lowest, drag.velocity);
        Step {
            y: if docks { self.offset.round() } else { self.offset },
            velocity_x: self.lateral.map_or(0.0, |lateral| lateral.velocity),
            velocity_y: drag.velocity,
            end: if docks { End::Docked } else { End::Returned },
            ..step
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
enum Mode {
    #[default]
    Idle,
    Fresh,
    Composer,
    Pending,
    Pulling,
    Discrete,
    Ignored,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DockSwipe {
    mode: Mode,
    x: Stroke,
    y: Stroke,
    pivot: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DockRoom {
    pub plain: bool,
    pub on_tile: bool,
    pub opens: bool,
    pub pulls: bool,
    pub may_pull: bool,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub enum DockStep {
    #[default]
    None,
    Compose,
    Open,
    Close,
    Pull {
        x: f64,
        y: f64,
        released: Option<(f64, f64)>,
    },
}

impl DockSwipe {
    fn fresh(time: f64) -> Self {
        Self { mode: Mode::Fresh, x: Stroke::at(time), y: Stroke::at(time), pivot: 0.0 }
    }

    pub fn scroll(&mut self, event: &Scroll, room: DockRoom) -> (bool, DockStep) {
        if !room.plain || (event.momentum == 0 && event.has(CANCELLED)) {
            *self = Self::default();
            return (true, DockStep::None);
        }
        if event.momentum != 0 || event.phase == 0 {
            return (false, DockStep::None);
        }
        let mut abandons = false;
        if event.has(BEGAN | MAY_BEGIN) && !room.pulls {
            abandons = self.mode != Mode::Idle;
            *self = if room.on_tile { Self::fresh(event.time) } else { Self::default() };
        }
        if self.mode == Mode::Idle {
            return (abandons, DockStep::None);
        }
        let ended = event.has(ENDED);
        let step = self.moved(event, room, ended);
        if ended {
            *self = Self::default();
        }
        (abandons, step)
    }

    fn moved(&mut self, event: &Scroll, room: DockRoom, ended: bool) -> DockStep {
        if self.mode == Mode::Fresh {
            self.mode = if room.may_pull && room.opens { Mode::Composer } else { Mode::Pending };
        }
        match self.mode {
            Mode::Composer if room.opens => return DockStep::Compose,
            Mode::Composer | Mode::Ignored => self.mode = Mode::Ignored,
            Mode::Pulling if !room.pulls => self.mode = Mode::Ignored,
            _ => {}
        }
        if self.mode == Mode::Ignored {
            return DockStep::None;
        }
        let (across, along) = event.moved();
        let along = self.y.translation + along;
        let kept = if self.mode == Mode::Pulling && along < 0.0 { 0.0 } else { along };
        self.x = self.x.moved(self.x.translation + across, event.time, ended);
        self.y = self.y.moved(kept, event.time, ended);
        if self.mode == Mode::Pending {
            self.decide(event.time, room);
        }
        match self.mode {
            Mode::Pulling => DockStep::Pull {
                x: self.x.translation,
                y: self.y.translation,
                released: ended.then_some((self.x.velocity, self.y.velocity)),
            },
            Mode::Discrete => self.turned(along, room.opens, ended),
            _ => DockStep::None,
        }
    }

    fn decide(&mut self, time: f64, room: DockRoom) {
        let (across, along) = (self.x.translation.abs(), self.y.translation.abs());
        let larger = if across <= along { along } else { across };
        if across == along || larger < LEAST_PULL {
            return;
        }
        if across > along || (room.may_pull && room.opens) {
            self.mode = Mode::Ignored;
        } else if !room.may_pull {
            self.mode = Mode::Discrete;
        } else if self.y.translation >= 0.0 {
            self.mode = Mode::Pulling;
        } else {
            (self.x, self.y) = (Stroke::at(time), Stroke::at(time));
        }
    }

    fn turned(&mut self, along: f64, opens: bool, ended: bool) -> DockStep {
        self.pivot = if (along > self.pivot) == opens { along } else { self.pivot };
        match (ended && (along - self.pivot).abs() >= LEAST_TURN, opens) {
            (false, _) => DockStep::None,
            (true, true) => DockStep::Close,
            (true, false) => DockStep::Open,
        }
    }
}
