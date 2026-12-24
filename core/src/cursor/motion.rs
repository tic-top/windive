use super::segment::{Curve, SEGMENT_LIMIT, Segment, active, append};
use super::{List, Vector, smooth};
use crate::swift_math;

const NANOSECONDS: f64 = 1_000_000_000.0;
const DEFAULT_WIDTH: f64 = 1800.0;
const PRESS_SECONDS: f64 = 0.05;
const RELEASE_SECONDS: f64 = 0.2;
const PICKUP_SECONDS: f64 = 0.022;
const DROP_SECONDS: f64 = 0.105;
const DOUBLE_TAP_NANOSECONDS: u64 = 150_000_000;
const ROUNDING_SECONDS: f64 = 0.08;
const RIPPLE_SECONDS: f64 = 0.4;
pub const RIPPLE_LIMIT: usize = 64;
pub const TRAIL_LIMIT: usize = 64;
const STEP_SECONDS: f64 = 0.001;
const CATCH_UP_SECONDS: f64 = 0.12;
const ROUND_AFTER_FLIGHT_SECONDS: f64 = 0.15;
const FLIGHT_SECONDS: f64 = 1.0 / 15.0;
const FADE_TRAIL_FRACTION: f64 = 0.6367425089094323;
const REST_DISTANCE: f64 = 0.05;
const DOT_RADIUS: f64 = 4.8668000000000005;
const RECOVERY_STEP: f64 = 0.014;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SampleKind {
    Move,
    Down,
    Drag,
    Up,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Sample {
    pub point: Vector,
    pub timestamp: u64,
    pub kind: SampleKind,
    pub duration: Option<f64>,
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Contact {
    point: Vector,
    timestamp: u64,
}

impl Contact {
    fn seconds(self) -> f64 {
        self.timestamp as f64 / NANOSECONDS
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Gesture {
    Pressed { contact: Contact, can_tap: bool },
    Idle,
    Dragging,
}

enum Effect {
    Track,
    Press,
    Drop,
    None,
    Pickup(Vector),
    Tap(Contact),
    Release,
}

impl Gesture {
    fn advance(&mut self, kind: SampleKind, contact: Contact) -> Effect {
        match (*self, kind) {
            (Self::Pressed { contact: pressed, .. }, SampleKind::Move) => {
                if pressed.point != contact.point {
                    *self = Self::Pressed { contact: pressed, can_tap: false };
                }
                Effect::Track
            }
            (Self::Pressed { contact: pressed, .. }, SampleKind::Drag) => {
                *self = Self::Dragging;
                Effect::Pickup(pressed.point)
            }
            (Self::Pressed { contact: pressed, can_tap }, SampleKind::Up) => {
                *self = Self::Idle;
                if can_tap && pressed.point == contact.point { Effect::Tap(pressed) } else { Effect::Release }
            }
            (Self::Idle, SampleKind::Move) | (Self::Dragging, SampleKind::Move | SampleKind::Drag) => Effect::Track,
            (Self::Idle, SampleKind::Down) => {
                *self = Self::Pressed { contact, can_tap: true };
                Effect::Press
            }
            (Self::Idle, SampleKind::Drag) => {
                *self = Self::Dragging;
                Effect::Pickup(contact.point)
            }
            (Self::Dragging, SampleKind::Up) => {
                *self = Self::Idle;
                Effect::Drop
            }
            (Self::Pressed { .. } | Self::Dragging, SampleKind::Down) | (Self::Idle, SampleKind::Up) => Effect::None,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Interval {
    start: f64,
    end: Option<f64>,
}

impl Interval {
    fn started_by(&mut self, time: f64) {
        if time < self.start {
            self.start = time;
        }
    }

    fn end_press(&mut self, time: f64) {
        let earliest = self.start + PRESS_SECONDS;
        self.end = Some(if time <= earliest { earliest } else { time });
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Ring {
    point: Vector,
    starts_at: f64,
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Tap {
    contact: Contact,
    has_ripple: bool,
}

#[derive(Clone, Debug, PartialEq)]
struct TapBurst {
    previous: Option<Tap>,
    rings: Vec<Ring>,
    rounding: Option<(f64, f64)>,
}

impl TapBurst {
    fn reusing(mut rings: Vec<Ring>) -> Self {
        rings.clear();
        Self { previous: None, rings, rounding: None }
    }

    fn forget_tap(&mut self) {
        self.previous = None;
        self.rounding = None;
    }

    fn follows(&self, timestamp: u64) -> Option<Contact> {
        self.previous
            .map(|tap| tap.contact)
            .filter(|contact| timestamp.saturating_sub(contact.timestamp) < DOUBLE_TAP_NANOSECONDS)
    }

    fn ring(&mut self, point: Vector, starts_at: f64) {
        if self.rings.len() >= RIPPLE_LIMIT {
            self.rings.drain(..self.rings.len() - (RIPPLE_LIMIT - 1));
        }
        self.rings.push(Ring { point, starts_at });
    }

    fn tap(&mut self, contact: Contact, now: f64) {
        let mut has_ripple = false;
        if let Some(previous) = self.previous
            && self.follows(contact.timestamp).is_some()
        {
            has_ripple = true;
            let started = contact.seconds();
            if now < started + RIPPLE_SECONDS {
                if !previous.has_ripple {
                    self.ring(previous.contact.point, previous.contact.seconds());
                }
                self.ring(contact.point, started);
                self.rounding = Some((now, now + ROUNDING_SECONDS));
            }
        }
        self.previous = Some(Tap { contact, has_ripple });
    }

    fn rounds(&self, time: f64) -> bool {
        self.rounding.is_some_and(|(start, end)| start <= time && time < end)
    }

    fn ripples(&mut self, now: f64) -> List<Ripple, RIPPLE_LIMIT> {
        self.rings.retain(|ring| ring.starts_at + RIPPLE_SECONDS > now);
        self.rings
            .iter()
            .filter(|ring| ring.starts_at <= now)
            .map(|ring| Ripple { point: ring.point, progress: (now - ring.starts_at) / RIPPLE_SECONDS })
            .collect()
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct Spring {
    phase: f64,
    velocity: f64,
}

impl Spring {
    const RISE: (f64, f64) = (0.24, 2.0);
    const FALL: (f64, f64) = (0.0093, 1.12);

    fn step(&mut self, goal: f64) {
        let (rate, damping) = if goal > 0.0 && self.phase < goal { Self::RISE } else { Self::FALL };
        let pull = (goal - self.phase) * (rate * rate);
        self.velocity += pull - self.velocity * (damping * rate);
        self.phase += self.velocity;
        if self.phase > 1.0 {
            *self = Self { phase: 1.0, velocity: 0.0 };
        }
        if goal == 0.0 && self.phase.hypot(self.velocity / rate) < 0.012 {
            *self = Self::default();
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Drift {
    simulated: f64,
    prior: Vector,
    drive: Vector,
    center: Vector,
    center_velocity: Vector,
    tail: Spring,
    shape: Spring,
    round_until: f64,
    recovery: f64,
}

impl Drift {
    fn at(time: f64, position: Vector) -> Self {
        Self {
            simulated: time,
            prior: position,
            drive: Vector::ZERO,
            center: Vector::ZERO,
            center_velocity: Vector::ZERO,
            tail: Spring::default(),
            shape: Spring::default(),
            round_until: f64::NEG_INFINITY,
            recovery: 0.0,
        }
    }

    fn step(&mut self, time: f64, segment: &Segment, rounding: bool, width: f64) {
        let position = segment.position(time);
        let moved = position - self.prior;
        let distance = moved.length();
        let divisor = if distance <= 1e-8 { 1e-8 } else { distance };
        let excess = self.center.length() + -4.0;
        let excess = if excess >= 0.0 { excess } else { 0.0 };
        let travels = match segment.curve {
            Curve::Flight { .. } => true,
            Curve::Tracking { rounds, .. } => rounds,
            Curve::Slow { .. } => segment.edge.is_some(),
            Curve::Stationary | Curve::Approach => false,
        };
        let speed = if travels { distance * 1000.0 / width } else { 0.0 };
        let recovered = segment.edge.as_ref().map_or(0.0, |edge| edge.recovery((position - segment.target).length()));
        self.recovery += (recovered - self.recovery).clamp(-RECOVERY_STEP, RECOVERY_STEP);
        let goal = if rounding { 1.0 } else { smooth((speed + -3.0) / 3.2) };
        self.tail.step(goal);
        if (self.tail.phase >= 0.8 || time < self.round_until) && (goal > 0.0 || speed > 0.35) {
            self.round_until = time + ROUND_AFTER_FLIGHT_SECONDS;
        }
        self.shape.step(if time < self.round_until { 1.0 } else { goal });

        let stiffness = excess * 0.003 + 0.016;
        let reach = (distance / 2.6).tanh() * 2.6 / divisor;
        let push = (moved.scaled(reach) - self.drive).scaled(0.24);
        self.drive = self.drive + push;
        let velocity = self.center_velocity - self.center.scaled(stiffness) + push.scaled(-0.52);
        self.center_velocity = velocity.scaled(0.916);
        self.center = self.center + self.center_velocity;
        self.prior = position;
        self.simulated = time;
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Ripple {
    pub point: Vector,
    pub progress: f64,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Node {
    pub point: Vector,
    pub radius: f64,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Frame {
    pub position: Vector,
    pub opacity: f64,
    pub is_animating: bool,
    pub ripples: List<Ripple, RIPPLE_LIMIT>,
    pub morph: f64,
    pub press: f64,
    pub scale: f64,
    pub stretch: f64,
    pub axis: Vector,
    pub tucked: f64,
    pub trail: List<Node, TRAIL_LIMIT>,
}

struct Smear {
    held: f64,
    grown: f64,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Motion {
    display_width: f64,
    segments: Vec<Segment>,
    gesture: Gesture,
    press: Option<Interval>,
    smear: Option<Interval>,
    burst: TapBurst,
    slow_clicks: bool,
    last_timestamp: Option<u64>,
    drift: Drift,
    reduced: bool,
}

pub(super) fn timestamp(seconds: f64) -> u64 {
    (seconds * NANOSECONDS).round() as u64
}

impl Motion {
    pub fn new(point: Vector, now: f64) -> Self {
        Self::reusing(Vec::with_capacity(SEGMENT_LIMIT), Vec::with_capacity(RIPPLE_LIMIT), point, now)
    }

    fn reusing(mut segments: Vec<Segment>, rings: Vec<Ring>, point: Vector, now: f64) -> Self {
        segments.clear();
        segments.push(Segment::stationary(now, point));
        Self {
            display_width: DEFAULT_WIDTH,
            segments,
            gesture: Gesture::Idle,
            press: None,
            smear: None,
            burst: TapBurst::reusing(rings),
            slow_clicks: false,
            last_timestamp: None,
            drift: Drift::at(now, point),
            reduced: false,
        }
    }

    pub fn set_display_width(&mut self, width: f64) {
        self.display_width = width.max(1.0);
    }

    fn last(&self) -> &Segment {
        &self.segments[self.segments.len() - 1]
    }

    fn settle_at(&mut self, point: Vector, time: f64) {
        self.segments.clear();
        self.segments.push(Segment::stationary(time, point));
        self.drift = Drift::at(time, active(&self.segments, time).position(time));
    }

    fn restart(&mut self, point: Vector, now: f64, reduced: bool, held: bool) {
        let timestamp = timestamp(now);
        let (segments, rings) = (std::mem::take(&mut self.segments), std::mem::take(&mut self.burst.rings));
        *self = Self {
            display_width: self.display_width,
            reduced,
            last_timestamp: Some(timestamp),
            ..Self::reusing(segments, rings, point, now)
        };
        if held {
            self.gesture = Gesture::Pressed { contact: Contact { point, timestamp }, can_tap: false };
        }
    }

    pub fn set_reduced(&mut self, reduced: bool, now: f64) {
        if reduced != self.reduced {
            let held = self.gesture != Gesture::Idle;
            self.restart(self.last().target, now, reduced, held);
        }
    }

    pub fn position(&self, now: f64) -> Vector {
        self.last().position(now)
    }

    pub fn jump(&mut self, point: Vector, now: f64) {
        self.settle_at(point, now);
    }

    pub fn arrive(&mut self, dock: Vector, now: f64) -> bool {
        let moved = self.update(dock, now, false, &[], false, None);
        if moved {
            self.cross(dock);
        }
        moved
    }

    pub fn cross(&mut self, dock: Vector) {
        if let Some(segment) = self.segments.last_mut() {
            segment.cross(dock);
        }
    }

    pub fn update(
        &mut self,
        point: Vector,
        now: f64,
        held: bool,
        samples: &[Sample],
        reduced: bool,
        from: Option<Vector>,
    ) -> bool {
        let unchanged = reduced == self.reduced && self.last().target == point && held == (self.gesture != Gesture::Idle);
        if unchanged && (reduced || samples.is_empty()) {
            return false;
        }
        if reduced {
            self.restart(point, now, true, held);
            return true;
        }
        self.reduced = false;
        let current = timestamp(now);
        for sample in samples {
            let stamp = if sample.timestamp == 0 { current } else { sample.timestamp.min(current) };
            self.record(Sample { timestamp: stamp, ..*sample }, from);
        }
        if held != (self.gesture != Gesture::Idle) {
            self.restart(point, now, false, held);
        } else if self.last().target != point {
            self.record(Sample { point, timestamp: current, kind: SampleKind::Move, duration: None }, None);
        }
        true
    }

    fn rest(&mut self, still: bool, point: Vector, time: f64) {
        if !still {
            append(&mut self.segments, Segment::stationary(time, point));
        }
    }

    fn record(&mut self, sample: Sample, from: Option<Vector>) {
        let stamp = self.last_timestamp.map_or(sample.timestamp, |last| last.max(sample.timestamp));
        let time = swift_math::max(stamp as f64 / NANOSECONDS, self.last().start);
        let gap = self.last_timestamp.map_or(f64::INFINITY, |last| (stamp - last) as f64 / NANOSECONDS);
        self.last_timestamp = Some(stamp);
        let point = sample.point;
        let end = self.last().end();
        let still = time < end && self.last().target == point;
        match self.gesture.advance(sample.kind, Contact { point, timestamp: stamp }) {
            Effect::Track => self.track(sample, time, gap, from),
            Effect::Press => {
                self.smear = None;
                let start = match self.burst.follows(stamp).filter(|_| !self.slow_clicks) {
                    Some(previous) => match self.press {
                        Some(press) if previous.seconds() >= press.start => press.start,
                        _ => previous.seconds(),
                    },
                    None => if still { end } else { time },
                };
                self.press = Some(Interval { start, end: None });
                self.rest(still, point, time);
            }
            Effect::Drop => {
                if let Some(press) = &mut self.press {
                    press.end_press(time);
                }
                if let Some(smear) = &mut self.smear {
                    smear.end = Some(time);
                }
                self.rest(false, point, time);
            }
            Effect::None => {}
            Effect::Pickup(pressed) => {
                self.burst.forget_tap();
                self.slow_clicks = false;
                match &mut self.press {
                    Some(press) if press.end.is_none() => press.started_by(time),
                    press => *press = Some(Interval { start: time, end: None }),
                }
                self.smear = Some(Interval { start: time, end: None });
                self.settle_at(pressed, time);
                self.follow(point, time, gap);
            }
            Effect::Release => {
                self.release(still, end, time);
                self.burst.forget_tap();
                self.rest(still, point, time);
            }
            Effect::Tap(contact) => {
                self.release(still, end, time);
                if self.slow_clicks {
                    let start = self.press.map_or(contact.seconds(), |press| press.start);
                    self.burst.forget_tap();
                    self.burst.ring(contact.point, start + PRESS_SECONDS);
                } else {
                    if self.burst.follows(contact.timestamp).is_some() {
                        self.simulate(time);
                    }
                    self.burst.tap(contact, time);
                }
                self.rest(still, point, time);
            }
        }
    }

    fn release(&mut self, still: bool, end: f64, time: f64) {
        if let Some(press) = &mut self.press {
            if !still {
                press.started_by(time);
            }
            press.end_press(if still { end } else { time });
        }
    }

    fn track(&mut self, sample: Sample, time: f64, gap: f64, from: Option<Vector>) {
        let point = sample.point;
        let idle = self.gesture == Gesture::Idle;
        if idle {
            self.slow_clicks = sample.duration.is_some();
            if self.slow_clicks {
                self.burst.forget_tap();
            }
        }
        if self.last().target == point {
            return;
        }
        if let Some(press) = &mut self.press
            && time < press.start
        {
            press.start = time;
            if press.end.is_some() {
                press.end = Some(time + PRESS_SECONDS);
            }
        }
        if idle {
            self.smear = None;
            if let Some(duration) = sample.duration {
                let remaining = (duration - (time + sample.timestamp as f64 / -NANOSECONDS)).max(1e-6);
                let origin = from.unwrap_or_else(|| self.last().position(time));
                append(&mut self.segments, Segment::new(time, point, origin, Curve::Slow { duration: remaining }));
                self.drift = Drift::at(time, active(&self.segments, time).position(time));
                return;
            }
        }
        self.follow(point, time, gap);
    }

    fn follow(&mut self, target: Vector, time: f64, gap: f64) {
        let last = self.last().clone();
        if last.target == target {
            return;
        }
        let held = self.gesture != Gesture::Idle;
        let width = self.display_width.max(1.0);
        let origin = last.position(time);
        let distance = (target - last.target).length();
        let speed = distance / if gap < 0.004 { 0.004 } else { gap };
        let nearby = width * 0.1 > distance;
        let tracks = if gap > 0.08 { held } else { held || nearby || width * 6.2 >= speed };
        let curve = if tracks {
            let mut omega = smooth(((target - origin).length() + -6.0) / 25.0) * 160.0 + 33.0;
            if gap < 0.022 {
                omega += smooth((speed + -100.0) / 350.0) * 280.0;
            }
            let velocity = (origin - last.position(time + -0.001)).scaled(1000.0);
            Curve::Tracking { omega, velocity, rounds: !held && width * 3.0 < speed }
        } else if gap > 0.08 && (nearby || (gap <= 0.15 && width * 3.0 >= speed)) {
            Curve::Approach
        } else {
            let continues = gap <= 0.08 && last.flight_duration() > 0.0;
            Curve::Flight { duration: if continues { gap.clamp(0.004, 0.016) } else { FLIGHT_SECONDS } }
        };
        append(&mut self.segments, Segment::new(time, target, origin, curve));
    }

    fn simulate(&mut self, now: f64) {
        let first = self.segments[0].start;
        let earliest = swift_math::max(now + -CATCH_UP_SECONDS, first);
        if self.drift.simulated < earliest {
            self.drift = Drift::at(earliest, active(&self.segments, earliest).position(earliest));
        }
        let width = self.display_width.max(1.0);
        let mut time = self.drift.simulated + STEP_SECONDS;
        while time <= now {
            self.drift.step(time, active(&self.segments, time), self.burst.rounds(time), width);
            time += STEP_SECONDS;
        }
    }

    fn press_amount(&self, now: f64) -> (f64, bool) {
        let Some(press) = self.press else { return (0.0, false) };
        let deadline = press.end.map_or(press.start + PRESS_SECONDS, |end| end + RELEASE_SECONDS);
        let released = press.end.map_or(0.0, |end| smooth((now - end) / RELEASE_SECONDS));
        (smooth((now - press.start) / PRESS_SECONDS) * (1.0 - released), now < deadline)
    }

    fn smear_amount(&self, now: f64) -> Option<Smear> {
        let smear = self.smear?;
        let held = smear.end.map_or(1.0, |end| 1.0 - smooth((now - end) / DROP_SECONDS));
        (held > 0.0).then(|| Smear { held, grown: smooth((now - smear.start) / PICKUP_SECONDS) })
    }

    fn flight(segment: &Segment, now: f64, trail_start: f64, solid: bool) -> (f64, f64, f64) {
        let Curve::Flight { duration } = segment.curve else { return (1.0, 1.0, trail_start) };
        let progress = smooth(segment.elapsed(now) / duration);
        let lasting = segment.flight_duration();
        if lasting <= 0.0 || solid || !segment.fades {
            return (progress, 1.0, trail_start);
        }
        let start = if progress >= 0.7 {
            swift_math::max(trail_start, segment.start + lasting * FADE_TRAIL_FRACTION)
        } else {
            trail_start
        };
        let leaving = 1.0 - smooth(progress / 0.2);
        let arriving = smooth((progress + -0.7) / 0.3);
        (progress, if leaving > arriving { leaving } else { arriving }, start)
    }

    fn resting_position(segment: &Segment, now: f64) -> (Vector, bool) {
        let position = segment.position(now);
        let moving = match segment.curve {
            Curve::Slow { duration } => now < segment.start + duration,
            _ => {
                (position - segment.target).length() > REST_DISTANCE
                    || (segment.position(now + 0.016) - position).length() > REST_DISTANCE
            }
        };
        (if moving { position } else { segment.target }, moving)
    }

    fn trail_path(&self, now: f64, start: f64, position: Vector, scale: f64, limit: f64, step: f64) -> (List<Node, TRAIL_LIMIT>, f64) {
        let mut nodes = List::default();
        let mut length = 0.0;
        if start >= now || limit <= 0.0 {
            return (nodes, length);
        }
        let mut time = now;
        let mut last = position;
        loop {
            time = swift_math::max(start, time + step);
            let moved = active(&self.segments, time).position(time) - last;
            let distance = moved.length();
            if distance >= REST_DISTANCE {
                if nodes.is_empty() {
                    nodes.push(Node { point: Vector::ZERO, radius: 0.0 });
                }
                let total = length + distance;
                let fraction = ((limit - length) / distance).min(1.0);
                length = if total < limit { total } else { limit };
                last = last + moved.scaled(fraction);
                let kept = nodes.push(Node { point: (last - position).divided(scale), radius: length });
                if !kept || total >= limit {
                    return (nodes, length);
                }
            }
            if start >= time {
                return (nodes, length);
            }
        }
    }

    pub fn frame(&mut self, now: f64) -> Frame {
        self.framed(now, false)
    }

    pub fn framed(&mut self, now: f64, solid: bool) -> Frame {
        self.simulate(now);
        let segment = self.last().clone();
        let (press, pressing) = self.press_amount(now);
        let smear = self.smear_amount(now);
        let (held, grown) = smear.as_ref().map_or((0.0, 0.0), |smear| (smear.held, smear.grown));
        let flying = segment.flight_duration() > 0.0;
        let Drift { center, tail, shape, recovery, .. } = self.drift;
        let trail_seconds = match smear {
            Some(_) => held * 0.16,
            None => smooth((tail.phase + -0.8) / 0.19) * if flying { 0.00851 } else { 0.01276 },
        };
        let oldest = self.smear.map_or(f64::NEG_INFINITY, |smear| smear.start);
        let trail_start = swift_math::max(now - trail_seconds, oldest);
        let (progress, opacity, trail_start) = Self::flight(&segment, now, trail_start, solid);
        let (position, moving) = Self::resting_position(&segment, now);

        let scale = (press * -0.125 + 1.0) * 1.04;
        let (limit, step) = if smear.is_some() { (held * 76.0, -0.003) } else { (160.0, -STEP_SECONDS) };
        let (mut trail, length) = self.trail_path(now, trail_start, position, scale, limit, step);

        let dragged = held * (grown * (1.0 - (length / -14.0).exp()));
        let rounded = if shape.phase >= 0.6 {
            let short = 0.8 - shape.phase;
            let short = if short >= 0.0 { short } else { 0.0 };
            short * short / -0.28 + 1.0
        } else {
            shape.phase / 0.7
        };
        let (morph, stretch, visible) = if smear.is_some() {
            (dragged * 0.525, 0.0, held)
        } else {
            (rounded, smooth(rounded) * ((center.length() * 4.6 / 10.75 * 0.6).tanh() * 0.13), 1.0)
        };
        let reach = length / scale;
        let tucked = (grown * -0.84 + 1.0) * smooth(reach / 5.0) * visible;
        let radii = TrailRadii {
            comet: smear.is_none() && (flying || self.burst.rounds(now)),
            flying,
            spread: smooth(reach / 15.0),
            held,
            grown,
            dragged,
            length,
            scale,
        };
        trail.iter_mut().for_each(|node| node.radius = radii.at(node.radius));

        let ripples = self.burst.ripples(now);
        let is_animating = moving
            || progress < 1.0
            || pressing
            || !ripples.is_empty()
            || !trail.is_empty()
            || (smear.is_none() && shape != Spring::default());
        let span = center.length();
        Frame {
            position,
            opacity,
            is_animating,
            ripples,
            morph: morph * (1.0 - recovery),
            press,
            scale,
            stretch,
            axis: center.divided(if span <= 1e-8 { 1e-8 } else { span }),
            tucked: tucked * (1.0 - recovery),
            trail,
        }
    }
}

struct TrailRadii {
    comet: bool,
    flying: bool,
    spread: f64,
    held: f64,
    grown: f64,
    dragged: f64,
    length: f64,
    scale: f64,
}

impl TrailRadii {
    fn at(&self, distance: f64) -> f64 {
        let fraction = distance / self.length;
        if self.comet {
            let (peak, power) = if self.flying { (1.0, 1.21) } else { (1.09, 1.35) };
            let taper = smooth(fraction.powf(power));
            return (self.spread * ((peak + -1.0) - (peak + -0.18) * taper) + 1.0) * DOT_RADIUS;
        }
        let glow = (distance / self.scale / -38.0).exp();
        let fall = 1.0 - fraction * fraction;
        let taper = smooth(fraction.powf(1.25));
        let head = self.dragged * 0.95 + 3.16;
        let core = (self.held * 0.65 + 0.35) * (head + (0.835 - head) * taper);
        let halo = 1.15 * (0.85 + fall * (glow * 1.75));
        halo + self.grown * (core - halo)
    }
}
