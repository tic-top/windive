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
        NonNull::new(unsafe { tailopus_create(48000, 2, 64000) })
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
        })
    }

    pub fn decode_rtp(&mut self, header: &RtpHeader, packet: &[u8]) -> Option<(u32, Vec<u8>)> {
        if packet.is_empty() {
            return None;
        }
        let timestamp = header.timestamp;
        let mut concealed = Vec::new();
        if let (Some(last), Some(previous)) = (self.last, &self.previous) {
            let elapsed = timestamp.wrapping_sub(last);
            let advance = header.sequence_number.wrapping_sub(previous.sequence);
            if previous.ssrc != header.ssrc {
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
}
