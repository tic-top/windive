use crate::visual::arrow::sprung;
use crate::visual::onboarding;

const WIDTH_SCALE: f64 = 320.0;
const HEIGHT_SCALE: f64 = 100.0;
const LEAST_DURATION: f64 = 0.24;
const EXTRA_DURATION: f64 = 0.32;
const GROWING_RESPONSE: f64 = 0.98;
const GROWING_BOUNCE: f64 = 0.2;
const OTHER_RESPONSE: f64 = 0.86;
const SINGLE_LINE: f64 = 32.0;
const FARTHEST_BLUR: f64 = 5.0;
const MOST_SHRINK: f64 = -0.1;
const LATEST_START: f64 = 0.12;
const MATERIAL_SHRINK: f64 = 0.2;
const MATERIAL_OVERHANG: f64 = 6.0;
const BLOSSOM: f64 = 28.0;
const LANDING_DURATION: f64 = 0.325;
const LANDING_RESPONSE: f64 = 0.25625;
const TITLE_START: f64 = -0.85;
const TITLE_FADE: f64 = 0.14;
const WIDTH_REST: f64 = 0.8;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Content {
    pub opacity: f64,
    pub scale: f64,
    pub blur: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Frame {
    pub width: f64,
    pub height: f64,
    pub radius: f64,
    pub outgoing: Content,
    pub incoming: Content,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Size {
    pub width: f64,
    pub height: f64,
    pub radius: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Timing {
    pub duration: f64,
    pub response: f64,
    pub bounce: f64,
}

pub const SHOWN: Content = Content { opacity: 1.0, scale: 1.0, blur: 0.0 };
pub const HIDDEN: Content = Content { opacity: 0.0, scale: 1.0, blur: 0.0 };

pub fn resting(size: Size) -> Frame {
    Frame { width: size.width, height: size.height, radius: size.radius, outgoing: HIDDEN, incoming: SHOWN }
}

pub fn departing(frame: Frame) -> Frame {
    Frame { outgoing: frame.incoming, incoming: HIDDEN, ..frame }
}

fn mix(from: f64, to: f64, progress: f64) -> f64 {
    from + progress * (to - from)
}

fn distance(from: Frame, to: Size) -> f64 {
    ((to.width - from.width) / WIDTH_SCALE).hypot((to.height - from.height) / HEIGHT_SCALE).min(1.0)
}

pub fn frame(from: Frame, to: Size, progress: f64) -> Frame {
    let distance = distance(from, to);
    let within = if progress >= 0.0 { progress.min(1.0) } else { 0.0 };
    let fading = (within / (distance * -0.42 + 0.9)).min(1.0);
    let smallest = distance * MOST_SHRINK + 1.0;
    let blurriest = distance * FARTHEST_BLUR;
    let continues = from.incoming.opacity > 0.0;
    let start = if continues { 0.0 } else { distance * LATEST_START };
    let (scale, blur) = if continues { (from.incoming.scale, from.incoming.blur) } else { (smallest, blurriest) };
    let arriving = (within - start) / (1.0 - start);
    let arrived = (if arriving >= 0.0 { arriving } else { 0.0 }).powf(distance * 0.5 + 2.0);
    let missing = 1.0 - arrived;
    Frame {
        width: mix(from.width, to.width, progress),
        height: mix(from.height, to.height, progress),
        radius: mix(from.radius, to.radius, progress),
        outgoing: Content {
            opacity: from.outgoing.opacity * (1.0 - fading),
            scale: mix(from.outgoing.scale, smallest, progress),
            blur: mix(from.outgoing.blur, blurriest, fading),
        },
        incoming: Content {
            opacity: mix(from.incoming.opacity.max(0.0), 1.0, arrived),
            scale: mix(scale, 1.0, progress),
            blur: missing * (blur * missing),
        },
    }
}

pub fn timing(from: Frame, to: Size) -> Timing {
    let duration = distance(from, to) * EXTRA_DURATION + LEAST_DURATION;
    let grows = from.height < to.height && to.height > SINGLE_LINE;
    let (response, bounce) = if grows { (GROWING_RESPONSE, GROWING_BOUNCE) } else { (OTHER_RESPONSE, 0.0) };
    Timing { duration, response: duration * response, bounce }
}

pub fn progress(timing: Timing, elapsed: f64) -> f64 {
    if elapsed.is_nan() || elapsed >= timing.duration {
        return 1.0;
    }
    let moved = |time| {
        if timing.bounce > 0.0 {
            sprung(timing.response, 1.0 - timing.bounce, time)
        } else {
            onboarding::settle(timing.response, time)
        }
    };
    moved(elapsed) / moved(timing.duration)
}

pub fn materialized(progress: f64, height: f64) -> f64 {
    let shrink = if height < 1.0 { MATERIAL_SHRINK } else { (MATERIAL_OVERHANG / height).min(MATERIAL_SHRINK) };
    shrink * (1.0 - progress) + 1.0
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Landing {
    pub width: f64,
    pub petals: f64,
    pub title: f64,
}

pub fn landed(elapsed: f64) -> f64 {
    if elapsed.is_nan() || elapsed >= LANDING_DURATION {
        return 1.0;
    }
    onboarding::settle(LANDING_RESPONSE, elapsed.max(0.0))
}

pub fn landing(progress: f64, width: f64) -> Landing {
    Landing {
        width: BLOSSOM + progress * (width - BLOSSOM),
        petals: (1.0 - progress).powf(3.0),
        title: ((progress + TITLE_START) / TITLE_FADE).clamp(0.0, 1.0),
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct WidthSpring {
    pub stiffness: f64,
    pub damping: f64,
}

pub const WIDTH_SPRING: WidthSpring = WidthSpring { stiffness: 280.0, damping: 38.0 };

pub fn widened(elapsed: f64) -> f64 {
    if elapsed.is_nan() || elapsed >= WIDTH_REST {
        return 1.0;
    }
    let time = elapsed.max(0.0);
    let half = WIDTH_SPRING.damping / 2.0;
    let spread = (half * half - WIDTH_SPRING.stiffness).sqrt();
    let (slow, fast) = (half - spread, half + spread);
    1.0 - (fast * (-slow * time).exp() - slow * (-fast * time).exp()) / (spread + spread)
}

#[cfg(test)]
mod tests {
    use super::*;

    const SHORT: Size = Size { width: 88.0, height: 27.0, radius: 13.5 };
    const LONG: Size = Size { width: 240.0, height: 27.0, radius: 13.5 };
    const TALL: Size = Size { width: 240.0, height: 60.0, radius: 20.0 };

    #[test]
    fn a_replacement_starts_with_the_old_content_and_ends_with_the_new() {
        let from = departing(resting(SHORT));
        let start = frame(from, LONG, 0.0);
        assert_eq!((start.width, start.outgoing, start.incoming.opacity), (88.0, SHOWN, 0.0));
        let end = frame(from, LONG, 1.0);
        assert_eq!((end.width, end.outgoing.opacity, end.incoming), (240.0, 0.0, SHOWN));
    }

    #[test]
    fn a_farther_change_takes_longer_and_only_a_taller_one_bounces() {
        let near = timing(resting(SHORT), SHORT);
        assert_eq!((near.duration, near.bounce), (0.24, 0.0));
        let far = timing(resting(SHORT), LONG);
        assert!(far.duration > near.duration && far.bounce == 0.0);
        let taller = timing(resting(LONG), TALL);
        assert_eq!((taller.bounce, taller.response), (0.2, taller.duration * 0.98));
        assert_eq!(timing(resting(TALL), LONG).bounce, 0.0);
        for timing in [near, far, taller] {
            assert_eq!((progress(timing, 0.0), progress(timing, timing.duration)), (0.0, 1.0));
            assert!((progress(timing, timing.duration - 1e-9) - 1.0).abs() < 1e-6);
        }
    }

    #[test]
    fn an_interrupted_replacement_does_not_jump() {
        let halfway = frame(departing(resting(SHORT)), LONG, 0.6);
        let next = frame(departing(halfway), SHORT, 0.0);
        assert_eq!((next.width, next.outgoing), (halfway.width, halfway.incoming));
    }

    #[test]
    fn a_new_platter_starts_at_most_a_fifth_larger() {
        assert_eq!((materialized(0.0, 0.5), materialized(0.0, 20.0)), (1.2, 1.2));
        assert_eq!((materialized(0.0, 60.0), materialized(1.0, 27.0)), (1.1, 1.0));
    }

    #[test]
    fn the_blossom_opens_into_the_title_pill() {
        assert_eq!(landing(0.0, 128.0), Landing { width: 28.0, petals: 1.0, title: 0.0 });
        assert_eq!(landing(1.0, 128.0), Landing { width: 128.0, petals: 0.0, title: 1.0 });
        assert_eq!((landing(0.85, 128.0).title, landing(0.5, 128.0).petals), (0.0, 0.125));
    }

    #[test]
    fn the_landing_spring_rests_after_a_third_of_a_second() {
        let places: Vec<_> = (0..=325).map(|step| landed(f64::from(step) / 1000.0)).collect();
        assert_eq!((places[0], places[325], landed(-1.0), landed(f64::NAN)), (0.0, 1.0, 0.0, 1.0));
        assert!(places.windows(2).all(|pair| pair[0] < pair[1]));
        assert!(places[324] > 0.996 && (places[128] - 0.82).abs() < 0.02);
    }

    #[test]
    fn a_width_change_never_overshoots_and_rests_within_a_second() {
        let places: Vec<_> = (0..=80).map(|step| widened(f64::from(step) / 100.0)).collect();
        assert!(places[0].abs() < 1e-12 && places[80] == 1.0 && places[79] > 0.999);
        assert!(places.windows(2).all(|pair| pair[0] < pair[1] && pair[1] <= 1.0));
        assert_eq!((widened(f64::NAN), widened(9.0)), (1.0, 1.0));
    }
}
