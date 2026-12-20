use SkydiveCore::frame::{PREFIX_CAPACITY, frame_prefix, prefix_offset};
use std::ffi::{c_int, c_void};

pub const MAX_FRAME_BYTES: usize = 8 * 1024 * 1024;
const MAX_PACKETS: usize = 8192;

unsafe extern "C" {
    fn windive_packetize(
        annex_b: *const u8,
        length: usize,
        sink: unsafe extern "C" fn(*mut c_void, *const u8, usize) -> c_int,
        context: *mut c_void,
    ) -> c_int;
}

unsafe extern "C" fn collect(context: *mut c_void, payload: *const u8, length: usize) -> c_int {
    let packets = unsafe { &mut *context.cast::<Vec<Vec<u8>>>() };
    if packets.len() >= MAX_PACKETS {
        return -1;
    }
    let bytes = unsafe { std::slice::from_raw_parts(payload, length) };
    packets.push(bytes.to_vec());
    0
}

fn validate(annex_b: &[u8]) -> Result<(), String> {
    if annex_b.len() > MAX_FRAME_BYTES {
        return Err("H.264 access unit exceeds 8 MiB".into());
    }
    let zeros = annex_b.iter().take_while(|&&byte| byte == 0).count();
    if zeros < 2 || annex_b.get(zeros) != Some(&1) || annex_b.len() <= zeros + 1 {
        return Err("expected an Annex B access unit".into());
    }
    Ok(())
}

pub fn encoded(annex_b: &[u8]) -> Result<Vec<Vec<u8>>, String> {
    validate(annex_b)?;
    split(&[annex_b], annex_b.len())
}

pub fn packetize(
    annex_b: &[u8],
    capture: u64,
    submitted_us: i64,
    display_us: i64,
    view: Option<&[u8]>,
) -> Result<Vec<Vec<u8>>, String> {
    validate(annex_b)?;
    if view.is_some_and(|bytes| bytes.len() != 10) {
        return Err("SVIEW must have 10 bytes".into());
    }
    let offset = prefix_offset(annex_b).ok_or("missing NAL after AUD")?;
    let mut prefix = [0; PREFIX_CAPACITY];
    let size = frame_prefix(&mut prefix, capture, submitted_us, display_us, view);
    split(
        &[&annex_b[..offset], &prefix[..size], &annex_b[offset..]],
        annex_b.len(),
    )
}

fn split(parts: &[&[u8]], frame_size: usize) -> Result<Vec<Vec<u8>>, String> {
    let mut packets = Vec::<Vec<u8>>::with_capacity(3 + frame_size / 1178);
    for part in parts {
        if part.is_empty() {
            continue;
        }
        let count = unsafe {
            windive_packetize(
                part.as_ptr(),
                part.len(),
                collect,
                (&raw mut packets).cast(),
            )
        };
        if count <= 0 {
            return Err("TailRTC rejected the frame or exceeded the packet limit".into());
        }
    }
    Ok(packets)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn timing_and_view_follow_delimiter() {
        let frame = [0, 0, 0, 1, 9, 16, 0, 0, 1, 0x65, 42];
        let packets = packetize(&frame, 1, 2, 3, Some(&[1; 10])).unwrap();
        assert_eq!(packets.len(), 4);
        assert_eq!(packets[0], [9, 16]);
        assert_eq!(&packets[1][13..19], b"STIME\x03");
        assert_eq!(&packets[2][13..19], b"SVIEW\x01");
        assert_eq!(packets[3], [0x65, 42]);
        let mut timed = Vec::new();
        for packet in &packets {
            timed.extend_from_slice(&[0, 0, 0, 1]);
            timed.extend_from_slice(packet);
        }
        assert_eq!(encoded(&timed).unwrap(), packets);
    }

    #[test]
    fn large_picture_uses_fu_a() {
        let mut frame = vec![0, 0, 1, 0x65];
        frame.resize(3004, 42);
        let packets = packetize(&frame, 1, 2, 3, None).unwrap();
        assert_eq!(packets.len(), 4);
        assert_eq!(&packets[0][13..19], b"STIME\x03");
        assert_eq!(&packets[1][..2], &[0x7c, 0x85]);
        assert_eq!(&packets[2][..2], &[0x7c, 0x05]);
        assert_eq!(&packets[3][..2], &[0x7c, 0x45]);
        let joined: Vec<_> = packets[1..]
            .iter()
            .flat_map(|packet| &packet[2..])
            .copied()
            .collect();
        assert_eq!(joined, frame[4..]);
    }

    #[test]
    fn invalid_or_excessive_input_is_rejected() {
        for frame in [&[][..], &[0, 0, 1], &[0, 0, 1, 9, 16], &[1, 0x65, 42]] {
            assert!(packetize(frame, 1, 2, 3, None).is_err());
        }
        assert!(packetize(&[0, 0, 1, 0x65, 42], 1, 2, 3, Some(&[1; 9])).is_err());
        assert!(packetize(&[0, 0, 1, 1, 42].repeat(MAX_PACKETS), 1, 2, 3, None).is_err());
    }
}
