use std::f64::consts::TAU;

const RESPONSE: f64 = 0.72;
const DAMPING_FRACTION: f64 = 1.0;
const ARC_HEIGHT: f64 = 50.0;
const TIME_STEP: f64 = 1.0 / 240.0;
const LONGEST_GAP: f64 = 1.0;
const GAP_RESUME: f64 = 1.0 / 60.0;
const MAX_STIFFNESS: f64 = 28_800.0;
const REST_SPEED: f64 = 0.06;
const REST_DISTANCE: f64 = 0.01;

const MAX_BLUR: f64 = 12.0;
const STROKE_OPACITY: f64 = 0.15;
const STROKE_INSET: f64 = 0.25;
const SHADOW_OUTSET: f64 = 30.0;

const PANEL_INSET: f64 = 10.0;
const ARROW_OFFSET: (f64, f64) = (31.0, 60.0);
const ARROW_SIDE: f64 = 100.0;

const ARROW_WAIT: f64 = 0.5;
const ARROW_STRETCH: f64 = 0.25;
const ARROW_REST: f64 = 4.0;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Rect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl Rect {
    fn mid_x(self) -> f64 {
        self.x + self.width / 2.0
    }

    fn mid_y(self) -> f64 {
        self.y + self.height / 2.0
    }

    fn max_x(self) -> f64 {
        self.x + self.width
    }

    fn integral(self) -> Self {
        let (x, y) = (self.x.floor(), self.y.floor());
        Self { x, y, width: self.max_x().ceil() - x, height: (self.y + self.height).ceil() - y }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Capture {
    pub frame: Rect,
    pub corner_radius: f64,
    pub has_image: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Spring {
    pub progress: f64,
    pub velocity: f64,
    pub force: f64,
    pub time: f64,
}

impl Spring {
    fn step(&mut self, stiffness: f64, damping: f64) {
        let speed = TIME_STEP * 0.5 * self.force + self.velocity;
        self.progress += TIME_STEP * speed;
        self.force = -damping * speed + stiffness * (1.0 - self.progress);
        self.velocity = TIME_STEP * 0.5 * self.force + speed;
        self.time += TIME_STEP;
    }

    fn rests(&self) -> bool {
        let busiest = (self.velocity * self.velocity).max(self.force * self.force);
        busiest <= REST_SPEED * REST_SPEED && (1.0 - self.progress).abs() <= REST_DISTANCE
    }

    pub fn advance(&mut self, now: f64) -> bool {
        if !now.is_finite() {
            return self.rests();
        }
        let stiffness = (TAU / RESPONSE).powi(2).min(MAX_STIFFNESS);
        let damping = 2.0 * DAMPING_FRACTION * stiffness.sqrt();
        if now - self.time > LONGEST_GAP {
            self.time = now - GAP_RESUME;
        }
        while self.time < now {
            self.step(stiffness, damping);
        }
        self.rests()
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Frame {
    pub rect: Rect,
    pub corner_radius: f64,
    pub source_opacity: f64,
    pub source_blur: f64,
    pub target_opacity: f64,
    pub target_blur: f64,
    pub destination_shadow: f64,
    pub stroke_opacity: f64,
    pub stroke_radius: f64,
}

pub fn arc(progress: f64, source: Rect, destination: Rect) -> Rect {
    let (from_x, from_y) = (source.mid_x(), source.mid_y());
    let (to_x, to_y) = (destination.mid_x(), destination.mid_y());
    let control_x = 2.0 * ((from_x + to_x) * 0.5 - from_x * 0.25 - to_x * 0.25);
    let control_y = 2.0 * (ARC_HEIGHT + from_y.max(to_y) - from_y * 0.25 - to_y * 0.25);
    let rest = 1.0 - progress;
    let (start, bend, end) = (rest * rest, progress * (rest + rest), progress * progress);
    let width = progress.mul_add(destination.width - source.width, source.width);
    let height = progress.mul_add(destination.height - source.height, source.height);
    Rect {
        x: end * to_x + (start * from_x + bend * control_x) - width * 0.5,
        y: end * to_y + (start * from_y + bend * control_y) - height * 0.5,
        width,
        height,
    }
}

pub fn frame(progress: f64, source: &Capture, destination: &Capture) -> Frame {
    let shown = progress.clamp(0.0, 1.0);
    let corner_radius = source.corner_radius + progress * (destination.corner_radius - source.corner_radius);
    let blends = source.has_image && destination.has_image;
    let blur = |amount: f64| if blends { MAX_BLUR * amount } else { 0.0 };
    Frame {
        rect: arc(progress, source.frame, destination.frame).integral(),
        corner_radius,
        source_opacity: match (source.has_image, destination.has_image) {
            (false, _) => 0.0,
            (true, false) => 1.0,
            (true, true) => 1.0 - shown,
        },
        source_blur: blur(shown),
        target_opacity: match (source.has_image, destination.has_image) {
            (_, false) => 0.0,
            (false, true) => 1.0,
            (true, true) => shown,
        },
        target_blur: blur(1.0 - shown),
        destination_shadow: shown,
        stroke_opacity: STROKE_OPACITY * shown,
        stroke_radius: (corner_radius - STROKE_INSET).max(0.0),
    }
}

pub fn on_screen(rect: Rect, screen: Rect) -> Rect {
    Rect {
        x: rect.x - screen.x - SHADOW_OUTSET,
        y: rect.y - screen.y - SHADOW_OUTSET,
        width: rect.width + 2.0 * SHADOW_OUTSET,
        height: rect.height + 2.0 * SHADOW_OUTSET,
    }
    .integral()
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Placement {
    pub panel: Rect,
    pub arrow: Rect,
}

pub fn place(settings: Rect, heading: Option<Rect>, primary_height: f64, width: f64, height: f64) -> Placement {
    let bottom = primary_height - settings.y - settings.height;
    let base = heading.map_or(bottom, |heading| bottom.max(primary_height - settings.y - heading.y - height));
    let panel =
        Rect { x: settings.max_x() - width - PANEL_INSET, y: base + PANEL_INSET, width, height }.integral();
    let (x, y) = ARROW_OFFSET;
    Placement { panel, arrow: Rect { x: panel.x + x, y: panel.y + y, width: ARROW_SIDE, height: ARROW_SIDE } }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Pulse {
    pub stretched: bool,
    pub wait: f64,
}

pub fn arrow_pulse(visible: f64, hovered: Option<f64>) -> Pulse {
    if let Some(hovered) = hovered {
        let left = ARROW_STRETCH - hovered.max(0.0);
        return Pulse { stretched: left > 0.0, wait: if left > 0.0 { left } else { ARROW_REST } };
    }
    let visible = visible.max(0.0);
    if visible < ARROW_WAIT {
        return Pulse { stretched: false, wait: ARROW_WAIT - visible };
    }
    let turn = (visible - ARROW_WAIT) % (ARROW_STRETCH + ARROW_REST);
    if turn < ARROW_STRETCH {
        Pulse { stretched: true, wait: ARROW_STRETCH - turn }
    } else {
        Pulse { stretched: false, wait: ARROW_STRETCH + ARROW_REST - turn }
    }
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Phase {
    #[default]
    Pending,
    Arriving,
    Presented,
    Returning,
    Ended,
}

impl Phase {
    pub const ALL: [Self; 5] = [Self::Pending, Self::Arriving, Self::Presented, Self::Returning, Self::Ended];
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Event {
    SettingsShown,
    SettingsHidden,
    Landed,
    Back,
}

impl Event {
    pub const ALL: [Self; 4] = [Self::SettingsShown, Self::SettingsHidden, Self::Landed, Self::Back];
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum Action {
    #[default]
    None,
    FlyOut,
    Retarget,
    Present,
    Hide,
    FlyBack,
    Finish,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Move {
    pub phase: Phase,
    pub action: Action,
}

const LAUNCH_LIMIT: f64 = 60.0;
const APPEARANCE_LIMIT: f64 = 5.0;

pub fn stops_waiting(requested: f64, launched: Option<f64>) -> bool {
    launched.map_or(requested >= LAUNCH_LIMIT, |launched| launched >= APPEARANCE_LIMIT)
}

pub fn next(phase: Phase, event: Event, flies: bool) -> Move {
    let (phase, action) = match (phase, event) {
        (Phase::Pending, Event::SettingsShown) if flies => (Phase::Arriving, Action::FlyOut),
        (Phase::Pending | Phase::Presented, Event::SettingsShown) => (Phase::Presented, Action::Present),
        (Phase::Arriving, Event::SettingsShown) => (Phase::Arriving, Action::Retarget),
        (Phase::Arriving, Event::Landed) => (Phase::Presented, Action::Present),
        (Phase::Arriving | Phase::Presented, Event::SettingsHidden) => (Phase::Presented, Action::Hide),
        (Phase::Presented, Event::Back) if flies => (Phase::Returning, Action::FlyBack),
        (Phase::Pending | Phase::Arriving | Phase::Presented, Event::Back) => (Phase::Ended, Action::Finish),
        (Phase::Returning, Event::Landed) => (Phase::Ended, Action::Finish),
        (Phase::Pending, Event::SettingsHidden | Event::Landed)
        | (Phase::Presented, Event::Landed)
        | (Phase::Returning, Event::SettingsShown | Event::SettingsHidden | Event::Back)
        | (Phase::Ended, _) => (phase, Action::None),
    };
    Move { phase, action }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ROW: Rect = Rect { x: 100.0, y: 500.0, width: 524.0, height: 76.0 };
    const PANEL: Rect = Rect { x: 700.0, y: 120.0, width: 531.0, height: 110.0 };

    fn capture(frame: Rect, corner_radius: f64) -> Capture {
        Capture { frame, corner_radius, has_image: true }
    }

    #[test]
    fn the_flight_starts_on_the_row_and_lands_on_the_panel() {
        let (row, panel) = (capture(ROW, 24.0), capture(PANEL, 14.0));
        let (start, end) = (frame(0.0, &row, &panel), frame(1.0, &row, &panel));
        assert_eq!((start.rect, start.corner_radius, start.source_opacity, start.target_opacity), (ROW, 24.0, 1.0, 0.0));
        assert_eq!((end.rect, end.corner_radius, end.source_opacity, end.target_opacity), (PANEL, 14.0, 0.0, 1.0));
        assert_eq!((start.source_blur, start.target_blur, end.source_blur, end.target_blur), (0.0, 12.0, 12.0, 0.0));
        assert_eq!((start.stroke_opacity, end.stroke_opacity, end.stroke_radius), (0.0, 0.15, 13.75));
    }

    #[test]
    fn the_arc_passes_fifty_points_above_the_higher_end() {
        let middle = arc(0.5, ROW, PANEL);
        assert_eq!(middle.mid_y(), ROW.mid_y() + 50.0);
        assert_eq!(middle.mid_x(), (ROW.mid_x() + PANEL.mid_x()) / 2.0);
    }

    #[test]
    fn the_spring_rises_without_overshoot_and_rests_near_one_second() {
        let mut spring = Spring::default();
        let mut last = 0.0;
        let landed = (1..200).map(|index| f64::from(index) / 60.0).find(|now| {
            let rests = spring.advance(*now);
            assert!(spring.progress >= last && spring.progress <= 1.0);
            last = spring.progress;
            rests
        });
        assert!((1.0..1.15).contains(&landed.unwrap()), "{landed:?}");
    }

    #[test]
    fn a_long_stall_resumes_one_frame_later() {
        let mut spring = Spring::default();
        spring.advance(0.1);
        let before = spring.progress;
        spring.advance(5.0);
        assert!(spring.progress > before && spring.progress < 0.5);
    }

    #[test]
    fn the_way_back_needs_a_landed_panel() {
        for phase in Phase::ALL {
            let back = next(phase, Event::Back, true).action;
            assert_eq!(back == Action::FlyBack, phase == Phase::Presented);
            assert_ne!(next(phase, Event::Back, false).action, Action::FlyBack);
        }
    }

    #[test]
    fn nothing_flies_without_motion() {
        for phase in [Phase::Pending, Phase::Presented, Phase::Ended] {
            for event in Event::ALL {
                assert!(!matches!(next(phase, event, false).action, Action::FlyOut | Action::FlyBack));
            }
        }
    }

    #[test]
    fn the_panel_rises_to_the_heading_but_never_below_the_window() {
        let settings = Rect { x: 200.0, y: 100.0, width: 720.0, height: 620.0 };
        let heading = |y| Some(Rect { x: 220.0, y, width: 300.0, height: 20.0 });
        let place = |heading| place(settings, heading, 900.0, 531.0, 110.0).panel;
        assert_eq!(place(None), Rect { x: 379.0, y: 190.0, width: 531.0, height: 110.0 });
        assert_eq!(place(heading(400.0)).y, 300.0);
        assert_eq!(place(heading(610.0)).y, 190.0);
    }
}
