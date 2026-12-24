use crate::packetizer::MAX_FRAME_BYTES;
use serde::Deserialize;
use serde_json::{Map, Value};
use std::io::{self, ErrorKind, Read, Write};

const CONTROL: u8 = 0;
const ENCODED: u8 = 1;
const PCM: u8 = 2;
const OPUS: u8 = 3;
const CAPTURED: u8 = 4;
const VIDEO: u8 = 5;
const MAX_CONTROL: usize = 1024 * 1024;

#[derive(Deserialize)]
#[serde(
    tag = "type",
    rename_all = "camelCase",
    rename_all_fields = "camelCase",
    deny_unknown_fields
)]
pub enum Command {
    Answer {
        sdp: String,
        session_id: Option<String>,
    },
    Data {
        text: String,
    },
    History {
        text: String,
    },
    Outbound {
        id: String,
        request: Value,
    },
    Close,
    VideoRate {
        maximum: u64,
    },
    Record {
        path: String,
        microphone: bool,
        rotation_seconds: Option<f64>,
        opening: Map<String, Value>,
    },
    Finish {
        seconds: f64,
    },
    #[serde(skip)]
    Audio {
        opus: Vec<u8>,
        timestamp: u32,
    },
    #[serde(skip)]
    Pcm {
        samples: Vec<u8>,
        timestamp: u32,
    },
    #[serde(skip)]
    Encoded {
        annex_b: Vec<u8>,
        timestamp_us: u64,
    },
    #[serde(skip)]
    Captured {
        annex_b: Vec<u8>,
        capture_ntp_us: u64,
        submitted_us: i64,
        display_us: i64,
    },
    #[serde(skip)]
    Video {
        annex_b: Vec<u8>,
        timestamp: u32,
        capture: u64,
        submitted_us: i64,
        display_us: i64,
        view: Option<[u8; 10]>,
    },
}

fn invalid() -> io::Error {
    io::Error::new(ErrorKind::InvalidData, "invalid RTC frame")
}

fn field<const SIZE: usize>(input: &mut impl Read) -> io::Result<[u8; SIZE]> {
    let mut bytes = [0; SIZE];
    input.read_exact(&mut bytes)?;
    Ok(bytes)
}

fn payload(input: &mut impl Read, size: usize, max: usize) -> io::Result<Vec<u8>> {
    if !(1..=max).contains(&size) {
        return Err(invalid());
    }
    let mut bytes = vec![0; size];
    input.read_exact(&mut bytes)?;
    Ok(bytes)
}

pub fn read(input: &mut impl Read) -> io::Result<Option<Command>> {
    let kind = match field::<1>(input) {
        Ok([kind]) => kind,
        Err(error) if error.kind() == ErrorKind::UnexpectedEof => return Ok(None),
        Err(error) => return Err(error),
    };
    let size = u32::from_le_bytes(field(input)?) as usize;
    let command = match kind {
        CONTROL => {
            serde_json::from_slice(&payload(input, size, MAX_CONTROL)?).map_err(|_| invalid())?
        }
        ENCODED if (9..=MAX_FRAME_BYTES + 8).contains(&size) => Command::Encoded {
            timestamp_us: u64::from_le_bytes(field(input)?),
            annex_b: payload(input, size - 8, MAX_FRAME_BYTES)?,
        },
        PCM if size == 3844 => Command::Pcm {
            timestamp: u32::from_le_bytes(field(input)?),
            samples: payload(input, size - 4, 3840)?,
        },
        OPUS if (5..=1204).contains(&size) => Command::Audio {
            timestamp: u32::from_le_bytes(field(input)?),
            opus: payload(input, size - 4, 1200)?,
        },
        CAPTURED if (25..=MAX_FRAME_BYTES + 24).contains(&size) => Command::Captured {
            capture_ntp_us: u64::from_le_bytes(field(input)?),
            submitted_us: i64::from_le_bytes(field(input)?),
            display_us: i64::from_le_bytes(field(input)?),
            annex_b: payload(input, size - 24, MAX_FRAME_BYTES)?,
        },
        VIDEO if (30..=MAX_FRAME_BYTES + 39).contains(&size) => {
            let timestamp = u32::from_le_bytes(field(input)?);
            let capture = u64::from_le_bytes(field(input)?);
            let submitted_us = i64::from_le_bytes(field(input)?);
            let display_us = i64::from_le_bytes(field(input)?);
            let [view_len] = field(input)?;
            let view = match view_len {
                0 => None,
                10 if size > 39 => Some(field(input)?),
                _ => return Err(invalid()),
            };
            let annex_b = payload(input, size - 29 - usize::from(view_len), MAX_FRAME_BYTES)?;
            Command::Video {
                timestamp,
                capture,
                submitted_us,
                display_us,
                view,
                annex_b,
            }
        }
        _ => return Err(invalid()),
    };
    Ok(Some(command))
}

fn write(output: &mut impl Write, kind: u8, prefix: &[u8], bytes: &[u8]) -> io::Result<()> {
    let size = (prefix.len() + bytes.len()) as u32;
    output.write_all(&[kind])?;
    output.write_all(&size.to_le_bytes())?;
    output.write_all(prefix)?;
    output.write_all(bytes)?;
    output.flush()
}

pub fn emit(event: Value) -> io::Result<()> {
    let bytes = serde_json::to_vec(&event)?;
    if bytes.len() > MAX_CONTROL {
        return Err(invalid());
    }
    write(&mut io::stdout().lock(), CONTROL, &[], &bytes)
}

pub fn playback(timestamp: u32, samples: &[u8]) -> io::Result<()> {
    if !(4..=23040).contains(&samples.len()) || !samples.len().is_multiple_of(4) {
        return Err(invalid());
    }
    write(
        &mut io::stdout().lock(),
        PCM,
        &timestamp.to_le_bytes(),
        samples,
    )
}

pub fn audio(timestamp: u32, opus: &[u8]) -> io::Result<()> {
    if !(1..=1275).contains(&opus.len()) {
        return Err(invalid());
    }
    write(
        &mut io::stdout().lock(),
        OPUS,
        &timestamp.to_le_bytes(),
        opus,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::BufReader;

    #[test]
    fn fragmented_binary_and_control_share_one_stream() {
        let mut stream = Vec::new();
        let video = [0, 0, 1, 0x65, 0, b'\n', 255];
        write(&mut stream, ENCODED, &u64::MAX.to_le_bytes(), &video).unwrap();
        assert_eq!(stream.len(), video.len() + 13);
        write(&mut stream, PCM, &u32::MAX.to_le_bytes(), &[42; 3840]).unwrap();
        write(&mut stream, OPUS, &12u32.to_le_bytes(), &video).unwrap();
        write(
            &mut stream,
            CONTROL,
            &[],
            br#"{"type":"videoRate","maximum":8000000}"#,
        )
        .unwrap();
        write(&mut stream, CONTROL, &[], br#"{"type":"close"}"#).unwrap();
        let mut input = BufReader::with_capacity(1, stream.as_slice());
        assert!(
            matches!(read(&mut input).unwrap(), Some(Command::Encoded {timestamp_us: u64::MAX, annex_b}) if annex_b == video)
        );
        assert!(
            matches!(read(&mut input).unwrap(), Some(Command::Pcm {timestamp: u32::MAX, samples}) if samples == [42; 3840])
        );
        assert!(
            matches!(read(&mut input).unwrap(), Some(Command::Audio {timestamp: 12, opus}) if opus == video)
        );
        assert!(matches!(
            read(&mut input).unwrap(),
            Some(Command::VideoRate { maximum: 8_000_000 })
        ));
        assert!(matches!(read(&mut input).unwrap(), Some(Command::Close)));
        assert!(read(&mut input).unwrap().is_none());
    }

    #[test]
    fn rejects_old_media_and_corrupt_frames() {
        for (kind, body) in [
            (
                CONTROL,
                br#"{"type":"encoded","timestampUs":1,"annexB":"AA=="}"#.as_slice(),
            ),
            (OPUS, &[0; 1205]),
            (PCM, &[0; 3843]),
            (ENCODED, &[0; 8]),
            (CAPTURED, &[0; 24]),
            (VIDEO, &[10; 39]),
            (VIDEO, &[9; 40]),
            (99, &[0]),
        ] {
            let mut stream = Vec::new();
            write(&mut stream, kind, &[], body).unwrap();
            assert!(read(&mut stream.as_slice()).is_err());
        }
        let mut stream = Vec::new();
        write(&mut stream, ENCODED, &[0; 8], &[0; 16]).unwrap();
        for end in 1..stream.len() {
            assert!(read(&mut &stream[..end]).is_err());
        }
        stream[1..5].copy_from_slice(&u32::MAX.to_le_bytes());
        for kind in [CONTROL, ENCODED, PCM, OPUS, CAPTURED, VIDEO] {
            stream[0] = kind;
            assert!(
                matches!(read(&mut &stream[..5]), Err(error) if error.kind() == ErrorKind::InvalidData)
            );
        }
    }
}
