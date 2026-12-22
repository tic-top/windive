use std::f64::consts::{FRAC_PI_2, FRAC_PI_3, FRAC_PI_8, TAU};

use crate::motion::ease_smoothstep;

const SUBMIT_TIME_SCALE: f64 = 1.25;
const PRESS_END: f64 = 0.18;
const PRESS_DEPTH: f64 = 0.04;
const PULSE_RISE: f64 = 0.29 - 0.18;
const PULSE_PEAK: f64 = 0.29;
const PULSE_END: f64 = 0.64;
const PULSE_FADE: f64 = 0.12;
const PULSE_DECAY: f64 = 17.0;
const PULSE_FREQUENCY: f64 = 26.0;
const PILL_HEAD_START: f64 = 0.08;
const PILL_SHRINK: f64 = 0.13 - 0.04;
const PILL_DROP: f64 = 2.5;

const COLLAPSE_RESPONSE: f64 = 0.48;
const EXPAND_RESPONSE: f64 = 0.42;
const FOLD_DAMPING_FRACTION: f64 = 0.72011;
const FOLD_BLEND_DURATION: f64 = 0.25;
const FOLD_REST_DISTANCE: f64 = 0.001;
const FOLD_REST_SPEED: f64 = 0.01;
const FOLDED_OVERSHOOT: f64 = 4.5;
const EXPANDED_OVERSHOOT: f64 = 5.0;

const PRESSED_OPACITY: f64 = 0.36;
const HOVERED_OPACITY: f64 = 0.12;
const HIGHLIGHT_FADE: f64 = 0.2;
const EASE_OUT_X: f64 = 0.58;
const CURVE_BISECTIONS: u32 = 40;

const ORB_TURN_SPEED: f64 = 0.11728612573401893;
const ORB_SETTLE_SPEED: f64 = FRAC_PI_8;
const ORB_SETTLE_MINIMUM: f64 = 0.35;

const SHIMMER_PERIOD: f64 = 3.6;
const SHIMMER_SWEEP: f64 = 2.4;
const SHIMMER_START: f64 = -0.8;
const SHIMMER_WIDTH: f64 = 0.8;
const SHIMMER_TRAVEL: f64 = 1.8;
const SHIMMER_OPACITY: f64 = 0.42;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct SubmitMotion {
    pub press_scale: f64,
    pub pill_scale: f64,
    pub pill_shift: f64,
    pub settled: bool,
}

fn press_scale(x: f64) -> f64 {
    if x < PRESS_END {
        1.0 - PRESS_DEPTH * (FRAC_PI_2 * x / PRESS_END).sin()
    } else {
        1.0 - PRESS_DEPTH + PRESS_DEPTH * ease_smoothstep(((x - PRESS_END) / PULSE_RISE).min(1.0))
    }
}

fn pulse(x: f64) -> f64 {
    if x < PULSE_PEAK {
        return ease_smoothstep(((x - PRESS_END) / PULSE_RISE).clamp(0.0, 1.0));
    }
    let remaining = PULSE_END - x;
    if remaining <= 0.0 {
        return 0.0;
    }
    let t = x - PULSE_PEAK;
    let (sin, cos) = (PULSE_FREQUENCY * t).sin_cos();
    (-PULSE_DECAY * t).exp()
        * (cos + PULSE_DECAY / PULSE_FREQUENCY * sin)
        * ease_smoothstep((remaining / PULSE_FADE).min(1.0))
}

pub fn submit_duration() -> f64 {
    (PULSE_END - PILL_HEAD_START) * SUBMIT_TIME_SCALE
}

pub fn submit(elapsed: f64) -> SubmitMotion {
    let elapsed = elapsed.max(0.0);
    if elapsed >= submit_duration() {
        return SubmitMotion { press_scale: 1.0, pill_scale: 1.0, pill_shift: 0.0, settled: true };
    }
    let x = elapsed / SUBMIT_TIME_SCALE;
    let pulse = pulse(x + PILL_HEAD_START);
    SubmitMotion {
        press_scale: press_scale(x),
        pill_scale: 1.0 - PILL_SHRINK * pulse,
        pill_shift: PILL_DROP * pulse,
        settled: false,
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct FoldSpring {
    pub response: f64,
    pub damping_fraction: f64,
    pub blend_duration: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Fold {
    pub from: f64,
    pub to: f64,
    pub velocity: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct FoldSample {
    pub progress: f64,
    pub velocity: f64,
    pub settled: bool,
}

pub fn fold_spring(to: f64) -> FoldSpring {
    FoldSpring {
        response: if to == 1.0 { COLLAPSE_RESPONSE } else { EXPAND_RESPONSE },
        damping_fraction: FOLD_DAMPING_FRACTION,
        blend_duration: FOLD_BLEND_DURATION,
    }
}

pub fn fold(fold: Fold, elapsed: f64) -> FoldSample {
    let elapsed = elapsed.max(0.0);
    let spring = fold_spring(fold.to);
    let stiffness = TAU / spring.response;
    let decay = spring.damping_fraction * stiffness;
    let frequency = stiffness * (1.0 - spring.damping_fraction * spring.damping_fraction).sqrt();
    let distance = fold.from - fold.to;
    let swing = (fold.velocity + decay * distance) / frequency;
    let envelope = (-decay * elapsed).exp();
    if !(distance.is_finite() && swing.is_finite()) {
        return FoldSample { progress: fold.to, velocity: 0.0, settled: true };
    }
    if envelope * distance.hypot(swing) < FOLD_REST_DISTANCE
        && envelope * stiffness * distance.hypot(swing) < FOLD_REST_SPEED
    {
        return FoldSample { progress: fold.to, velocity: 0.0, settled: true };
    }
    let (sin, cos) = (frequency * elapsed).sin_cos();
    FoldSample {
        progress: fold.to + envelope * (distance * cos + swing * sin),
        velocity: envelope
            * ((swing * frequency - decay * distance) * cos - (distance * frequency + decay * swing) * sin),
        settled: false,
    }
}

pub fn fold_width(progress: f64, field_width: f64, diameter: f64) -> f64 {
    let width = field_width + progress * (diameter - field_width);
    if progress > 1.0 {
        diameter + FOLDED_OVERSHOOT * ((width - diameter) / FOLDED_OVERSHOOT).tanh()
    } else if progress < 0.0 {
        (field_width + EXPANDED_OVERSHOOT * ((width - field_width) / EXPANDED_OVERSHOOT).tanh()).max(1.0)
    } else {
        width
    }
}

pub fn fold_drop(progress: f64, diameter: f64, orb: f64) -> f64 {
    (orb - diameter) / 2.0 * progress.max(0.0)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Highlight {
    pub from: f64,
    pub to: f64,
    pub duration: f64,
}

pub fn highlight_target(enabled: bool, hovered: bool, pressed: bool, reduce_motion: bool) -> Highlight {
    let to = match (enabled, pressed, hovered) {
        (true, true, _) => PRESSED_OPACITY,
        (true, false, true) => HOVERED_OPACITY,
        _ => 0.0,
    };
    Highlight { from: to, to, duration: if pressed || reduce_motion { 0.0 } else { HIGHLIGHT_FADE } }
}

pub fn highlight_opacity(highlight: Highlight, elapsed: f64) -> f64 {
    if highlight.duration <= 0.0 || elapsed >= highlight.duration {
        return highlight.to;
    }
    if elapsed <= 0.0 {
        return highlight.from;
    }
    let eased = ease_out(elapsed / highlight.duration);
    highlight.from + (highlight.to - highlight.from) * eased
}

fn ease_out(time: f64) -> f64 {
    let (mut low, mut high) = (0.0, 1.0);
    for _ in 0..CURVE_BISECTIONS {
        let middle: f64 = (low + high) / 2.0;
        let x = middle * middle * (3.0 * (1.0 - middle) * EASE_OUT_X + middle);
        if x < time { low = middle } else { high = middle }
    }
    ease_smoothstep((low + high) / 2.0)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct OrbTurn {
    pub angle: f64,
    pub settled: bool,
}

pub fn orb_turn(from: f64, turning: bool, elapsed: f64) -> OrbTurn {
    let elapsed = elapsed.max(0.0);
    if turning {
        return OrbTurn { angle: from + ORB_TURN_SPEED * elapsed, settled: false };
    }
    let petal = (from / FRAC_PI_3).round() * FRAC_PI_3;
    let duration = ((petal - from).abs() / ORB_SETTLE_SPEED).max(ORB_SETTLE_MINIMUM);
    if elapsed >= duration {
        return OrbTurn { angle: petal, settled: true };
    }
    OrbTurn { angle: from + (petal - from) * ease_smoothstep(elapsed / duration), settled: false }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Shimmer {
    pub start: f64,
    pub end: f64,
    pub opacity: f64,
}

pub fn shimmer(time: f64) -> Shimmer {
    let phase = time.rem_euclid(SHIMMER_PERIOD);
    let travel = if phase < SHIMMER_SWEEP { SHIMMER_TRAVEL * phase / SHIMMER_SWEEP } else { SHIMMER_TRAVEL };
    let start = SHIMMER_START + travel;
    Shimmer { start, end: start + SHIMMER_WIDTH, opacity: SHIMMER_OPACITY }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NUDGE: f64 = 1e-9;

    fn close(a: f64, b: f64, tolerance: f64) {
        assert!((a - b).abs() <= tolerance, "{a} and {b} differ by more than {tolerance}");
    }

    #[test]
    fn submit_starts_and_ends_at_rest() {
        assert_eq!(submit(0.0), SubmitMotion { press_scale: 1.0, pill_scale: 1.0, pill_shift: 0.0, settled: false });
        assert_eq!(submit(-1.0), submit(0.0));
        assert_eq!(
            submit(submit_duration()),
            SubmitMotion { press_scale: 1.0, pill_scale: 1.0, pill_shift: 0.0, settled: true }
        );
        close(submit_duration(), 0.7, 1e-12);
    }

    #[test]
    fn submit_presses_the_header_then_dips_the_pill() {
        close(submit(0.225).press_scale, 0.96, 1e-12);
        close(submit(0.2625).pill_scale, 0.91, 1e-12);
        close(submit(0.2625).pill_shift, 2.5, 1e-12);
        assert_eq!(submit(0.12).pill_scale, 1.0);
        assert!(submit(0.42).pill_shift < 0.0);
    }

    #[test]
    fn submit_is_continuous_at_every_boundary() {
        for boundary in [0.125, 0.225, 0.2625, 0.3625, 0.55, submit_duration()] {
            let (before, after) = (submit(boundary - NUDGE), submit(boundary + NUDGE));
            close(before.press_scale, after.press_scale, 1e-7);
            close(before.pill_scale, after.pill_scale, 1e-7);
            close(before.pill_shift, after.pill_shift, 1e-6);
        }
    }

    #[test]
    fn fold_reaches_its_target_and_overshoots_once() {
        for (from, to) in [(0.0, 1.0), (1.0, 0.0)] {
            let motion = Fold { from, to, velocity: 0.0 };
            assert_eq!(fold(motion, 0.0).progress, from);
            let samples: Vec<_> = (0..2000).map(|index| fold(motion, f64::from(index) / 1000.0)).collect();
            let farthest = samples.iter().map(|sample| (sample.progress - to) * (to - from)).fold(0.0, f64::max);
            assert!((0.03..0.05).contains(&farthest), "{farthest}");
            let rest = samples.iter().position(|sample| sample.settled).unwrap();
            assert!(rest < 1000 && samples[rest..].iter().all(|sample| sample.settled && sample.progress == to));
        }
    }

    #[test]
    fn fold_retargets_from_its_position_and_speed() {
        for time in [0.02, 0.1, 0.2, 0.35] {
            let opening = fold(Fold { from: 1.0, to: 0.0, velocity: 0.0 }, time);
            let closing = Fold { from: opening.progress, to: 1.0, velocity: opening.velocity };
            close(fold(closing, 0.0).progress, opening.progress, 1e-12);
            close(fold(closing, 0.0).velocity, opening.velocity, 1e-9);
            let slope = (fold(closing, NUDGE).progress - opening.progress) / NUDGE;
            close(slope, opening.velocity, 1e-4);
            assert_eq!(fold(closing, 2.0), FoldSample { progress: 1.0, velocity: 0.0, settled: true });
        }
    }

    #[test]
    fn fold_velocity_is_the_slope_of_its_progress() {
        let motion = Fold { from: 0.3, to: 1.0, velocity: -4.0 };
        for time in [0.01, 0.1, 0.25] {
            let slope = (fold(motion, time + 1e-6).progress - fold(motion, time - 1e-6).progress) / 2e-6;
            close(slope, fold(motion, time).velocity, 1e-5);
        }
    }

    #[test]
    fn a_fold_already_at_rest_is_settled() {
        assert!(fold(Fold { from: 1.0, to: 1.0, velocity: 0.0 }, 0.0).settled);
    }

    #[test]
    fn fold_width_is_limited_past_both_ends() {
        assert_eq!((fold_width(0.0, 240.0, 36.0), fold_width(1.0, 240.0, 36.0)), (240.0, 36.0));
        assert_eq!(fold_width(0.5, 240.0, 36.0), 138.0);
        for progress in [-10.0, -0.04, 1.04, 10.0] {
            assert!((31.5..=245.0).contains(&fold_width(progress, 240.0, 36.0)));
        }
    }

    #[test]
    fn fold_drops_the_header_to_the_middle_of_the_orb() {
        assert_eq!((fold_drop(0.0, 36.0, 54.0), fold_drop(1.0, 36.0, 54.0)), (0.0, 9.0));
        assert_eq!(fold_drop(-0.04, 36.0, 54.0), 0.0);
    }

    #[test]
    fn a_fold_without_a_usable_speed_rests_at_its_target() {
        for velocity in [f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
            let sample = fold(Fold { from: 0.5, to: 1.0, velocity }, 0.1);
            assert_eq!(sample, FoldSample { progress: 1.0, velocity: 0.0, settled: true });
        }
    }

    #[test]
    fn highlight_is_instant_when_pressed_and_fades_otherwise() {
        let press = highlight_target(true, true, true, false);
        assert_eq!((press.to, press.duration), (0.36, 0.0));
        assert_eq!(highlight_opacity(Highlight { from: 0.0, ..press }, 0.0), 0.36);
        let release = Highlight { from: 0.36, ..highlight_target(true, true, false, false) };
        assert_eq!((release.to, release.duration), (0.12, 0.2));
        assert_eq!(highlight_opacity(release, 0.0), 0.36);
        close(highlight_opacity(release, NUDGE), 0.36, 1e-7);
        assert!(highlight_opacity(release, 0.1) < 0.24);
        assert_eq!(highlight_opacity(release, 0.2), 0.12);
    }

    #[test]
    fn highlight_ignores_a_disabled_button_and_skips_fades_under_reduced_motion() {
        assert_eq!(highlight_target(false, true, true, false).to, 0.0);
        let hover = Highlight { from: 0.0, ..highlight_target(true, true, false, true) };
        assert_eq!(highlight_opacity(hover, 0.0), 0.12);
    }

    #[test]
    fn the_orb_turns_steadily_and_settles_on_the_nearest_petal() {
        close(orb_turn(1.0, true, 60.0).angle, 1.0 + 60.0 * ORB_TURN_SPEED, 1e-12);
        assert!(!orb_turn(0.0, true, 3600.0).settled);
        for (from, petal) in [(0.0, 0.0), (0.5, 0.0), (0.6, 1.0), (1.2, 1.0), (13.0, 12.0)] {
            assert_eq!(orb_turn(from, false, 0.0).angle, from);
            let rest = orb_turn(from, false, 1.34);
            assert!(rest.settled);
            close(rest.angle, petal * FRAC_PI_3, 1e-12);
            assert_eq!(orb_turn(from, false, 60.0), rest);
        }
        assert!(!orb_turn(0.5, false, 0.5 / FRAC_PI_8 - NUDGE).settled);
        assert!(orb_turn(0.01, false, ORB_SETTLE_MINIMUM).settled);
    }

    #[test]
    fn the_shimmer_crosses_the_title_then_waits() {
        let shimmer_at = |time| (shimmer(time).start, shimmer(time).end);
        assert_eq!(shimmer_at(0.0), (-0.8, 0.0));
        close(shimmer(1.2).start, 0.1, 1e-12);
        close(shimmer(1.2).end, 0.9, 1e-12);
        for time in [2.4, 3.0, 3.6 - NUDGE] {
            close(shimmer(time).start, 1.0, 1e-12);
        }
        close(shimmer(3.6 * 1000.0 + 1.2).start, 0.1, 1e-9);
        assert_eq!(shimmer(1.2).opacity, 0.42);
    }
}
