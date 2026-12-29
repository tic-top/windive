use super::anchor::{self, Anchor, Edge, TILE_MARGIN};
use super::clock::{Clock, PillReveal, Release};
use super::focus::Focus;
use super::pose::{BLEND_SECONDS, Course, Pose, Surface, ghost};
use super::pull::Pull;
use super::spring::{DOCK, Track};
use super::{Bounds, Rect, Vector, eased, unit};
use crate::swift_math;

const DOCK_SETTLED: f64 = 0.05;
const NEAR_DOCK: f64 = 0.55;
const RETARGET_FROM: f64 = 0.5;
const TILE_REACH: f64 = 0.15;
const TILE_TOUCH: f64 = 0.5;
const GHOST_SECONDS: f64 = 0.16;
const OPEN_SHARE: f64 = 0.35;
const LONGEST_OPENING: f64 = 120.0;
const SPEED_SHARE: f64 = 0.2;
const RUBBER: f64 = 0.45;

#[derive(Clone, Copy, Debug, PartialEq)]
struct DockSpring {
    middle: Track,
    width: f64,
    width_velocity: f64,
}

impl DockSpring {
    fn at(plate: Rect) -> Self {
        Self { middle: Track::at(plate.middle()), width: plate.width, width_velocity: 0.0 }
    }

    fn aimed(mut self, plate: Rect) -> Self {
        self.middle.target = plate.middle();
        self
    }

    fn update(&mut self, plate: Rect, seconds: f64) {
        *self = self.aimed(plate);
        self.middle.update(DOCK, seconds);
        DOCK.update(&mut self.width, &mut self.width_velocity, plate.width, seconds);
    }

    fn energy(&self, plate: Rect) -> f64 {
        let gap = self.middle.position - plate.middle();
        let wider = self.width - plate.width;
        let (velocity, pace) = (self.middle.velocity, DOCK.pace());
        let distance = gap.x * gap.x + gap.y * gap.y + wider * wider;
        let speed = velocity.x * velocity.x + velocity.y * velocity.y + self.width_velocity * self.width_velocity;
        (distance + pace * (speed * pace)).sqrt()
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Tile {
    Landing(f64),
    Seated,
    Away,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Outcome {
    Flying,
    Opened,
    Docked,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Frame {
    pub pose: Pose,
    pub stretch: Vector,
    pub surface: Surface,
    pub opacity: f64,
    pub focus: f64,
    pub tile: Option<Tile>,
    pub pill: bool,
    pub outcome: Outcome,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Plan {
    pub resting: Rect,
    pub screen: Rect,
    pub anchor: Anchor,
    pub opening: bool,
    pub focused: bool,
    pub shows_pill: bool,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Flight {
    resting: Rect,
    screen: Rect,
    anchor: Anchor,
    shows_pill: bool,
    clock: Clock,
    caught: Option<Rect>,
    shown: Rect,
    pull: Option<Pull>,
    dock_pull: Option<Pull>,
    held: Vector,
    dock_spring: Option<DockSpring>,
    blend: Option<(Anchor, f64)>,
    focus: Focus,
    tile: Option<Tile>,
}

impl Flight {
    pub fn new(plan: &Plan, release: Option<&Release>) -> Self {
        let span = plan.anchor.span(plan.resting).length();
        let bend = plan.anchor.bend(plan.resting, plan.screen);
        let progress = if plan.opening { 0.0 } else { 1.0 };
        let pull = release.and_then(|release| release.tracking);
        let mut flight = Self {
            resting: plan.resting,
            screen: plan.screen,
            anchor: plan.anchor,
            shows_pill: plan.shows_pill,
            clock: Clock::new(progress, bend, plan.anchor.is_dock(), span),
            caught: None,
            shown: plan.resting,
            pull,
            dock_pull: None,
            held: pull.map_or(Vector::ZERO, |pull| pull.growth.target),
            dock_spring: None,
            blend: None,
            focus: Focus { focused: plan.focused, anchor: None },
            tile: None,
        };
        flight.start(plan.opening, release);
        flight
    }

    fn start(&mut self, opening: bool, release: Option<&Release>) {
        let end = if opening { self.resting } else { self.anchor.rect() };
        let estimate = (end.middle().y - self.screen.y) / self.screen.height.max(1.0);
        self.clock.retarget(opening, self.shows_pill, release, estimate, self.resting.width);
    }

    fn holds_at_dock(&self) -> bool {
        self.dock_pull.is_some() || (self.caught.is_some() && self.clock.target == 0.0)
    }

    pub fn opens(&self) -> bool {
        self.holds_at_dock() || self.clock.target == 1.0
    }

    fn held_or_shown(&self) -> Rect {
        self.caught.unwrap_or(self.shown)
    }

    fn displacement(&self) -> Vector {
        self.held_or_shown().middle() - self.resting.middle()
    }

    fn drop_to_dock(&self) -> f64 {
        self.anchor.rect().middle().y - self.resting.middle().y
    }

    fn room(&self, width: f64) -> (f64, f64) {
        anchor::room(self.resting, self.caught.unwrap_or(self.resting), self.screen, width)
    }

    fn pulled(&self, height: f64) -> f64 {
        let moved = self.displacement().y;
        let left = height - moved;
        unit(if moved > -1.0 { left } else { left / -moved })
    }

    fn moved_anchor(&self) -> Anchor {
        match (self.dock_spring, self.anchor) {
            (Some(spring), Anchor::Tile { edge, .. } | Anchor::ScreenEdge { edge, .. }) => {
                let half = spring.width * 0.5;
                let place = spring.middle.position - Vector { x: half, y: half };
                let tile = Rect { x: place.x, y: place.y, width: spring.width, height: spring.width };
                Anchor::Tile { tile, artwork: 0.0, edge }
            }
            _ => self.anchor,
        }
    }

    pub fn pose(&self, now: f64, pulled: f64) -> Pose {
        let mut clock = self.clock;
        if pulled > 0.0 {
            clock.freeze(pulled);
        }
        let (course, offset) = (Course::of(&clock), clock.offset());
        let pose = Pose::new(self.resting, self.moved_anchor(), &course, offset);
        match self.blend {
            Some((from, started)) => {
                Pose::new(self.resting, from, &course, offset).blended(&pose, now - started)
            }
            None => pose,
        }
    }

    pub fn toggle(&mut self, opening: bool, focused: Option<bool>, now: f64) {
        if let Some(focused) = focused {
            let content = self.pose(now, 0.0).content;
            self.focus.set(focused, content);
        }
        if opening == self.opens() {
            return;
        }
        if self.caught.is_some() {
            self.fly(now, opening, None);
        } else {
            self.dock_pull = None;
            self.start(opening, None);
        }
    }

    fn catch(&mut self, now: f64) -> Vector {
        let held = self.held_or_shown();
        let growth = Vector { x: held.width - self.resting.width, y: held.height - self.resting.height };
        if self.caught.is_none() {
            let velocity = self.pull.map_or_else(|| self.pose(now, 0.0).velocity, |pull| pull.offset.velocity);
            let growing = self.pull.map_or(Vector::ZERO, |pull| pull.growth.velocity);
            self.pull = Some(Pull {
                offset: Track { velocity, ..Track::at(self.displacement()) },
                growth: Track { velocity: growing, ..Track::at(growth) },
                time: now,
                ..Pull::default()
            });
            self.caught = Some(held);
        }
        if let Some(pull) = &mut self.pull {
            pull.advance(now);
        }
        growth
    }

    pub fn drag(&mut self, moved: Vector, now: f64) {
        if let Some(pull) = &mut self.dock_pull {
            pull.advance(now);
            pull.offset.target = moved;
            return;
        }
        let from = self.displacement();
        let growth = self.catch(now);
        let height = (moved.y + from.y).min(0.0);
        let kept = 1.0 - self.pulled(height);
        let wider = growth.x * kept;
        let (least, most) = self.room(wider + self.resting.width);
        let middle = self.resting.middle().x;
        if let Some(pull) = &mut self.pull {
            let place = moved.x + (from.x + middle);
            let place = if least <= place { place } else { least };
            let place = if place < most { place } else { most };
            pull.offset.target = Vector { x: place - middle, y: height };
            pull.growth.target = Vector { x: wider, y: growth.y * kept };
        }
    }

    pub fn swipe(&mut self, moved: Vector, limit: f64, now: f64) {
        let growth = self.catch(now);
        let held = self.held_or_shown();
        let height = moved.y - self.displacement().y;
        if let Some(pull) = &mut self.pull {
            let share = RUBBER / limit.max(1.0);
            pull.landing = None;
            pull.growth_per_point = Vector { x: share * held.width, y: share * held.height };
            let stretched = if height >= -limit { height } else { -limit }.min(0.0);
            pull.offset.target = moved;
            pull.growth.target = growth + pull.growth_per_point.scaled(stretched);
        }
    }

    pub fn pull_out(&mut self, moved: Vector, time: f64, now: f64) {
        self.dock_pull = Some(Pull::at(Vector::ZERO, time));
        self.drag(moved, time);
        self.follow_dock_pull(now);
    }

    fn dock_progress(&self, height: f64) -> f64 {
        let drop = (self.resting.middle().y - self.anchor.rect().middle().y).abs();
        unit(if drop < 1.0 { height } else { height / drop })
    }

    fn follow_dock_pull(&mut self, now: f64) {
        let Some(mut pull) = self.dock_pull else { return };
        pull.advance(now);
        let progress = self.dock_progress(pull.offset.position.y);
        let span = self.anchor.span(self.resting);
        self.clock.settle(progress);
        self.clock.hold(progress, pull.offset.position, pull.offset.velocity, span);
    }

    pub fn release(&mut self, velocity: Vector, now: f64, cancelled: bool) -> bool {
        if self.dock_pull.is_none() && !self.holds_at_dock() {
            return self.clock.target == 1.0;
        }
        let drop = self.drop_to_dock();
        let height = match (self.dock_pull, self.pull) {
            (Some(pull), _) => pull.offset.target.y,
            (None, pull) => pull.map_or(0.0, |pull| pull.offset.target.y) - drop,
        };
        let needed = ((-drop).max(1.0) * OPEN_SHARE).min(LONGEST_OPENING);
        let opening = !cancelled && needed <= velocity.y * SPEED_SHARE + height;
        let Some(mut pull) = self.dock_pull else {
            self.fly(now, opening, (!cancelled).then_some(velocity));
            return opening;
        };
        pull.advance(now);
        self.dock_pull = None;
        let progress = self.dock_progress(pull.offset.position.y);
        let span = self.anchor.span(self.resting);
        self.clock.settle(progress);
        self.clock.hold(progress, pull.offset.position, pull.offset.velocity, span);
        let release = Release {
            time: now,
            offset: self.clock.offset().unwrap_or_default().position,
            velocity,
            tracking: Some(pull),
            dock_clearance: None,
            room: f64::INFINITY,
        };
        self.start(opening, Some(&release));
        opening
    }

    pub fn fly(&mut self, now: f64, opening: bool, thrown: Option<Vector>) {
        let (Some(_), Some(mut pull)) = (self.caught, self.pull) else { return };
        pull.advance(now);
        self.pull = Some(pull);
        let at_dock = self.holds_at_dock();
        let pulled = if at_dock { self.pulled(pull.offset.position.y) } else { 0.0 };
        self.caught = None;
        self.held = pull.growth.target;
        let velocity = thrown.unwrap_or(pull.offset.velocity);
        self.clock.freeze(pulled);
        let release = if at_dock && opening {
            self.release_open(now, pull, velocity)
        } else {
            self.release_home(now, pull, velocity, thrown.is_none(), opening)
        };
        self.start(opening, Some(&release));
    }

    fn release_open(&mut self, now: f64, mut pull: Pull, velocity: Vector) -> Release {
        let end = self.anchor.rect().middle();
        let span = self.resting.middle() - end;
        let drop = self.drop_to_dock();
        let shift = |place: Vector| Vector { x: place.x + span.x, y: place.y - drop };
        pull.offset.position = shift(pull.offset.position);
        pull.offset.target = shift(pull.offset.target);
        self.clock.hold(self.clock.progress(), pull.offset.position, pull.offset.velocity, span);
        let place = pull.offset.target.x + end.x;
        let (least, most) = self.room(pull.growth.target.x + self.resting.width);
        Release {
            time: now,
            offset: self.clock.offset().unwrap_or_default().position,
            velocity,
            tracking: Some(pull),
            dock_clearance: None,
            room: if velocity.x > 0.0 { most - place } else { place - least },
        }
    }

    fn release_home(&mut self, now: f64, pull: Pull, velocity: Vector, dropped: bool, opening: bool) -> Release {
        let pose = self.pose(now, 0.0);
        let place = if dropped { pull.offset.position } else { pull.offset.target };
        self.held = Vector {
            x: pull.growth.target.x + (self.resting.width - pose.width),
            y: pull.growth.target.y + (self.resting.height - pose.height),
        };
        let lands_on_tile = !opening && matches!(self.anchor, Anchor::Tile { edge: Edge::Bottom, .. });
        Release {
            time: now,
            offset: place + self.resting.middle() - pose.center,
            velocity,
            tracking: Some(pull),
            dock_clearance: lands_on_tile.then(|| place.y - self.drop_to_dock()),
            room: f64::INFINITY,
        }
    }

    pub fn retarget(&mut self, anchor: Option<Anchor>, now: f64, seconds: f64, shapes_tile: bool) -> Option<Frame> {
        if self.opens() || self.clock.progress() <= RETARGET_FROM {
            return None;
        }
        let next = anchor.unwrap_or(Anchor::Materialize { center: self.resting.middle() });
        if !(next.is_button() || self.anchor.is_button()) || next == self.anchor {
            return None;
        }
        let from = self.moved_anchor();
        self.blend = Some((from, now));
        self.dock_spring = None;
        if next.is_button() != self.anchor.is_button() && matches!(from, Anchor::Tile { .. }) {
            self.tile = Some(Tile::Seated);
        }
        self.anchor = next;
        Some(self.frame(now, seconds, shapes_tile, Outcome::Flying))
    }

    pub fn follows_dock(&self) -> bool {
        matches!(self.anchor, Anchor::Tile { .. })
            && self.dock_pull.is_none()
            && self.caught.is_none()
            && self.clock.target == 0.0
            && self.blend.is_none()
            && self.clock.progress() < NEAR_DOCK
    }

    fn move_dock(&mut self, next: Anchor, now: f64) -> bool {
        let Some(plate) = self.anchor.plate() else { return false };
        if !self.follows_dock() || next.plate() == Some(plate) {
            return false;
        }
        if self.tile == Some(Tile::Seated) {
            return true;
        }
        match next {
            Anchor::Tile { .. } => self.dock_spring = self.dock_spring.or(Some(DockSpring::at(plate))),
            Anchor::ScreenEdge { .. } => {
                self.blend = Some((self.moved_anchor(), now));
                self.dock_spring = None;
                self.tile = Some(Tile::Seated);
            }
            Anchor::Button { .. } | Anchor::Materialize { .. } => return false,
        }
        self.anchor = next;
        false
    }

    pub fn begin(&mut self, now: f64, seconds: f64, shapes_tile: bool) -> Frame {
        if self.clock.offset().is_some() {
            self.clock.advance(now, self.resting.width);
        }
        self.frame(now, seconds, shapes_tile, Outcome::Flying)
    }

    pub fn advance(&mut self, now: f64, seconds: f64, shapes_tile: bool, dock: Option<Anchor>) -> Frame {
        if self.dock_pull.is_some() || self.caught.is_some() {
            self.follow_dock_pull(now);
            return self.frame(now, seconds, shapes_tile, Outcome::Flying);
        }
        self.clock.advance(now, self.resting.width);
        if dock.is_some_and(|dock| self.move_dock(dock, now)) {
            return self.frame(now, seconds, shapes_tile, Outcome::Docked);
        }
        if let (Some(spring), Some(plate)) = (&mut self.dock_spring, self.anchor.plate()) {
            spring.update(plate, seconds);
            if spring.energy(plate) < DOCK_SETTLED {
                self.dock_spring = None;
            }
        }
        if self.blend.is_some_and(|(_, started)| now - started >= BLEND_SECONDS) {
            self.blend = None;
        }
        let busy = matches!(self.tile, Some(Tile::Landing(_)))
            || self.clock.running
            || self.blend.is_some()
            || self.dock_spring.is_some()
            || self.pull.is_some_and(|pull| !pull.is_settled());
        let outcome = match (busy, self.opens()) {
            (true, _) => Outcome::Flying,
            (false, true) => Outcome::Opened,
            (false, false) => Outcome::Docked,
        };
        self.frame(now, seconds, shapes_tile, outcome)
    }

    fn follow_course(&mut self, pull: &mut Pull, pose: &Pose, now: f64) {
        if let Some(dock) = &self.clock.dock {
            pull.growth.target = self.held.scaled(1.0 - dock.progress());
            pull.advance(now);
            let span = self.clock.dock_span;
            pull.offset = Track {
                position: dock.artwork.position - span,
                velocity: dock.artwork.velocity,
                target: dock.artwork.target - span,
            };
            return;
        }
        let left = 1.0 - self.clock.fold.progress;
        let left = if left < 1.0 { if left >= 0.0 { left } else { 0.0 } } else { 1.0 };
        let share = if self.dock_pull.is_some() || self.clock.target == 1.0 { 0.0 } else { 1.0 };
        let held = self.held.scaled(left * share);
        pull.offset.target = pose.center - self.resting.middle();
        pull.growth.target = Vector {
            x: held.x + (pose.width - self.resting.width),
            y: held.y + (pose.height - self.resting.height),
        };
        pull.advance(now);
    }

    fn placed(&mut self, now: f64) -> Pose {
        let mut pose = self.pose(now, 0.0);
        let Some(mut pull) = self.pull else { return pose };
        if self.caught.is_some() {
            pull.advance(now);
            if self.holds_at_dock() {
                pose = self.pose(now, self.pulled(pull.offset.position.y));
            }
            pose.velocity = pull.offset.velocity;
        } else {
            self.follow_course(&mut pull, &pose, now);
            self.pull = Some(pull);
        }
        pose.center = self.resting.middle() + pull.offset.position;
        pose.width = (self.resting.width + pull.growth.position.x).max(1.0);
        pose.height = (self.resting.height + pull.growth.position.y).max(1.0);
        pose
    }

    fn on_tile(&self, pose: &Pose, plate: Rect, shapes_tile: bool) -> f64 {
        let place = self.clock.glide.position - self.clock.pull.position;
        let resting_in_tile = place == Vector::ZERO
            && self.clock.velocity() == Vector::ZERO
            && self.clock.offset().is_none();
        if self.caught.is_none() && resting_in_tile {
            return 1.0;
        }
        let artwork = anchor::artwork(plate.inset(TILE_MARGIN));
        let (wider, taller) = ((pose.width - artwork.width).abs(), (pose.height - artwork.height).abs());
        let larger = if wider <= taller { taller } else { wider };
        let away = pose.stretch().length() * 0.5 + ((pose.center - artwork.middle()).length() + larger * 0.5);
        if !shapes_tile {
            return if away > TILE_TOUCH { 0.0 } else { 1.0 };
        }
        let reach = artwork.width * TILE_REACH;
        1.0 - eased(if reach < 1.0 { away } else { away / reach })
    }

    fn seen_in_tile(&mut self, pose: &Pose, seconds: f64, shapes_tile: bool) -> f64 {
        let Some(plate) = self.anchor.plate() else { return 0.0 };
        let on_tile = self.on_tile(pose, plate, shapes_tile);
        let moving = self.dock_spring.map_or(0.0, |spring| spring.energy(plate));
        let mut seen = swift_math::min(on_tile, ghost(&self.clock, moving));
        let returning = !self.holds_at_dock() && self.caught.is_none() && self.clock.target == 0.0;
        if let (true, Some(Tile::Landing(last))) = (returning, self.tile) {
            seen = swift_math::min(seen, last + seconds / GHOST_SECONDS);
        }
        let lands = shapes_tile && returning && pose.tile > 0.0 && seen < 1.0;
        self.tile = Some(if lands {
            Tile::Landing(seen)
        } else if seen <= 0.0 {
            Tile::Away
        } else {
            Tile::Seated
        });
        if shapes_tile { seen } else { 0.0 }
    }

    fn frame(&mut self, now: f64, seconds: f64, shapes_tile: bool, outcome: Outcome) -> Frame {
        let pose = self.placed(now);
        self.shown = Rect {
            x: pose.center.x - pose.width * 0.5,
            y: pose.center.y - pose.height * 0.5,
            width: pose.width,
            height: pose.height,
        };
        let seen = self.seen_in_tile(&pose, seconds, shapes_tile);
        Frame {
            pose,
            stretch: pose.stretch(),
            surface: pose.surface(self.resting),
            opacity: 1.0 - seen,
            focus: self.focus.progress(pose.content),
            tile: self.tile,
            pill: self.clock.target == 1.0 && self.clock.pill == PillReveal::Visible,
            outcome,
        }
    }
}
