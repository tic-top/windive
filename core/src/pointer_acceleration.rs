use std::collections::HashMap;

use serde_json::Value;

const FIXED: f64 = 1.0 / 65536.0;
const SENSOR_RESOLUTION: f64 = 67.0;
const CURVE_SCALE: f64 = f64::from_bits(0x3ff6_ece5_40f4_898d);
const LONGEST_INTERVAL: f64 = 0.1;
const LEARNING_DISTANCE: f64 = 2.0;
const GAINS: [&str; 4] = ["GainLinear", "GainParabolic", "GainCubic", "GainQuartic"];

#[derive(Clone, Copy, Debug, PartialEq)]
struct Segment {
    until: f64,
    slope: f64,
    intercept: f64,
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Tangent {
    from: f64,
    slope: f64,
    intercept: f64,
}

#[derive(Clone, Debug, PartialEq)]
struct Parametric {
    coefficients: [f64; 4],
    scale: f64,
    linear: Option<Tangent>,
    root: Option<Tangent>,
}

#[derive(Clone, Debug, PartialEq)]
enum Curve {
    Table(Vec<Segment>),
    Linear(f64),
    Parametric(Parametric),
}

#[derive(Clone, Debug, PartialEq)]
pub struct Profile {
    curve: Curve,
    report_interval: f64,
    multiplier: f64,
    rate: f64,
}

fn fixed(properties: &Value, key: &str) -> Option<f64> {
    properties.get(key)?.as_f64().filter(|value| value.is_finite()).map(|value| value * FIXED)
}

fn polynomial(coefficients: &[f64; 4], speed: f64) -> f64 {
    coefficients.iter().rev().fold(0.0, |sum, coefficient| speed * (sum + coefficient))
}

impl Tangent {
    fn at(coefficients: &[f64; 4], from: f64) -> Self {
        let slope = coefficients.iter().enumerate().fold(0.0, |sum, (index, coefficient)| {
            sum + coefficient * (index + 1) as f64 * from.powf(index as f64)
        });
        Self { from, slope, intercept: polynomial(coefficients, from) - from * slope }
    }

    fn value(&self, speed: f64) -> f64 {
        speed * self.slope + self.intercept
    }
}

impl Parametric {
    fn new(properties: &Value, resolution: f64) -> Option<Self> {
        let gains = GAINS.map(|key| fixed(properties, key).unwrap_or(0.0));
        let usable = gains.iter().all(|gain| *gain >= 0.0) && gains.iter().any(|gain| *gain > 0.0);
        if !usable || resolution <= 0.0 {
            return None;
        }
        let linear_from = fixed(properties, "TangentSpeedLinear").unwrap_or(0.0);
        let root_from = fixed(properties, "TangentSpeedParabolicRoot").unwrap_or(0.0);
        if linear_from < 0.0 || root_from < 0.0 || (root_from != 0.0 && linear_from > root_from) {
            return None;
        }
        let [linear, parabolic, cubic, quartic] = gains;
        let coefficients = [linear, parabolic.powf(2.0), cubic.powf(3.0), quartic.powf(4.0)];
        let linear = (linear_from > 0.0).then(|| Tangent::at(&coefficients, linear_from));
        let root = (root_from > 0.0).then(|| {
            let (value, slope) = match linear {
                Some(line) => {
                    let value = line.intercept + root_from * line.slope;
                    (value, line.slope * (value + value))
                }
                None => {
                    let line = Tangent::at(&coefficients, root_from);
                    (line.intercept + root_from * line.slope, line.slope)
                }
            };
            Tangent { from: root_from, slope, intercept: value * value - root_from * slope }
        });
        Some(Self { coefficients, scale: resolution / SENSOR_RESOLUTION, linear, root })
    }

    fn value(&self, speed: f64) -> f64 {
        let speed = speed / self.scale;
        let value = match (self.root, self.linear) {
            (Some(root), _) if speed > root.from => root.value(speed).sqrt(),
            (_, Some(linear)) if speed > linear.from => linear.value(speed),
            _ => polynomial(&self.coefficients, speed),
        };
        value * CURVE_SCALE
    }
}

impl Curve {
    fn new(accelerator: &Value) -> Option<Self> {
        match accelerator.get("Class")?.as_str()? {
            "IOHIDSimpleAccelerator" => fixed(accelerator, "Multiplier").filter(|gain| *gain >= 0.0).map(Self::Linear),
            "IOHIDPointerAccelerator" => {
                let curve = accelerator.get("Accelerator")?;
                match curve.get("Class")?.as_str()? {
                    "IOHIDParametricAcceleration" => {
                        Parametric::new(curve, fixed(accelerator, "Resolution")?).map(Self::Parametric)
                    }
                    "IOHIDTableAcceleration" => Self::table(curve.get("Curves")?.as_array()?),
                    _ => None,
                }
            }
            _ => None,
        }
    }

    fn table(rows: &[Value]) -> Option<Self> {
        let mut segments = Vec::with_capacity(rows.len());
        let mut previous = 0.0;
        for row in rows {
            let segment = Segment { until: fixed(row, "x")?, slope: fixed(row, "m")?, intercept: fixed(row, "b")? };
            let rises = segment.until > previous && segment.slope >= 0.0;
            if !rises || segment.until * segment.slope + segment.intercept < 0.0 {
                return None;
            }
            previous = segment.until;
            segments.push(segment);
        }
        (!segments.is_empty()).then_some(Self::Table(segments))
    }

    fn gain(&self, speed: f64) -> f64 {
        match self {
            Self::Linear(gain) => *gain,
            Self::Parametric(curve) => curve.value(speed) / speed,
            Self::Table(segments) => {
                let segment = segments.iter().find(|segment| speed <= segment.until).or(segments.last());
                segment.map_or(1.0, |segment| (segment.intercept + speed * segment.slope) / speed)
            }
        }
    }
}

impl Profile {
    pub fn new(properties: &Value, report_interval: f64) -> Option<Self> {
        if !report_interval.is_finite() || report_interval <= 0.0 {
            return None;
        }
        let accelerator = properties.get("Pointer Accelerator")?;
        let multiplier = properties
            .get("Property")
            .and_then(|property| fixed(property, "HIDPointerAccelerationMultiplier"))
            .filter(|multiplier| *multiplier != 0.0)
            .unwrap_or(1.0);
        let rate = fixed(accelerator, "Rate").unwrap_or(0.0);
        if multiplier <= 0.0 || rate < 0.0 {
            return None;
        }
        Some(Self { curve: Curve::new(accelerator)?, report_interval, multiplier, rate })
    }

    pub fn apply(&self, (dx, dy): (f64, f64), interval: Option<f64>) -> (f64, f64) {
        let gain = self.curve.gain(self.speed(dx.hypot(dy), interval.unwrap_or(self.report_interval)));
        (dx * gain, dy * gain)
    }

    fn speed(&self, distance: f64, interval: f64) -> f64 {
        let ratio = interval / self.report_interval;
        let reports = if ratio >= 1.0 { ratio } else { 1.0 };
        let multiplier = if self.multiplier == 1.0 && self.rate > 0.0 {
            (reports / (interval * self.rate)).min(1.0)
        } else {
            self.multiplier
        };
        (multiplier * (distance / reports).floor()).max(FIXED)
    }
}

#[derive(Clone, Copy, Debug)]
pub struct RawMove {
    pub device: i64,
    pub timestamp: u64,
    pub delta: (f64, f64),
    pub accelerated: Option<(f64, f64)>,
}

#[derive(Clone, Copy, Debug, Default)]
struct Sample {
    timestamp: u64,
    interval: Option<f64>,
    gain: Option<f64>,
}

#[derive(Debug, Default)]
pub struct PhysicalMotion {
    samples: HashMap<i64, Sample>,
}

impl PhysicalMotion {
    pub fn delta(&mut self, raw: RawMove, profile: Option<&Profile>) -> (f64, f64) {
        let (dx, dy) = raw.delta;
        if !dx.is_finite() || !dy.is_finite() {
            return (0.0, 0.0);
        }
        let sample = self.samples.entry(raw.device).or_default();
        if sample.timestamp != 0 && sample.timestamp < raw.timestamp {
            let elapsed = (raw.timestamp - sample.timestamp) as f64 / 1e9;
            if elapsed <= LONGEST_INTERVAL {
                sample.interval = Some(elapsed);
            }
        }
        sample.timestamp = raw.timestamp;
        if let Some(accelerated) = raw.accelerated {
            let (before, after) = (dx.hypot(dy), accelerated.0.hypot(accelerated.1));
            if before >= LEARNING_DISTANCE && after > 0.0 {
                let gain = after / before;
                sample.gain = Some(sample.gain.map_or(gain, |old| old * 0.8 + gain * 0.2));
            }
            return accelerated;
        }
        match profile.filter(|_| raw.device != 0) {
            Some(profile) => profile.apply(raw.delta, sample.interval),
            None => {
                let gain = sample.gain.unwrap_or(1.0);
                (dx * gain, dy * gain)
            }
        }
    }
}
