use std::collections::VecDeque;

pub const BLOCK_FRAMES: usize = 960;
pub const HOLD_US: u64 = 250_000;
const DRIFT_FRAMES: i64 = 9600;

#[derive(Clone, Copy)]
pub enum Source {
    Microphone,
    Remote,
}

#[derive(Clone, Copy)]
struct Anchor {
    frame: i64,
    timestamp: u32,
    late: Option<i64>,
    written: i64,
}

#[derive(Debug, PartialEq)]
pub struct SoundOpening {
    pub silent_blocks: u64,
    pub lead: u32,
}

#[derive(Default)]
pub struct Mixer {
    anchors: [Option<Anchor>; 2],
    pending: VecDeque<[i32; 2]>,
    emitted: i64,
}

fn frames(at_us: u64) -> i64 {
    (u128::from(at_us) * 48 / 1000) as i64
}

impl Mixer {
    pub fn push(&mut self, source: Source, at_us: u64, timestamp: u32, pcm: &[u8]) {
        let anchor = &mut self.anchors[source as usize];
        let arrival = frames(at_us);
        let samples = pcm.as_chunks::<4>().0;
        let length = samples.len() as i64;
        let (mut start, mut late, mut written) = (arrival, None, i64::MIN);
        if let Some(anchor) = anchor {
            let expected = anchor.frame + i64::from(timestamp.wrapping_sub(anchor.timestamp) as i32);
            let delay = arrival - expected;
            let catching_up = anchor.late.is_none_or(|previous| previous - delay >= length / 2);
            let stalled_again = anchor.late.is_some_and(|previous| delay - previous > DRIFT_FRAMES);
            written = anchor.written;
            if delay.abs() <= DRIFT_FRAMES {
                start = expected;
                late = anchor.late.filter(|_| delay > DRIFT_FRAMES / 2);
            } else if delay > 0 && (catching_up || stalled_again) && matches!(source, Source::Microphone) {
                (start, late) = (expected, Some(delay));
            }
        }
        *anchor = Some(Anchor { frame: start, timestamp, late, written: written.max(start + length) });
        for (frame, sample) in (start..).zip(samples) {
            if frame < written {
                continue;
            }
            let Ok(slot) = usize::try_from(frame - self.emitted) else {
                continue;
            };
            if self.pending.len() <= slot {
                self.pending.resize(slot + 1, [0; 2]);
            }
            self.pending[slot][0] += i32::from(i16::from_le_bytes([sample[0], sample[1]]));
            self.pending[slot][1] += i32::from(i16::from_le_bytes([sample[2], sample[3]]));
        }
    }

    pub fn opening(&self, at_us: u64) -> SoundOpening {
        let offset = frames(at_us) - self.emitted;
        let missing = u64::try_from(-offset).unwrap_or(0);
        let silent_blocks = missing.div_ceil(BLOCK_FRAMES as u64);
        SoundOpening { silent_blocks, lead: (offset + silent_blocks as i64 * BLOCK_FRAMES as i64) as u32 }
    }

    pub fn drain(&mut self, until_us: u64) -> Vec<Vec<u8>> {
        let mut blocks = Vec::new();
        while self.emitted + BLOCK_FRAMES as i64 <= frames(until_us) {
            let mut block = Vec::with_capacity(BLOCK_FRAMES * 4);
            for _ in 0..BLOCK_FRAMES {
                for value in self.pending.pop_front().unwrap_or_default() {
                    let clipped = value.clamp(i32::from(i16::MIN), i32::from(i16::MAX)) as i16;
                    block.extend(clipped.to_le_bytes());
                }
            }
            self.emitted += BLOCK_FRAMES as i64;
            blocks.push(block);
        }
        blocks
    }
}
