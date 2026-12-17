use std::ffi::{c_int, c_void};
use std::ptr::NonNull;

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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn requires_a_complete_stereo_frame() {
        let mut encoder = Encoder::new().unwrap();
        assert!(encoder.encode(&[0; 3839]).is_err());
        assert_eq!(encoder.encode(&[0; 3840]).unwrap()[0], 0xfc);
    }
}
