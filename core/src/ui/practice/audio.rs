use std::f64::consts::TAU;

use super::trim::{SOUND_END, SOUND_START, TOTAL};

const RATE: u32 = 16_000;
pub const BARS: usize = 144;
const NOTES: [f64; 13] = [196.0, 220.0, 247.0, 294.0, 247.0, 220.0, 262.0, 330.0, 294.0, 247.0, 220.0, 247.0, 196.0];

fn samples() -> Vec<i16> {
    let length = (SOUND_END - SOUND_START) / NOTES.len() as f64;
    (0..(TOTAL * f64::from(RATE)).ceil() as usize)
        .map(|index| {
            let time = index as f64 / f64::from(RATE) - SOUND_START;
            if time < 0.0 || time >= SOUND_END - SOUND_START {
                return 0;
            }
            let position = time / length;
            let note = NOTES[(position as usize).min(NOTES.len() - 1)];
            let within = position.fract();
            let envelope = (within * 12.0).min(1.0) * ((1.0 - within) * 4.0).min(1.0) * (1.0 - 0.5 * within);
            let tone = (TAU * note * time).sin() + 0.4 * (TAU * 2.0 * note * time).sin() + 0.2 * (TAU * 3.0 * note * time).sin();
            (tone / 1.6 * envelope * 0.6 * f64::from(i16::MAX)) as i16
        })
        .collect()
}

fn bars(samples: &[i16]) -> Vec<f64> {
    (0..BARS)
        .map(|bar| {
            let part = &samples[bar * samples.len() / BARS..(bar + 1) * samples.len() / BARS];
            let peak = part.iter().map(|sample| f64::from(sample.unsigned_abs())).fold(0.0, f64::max) / 32768.0;
            (peak.sqrt().min(1.0) * 0.94 * 1000.0).round() / 1000.0
        })
        .collect()
}

pub fn recording() -> (Vec<u8>, Vec<f64>) {
    let samples = samples();
    let size = samples.len() as u32 * 2;
    let mut wav = Vec::with_capacity(44 + size as usize);
    wav.extend(b"RIFF");
    wav.extend((36 + size).to_le_bytes());
    wav.extend(b"WAVEfmt ");
    wav.extend(16u32.to_le_bytes());
    wav.extend(1u16.to_le_bytes());
    wav.extend(1u16.to_le_bytes());
    wav.extend(RATE.to_le_bytes());
    wav.extend((RATE * 2).to_le_bytes());
    wav.extend(2u16.to_le_bytes());
    wav.extend(16u16.to_le_bytes());
    wav.extend(b"data");
    wav.extend(size.to_le_bytes());
    wav.extend(samples.iter().flat_map(|sample| sample.to_le_bytes()));
    (wav, bars(&samples))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sound_fills_exactly_the_part_to_keep() {
        let samples = samples();
        let heard = |sample: &i16| *sample != 0;
        let at = |index: usize| index as f64 / f64::from(RATE);
        let (first, last) = (samples.iter().position(heard).unwrap(), samples.iter().rposition(heard).unwrap());
        assert!((at(first) - SOUND_START).abs() < 0.01, "{}", at(first));
        assert!((at(last) - SOUND_END).abs() < 0.01, "{}", at(last));
        let (wav, bars) = recording();
        assert_eq!(wav.len(), 44 + samples.len() * 2);
        assert_eq!(bars.len(), BARS);
        assert!(bars[0] == 0.0 && bars[BARS - 1] == 0.0 && bars[BARS / 2] > 0.4);
    }
}
