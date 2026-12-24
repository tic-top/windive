use std::f64::consts::PI;

const LONGEST_STEP: f64 = 0.1;
const SWIRL_SPEED: f64 = 0.1;
const SPEECH_SWIRL: f64 = 5.25;
const SWIRL_PACE: f64 = 0.57;
const SWIRL_START: f64 = 1.8;
const TRANSITION_FRAME: f64 = 1.0 / 60.0;
const WORKING_FRAME: f64 = 1.0 / 30.0;
const IDLE_FRAME: f64 = 1.0 / 20.0;
const LOBES: [[f64; 3]; 4] = [[0.9, 0.34, 0.07], [0.64, 0.27, 3.22], [1.17, 0.41, 4.07], [0.73, 0.36, 1.31]];
const GLOW_DISTANCE: f64 = 0.27;
const GLOW_RADIUS: f64 = 0.24;
const GLOW_TURN: f64 = 0.23;
const SWIRL_GLOW: f64 = 0.34;
const SPEECH_GLOW: f64 = 0.5;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Material {
    pub face: [f32; 4],
    pub rim: [f32; 4],
    pub glint: [f32; 4],
    pub rates: [f32; 4],
}

const IDLE: Material = Material {
    face: [0.5452, 1.18, 0.7507, 0.0],
    rim: [0.75, 0.6079, 3.114, 1.3546],
    glint: [1.0339, 1.4601, 0.0, 0.3],
    rates: [0.3, 0.0, 1.2971, 4.82],
};

pub fn material(working: bool, speaking: bool) -> Material {
    if !working && !speaking {
        return IDLE;
    }
    let spoken = |value| if speaking { value } else { 0.0 };
    Material {
        face: [1.0, 1.54, 1.54, 0.0],
        rim: [0.75, 0.6079, if speaking { 4.0 } else { 3.114 }, 1.3491],
        glint: [1.0339, 1.4601, spoken(1.4043), 1.1991],
        rates: [2.0, spoken(2.0), if speaking { 2.0 } else { 1.2971 }, 4.82],
    }
}

fn mix(from: Material, to: Material, fraction: f32) -> Material {
    let four = |from: [f32; 4], to: [f32; 4]| std::array::from_fn(|index| from[index] + (to[index] - from[index]) * fraction);
    Material {
        face: four(from.face, to.face),
        rim: four(from.rim, to.rim),
        glint: four(from.glint, to.glint),
        rates: four(from.rates, to.rates),
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Timing {
    pub speaking_threshold: f64,
    pub idle_threshold: f64,
    pub fade_in: f64,
    pub fade_out: f64,
}

pub const TIMING: Timing = Timing { speaking_threshold: 8.0, idle_threshold: 4.0, fade_in: 420.0, fade_out: 420.0 };

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Input {
    pub now: f64,
    pub level: f64,
    pub petals: f64,
    pub working: bool,
    pub reduce_motion: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Life {
    pub source: Material,
    pub target: Material,
    pub started: f64,
    pub duration: f64,
    pub last: f64,
    pub swirl: f64,
    pub pulse: f64,
    pub breath: f64,
    pub ticking: bool,
    pub speaking: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Glow {
    pub x: f64,
    pub y: f64,
    pub radius: f64,
    pub opacity: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Look {
    pub material: Material,
    pub pulse: [f32; 4],
    pub swirl: [f32; 4],
    pub scale: f32,
    pub level: f64,
    pub frame: f64,
    pub glows: [Glow; 4],
}

impl Default for Life {
    fn default() -> Self {
        Self {
            source: IDLE,
            target: IDLE,
            started: 0.0,
            duration: 0.0,
            last: 0.0,
            swirl: 0.0,
            pulse: 0.0,
            breath: 0.0,
            ticking: false,
            speaking: false,
        }
    }
}

pub fn lobe([speed, sway, phase]: [f64; 3], time: f64) -> f32 {
    let bend = ((phase * 1.35 + sway * time).sin() * 0.77 + (phase + speed * time)).cos() * 0.5 + 0.5;
    ((((sway * time - phase * 1.7).cos() * 0.18) + 0.82) * (bend * (bend * 0.975)) + 0.025) as f32
}

fn audible(level: f64) -> f64 {
    if level.is_finite() && level >= 0.0 { level.min(1.0) } else { 0.0 }
}

fn breathing(material: Material, petals: f32, breath: f64) -> f32 {
    let lit = (material.face[0] + -0.5452) / 0.4548;
    let lit = if lit >= 0.0 { lit.min(1.0) } else { 0.0 };
    let bar = lit * 0.0047 + 0.0108;
    let blossom = lit * 0.0051 + 0.0149;
    (bar + (blossom - bar) * petals) * breath.sin() as f32 + 1.0
}

impl Life {
    pub fn tick(&mut self, input: Input, timing: Timing) -> Look {
        let Input { now, petals, working, reduce_motion, .. } = input;
        let level = audible(input.level);
        let threshold = if self.speaking { timing.idle_threshold } else { timing.speaking_threshold } / 100.0;
        let speaking = threshold <= level;
        let wanted = material(working, speaking);
        let still = reduce_motion || !self.ticking;
        let mut shown = if still { wanted } else { self.shown(now) };
        if still || wanted != self.target {
            let fade = if speaking || !self.speaking { timing.fade_in } else { timing.fade_out };
            (self.source, self.target, self.started, self.duration) = (shown, wanted, now, fade / 1000.0);
            if self.duration == 0.0 {
                shown = wanted;
            }
        }
        self.speaking = speaking;
        if !still {
            self.move_on((now - self.last).min(LONGEST_STEP), level, shown);
        }
        (self.last, self.ticking) = (now, true);
        self.look(shown, level, petals, working, reduce_motion)
    }

    fn shown(&self, now: f64) -> Material {
        let elapsed = now - self.started;
        if self.duration <= 0.0 || elapsed.partial_cmp(&self.duration) != Some(std::cmp::Ordering::Less) {
            return self.target;
        }
        let part = (elapsed.max(0.0) / self.duration) as f32;
        mix(self.source, self.target, part * part * (3.0 - (part + part)))
    }

    fn move_on(&mut self, seconds: f64, level: f64, shown: Material) {
        let [swirling, speech, pulsing, period] = shown.rates.map(f64::from);
        let spoken = level * f64::from(shown.glint[2]) * SPEECH_SWIRL * speech;
        self.swirl += (swirling * SWIRL_SPEED + spoken) * seconds;
        self.pulse += seconds * (PI / 3.0) * pulsing;
        self.breath += (seconds + seconds) * PI / period;
    }

    fn look(&self, material: Material, level: f64, petals: f64, working: bool, reduce_motion: bool) -> Look {
        let (swirl, pulse, breath) = if reduce_motion { (0.0, 0.0, 0.0) } else { (self.swirl, self.pulse, self.breath) };
        let pulse = if reduce_motion { [0.0; 4] } else { LOBES.map(|lobe_| lobe(lobe_, pulse)) };
        let swirl = LOBES.map(|lobe_| lobe(lobe_, swirl * SWIRL_PACE + SWIRL_START));
        let settled = material == self.target;
        let frame = match (self.speaking || !settled, working) {
            (true, _) => TRANSITION_FRAME,
            (false, true) => WORKING_FRAME,
            (false, false) => IDLE_FRAME,
        };
        Look {
            material,
            pulse,
            swirl,
            scale: breathing(material, petals as f32, breath),
            level,
            frame,
            glows: glows(material, level, pulse, swirl),
        }
    }
}

fn glows(material: Material, level: f64, pulse: [f32; 4], swirl: [f32; 4]) -> [Glow; 4] {
    let awake = f64::from(((material.face[0] - IDLE.face[0]) / (1.0 - IDLE.face[0])).clamp(0.0, 1.0));
    let speech = f64::from(material.glint[2]) / 1.4043 * level;
    std::array::from_fn(|index| {
        let (sine, cosine) = (GLOW_TURN + index as f64 * PI / 2.0).sin_cos();
        Glow {
            x: 0.5 + GLOW_DISTANCE * cosine,
            y: 0.5 + GLOW_DISTANCE * sine,
            radius: GLOW_RADIUS,
            opacity: (SWIRL_GLOW * awake * f64::from(swirl[index]) + SPEECH_GLOW * speech * f64::from(pulse[index])).clamp(0.0, 1.0),
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn input(now: f64, level: f64, working: bool) -> Input {
        Input { now, level, petals: 1.0, working, reduce_motion: false }
    }

    #[test]
    fn speech_starts_at_eight_percent_and_ends_below_four() {
        let mut life = Life::default();
        for (now, level, speaking) in [(0.0, 0.079, false), (0.1, 0.08, true), (0.2, 0.04, true), (0.3, 0.039, false), (0.4, 0.079, false)] {
            life.tick(input(now, level, false), TIMING);
            assert_eq!(life.speaking, speaking, "{now}");
        }
    }

    #[test]
    fn the_material_fades_in_and_out_over_420_milliseconds() {
        let mut life = Life::default();
        assert_eq!(life.tick(input(0.0, 0.0, false), TIMING).material, material(false, false));
        assert_eq!(life.tick(input(1.0, 0.5, false), TIMING).material, material(false, false));
        let halfway = life.tick(input(1.21, 0.5, false), TIMING).material;
        assert!((halfway.face[0] - (0.5452 + 1.0) / 2.0).abs() < 1e-3);
        let spoken = life.tick(input(1.43, 0.5, false), TIMING);
        assert_eq!((spoken.frame, spoken.material), (1.0 / 60.0, material(false, true)));
        assert_eq!(life.tick(input(2.0, 0.0, false), TIMING).frame, 1.0 / 60.0);
        let rest = life.tick(input(2.43, 0.0, false), TIMING);
        assert_eq!((rest.frame, rest.material), (1.0 / 20.0, material(false, false)));
    }

    #[test]
    fn a_breath_takes_4_82_seconds_and_stays_within_two_percent() {
        let mut life = Life::default();
        let scales: Vec<_> = (0..482).map(|step| life.tick(input(f64::from(step) / 100.0, 0.0, true), TIMING).scale).collect();
        assert!(scales.iter().all(|scale| (0.979..=1.021).contains(scale)));
        assert!((scales[120] - 1.02).abs() < 1e-3 && (scales[361] - 0.98).abs() < 1e-3 && (scales[481] - 1.0).abs() < 1e-3);
    }

    #[test]
    fn a_louder_voice_turns_the_light_faster() {
        let turned = |level| {
            let mut life = Life::default();
            for step in 0..=60 {
                life.tick(input(f64::from(step) / 60.0, level, true), TIMING);
            }
            life.swirl
        };
        assert!(turned(1.0) > turned(0.3) && turned(0.3) > turned(0.0) * 3.0);
    }

    #[test]
    fn reduced_motion_holds_everything_still() {
        let mut life = Life::default();
        let look = |life: &mut Life, now| life.tick(Input { reduce_motion: true, ..input(now, 0.6, true) }, TIMING);
        let first = look(&mut life, 0.0);
        assert!(first.scale == 1.0 && first.pulse == [0.0; 4]);
        assert_eq!(look(&mut life, 3.0), first);
        let quiet = |life: &mut Life, now, working| life.tick(Input { reduce_motion: true, ..input(now, 0.0, working) }, TIMING).material;
        assert_eq!(quiet(&mut life, 4.0, true), material(true, false));
        assert_eq!(quiet(&mut life, 5.0, false), material(false, false));
    }

    #[test]
    fn a_level_that_is_not_a_number_is_silence() {
        for level in [f64::NAN, f64::INFINITY, -1.0] {
            assert_eq!(Life::default().tick(input(0.0, level, false), TIMING).level, 0.0);
        }
    }
}
