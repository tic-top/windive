use std::f64::consts::{PI, TAU};

use super::pull::Pull;
use super::anchor::ORB;
use super::landing::{DockPull, LEAST_CLEARANCE, Landing, spring_for_headroom};
use super::spring::{GLIDE, Spring, Track};
use super::{Vector, unit};

const FORWARD_SECONDS: f64 = 0.435;
const BACKWARD_SECONDS: f64 = 0.26;
const CATCH_UP_SECONDS: f64 = 0.2;
const FIRST_FRAME: f64 = 1.0 / 60.0;
const LONGEST_FRAME: f64 = 1.0 / 24.0;
const LAUNCH_ACROSS: f64 = 2.0;
const LAUNCH_ALONG: f64 = 4.0;
const RELEASE_REST: f64 = 0.1;
const REST: f64 = 0.0001;
const PHASE_SMOOTHING: f64 = 0.048;
const LONGEST_SMOOTHING: f64 = 0.028;
const DOCK_FOLD: Spring = Spring::new(0.15, 1.0);
const OPENING_SECONDS: f64 = 0.3654;
const OPENING_BOUNCE: f64 = 0.3;
const CLOSING_SECONDS: f64 = 0.26;
const CLOSING_BOUNCE: f64 = 0.1;
const OPENING_PHASE: f64 = 0.16;
const PILL_REVEAL: f64 = 0.6;
const PILL_LEAD: f64 = 0.7;
const LONGEST_REHEARSAL: f64 = 2.0;
const SMALLEST_CHANGE: f64 = 0.12;
const INTERRUPTED: Spring = Spring::new(0.225, 1.0);
const FIRST_LANDING: Spring = Spring::new(0.36, 0.9);

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Fold {
    pub progress: f64,
    pub velocity: f64,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum PillReveal {
    Delayed(f64),
    Hidden,
    Approaching,
    Visible,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Release {
    pub time: f64,
    pub offset: Vector,
    pub velocity: Vector,
    pub tracking: Option<Pull>,
    pub dock_clearance: Option<f64>,
    pub room: f64,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Clock {
    pub bend: f64,
    pub from_dock: bool,
    pub span: f64,
    pub phase: f64,
    pub phase_velocity: f64,
    pub target: f64,
    pub running: bool,
    pub fold: Fold,
    pub glide: Track,
    pub pull: Track,
    pub released: Option<Track>,
    pub momentum: Track,
    pub along: Spring,
    pub pull_rate: f64,
    pub dock_span: Vector,
    pub dock: Option<DockPull>,
    pub landing: Spring,
    pub last_frame: Option<f64>,
    pub fresh: bool,
    pub needs_launch: bool,
    pub pill: PillReveal,
}

fn step_fold(fold: &mut Fold, forward: bool, phase: f64, seconds: f64) {
    let mut wait = 0.0;
    let left = (OPENING_PHASE - phase) * FORWARD_SECONDS;
    if forward && fold.progress == 1.0 && fold.velocity == 0.0 && left >= 0.0 {
        if left >= seconds {
            return;
        }
        wait = left;
    } else if seconds <= 0.0 {
        return;
    }
    let (spring, target) = if forward {
        (Spring::bouncing(OPENING_SECONDS, OPENING_BOUNCE), 0.0)
    } else {
        (Spring::bouncing(CLOSING_SECONDS, CLOSING_BOUNCE), 1.0)
    };
    spring.update(&mut fold.progress, &mut fold.velocity, target, seconds - wait);
}

fn landing_spring(forward: bool, estimate: f64, span: f64, docking: bool) -> Spring {
    let (damping, reach) = if forward {
        (estimate * 0.06 + 0.8, span * 0.125)
    } else {
        (0.9, span / 2.5)
    };
    let needed = reach.max(1.0).ln() / PI;
    let needed = needed / 1.0_f64.hypot(needed);
    let damping = if docking {
        1.0
    } else if damping <= needed {
        needed
    } else {
        damping
    };
    Spring::new(estimate * 0.08 + 0.36, damping)
}

impl Clock {
    pub fn new(progress: f64, bend: f64, from_dock: bool, span: f64) -> Self {
        Self {
            bend,
            from_dock,
            span,
            phase: progress,
            phase_velocity: 0.0,
            target: progress,
            running: false,
            fold: Fold { progress: 1.0 - progress, velocity: 0.0 },
            glide: Track::at(Vector { x: progress, y: 0.0 }),
            pull: Track::default(),
            released: None,
            momentum: Track::default(),
            along: GLIDE,
            pull_rate: 1.0,
            dock_span: Vector::ZERO,
            dock: None,
            landing: FIRST_LANDING,
            last_frame: None,
            fresh: false,
            needs_launch: false,
            pill: PillReveal::Hidden,
        }
    }

    pub fn progress(&self) -> f64 {
        self.glide.position.x - self.pull.position.x
    }

    pub fn velocity(&self) -> Vector {
        self.glide.velocity - self.pull.velocity.scaled(self.pull_rate)
    }

    fn rest(&mut self, progress: f64, fold: f64) {
        self.phase = progress;
        self.phase_velocity = 0.0;
        self.running = false;
        self.target = progress;
        self.glide = Track::at(Vector { x: progress, y: 0.0 });
        self.pull = Track::default();
        self.released = None;
        self.pull_rate = 1.0;
        self.dock = None;
        self.fold = Fold { progress: fold, velocity: 0.0 };
    }

    pub fn freeze(&mut self, pulled: f64) {
        let progress = self.progress();
        let fold = (1.0 - pulled) * self.fold.progress;
        self.rest(progress + pulled * (1.0 - progress), fold - 1.0 + 1.0);
    }

    pub fn settle(&mut self, progress: f64) {
        self.rest(progress, 1.0 - progress);
    }

    pub fn hold(&mut self, progress: f64, offset: Vector, velocity: Vector, span: Vector) {
        self.dock_span = span;
        self.momentum = Track::default();
        self.released = Some(Track { position: offset - span.scaled(progress), velocity, target: Vector::ZERO });
    }

    pub fn offset(&self) -> Option<Track> {
        if let Some(dock) = &self.dock {
            return Some(Track {
                position: dock.artwork.position - self.dock_span.scaled(self.progress()),
                velocity: dock.artwork.velocity - self.dock_span.scaled(self.velocity().x),
                target: dock.artwork.target,
            });
        }
        self.released.map(|released| Track {
            position: self.momentum.position + released.position,
            velocity: released.velocity.scaled(self.pull_rate) + self.momentum.velocity,
            target: released.target,
        })
    }

    fn rebase(&mut self) {
        let offset = self.offset();
        self.pull.position = self.pull.position - self.glide.position + Vector::ZERO;
        self.pull.velocity = self.pull.velocity.scaled(self.pull_rate) - self.glide.velocity + Vector::ZERO;
        self.pull.target = Vector::ZERO;
        self.glide = Track::default();
        self.pull_rate = 1.0;
        self.dock = None;
        self.released = offset.map(|offset| Track { target: Vector::ZERO, ..offset });
        self.momentum = Track::default();
        self.needs_launch = false;
    }

    fn take(&mut self, release: &Release, forward: bool) {
        let held = !self.running && self.released.is_some();
        self.released = Some(Track { position: release.offset, ..Track::default() });
        self.momentum = Track { velocity: release.velocity, ..Track::default() };
        self.along = GLIDE;
        if let Some(tracking) = release.tracking {
            if held {
                let target = if forward { self.dock_span } else { Vector::ZERO };
                self.dock = Some(DockPull {
                    start: tracking.offset.position,
                    fold: 1.0 - self.fold.progress,
                    landing: Landing::new(tracking.offset.target, release.velocity, Some(target), release.room),
                    artwork: tracking.offset,
                });
            } else {
                let mut reach = release.velocity.scaled(GLIDE.pace());
                if let Some(clearance) = release.dock_clearance {
                    let clearance = if clearance >= LEAST_CLEARANCE { clearance } else { LEAST_CLEARANCE };
                    if clearance < -reach.y {
                        reach.y = -clearance;
                        self.along = spring_for_headroom(clearance, release.velocity.y);
                    }
                }
                self.momentum.target = reach;
                if let Some(released) = &mut self.released {
                    released.target = Vector::ZERO - reach;
                }
            }
        }
        self.pull_rate = 0.0;
        self.needs_launch = false;
        self.last_frame = Some(release.time);
    }

    pub fn retarget(&mut self, forward: bool, shows_pill: bool, release: Option<&Release>, estimate: f64, width: f64) {
        let target = if forward { 1.0 } else { 0.0 };
        if self.target == target && release.is_none() {
            return;
        }
        let mut interrupted = false;
        match release {
            Some(release) => self.take(release, forward),
            None if self.running && (self.from_dock || self.dock.is_some()) => {
                interrupted = true;
                self.rebase();
            }
            None => self.needs_launch = self.needs_launch || !self.running,
        }
        self.fresh = !self.running || self.phase_velocity == 0.0;
        self.target = target;
        self.running = true;
        self.landing = if interrupted {
            INTERRUPTED
        } else {
            landing_spring(forward, unit(estimate), self.span, self.dock.is_some())
        };
        self.pull.target = Vector { x: self.glide.target.x - target, y: self.glide.target.y };
        self.pill = PillReveal::Hidden;
        if forward && shows_pill {
            self.pill = if self.from_dock { PillReveal::Approaching } else { PillReveal::Delayed(self.rehearsed(width)) };
        }
    }

    fn rehearsed(&self, width: f64) -> f64 {
        let mut rehearsal = *self;
        rehearsal.last_frame = Some(0.0);
        let mut seconds = 0.0;
        while rehearsal.running && seconds < LONGEST_REHEARSAL {
            seconds += FIRST_FRAME;
            rehearsal.advance(seconds, width);
        }
        seconds * PILL_LEAD
    }

    fn launch(&mut self) -> bool {
        self.needs_launch = false;
        if self.progress() == self.target {
            let fold = 1.0 - self.target;
            self.rest(self.target, fold);
            return false;
        }
        let across = if self.target == 1.0 { LAUNCH_ACROSS } else { -LAUNCH_ACROSS };
        self.glide.velocity = Vector { x: across, y: self.bend * LAUNCH_ALONG };
        self.glide.target = self.glide.position + self.glide.velocity.scaled(GLIDE.pace());
        self.pull.target = Vector { x: self.glide.target.x - self.target, y: self.glide.target.y };
        true
    }

    fn step_release(&mut self, seconds: f64, landing_seconds: f64) {
        if let Some(dock) = &mut self.dock {
            dock.advance(seconds);
            if dock.is_settled() && self.pull.energy(self.landing) < REST && self.glide.energy(GLIDE) < REST {
                self.dock = None;
                self.released = None;
            }
        } else if let Some(released) = &mut self.released {
            released.update(self.landing, landing_seconds);
            let momentum = &mut self.momentum;
            GLIDE.update(&mut momentum.position.x, &mut momentum.velocity.x, momentum.target.x, seconds);
            self.along.update(&mut momentum.position.y, &mut momentum.velocity.y, momentum.target.y, seconds);
            if released.energy(self.landing) < RELEASE_REST && momentum.energy(GLIDE) < RELEASE_REST {
                self.released = None;
            }
        }
    }

    fn step_pill(&mut self, seconds: f64) {
        match self.pill {
            PillReveal::Delayed(left) if seconds >= left => self.pill = PillReveal::Visible,
            PillReveal::Delayed(left) => self.pill = PillReveal::Delayed(left - seconds),
            PillReveal::Approaching if self.progress() >= PILL_REVEAL && self.velocity().x >= 0.0 => {
                self.pill = PillReveal::Visible;
            }
            PillReveal::Approaching | PillReveal::Hidden | PillReveal::Visible => {}
        }
    }

    fn step_phase(&mut self, seconds: f64, duration: f64) {
        if self.phase == self.target {
            return;
        }
        let speed = if self.target == 1.0 { 1.0 / duration } else { -1.0 / duration };
        if self.fresh {
            self.phase_velocity = speed;
        }
        self.fresh = false;
        let smoothing = (duration * PHASE_SMOOTHING).min(LONGEST_SMOOTHING);
        let kept = (-seconds / smoothing).exp();
        let ahead = self.phase_velocity - speed;
        self.phase = unit(self.phase + seconds * speed + (1.0 - kept) * (smoothing * ahead));
        self.phase_velocity = if self.phase == self.target { 0.0 } else { speed + kept * ahead };
    }

    fn finishes(&self, width: f64) -> bool {
        if self.phase != self.target
            || self.offset().is_some()
            || !(self.glide.energy(GLIDE) < REST && self.pull.energy(self.landing) < REST)
        {
            return false;
        }
        let (left, response) = if self.target == 1.0 {
            (self.fold.progress, OPENING_SECONDS)
        } else {
            (self.fold.progress + -1.0, CLOSING_SECONDS)
        };
        (width + -ORB).abs() * left.hypot(response * self.fold.velocity / TAU) < SMALLEST_CHANGE
    }

    pub fn advance(&mut self, now: f64, width: f64) {
        let last = self.last_frame.replace(now);
        let (true, Some(last)) = (self.running, last) else { return };
        let elapsed = now - last;
        let mut seconds = if elapsed >= 0.0 { elapsed } else { 0.0 };
        if self.released.is_none() {
            let longest = if self.fresh { FIRST_FRAME } else { LONGEST_FRAME };
            seconds = if seconds < longest { seconds } else { longest };
        }
        if seconds <= 0.0 {
            return;
        }
        let forward = self.target == 1.0;
        let duration = if forward { FORWARD_SECONDS } else { BACKWARD_SECONDS };
        if self.needs_launch && !self.launch() {
            return;
        }
        self.glide.update(GLIDE, seconds);
        let lag = if self.dock.is_none() { GLIDE.pace() } else { CATCH_UP_SECONDS };
        let before = self.pull_rate;
        self.pull_rate = 1.0 - (-seconds / lag).exp() * (1.0 - before);
        let left = seconds - lag * (self.pull_rate - before);
        let landing_seconds = if left >= 0.0 { left } else { 0.0 };
        self.pull.update(self.landing, landing_seconds);
        self.step_release(seconds, landing_seconds);
        match &self.dock {
            Some(dock) if forward => {
                let opened = dock.fold + (1.0 - dock.fold) * dock.progress();
                DOCK_FOLD.update(&mut self.fold.progress, &mut self.fold.velocity, 1.0 - opened, seconds);
            }
            _ => step_fold(&mut self.fold, forward, self.phase, seconds),
        }
        self.step_pill(seconds);
        self.step_phase(seconds, duration);
        if self.finishes(width) {
            self.rest(self.target, 1.0 - self.target);
        }
    }
}
