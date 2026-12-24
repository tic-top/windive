//! Pointer motion: how a `computer.move` travels from the model cursor to its
//! target. See `core/tests/fixtures/motion`.
//!
//! The original never jumps for an ordinary move. It takes the session's
//! cursor speed preset (deliberate 2600, balanced 5200 points per second, fast
//! = jump), turns the straight-line distance into a duration with a
//! logarithmic curve calibrated to those rates at 600 points, then posts one
//! event every 8 ms until the deadline, each at the eased position for the
//! time actually elapsed. The last event lands exactly on the target.
//!
//! Everything here is pure arithmetic over values the client passes in (start,
//! target, elapsed nanoseconds); the client owns the clock, the sleeping and
//! the event posting. Both clients replay the same motion vectors.

/// The original's `cursorSpeed` presets, in its raw order (default balanced).
#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Preset {
    Deliberate = 0,
    Balanced = 1,
    Fast = 2,
}

impl Preset {
    pub fn from_raw(raw: i32) -> Option<Self> {
        match raw {
            0 => Some(Self::Deliberate),
            1 => Some(Self::Balanced),
            2 => Some(Self::Fast),
            _ => None,
        }
    }

    pub fn named(name: &str) -> Option<Self> {
        match name {
            "deliberate" => Some(Self::Deliberate),
            "balanced" => Some(Self::Balanced),
            "fast" => Some(Self::Fast),
            _ => None,
        }
    }

    /// Points per second; `None` moves at once .
    pub fn rate(self) -> Option<f64> {
        match self {
            Self::Deliberate => Some(2600.0),
            Self::Balanced => Some(5200.0),
            Self::Fast => None,
        }
    }
}

/// Interval between motion events .
pub const STEP_NS: u64 = 8_000_000;
/// Below 2.5 ms of remaining wait the original sleeps with zero tolerance
/// .
pub const EXACT_SLEEP_NS: u64 = 2_500_000;
/// Explicit speeds above this move at once unless a button is held .
pub const IMMEDIATE_ABOVE: f64 = 5200.0;
/// ln 7: the log curve
/// `600 · ln(1 + d/100) / ln 7` equals `d` at 600 points.
const LN_7: f64 = f64::from_bits(0x3fff_2272_ae32_5a57);
pub const CURVE_BISECTIONS: u32 = 40;
/// `1 − 8e⁻⁷`, so the curve ends at 1.
const EASE_SCALE: f64 = f64::from_bits(0x3fef_c43d_28c7_b6ad);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Invalid {
    /// The original: "Move speed must be finite and at least 1 desktop point per second."
    Speed,
    /// A coordinate or the resulting duration is not finite.
    Geometry,
}

/// Rate for one move. `speed` is an explicit rate (the JSON protocol never
/// sends one; the original's text protocol does), otherwise the preset's.
/// `Ok(None)` means move at once.
pub fn rate(preset: Preset, speed: Option<f64>, holding: bool) -> Result<Option<f64>, Invalid> {
    match speed {
        None => Ok(preset.rate()),
        Some(speed) if !(speed.is_finite() && speed >= 1.0) => Err(Invalid::Speed),
        // `speed <= 5200` keeps the rate; faster ones only animate
        // while a button is held (a drag).
        Some(speed) => Ok((speed <= IMMEDIATE_ABOVE || holding).then_some(speed)),
    }
}

/// Duration in nanoseconds for `distance` points at `rate` points per second
/// . `ordinary` moves (no
/// explicit speed) on a local target use the log curve; the rest are linear.
pub fn duration_ns(distance: f64, rate: f64, ordinary: bool, local: bool) -> Option<u64> {
    let mut value = distance;
    if ordinary && local {
        value = (value / 100.0).ln_1p();
        value *= 600.0;
        value /= LN_7;
    }
    value /= rate;
    let milliseconds = value * 1000.0;
    // negative or non-finite fails; ceil(ms × 1e6) nanoseconds.
    if milliseconds.is_nan() || milliseconds < 0.0 {
        return None;
    }
    let nanoseconds = (milliseconds * 1_000_000.0).ceil();
    (nanoseconds < 18_446_744_073_709_551_616.0).then_some(nanoseconds as u64)
}

/// Position easing : a critically damped approach
/// `(1 − (1 + 7u)·e^(−7u)) / (1 − 8e⁻⁷)`, 0 at `u = 0`, 1 at `u = 1`.
pub fn ease_exponential(progress: f64) -> f64 {
    let clamped = progress.min(1.0) * 7.0;
    let scaled = if progress >= 0.0 { clamped } else { 0.0 };
    let factor = scaled + 1.0;
    (1.0 - factor * (-scaled).exp()) / EASE_SCALE
}

/// Smoothstep `u²(3 − 2u)` , used off the local target.
pub fn ease_smoothstep(progress: f64) -> f64 {
    let square = progress * progress;
    square * (3.0 - (progress + progress))
}

fn curve(first: f64, second: f64, parameter: f64) -> f64 {
    let rest = 1.0 - parameter;
    3.0 * rest * rest * parameter * first + parameter * parameter * (3.0 * rest * second + parameter)
}

pub fn curve_parameter(first: f64, second: f64, time: f64) -> f64 {
    let (mut low, mut high) = (0.0, 1.0);
    for _ in 0..CURVE_BISECTIONS {
        let middle: f64 = (low + high) / 2.0;
        if curve(first, second, middle) < time { low = middle } else { high = middle }
    }
    (low + high) / 2.0
}

pub fn ease_curve([first_x, first_y, second_x, second_y]: [f64; 4], time: f64) -> f64 {
    if time >= 1.0 {
        return 1.0;
    }
    if time > 0.0 { curve(first_y, second_y, curve_parameter(first_x, second_x, time)) } else { 0.0 }
}

/// Same layout as `SkydiveMotion` in `include/SkydiveCore.h`. Built by
/// [`Motion::plan`], advanced by [`Motion::step`].
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Motion {
    pub start_x: f64,
    pub start_y: f64,
    pub target_x: f64,
    pub target_y: f64,
    /// 0 = a single event at the target.
    pub duration_ns: u64,
    /// Rounded cumulative offset already reported as event deltas.
    pub sent_x: f64,
    pub sent_y: f64,
    /// 0 = exponential, 1 = smoothstep.
    pub easing: u8,
    pub done: bool,
}

/// Same layout as `SkydiveMotionStep` in `include/SkydiveCore.h`.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct MotionStep {
    pub x: f64,
    pub y: f64,
    /// Integer deltas for the event (`kCGMouseEventDeltaX/Y`), summing to the
    /// rounded total offset.
    pub delta_x: i64,
    pub delta_y: i64,
    pub done: bool,
}

/// round half away from zero.
fn round(value: f64) -> f64 {
    value.round()
}

impl Motion {
    /// Plans a move from `start` to `target` (both in the caller's units).
    /// `points_per_unit` converts the distance to desktop points (1 on macOS).
    pub fn plan(
        start: (f64, f64),
        target: (f64, f64),
        points_per_unit: f64,
        preset: Preset,
        speed: Option<f64>,
        holding: bool,
        local: bool,
    ) -> Result<Self, Invalid> {
        let values = [start.0, start.1, target.0, target.1, points_per_unit];
        if values.iter().any(|value| !value.is_finite()) || points_per_unit <= 0.0 {
            return Err(Invalid::Geometry);
        }
        let rate = rate(preset, speed, holding)?;
        let distance = (target.0 - start.0).hypot(target.1 - start.1) * points_per_unit;
        let duration_ns = match rate {
            None => 0,
            Some(rate) => duration_ns(distance, rate, speed.is_none(), local).ok_or(Invalid::Geometry)?,
        };
        Ok(Self {
            start_x: start.0,
            start_y: start.1,
            target_x: target.0,
            target_y: target.1,
            duration_ns,
            sent_x: 0.0,
            sent_y: 0.0,
            easing: if local { 0 } else { 1 },
            done: false,
        })
    }

    /// Sample at `elapsed_ns` since the move started .
    pub fn step(&mut self, elapsed_ns: u64) -> MotionStep {
        let done = elapsed_ns >= self.duration_ns;
        let progress = if done { 1.0 } else { elapsed_ns as f64 / self.duration_ns as f64 };
        let eased =
            if self.easing == 0 { ease_exponential(progress.clamp(0.0, 1.0)) } else { ease_smoothstep(progress) };
        let offset_x = target_offset(self.start_x, self.target_x);
        let offset_y = target_offset(self.start_y, self.target_y);
        let (x, y) = if done {
            (self.target_x, self.target_y)
        } else {
            (self.start_x + eased * offset_x, self.start_y + eased * offset_y)
        };
        let rounded_x = round(eased * offset_x);
        let rounded_y = round(eased * offset_y);
        let delta_x = rounded_x - self.sent_x;
        let delta_y = rounded_y - self.sent_y;
        self.sent_x = rounded_x;
        self.sent_y = rounded_y;
        self.done = done;
        MotionStep { x, y, delta_x: delta_x as i64, delta_y: delta_y as i64, done }
    }

    /// When to take the next sample: `min(now + 8 ms, deadline)`, as elapsed
    /// nanoseconds. The first sample also waits (the original posts nothing at 0).
    pub fn wake(&self, elapsed_ns: u64) -> u64 {
        elapsed_ns.saturating_add(STEP_NS).min(self.duration_ns)
    }
}

fn target_offset(start: f64, target: f64) -> f64 {
    target - start
}

#[cfg(test)]
mod tests {
    use super::*;

    fn run(mut motion: Motion) -> Vec<(u64, MotionStep)> {
        let mut steps = Vec::new();
        let mut now = 0;
        if motion.duration_ns == 0 {
            return vec![(0, motion.step(0))];
        }
        loop {
            now = motion.wake(now);
            let step = motion.step(now);
            steps.push((now, step));
            if step.done {
                return steps;
            }
        }
    }

    #[test]
    fn log_curve_matches_rate_at_600_points() {
        let ns = duration_ns(600.0, 5200.0, true, true).unwrap();
        // 600 / 5200 s = 115.384615… ms, rounded up to the nanosecond.
        assert_eq!(ns, 115_384_616);
        assert_eq!(duration_ns(600.0, 2600.0, true, true).unwrap(), 230_769_231);
        assert_eq!(duration_ns(100.0, 5200.0, true, true).unwrap(), 41_100_830);
        assert_eq!(duration_ns(0.0, 5200.0, true, true).unwrap(), 0);
        // Explicit speed: distance / speed.
        assert_eq!(duration_ns(1000.0, 1000.0, false, true).unwrap(), 1_000_000_000);
        assert_eq!(duration_ns(f64::NAN, 5200.0, true, true), None);
        assert_eq!(duration_ns(f64::INFINITY, 5200.0, false, true), None);
    }

    #[test]
    fn easing_runs_from_zero_to_one() {
        assert_eq!(ease_exponential(0.0), 0.0);
        assert_eq!(ease_exponential(1.0), 1.0);
        assert_eq!(ease_exponential(-1.0), 0.0);
        assert_eq!(ease_exponential(7.0), 1.0);
        assert_eq!(ease_smoothstep(0.5), 0.5);
        let mut previous = 0.0;
        for index in 1..=1000 {
            let value = ease_exponential(index as f64 / 1000.0);
            assert!(value > previous, "{index}");
            previous = value;
        }
        // Front-loaded: past 87% of the way at half the time.
        assert!(ease_exponential(0.5) > 0.87);
    }

    #[test]
    fn presets_and_speed_rules() {
        assert_eq!(rate(Preset::Balanced, None, false), Ok(Some(5200.0)));
        assert_eq!(rate(Preset::Deliberate, None, false), Ok(Some(2600.0)));
        assert_eq!(rate(Preset::Fast, None, true), Ok(None));
        assert_eq!(rate(Preset::Fast, Some(5200.0), false), Ok(Some(5200.0)));
        assert_eq!(rate(Preset::Fast, Some(5200.5), false), Ok(None));
        assert_eq!(rate(Preset::Fast, Some(9000.0), true), Ok(Some(9000.0)));
        assert_eq!(rate(Preset::Balanced, Some(0.5), false), Err(Invalid::Speed));
        assert_eq!(rate(Preset::Balanced, Some(f64::NAN), false), Err(Invalid::Speed));
        assert_eq!(Preset::named("deliberate"), Some(Preset::Deliberate));
        assert_eq!(Preset::named("Fast"), None);
    }

    #[test]
    fn schedule_lands_on_target_every_8ms() {
        let motion = Motion::plan((100.0, 100.0), (700.0, 100.0), 1.0, Preset::Balanced, None, false, true).unwrap();
        assert_eq!(motion.duration_ns, 115_384_616);
        let steps = run(motion);
        assert_eq!(steps.len(), 15); // 14 × 8 ms, then the deadline
        assert_eq!(steps[0].0, 8_000_000);
        assert_eq!(steps[13].0, 112_000_000);
        assert_eq!(steps[14].0, 115_384_616);
        let last = steps.last().unwrap().1;
        assert!(last.done);
        assert_eq!((last.x, last.y), (700.0, 100.0));
        let total: i64 = steps.iter().map(|(_, step)| step.delta_x).sum();
        assert_eq!(total, 600);
        assert!(steps.iter().all(|(_, step)| step.delta_y == 0));
        // Positions never go backwards or past the target.
        let mut previous = 100.0;
        for (_, step) in &steps {
            assert!(step.x >= previous && step.x <= 700.0);
            previous = step.x;
        }
    }

    #[test]
    fn fast_and_zero_distance_send_one_event() {
        for motion in [
            Motion::plan((10.0, 10.0), (500.0, 300.0), 1.0, Preset::Fast, None, false, true).unwrap(),
            Motion::plan((10.0, 10.0), (10.0, 10.0), 1.0, Preset::Balanced, None, false, true).unwrap(),
        ] {
            assert_eq!(motion.duration_ns, 0);
            let steps = run(motion);
            assert_eq!(steps.len(), 1);
            assert!(steps[0].1.done);
            assert_eq!((steps[0].1.x, steps[0].1.y), (motion.target_x, motion.target_y));
        }
    }

    #[test]
    fn late_wakeups_sample_the_real_time() {
        let mut motion = Motion::plan((0.0, 0.0), (-300.0, 400.0), 1.0, Preset::Deliberate, None, false, true).unwrap();
        let first = motion.step(50_000_000);
        let second = motion.step(motion.duration_ns + 1);
        assert!(!first.done && second.done);
        assert_eq!((second.x, second.y), (-300.0, 400.0));
        assert_eq!(first.delta_x + second.delta_x, -300);
        assert_eq!(first.delta_y + second.delta_y, 400);
    }

    #[test]
    fn points_per_unit_scales_only_the_duration() {
        let pixels = Motion::plan((0.0, 0.0), (1200.0, 0.0), 0.5, Preset::Balanced, None, false, true).unwrap();
        let points = Motion::plan((0.0, 0.0), (600.0, 0.0), 1.0, Preset::Balanced, None, false, true).unwrap();
        assert_eq!(pixels.duration_ns, points.duration_ns);
        assert_eq!(
            Motion::plan((0.0, 0.0), (1.0, 0.0), 0.0, Preset::Balanced, None, false, true),
            Err(Invalid::Geometry)
        );
        assert_eq!(
            Motion::plan((0.0, f64::NAN), (1.0, 0.0), 1.0, Preset::Balanced, None, false, true),
            Err(Invalid::Geometry)
        );
    }

    #[test]
    fn remote_targets_use_smoothstep_and_linear_time() {
        let motion = Motion::plan((0.0, 0.0), (600.0, 0.0), 1.0, Preset::Balanced, None, false, false).unwrap();
        assert_eq!(motion.easing, 1);
        assert_eq!(motion.duration_ns, 115_384_616);
        let far = Motion::plan((0.0, 0.0), (6000.0, 0.0), 1.0, Preset::Balanced, None, false, false).unwrap();
        assert_eq!(far.duration_ns, 1_153_846_154);
    }
}
