//! Per-frame metadata carried in H.264 SEI messages (user_data_unregistered).
//!
//! Every encoded frame is prefixed with a timing SEI (`STIME`, version 3:
//! capture id, submit and display time in microseconds) and optionally a view
//! SEI (`SVIEW`, version 1, 10 bytes) describing the captured region.
//! [`prefix_offset`] says where in an Annex B access unit that prefix goes.

/// Upper bound for [`frame_prefix`] output; callers size their buffers to this.
pub const PREFIX_CAPACITY: usize = 104;

const UUID_PREFIX: [u8; 10] = [0x76, 0x8b, 0xb5, 0x8b, 0x6d, 0x65, 0x47, 0x3f, 0xa6, 0x8d];
const TIMING_ID: [u8; 6] = *b"STIME\x03";
const VIEW_ID: [u8; 6] = *b"SVIEW\x01";

/// Bytes one SEI needs at most: start code, NAL/payload type, size, 16-byte
/// UUID, the payload with one emulation-prevention byte per two input bytes,
/// and the trailing byte.
const fn sei_capacity(payload: usize) -> usize {
    7 + 16 + payload + payload / 2 + 1
}

/// Writes one Annex B SEI NAL unit at the start of `output` and returns its
/// length.
///
/// Panics if `output` is shorter than `sei_capacity(payload.len())`. That
/// single check up front lets the per-byte writes skip bounds checks, which
/// keeps this as fast as the earlier C core.
fn write_sei(output: &mut [u8], identifier: &[u8; 6], payload: &[u8]) -> usize {
    assert!(payload.len() <= 64 && output.len() >= sei_capacity(payload.len()));
    let head = [0, 0, 0, 1, 6, 5, (16 + payload.len()) as u8];
    output[..7].copy_from_slice(&head);
    output[7..17].copy_from_slice(&UUID_PREFIX);
    output[17..23].copy_from_slice(identifier);
    let mut offset = 23;
    let mut zeros = 0;
    for &byte in payload {
        // SAFETY: at most payload.len() + payload.len() / 2 bytes are written
        // after offset 23 (an escape needs two zeros first), and the assert
        // above guarantees room for that plus the trailing byte.
        unsafe {
            if zeros == 2 && byte <= 3 {
                *output.get_unchecked_mut(offset) = 3; // emulation prevention
                offset += 1;
                zeros = 0;
            }
            *output.get_unchecked_mut(offset) = byte;
        }
        offset += 1;
        zeros = if byte == 0 { zeros + 1 } else { 0 };
    }
    output[offset] = 0x80; // rbsp trailing bits
    offset + 1
}

const _: () = assert!(sei_capacity(24) + sei_capacity(10) <= PREFIX_CAPACITY);

/// Writes the SEI prefix for one frame into `output` and returns its length,
/// or 0 when `output` is shorter than [`PREFIX_CAPACITY`]. The view SEI is
/// written only for a 10-byte view whose first byte is non-zero.
pub fn frame_prefix(output: &mut [u8], capture: u64, submitted_us: i64, display_us: i64, view: Option<&[u8]>) -> usize {
    if output.len() < PREFIX_CAPACITY {
        return 0;
    }
    let mut timing = [0u8; 24];
    for (chunk, word) in timing.as_chunks_mut::<8>().0.iter_mut().zip([capture, submitted_us as u64, display_us as u64])
    {
        chunk.copy_from_slice(&word.to_be_bytes());
    }
    let mut count = write_sei(output, &TIMING_ID, &timing);
    if let Some(view) = view.filter(|view| view.len() == 10 && view[0] != 0) {
        count += write_sei(&mut output[count..], &VIEW_ID, view);
    }
    count
}

/// NAL unit type of an access unit delimiter (H.264 7.4.1.2.3).
const ACCESS_UNIT_DELIMITER: u8 = 9;

/// Where the [`frame_prefix`] SEIs go in one Annex B access unit: 0 unless the
/// unit starts with an access unit delimiter, else the start code of the NAL
/// unit after it, because H.264 (7.4.1.2.3) puts the delimiter before any SEI.
/// Media Foundation starts every access unit with one; VideoToolbox emits
/// none. `None` when that delimiter is not followed by a NAL unit.
///
/// The leading start code may have any number of zero bytes before its `01`
/// (`leading_zero_8bits`). Zero bytes after the delimiter stay with it, so
/// the result is the start of the next three- or four-byte start code.
pub fn prefix_offset(unit: &[u8]) -> Option<usize> {
    let zeros = unit.iter().take_while(|&&byte| byte == 0).count();
    let delimited = zeros >= 2
        && unit.get(zeros) == Some(&1)
        && unit.get(zeros + 1).is_some_and(|header| header & 0x1f == ACCESS_UNIT_DELIMITER);
    if !delimited {
        return Some(0);
    }
    // Emulation prevention keeps 00 00 01 out of NAL payloads, so the first one is the next unit.
    let after = zeros + 2;
    let next = after + unit[after..].windows(3).position(|bytes| bytes == [0, 0, 1])?;
    if next + 3 >= unit.len() {
        return None; // a start code with no NAL header after it
    }
    // The delimiter's header byte is non-zero, so `next - 1` is still inside the delimiter or after it.
    Some(if unit[next - 1] == 0 { next - 1 } else { next })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn timing_only() {
        let mut out = [0u8; PREFIX_CAPACITY];
        let n = frame_prefix(&mut out, 1, 2, 3, None);
        assert_eq!(&out[..7], &[0, 0, 0, 1, 6, 5, 40]);
        assert_eq!(&out[17..23], b"STIME\x03");
        // 00 00 00 ... each run of two zeros followed by <= 3 gets a 03 inserted.
        assert_eq!(out[n - 1], 0x80);
        assert!(n > 7 + 16 + 24 + 1);
    }

    #[test]
    fn view_requires_ten_bytes_and_nonzero_head() {
        let mut out = [0u8; PREFIX_CAPACITY];
        let base = frame_prefix(&mut out, 9, 9, 9, None);
        assert_eq!(frame_prefix(&mut out, 9, 9, 9, Some(&[0; 10])), base);
        assert_eq!(frame_prefix(&mut out, 9, 9, 9, Some(&[1; 9])), base);
        assert!(frame_prefix(&mut out, 9, 9, 9, Some(&[1; 10])) > base);
    }

    #[test]
    fn short_buffer_writes_nothing() {
        let mut out = [0u8; PREFIX_CAPACITY - 1];
        assert_eq!(frame_prefix(&mut out, 1, 2, 3, None), 0);
    }

    #[test]
    fn prefix_goes_after_a_leading_delimiter() {
        assert_eq!(prefix_offset(&[]), Some(0));
        assert_eq!(prefix_offset(&[0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68]), Some(0));
        assert_eq!(prefix_offset(&[0, 0, 0, 1, 9, 0xf0, 0, 0, 0, 1, 0x65, 0x88]), Some(6));
        assert_eq!(prefix_offset(&[0, 0, 1, 9, 0x10, 0, 0, 1, 0x41]), Some(5));
        assert_eq!(prefix_offset(&[0, 0, 0, 1, 9, 0xf0]), None);
        assert_eq!(prefix_offset(&[0, 0, 0, 1, 9, 0xf0, 0, 0, 1]), None);
    }

    #[test]
    fn worst_case_fits() {
        let mut out = [0u8; PREFIX_CAPACITY];
        let n = frame_prefix(&mut out, 0, 0, 0, Some(&[1, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        assert!(n <= PREFIX_CAPACITY);
    }
}
