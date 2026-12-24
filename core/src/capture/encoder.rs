pub const START_BITRATE: i64 = 2_000_000;
const KEY_FRAME_FRAMES: i32 = 7200;
const KEY_FRAME_SECONDS: i32 = 240;
const MAX_QP: i32 = 39;
const BURST_SECONDS: f64 = 1.0;
const WINDOW_SECONDS: f64 = 5.0;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct EncoderRate {
    pub average: i64,
    pub burst_bytes: i64,
    pub burst_seconds: f64,
    pub window_bytes: i64,
    pub window_seconds: f64,
    pub key_frame_frames: i32,
    pub key_frame_seconds: i32,
    pub max_qp: i32,
    pub reserved: i32,
}

pub fn encoder_rate(ceiling: i64, estimate: i64) -> Option<EncoderRate> {
    let limit = u32::try_from(ceiling).ok().filter(|limit| *limit > 0)?;
    let average = match estimate {
        ..=0 => limit,
        estimate => limit.min(u32::try_from(estimate).unwrap_or(u32::MAX)),
    };
    Some(EncoderRate {
        average: average.into(),
        burst_bytes: ((average as f32 * 10.0 * 0.125) as u32).into(),
        burst_seconds: BURST_SECONDS,
        window_bytes: (((average >> 3) as f32 * 5.0) as u32).into(),
        window_seconds: WINDOW_SECONDS,
        key_frame_frames: KEY_FRAME_FRAMES,
        key_frame_seconds: KEY_FRAME_SECONDS,
        max_qp: MAX_QP,
        reserved: 0,
    })
}
