pub mod droplet;
pub mod ink;
pub mod outline;

use std::f64::consts::FRAC_PI_2;

use crate::motion::ease_smoothstep;

const TIME_SCALE: f64 = 1.25;
const PRESS_END: f64 = 0.18;
const PRESS_DEPTH: f64 = 0.04;
const PULSE_PEAK: f64 = 0.29;
const PULSE_RISE: f64 = PULSE_PEAK - PRESS_END;
const PULSE_END: f64 = 0.64;
const PULSE_FADE: f64 = 0.12;
const PULSE_DECAY: f64 = 17.0;
const PULSE_FREQUENCY: f64 = 26.0;
const PILL_HEAD_START: f64 = 0.08;
const BLOSSOM_SHRINK: f64 = 0.13;
const PILL_SHRINK: f64 = BLOSSOM_SHRINK - 0.04;
const DROP: f64 = 2.5;
const EDITOR_RETURNS: f64 = 105.0;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Animation {
    Pill,
    Blossom,
    Droplet,
}

impl Animation {
    pub const ALL: [Animation; 3] = [Animation::Pill, Animation::Blossom, Animation::Droplet];

    pub fn from_code(code: u8) -> Animation {
        Animation::ALL.get(usize::from(code)).copied().unwrap_or(Animation::Pill)
    }

    pub fn name(self) -> &'static str {
        match self {
            Animation::Pill => "pill",
            Animation::Blossom => "blossom",
            Animation::Droplet => "droplet",
        }
    }

    pub fn parse(name: &str) -> Option<Animation> {
        Animation::ALL.into_iter().find(|animation| animation.name() == name)
    }

    fn pulse(self, x: f64) -> f64 {
        match self {
            Animation::Pill => pulse(x + PILL_HEAD_START),
            Animation::Blossom => pulse(x),
            Animation::Droplet => 0.0,
        }
    }

    pub fn duration(self) -> f64 {
        match self {
            Animation::Pill | Animation::Blossom => self.motion_end(),
            Animation::Droplet => droplet::END,
        }
    }

    pub fn ink_duration(self) -> f64 {
        match self {
            Animation::Pill => 0.0,
            Animation::Blossom | Animation::Droplet => ink::DURATION / 1000.0 * TIME_SCALE,
        }
    }

    fn motion_end(self) -> f64 {
        match self {
            Animation::Pill => (PULSE_END - PILL_HEAD_START) * TIME_SCALE,
            Animation::Blossom => PULSE_END * TIME_SCALE,
            Animation::Droplet => PULSE_PEAK * TIME_SCALE,
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Motion {
    pub press_scale: f64,
    pub activity_scale: f64,
    pub activity_shift: f64,
    pub ink_time: f64,
    pub ink_blur: f64,
    pub ink_opacity: f64,
    pub shows_ink: bool,
    pub shows_editor: bool,
    pub settled: bool,
}

const REST: Motion = Motion {
    press_scale: 1.0,
    activity_scale: 1.0,
    activity_shift: 0.0,
    ink_time: 0.0,
    ink_blur: 0.0,
    ink_opacity: 0.0,
    shows_ink: false,
    shows_editor: true,
    settled: true,
};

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
    let bounce = (-PULSE_DECAY * t).exp() * (cos + PULSE_DECAY / PULSE_FREQUENCY * sin);
    let fade = (remaining / PULSE_FADE).min(1.0);
    fade * (fade * bounce) * (3.0 - (fade + fade))
}

pub fn motion(animation: Animation, elapsed: f64) -> Motion {
    if elapsed.is_nan() || elapsed >= animation.motion_end() {
        return REST;
    }
    let x = elapsed.max(0.0) / TIME_SCALE;
    let pulse = animation.pulse(x);
    let shrink = if animation == Animation::Pill { PILL_SHRINK } else { BLOSSOM_SHRINK };
    let ink_time = x * 1000.0;
    let shows_ink = animation != Animation::Pill && ink_time < ink::DURATION;
    let look = if shows_ink { ink::look(ink_time) } else { ink::Look { blur: 0.0, opacity: 0.0 } };
    Motion {
        press_scale: press_scale(x),
        activity_scale: 1.0 - shrink * pulse,
        activity_shift: DROP * pulse,
        ink_time: if shows_ink { ink_time } else { 0.0 },
        ink_blur: look.blur,
        ink_opacity: look.opacity,
        shows_ink,
        shows_editor: animation == Animation::Pill || ink_time >= EDITOR_RETURNS,
        settled: false,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NUDGE: f64 = 1e-9;

    fn close(a: f64, b: f64, tolerance: f64) {
        assert!((a - b).abs() <= tolerance, "{a} and {b} differ by more than {tolerance}");
    }

    #[test]
    fn every_animation_starts_and_ends_at_rest() {
        for (animation, duration) in Animation::ALL.into_iter().zip([0.7, 0.8, 0.3625]) {
            let start = motion(animation, 0.0);
            assert_eq!((start.press_scale, start.activity_scale, start.activity_shift, start.settled), (1.0, 1.0, 0.0, false));
            assert_eq!(motion(animation, -1.0), start);
            close(animation.motion_end(), duration, 1e-12);
            assert_eq!(motion(animation, animation.motion_end()), REST);
            assert!(motion(animation, animation.duration()).settled);
            assert_eq!(motion(animation, f64::NAN), REST);
        }
    }

    #[test]
    fn each_animation_moves_the_activity_its_own_way() {
        close(motion(Animation::Pill, 0.225).press_scale, 0.96, 1e-12);
        close(motion(Animation::Pill, 0.2625).activity_scale, 0.91, 1e-12);
        close(motion(Animation::Blossom, 0.3625).activity_scale, 0.87, 1e-12);
        close(motion(Animation::Blossom, 0.3625).activity_shift, 2.5, 1e-12);
        assert_eq!(motion(Animation::Droplet, 0.3).activity_scale, 1.0);
        assert!(motion(Animation::Pill, 0.42).activity_shift < 0.0);
    }

    #[test]
    fn the_motion_is_continuous_at_every_boundary() {
        for animation in Animation::ALL {
            for boundary in [0.125, 0.225, 0.2625, 0.3625, 0.55, 0.65, animation.motion_end()] {
                let (before, after) = (motion(animation, boundary - NUDGE), motion(animation, boundary + NUDGE));
                close(before.press_scale, after.press_scale, 1e-7);
                close(before.activity_scale, after.activity_scale, 1e-7);
                close(before.activity_shift, after.activity_shift, 1e-6);
            }
        }
    }

    #[test]
    fn the_text_flows_before_the_editor_returns() {
        for animation in [Animation::Blossom, Animation::Droplet] {
            assert!(motion(animation, 0.0).shows_ink && !motion(animation, 0.0).shows_editor);
            assert!(!motion(animation, 0.131).shows_editor && motion(animation, 0.132).shows_editor);
            assert!(motion(animation, 0.272).shows_ink && !motion(animation, 0.273).shows_ink);
        }
        let pill = motion(Animation::Pill, 0.0);
        assert!(!pill.shows_ink && pill.shows_editor);
    }
}
