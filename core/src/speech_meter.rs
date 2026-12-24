use std::f64::consts::TAU;

pub const RATE: f64 = 48_000.0;
const WINDOW: usize = 1024;
const HALF: usize = WINDOW / 2;
const HOP: usize = 512;
const HOP_SECONDS: f64 = HOP as f64 / RATE;
const BANDS: usize = 6;
const EDGES: [f64; BANDS + 1] = [90.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0];
const LOW_BANDS: usize = 3;

const QUIET_POWER: f32 = 1e-8;
const NOISE_MARGIN: f32 = -1.35;
const SPEECH_EXCESS: f32 = 1e-6;
const PEAK_SHARE: f32 = 0.04;
const PEAK_SPREAD: usize = 2;
const TONAL_SHARE: f32 = 0.3;
const TONAL_FLOOR: f32 = 1e-12;

const CONFIRM_SECONDS: f64 = 0.035;
const EVIDENCE_LIMIT: f64 = 0.12;
const EVIDENCE_DECAY: f64 = 4.0;
const ATTACK: f64 = 0.055;
const RELEASE: f64 = 0.22;
const START_GAIN: f64 = 12.0;
const MAX_GAIN: f64 = 24.0;
const GAIN_TARGET: f64 = 0.05;
const GAIN_TIME: f64 = 3.0;
const NOISE_FALL: f64 = 0.12;
const NOISE_RISE: f64 = 0.35;
const NOISE_RISE_IN_SPEECH: f64 = 5.0;

const GAP: f64 = 0.05;
const LONG_GAP: f64 = 0.25;
const DISPLAY_FLOOR: f64 = -0.003;
const DISPLAY_SCALE: f64 = 11.0;

#[derive(Clone, Copy)]
struct Heard {
    now: f64,
    end: f64,
}

pub struct SpeechMeter {
    window: [f32; WINDOW],
    scale: f32,
    edges: [usize; BANDS + 1],
    twiddles: [(f64, f64); HALF],
    spectrum: [(f64, f64); WINDOW],
    frame: [f32; WINDOW],
    filled: usize,
    power: [f32; HALF],
    noise: [f32; BANDS],
    has_noise: bool,
    evidence: f64,
    level: f64,
    gain: f64,
    last: Option<Heard>,
}

impl Default for SpeechMeter {
    fn default() -> Self {
        let window = std::array::from_fn(|index| {
            (0.5 - (index as f64 * TAU / WINDOW as f64).cos() * 0.5) as f32
        });
        let energy = window.iter().fold(0.0_f32, |sum, value| sum + value * value);
        Self {
            window,
            scale: 0.5 / (energy * WINDOW as f32),
            edges: EDGES.map(|edge| (edge * WINDOW as f64 / RATE).ceil() as usize),
            twiddles: std::array::from_fn(|index| {
                let angle = -TAU * index as f64 / WINDOW as f64;
                (angle.cos(), angle.sin())
            }),
            spectrum: [(0.0, 0.0); WINDOW],
            frame: [0.0; WINDOW],
            filled: 0,
            power: [0.0; HALF],
            noise: [0.0; BANDS],
            has_noise: false,
            evidence: 0.0,
            level: 0.0,
            gain: START_GAIN,
            last: None,
        }
    }
}

impl SpeechMeter {
    pub fn feed(&mut self, samples: &[i16], start: f64, now: f64) -> bool {
        if samples.is_empty() {
            return false;
        }
        self.bridge(start, now);
        self.last = Some(Heard { now, end: start + samples.len() as f64 / RATE });
        let mut speech = false;
        for sample in samples {
            self.frame[self.filled] = f32::from(*sample) / 32768.0;
            self.filled += 1;
            if self.filled == WINDOW {
                self.transform();
                speech |= self.analyze();
                self.frame.copy_within(HOP.., 0);
                self.filled = WINDOW - HOP;
            }
        }
        speech
    }

    pub fn level(&self, now: f64) -> f64 {
        let Some(last) = self.last else { return 0.0 };
        let late = (now - last.now - GAP).max(0.0);
        let faded = self.level * (-late / RELEASE).exp();
        let above = (faded * 10_f64.powf(self.gain / 20.0) + DISPLAY_FLOOR).max(0.0) * DISPLAY_SCALE;
        above / (above + 1.0)
    }

    fn bridge(&mut self, start: f64, now: f64) {
        let Some(last) = self.last else { return };
        let gap = now - last.now;
        if gap > LONG_GAP {
            self.level = 0.0;
            self.evidence = 0.0;
            self.filled = 0;
            return;
        }
        if gap > GAP {
            let late = gap - GAP;
            self.level *= (late / -RELEASE).exp();
            self.evidence *= (late * -EVIDENCE_DECAY).exp();
        }
        if (start - last.end).abs() > GAP {
            self.filled = 0;
        }
    }

    fn transform(&mut self) {
        for (index, (sample, weight)) in self.frame.iter().zip(&self.window).enumerate() {
            let target = index.reverse_bits() >> (usize::BITS - WINDOW.trailing_zeros());
            self.spectrum[target] = (f64::from(sample * weight), 0.0);
        }
        let mut span = 1;
        while span < WINDOW {
            let stride = HALF / span;
            for block in self.spectrum.chunks_exact_mut(span * 2) {
                let (even, odd) = block.split_at_mut(span);
                for (index, (a, b)) in even.iter_mut().zip(odd).enumerate() {
                    let (cos, sin) = self.twiddles[index * stride];
                    let turned = (b.0 * cos - b.1 * sin, b.0 * sin + b.1 * cos);
                    *b = (a.0 - turned.0, a.1 - turned.1);
                    *a = (a.0 + turned.0, a.1 + turned.1);
                }
            }
            span *= 2;
        }
        for (power, (real, imaginary)) in self.power.iter_mut().zip(&self.spectrum) {
            *power = (4.0 * (real * real + imaginary * imaginary)) as f32;
        }
    }

    fn analyze(&mut self) -> bool {
        let bands: [f32; BANDS] = std::array::from_fn(|band| {
            self.scale * self.power[self.edges[band]..self.edges[band + 1]].iter().fold(0.0, |sum, power| sum + power)
        });
        let mut active = 0;
        let mut low = false;
        let mut excess = 0.0_f32;
        for (band, power) in bands.iter().enumerate() {
            if *power > (self.noise[band] * 2.0).max(QUIET_POWER) {
                active += 1;
                low |= band < LOW_BANDS;
            }
            excess += (power + self.noise[band] * NOISE_MARGIN).max(0.0);
        }
        let speech = active > 1 && low && excess >= SPEECH_EXCESS && self.voiced(&bands, excess);

        let limit = (CONFIRM_SECONDS * 2.0).max(EVIDENCE_LIMIT);
        let mut target = 0.0;
        if speech {
            self.evidence = (self.evidence + HOP_SECONDS).min(limit);
            if self.evidence >= CONFIRM_SECONDS {
                target = f64::from(excess).sqrt();
            }
        } else {
            self.evidence *= (-EVIDENCE_DECAY * HOP_SECONDS).exp();
        }
        let time = if self.level < target { ATTACK } else { RELEASE };
        self.level += (target - self.level) * approach(time);
        if target > 0.0 && self.evidence >= limit {
            let gain = ((GAIN_TARGET / target).log10() * 20.0).clamp(0.0, MAX_GAIN);
            self.gain += (gain - self.gain) * approach(GAIN_TIME);
        }

        for (noise, power) in self.noise.iter_mut().zip(bands) {
            let time = if power < *noise {
                NOISE_FALL
            } else if speech {
                NOISE_RISE_IN_SPEECH
            } else {
                NOISE_RISE
            };
            *noise = if self.has_noise || speech { *noise + (power - *noise) * approach(time) as f32 } else { power };
        }
        self.has_noise |= !speech;
        target > 0.0
    }

    fn voiced(&self, bands: &[f32; BANDS], excess: f32) -> bool {
        let share = (excess * PEAK_SHARE).max(QUIET_POWER);
        let mut peaks = (0..BANDS)
            .filter(|band| bands[*band] + self.noise[*band] * NOISE_MARGIN > share)
            .map(|band| self.peak(self.edges[band], self.edges[band + 1]));
        let Some(first) = peaks.next() else { return false };
        if !peaks.any(|peak| peak > first + PEAK_SPREAD) {
            return false;
        }
        let range = &self.power[self.edges[1]..self.edges[4]];
        let (mut sum, mut logs) = (0.0_f32, 0.0_f32);
        for power in range {
            let power = power.max(TONAL_FLOOR);
            sum += power;
            logs += power.ln();
        }
        let count = range.len() as f32;
        (logs / count).exp() < sum * TONAL_SHARE / count
    }

    fn peak(&self, from: usize, to: usize) -> usize {
        (from..to).fold(from, |best, bin| if self.power[best] < self.power[bin] { bin } else { best })
    }
}

fn approach(time: f64) -> f64 {
    1.0 - (-HOP_SECONDS / time).exp()
}
