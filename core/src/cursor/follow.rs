use super::Vector;
use super::dock::{Crossing, Nested, SHOWN_BEYOND, nest};
use super::motion::{Frame, Motion, Sample, SampleKind};

const TRAVEL_GRACE_SECONDS: f64 = 0.1;
const ARRIVAL_DISTANCE: f64 = 1.0;

#[derive(Clone, Debug, PartialEq)]
pub struct Follower {
    pub motion: Motion,
    target: Vector,
    held: bool,
    travel_ends: f64,
    dock: Option<Vector>,
    crossing: Option<Crossing>,
}

pub struct Docked {
    pub frame: Frame,
    pub nested: Nested,
    pub arrived: bool,
}

impl Follower {
    pub fn new(point: Vector, now: f64) -> Self {
        Self {
            motion: Motion::new(point, now),
            target: point,
            held: false,
            travel_ends: f64::NEG_INFINITY,
            dock: None,
            crossing: None,
        }
    }

    pub fn leaving(dock: Vector, now: f64) -> Self {
        Self { dock: Some(dock), ..Self::new(dock, now) }
    }

    pub fn arrive(&mut self, dock: Vector, now: f64) -> bool {
        self.held = false;
        self.travel_ends = f64::NEG_INFINITY;
        self.target = dock;
        self.dock = Some(dock);
        self.crossing = Some(Crossing::Arrival);
        self.motion.arrive(dock, now)
    }

    pub fn docked_frame(&mut self, now: f64, blossom: bool, dock: Option<Vector>) -> Docked {
        let arriving = self.crossing == Some(Crossing::Arrival);
        if let Some(moved) = dock.filter(|dock| arriving && self.dock != Some(*dock)) {
            self.arrive(moved, now);
        }
        let mut frame = self.motion.framed(now, blossom);
        let arrived = arriving && (dock.is_none() || !frame.is_animating);
        let nested = nest(&mut frame, self.crossing, dock);
        self.crossing = nested.crossing;
        Docked { frame, nested, arrived }
    }

    pub fn travel(&mut self, from: Vector, to: Vector, duration: f64, now: f64, reduced: bool) -> bool {
        if self.held {
            return false;
        }
        self.travel_ends = now + duration + TRAVEL_GRACE_SECONDS;
        self.feed(SampleKind::Move, to, now, reduced, Some((from, duration)))
    }

    pub fn event(&mut self, kind: SampleKind, point: Vector, now: f64, reduced: bool) -> bool {
        if kind == SampleKind::Move && now < self.travel_ends {
            if (point - self.target).length() < ARRIVAL_DISTANCE {
                self.travel_ends = f64::NEG_INFINITY;
            }
            return false;
        }
        self.travel_ends = f64::NEG_INFINITY;
        match kind {
            SampleKind::Down | SampleKind::Drag => self.held = true,
            SampleKind::Up => self.held = false,
            SampleKind::Move => {}
        }
        self.feed(kind, point, now, reduced, None)
    }

    fn feed(&mut self, kind: SampleKind, point: Vector, now: f64, reduced: bool, travel: Option<(Vector, f64)>) -> bool {
        self.target = point;
        let sample = Sample {
            point,
            timestamp: super::motion::timestamp(now),
            kind,
            duration: travel.map(|(_, duration)| duration),
        };
        let from = travel.map(|(from, _)| from);
        let Some(dock) = self.dock.take() else {
            return self.motion.update(point, now, self.held, &[sample], reduced, from);
        };
        let interrupted = self.crossing.take() == Some(Crossing::Arrival);
        if kind != SampleKind::Move || reduced {
            if !interrupted {
                self.motion.jump(point, now);
            }
            return self.motion.update(point, now, self.held, &[sample], reduced, from);
        }
        let crosses = !interrupted || (self.motion.position(now) - dock).length() < SHOWN_BEYOND;
        self.crossing = Some(Crossing::Departure);
        let from = if interrupted { None } else { from.map(|_| dock) };
        let moved = self.motion.update(point, now, self.held, &[sample], reduced, from);
        if moved && crosses {
            self.motion.cross(dock);
        }
        moved
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const START: Vector = Vector { x: 60.0, y: 50.0 };
    const END: Vector = Vector { x: 150.0, y: 110.0 };

    #[test]
    fn steps_of_a_timed_move_do_not_change_its_course() {
        let mut follower = Follower::new(START, 10.0);
        assert!(follower.travel(START, END, 0.2, 10.0, false));
        let mut alone = follower.clone();
        assert!(!follower.event(SampleKind::Move, Vector { x: 100.0, y: 80.0 }, 10.1, false));
        assert_eq!(follower.motion.frame(10.15), alone.motion.frame(10.15));
        assert!(!follower.event(SampleKind::Move, END, 10.2, false));
        assert!(follower.event(SampleKind::Move, START, 10.21, false));
    }

    #[test]
    fn a_click_after_a_timed_move_leaves_one_ring_and_rests() {
        let mut follower = Follower::new(START, 10.0);
        follower.travel(START, END, 0.2, 10.0, false);
        follower.event(SampleKind::Move, END, 10.2, false);
        follower.event(SampleKind::Down, END, 10.25, false);
        follower.event(SampleKind::Up, END, 10.26, false);
        let clicked = follower.motion.frame(10.4);
        assert_eq!((clicked.position, clicked.ripples.len(), clicked.ripples[0].point), (END, 1, END));
        assert!(!follower.motion.frame(11.5).is_animating);
    }

    #[test]
    fn dragging_smears_until_release_and_ignores_timed_moves() {
        let mut follower = Follower::new(START, 10.0);
        follower.event(SampleKind::Down, START, 10.1, false);
        assert!(!follower.travel(START, END, 0.2, 10.12, false));
        follower.event(SampleKind::Drag, END, 10.15, false);
        assert!(!follower.motion.frame(10.2).trail.is_empty());
        follower.event(SampleKind::Up, END, 10.3, false);
        assert!(follower.motion.frame(12.0).trail.is_empty());
    }

    #[test]
    fn a_docked_cursor_flies_out_through_the_edge_and_back() {
        let mut follower = Follower::leaving(START, 10.0);
        assert!(follower.travel(END, END, 0.2, 10.0, false));
        let leaving = follower.docked_frame(10.02, true, Some(START));
        assert!(leaving.nested.shown < 1.0 && !leaving.nested.entering);
        assert_eq!(leaving.nested.crossing, Some(Crossing::Departure));
        let out = follower.docked_frame(10.4, true, Some(START));
        assert_eq!((out.frame.position, out.nested.shown, out.nested.crossing), (END, 1.0, None));
        assert!(follower.arrive(START, 12.0));
        assert!(!follower.docked_frame(12.05, true, Some(START)).arrived);
        let home = follower.docked_frame(14.0, true, Some(START));
        assert_eq!((home.frame.position, home.nested.shown, home.arrived), (START, 0.0, true));
    }

    #[test]
    fn a_docked_cursor_that_clicks_first_appears_where_it_clicks() {
        let mut follower = Follower::leaving(START, 10.0);
        follower.event(SampleKind::Down, END, 10.0, false);
        let pressed = follower.docked_frame(10.0, true, Some(START));
        assert_eq!((pressed.frame.position, pressed.nested.crossing), (END, None));
    }

    #[test]
    fn an_arrival_follows_the_dock_and_gives_way_to_the_next_move() {
        let mut follower = Follower::new(END, 10.0);
        follower.arrive(START, 11.0);
        let moved = Vector { x: 90.0, y: 50.0 };
        assert!(!follower.docked_frame(11.01, true, Some(moved)).arrived);
        assert_eq!(follower.docked_frame(14.0, true, Some(moved)).frame.position, moved);
        assert!(follower.event(SampleKind::Move, END, 14.1, false));
        assert_eq!(follower.docked_frame(14.11, true, Some(moved)).nested.crossing, Some(Crossing::Departure));
    }

    #[test]
    fn an_abandoned_timed_move_gives_way_to_the_next_event() {
        let mut follower = Follower::new(START, 10.0);
        follower.travel(START, END, 0.2, 10.0, false);
        follower.event(SampleKind::Move, Vector { x: 80.0, y: 60.0 }, 10.05, false);
        assert!(follower.event(SampleKind::Move, START, 10.31, false));
        assert_eq!(follower.motion.frame(12.0).position, START);
    }
}
