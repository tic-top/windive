use opus_decoder::OpusDecoder;
use std::ffi::{c_int, c_void};
use std::ptr::NonNull;
use str0m::rtp::{RtpHeader, Ssrc};

unsafe extern "C" {
    fn tailopus_create(rate: c_int, channels: c_int, bitrate: c_int) -> *mut c_void;
    fn tailopus_destroy(encoder: *mut c_void);
    fn tailopus_encode_i16(
        encoder: *mut c_void,
        samples: *const i16,
        frame_size: c_int,
        output: *mut u8,
        capacity: c_int,
    ) -> c_int;
}

pub struct Encoder(NonNull<c_void>);

impl Encoder {
    pub fn new() -> Result<Self, &'static str> {
        Self::at_bitrate(64_000)
    }

    pub fn recording() -> Result<Self, &'static str> {
        Self::at_bitrate(128_000)
    }

    fn at_bitrate(bitrate: c_int) -> Result<Self, &'static str> {
        NonNull::new(unsafe { tailopus_create(48000, 2, bitrate) })
            .map(Self)
            .ok_or("TailOpus initialization failed")
    }

    pub fn encode(&mut self, bytes: &[u8]) -> Result<Vec<u8>, &'static str> {
        if bytes.len() != 3840 {
            return Err("expected 20 ms stereo 48 kHz PCM16LE");
        }
        let mut samples = [0i16; 1920];
        for (sample, pair) in samples.iter_mut().zip(bytes.as_chunks::<2>().0) {
            *sample = i16::from_le_bytes(*pair);
        }
        let mut output = vec![0; 1200];
        let length = unsafe {
            tailopus_encode_i16(
                self.0.as_ptr(),
                samples.as_ptr(),
                960,
                output.as_mut_ptr(),
                output.len() as c_int,
            )
        };
        if !(1..=1200).contains(&length) {
            return Err("TailOpus encoding failed");
        }
        output.truncate(length as usize);
        Ok(output)
    }
}

impl Drop for Encoder {
    fn drop(&mut self) {
        unsafe { tailopus_destroy(self.0.as_ptr()) }
    }
}

pub struct Decoder {
    opus: OpusDecoder,
    samples: Vec<i16>,
    last: Option<u32>,
    previous: Option<PacketTiming>,
    retired: Option<Ssrc>,
}

struct PacketTiming {
    ssrc: Ssrc,
    sequence: u16,
    duration: u32,
    active: bool,
}

impl Decoder {
    pub fn new() -> Result<Self, &'static str> {
        let opus = OpusDecoder::new(48_000, 2).map_err(|_| "Opus decoder initialization failed")?;
        Ok(Self {
            samples: vec![0; opus.max_frame_size_per_channel() * 2],
            opus,
            last: None,
            previous: None,
            retired: None,
        })
    }

    pub fn decode_rtp(&mut self, header: &RtpHeader, packet: &[u8]) -> Option<(u32, Vec<u8>)> {
        if packet.is_empty() || self.retired == Some(header.ssrc) {
            return None;
        }
        let timestamp = header.timestamp;
        let mut concealed = Vec::new();
        if let (Some(last), Some(previous)) = (self.last, &self.previous) {
            let elapsed = timestamp.wrapping_sub(last);
            let advance = header.sequence_number.wrapping_sub(previous.sequence);
            if previous.ssrc != header.ssrc {
                self.retired = Some(previous.ssrc);
                self.opus.reset();
                self.last = None;
                self.previous = None;
            } else if advance as i16 <= 0 || elapsed as i32 <= 0 {
                return None;
            } else if advance == 2
                && !header.marker
                && previous.active
                && packet.len() > 3
                && previous.duration <= 960
                && elapsed == 2 * previous.duration
                && let Ok(frames) = self.opus.decode(&[], &mut self.samples, false)
            {
                concealed = self.pcm(frames);
            }
        }
        let pcm = self.decode(timestamp, packet)?;
        self.previous = Some(PacketTiming {
            ssrc: header.ssrc,
            sequence: header.sequence_number,
            duration: (pcm.len() / 4) as u32,
            active: packet.len() > 3,
        });
        if concealed.is_empty() || concealed.len() + pcm.len() > self.samples.len() * 2 {
            return Some((timestamp, pcm));
        }
        let start = timestamp.wrapping_sub((concealed.len() / 4) as u32);
        concealed.extend_from_slice(&pcm);
        Some((start, concealed))
    }

    pub fn decode(&mut self, timestamp: u32, packet: &[u8]) -> Option<Vec<u8>> {
        if packet.is_empty()
            || self
                .last
                .is_some_and(|last| timestamp.wrapping_sub(last) as i32 <= 0)
        {
            return None;
        }
        let frames = self.opus.decode(packet, &mut self.samples, false).ok()?;
        self.last = Some(timestamp);
        self.previous = None;
        Some(self.pcm(frames))
    }

    fn pcm(&self, frames: usize) -> Vec<u8> {
        self.samples[..frames * 2]
            .iter()
            .flat_map(|sample| sample.to_le_bytes())
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn requires_a_complete_stereo_frame() {
        let mut encoder = Encoder::new().unwrap();
        assert!(encoder.encode(&[0; 3839]).is_err());
        assert_eq!(encoder.encode(&[0; 3840]).unwrap()[0], 0xfc);
    }

    #[test]
    fn a_recording_delays_sound_by_the_pre_skip_it_declares() {
        let mut encoder = Encoder::recording().unwrap();
        let mut decoder = Decoder::new().unwrap();
        let heard: Vec<i16> = (0..10_u32)
            .flat_map(|block| {
                let mut samples = vec![0; 3840];
                if block == 5 {
                    samples[..64].copy_from_slice(&20_000_i16.to_le_bytes().repeat(32));
                }
                decoder.decode(block * 960, &encoder.encode(&samples).unwrap()).unwrap()
            })
            .collect::<Vec<u8>>()
            .as_chunks::<4>()
            .0
            .iter()
            .map(|sample| i16::from_le_bytes([sample[0], sample[1]]))
            .collect();
        let peak = heard.iter().map(|sample| sample.unsigned_abs()).max().unwrap();
        let first = heard.iter().position(|sample| sample.unsigned_abs() > peak / 2).unwrap();
        let declared = usize::from(SkydiveCore::recording::movie::PRE_SKIP);
        assert!((first as i64 - (5 * 960 + declared) as i64).abs() <= 8, "{first} {declared}");
    }

    #[test]
    fn a_recording_keeps_more_of_the_sound_than_the_microphone() {
        let bytes = |mut encoder: Encoder| -> usize {
            let mut noise = 1_u32;
            (0..50)
                .map(|_| {
                    let samples: Vec<u8> = (0..1920)
                        .flat_map(|_| {
                            noise = noise.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                            ((noise >> 18) as i16).to_le_bytes()
                        })
                        .collect();
                    encoder.encode(&samples).unwrap().len()
                })
                .sum()
        };
        let (recording, microphone) = (bytes(Encoder::recording().unwrap()), bytes(Encoder::new().unwrap()));
        assert!((15_500..=16_500).contains(&recording), "{recording}");
        assert!((6_500..=9_500).contains(&microphone), "{microphone}");
    }

    fn header(sequence_number: u16, timestamp: u32, marker: bool) -> RtpHeader {
        RtpHeader {
            sequence_number,
            timestamp,
            marker,
            ..Default::default()
        }
    }

    fn tone() -> Vec<u8> {
        (0..960)
            .flat_map(|index| {
                let value = if index % 96 < 48 { 3000i16 } else { -3000i16 };
                value.to_le_bytes().repeat(2)
            })
            .collect()
    }

    #[test]
    fn conceals_one_lost_packet_across_wrap_and_discards_late_copies() {
        let mut encoder = Encoder::new().unwrap();
        let mut decoder = Decoder::new().unwrap();
        let samples = tone();
        let first = encoder.encode(&samples).unwrap();
        let lost = encoder.encode(&samples).unwrap();
        let third = encoder.encode(&samples).unwrap();
        decoder
            .decode_rtp(&header(u16::MAX, u32::MAX - 959, true), &first)
            .unwrap();
        let (start, pcm) = decoder.decode_rtp(&header(1, 960, false), &third).unwrap();
        assert_eq!(start, 0);
        assert_eq!(pcm.len(), 2 * 3840);
        assert!(pcm[..3840].iter().any(|byte| *byte != 0));
        assert!(decoder.decode_rtp(&header(0, 0, false), &lost).is_none());
        assert!(decoder.decode_rtp(&header(1, 960, false), &third).is_none());
        assert!(
            decoder
                .decode_rtp(&header(1, 1920, false), &third)
                .is_none()
        );
        assert_eq!(
            decoder
                .decode_rtp(&header(2, 1920, false), &third)
                .unwrap()
                .1
                .len(),
            3840
        );
    }

    #[test]
    fn never_fills_silence_talkspurt_boundaries_or_long_gaps() {
        let mut encoder = Encoder::new().unwrap();
        let packet = encoder.encode(&tone()).unwrap();
        let mut decoder = Decoder::new().unwrap();
        let silence = [0xf8, 0xff, 0xfe];
        for (sequence, stamp, marker, data) in [
            (1, 0, true, packet.as_slice()),
            (2, 1920, false, &packet),
            (4, 3840, true, &packet),
            (8, 7680, false, &packet),
            (10, 48000, false, &packet),
            (12, 49920, false, &silence),
            (14, 51840, false, &packet),
        ] {
            let (start, pcm) = decoder
                .decode_rtp(&header(sequence, stamp, marker), data)
                .unwrap();
            assert_eq!(start, stamp);
            assert_eq!(pcm.len(), 3840);
        }
    }

    #[test]
    fn keeps_full_size_opus_and_restarts_for_new_source() {
        let packet = Encoder::new().unwrap().encode(&tone()).unwrap();
        let mut decoder = Decoder::new().unwrap();
        decoder.decode_rtp(&header(1, 0, true), &packet).unwrap();
        let mut full = vec![0xfb, 6];
        full.extend([0xff, 0xfe].repeat(6));
        let (start, pcm) = decoder.decode_rtp(&header(3, 1920, false), &full).unwrap();
        assert_eq!(start, 1920);
        assert_eq!(pcm.len(), 5760 * 4);
        let mut other = header(0, 0, true);
        other.ssrc = 1.into();
        let fresh = Decoder::new().unwrap().decode(0, &packet).unwrap();
        assert_eq!(decoder.decode_rtp(&other, &packet), Some((0, fresh)));
    }

    #[test]
    fn stereo_playback_survives_wrap_and_ignores_duplicates() {
        let mut encoder = Encoder::new().unwrap();
        let mut decoder = Decoder::new().unwrap();
        let packet = encoder.encode(&tone()).unwrap();
        let pcm = decoder.decode(u32::MAX - 959, &packet).unwrap();
        assert_eq!(pcm.len(), 3840);
        assert!(pcm.iter().any(|byte| *byte != 0));
        assert!(decoder.decode(0, &packet).is_some());
        assert!(decoder.decode(0, &packet).is_none());
        assert!(decoder.decode(u32::MAX, &packet).is_none());
    }

    struct Sent {
        ssrc: u32,
        sequence: u16,
        timestamp: u32,
        marker: bool,
        active: bool,
    }

    struct Random(u64);

    impl Random {
        fn next(&mut self) -> u64 {
            self.0 ^= self.0 << 13;
            self.0 ^= self.0 >> 7;
            self.0 ^= self.0 << 17;
            self.0
        }

        fn chance(&mut self, percent: u64) -> bool {
            self.next() % 100 < percent
        }

        fn below(&mut self, limit: u64) -> u64 {
            self.next() % limit
        }
    }

    fn talk(random: &mut Random) -> Vec<Sent> {
        let mut sent = Vec::new();
        for (ssrc, count, mut sequence, mut timestamp) in [
            (0x1111u32, 700, 65_400u16, u32::MAX - 960 * 150),
            (0x2222u32, 500, 17u16, 960 * 9),
        ] {
            let mut left = 0;
            for _ in 0..count {
                let marker = left == 0;
                if marker {
                    left = 5 + random.below(36);
                    timestamp = timestamp.wrapping_add(960 * (2 + random.below(19)) as u32);
                } else {
                    timestamp = timestamp.wrapping_add(960);
                }
                left -= 1;
                sequence = sequence.wrapping_add(1);
                sent.push(Sent {
                    ssrc,
                    sequence,
                    timestamp,
                    marker,
                    active: !random.chance(10),
                });
            }
        }
        sent
    }

    fn channel(random: &mut Random, count: usize) -> Vec<usize> {
        let mut flight = Vec::new();
        for index in 0..count {
            if random.chance(8) {
                continue;
            }
            let delay = if random.chance(6) {
                1 + random.below(3)
            } else {
                0
            };
            flight.push((index as u64 + delay, flight.len(), index));
            if random.chance(3) {
                flight.push((index as u64 + 1 + random.below(5), flight.len(), index));
            }
        }
        flight.sort();
        flight.into_iter().map(|(_, _, index)| index).collect()
    }

    fn replay(seed: u64, active: &[u8]) -> (usize, usize, usize) {
        let silence = [0xf8, 0xff, 0xfe];
        let (mut played, mut concealed, mut discarded) = (0usize, 0usize, 0usize);
        let mut random = Random(seed.wrapping_mul(0x9e37_79b9_7f4a_7c15) | 1);
        let sent = talk(&mut random);
        let mut decoder = Decoder::new().unwrap();
        let mut output: Vec<Option<usize>> = vec![None; sent.len()];
        let mut last: Option<(usize, u32)> = None;
        for index in channel(&mut random, sent.len()) {
            let packet = &sent[index];
            let mut header = header(packet.sequence, packet.timestamp, packet.marker);
            header.ssrc = packet.ssrc.into();
            let payload: &[u8] = if packet.active { active } else { &silence };
            let current = last.filter(|(previous, _)| sent[*previous].ssrc == packet.ssrc);
            let newer = current.is_none_or(|(previous, _)| {
                packet.sequence.wrapping_sub(sent[previous].sequence) as i16 > 0
                    && packet.timestamp.wrapping_sub(sent[previous].timestamp) as i32 > 0
            });
            let Some((start, pcm)) = decoder.decode_rtp(&header, payload) else {
                assert!(
                    !newer || last.is_some_and(|(previous, _)| sent[previous].ssrc != packet.ssrc),
                    "seed {seed}: in-order packet {index} was dropped"
                );
                discarded += 1;
                continue;
            };
            assert!(
                output[index].is_none(),
                "seed {seed}: packet {index} played twice"
            );
            assert!(
                last.is_none_or(
                    |(previous, _)| previous < index || sent[previous].ssrc == packet.ssrc
                ),
                "seed {seed}: retired stream packet {index} played after the new stream"
            );
            if let Some((previous, end)) = current {
                assert!(
                    newer,
                    "seed {seed}: late packet {index} played after {previous}"
                );
                assert!(
                    start.wrapping_sub(end) as i32 >= 0,
                    "seed {seed}: packet {index} overlaps"
                );
            }
            let frames = (pcm.len() / 4) as u32;
            if frames == 1920 {
                let (previous, _) = current.expect("concealment needs a previous packet");
                let before = &sent[previous];
                assert_eq!(start, packet.timestamp.wrapping_sub(960), "seed {seed}");
                assert_eq!(
                    packet.sequence.wrapping_sub(before.sequence),
                    2,
                    "seed {seed}"
                );
                assert_eq!(
                    packet.timestamp.wrapping_sub(before.timestamp),
                    1920,
                    "seed {seed}"
                );
                assert!(
                    !packet.marker && before.active && packet.active,
                    "seed {seed}"
                );
                assert!(
                    output[index - 1].is_none(),
                    "seed {seed}: concealed a packet that played"
                );
                concealed += 1;
            } else {
                assert_eq!((start, frames), (packet.timestamp, 960), "seed {seed}");
            }
            output[index] = Some(index);
            last = Some((index, packet.timestamp.wrapping_add(960)));
            played += 1;
        }
        (played, concealed, discarded)
    }

    #[test]
    fn seeded_loss_reordering_and_duplicates_keep_one_monotonic_timeline() {
        let active = Encoder::new().unwrap().encode(&tone()).unwrap();
        let (mut played, mut concealed, mut discarded) = (0usize, 0usize, 0usize);
        std::thread::scope(|scope| {
            let replays = (1..=16u64)
                .map(|seed| {
                    let active = &active;
                    scope.spawn(move || replay(seed, active))
                })
                .collect::<Vec<_>>();
            for thread in replays {
                let counts = thread.join().unwrap();
                played += counts.0;
                concealed += counts.1;
                discarded += counts.2;
            }
        });
        assert!(
            played > 15_000 && concealed > 125 && discarded > 250,
            "{played} {concealed} {discarded}"
        );
    }
}
