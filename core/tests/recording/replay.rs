use std::ffi::{CStr, CString};

use serde_json::{Map, Value, json};

use super::*;
use crate::ffi::skydive_string_free;
use crate::recording::journal::{Journal, logged};
use crate::recording::mixer::{HOLD_US, Mixer, SoundOpening, Source};
use crate::recording::movie::{AccessUnit, Movie, Opening};
use crate::recording::parts::{Parts, Step, log_path, part_path};
use crate::recording::sps::picture_size;
use crate::recording::{rotation_minutes, trailing_seconds};

#[test]
fn recording_fixtures() {
    let cases: Value = serde_json::from_str(include_str!("../fixtures/recording/plan.json")).unwrap();
    for case in cases.as_array().unwrap() {
        let request = CString::new(case["request"].to_string()).unwrap();
        let raw = unsafe { skydive_recording_call(request.as_ptr()) };
        let reply: Value = serde_json::from_slice(unsafe { CStr::from_ptr(raw) }.to_bytes()).unwrap();
        unsafe { skydive_string_free(raw) };
        assert_eq!(reply, case["response"], "{}", case["name"]);
    }
}

#[test]
fn recording_limits() {
    let trailing = [(f64::NAN, 0.5), (f64::INFINITY, 0.5), (-1.0, 0.0), (0.0, 0.0), (0.3, 0.3), (60.0, 60.0), (60.1, 60.0)];
    for (value, expected) in trailing {
        assert_eq!(trailing_seconds(value), expected, "{value}");
    }
    let rotation = [(f64::NAN, 5.0), (f64::NEG_INFINITY, 5.0), (0.0, 1.0), (1.5, 1.5), (1440.0, 1440.0), (1441.0, 1440.0)];
    for (value, expected) in rotation {
        assert_eq!(rotation_minutes(value), expected, "{value}");
    }
}

#[test]
fn recording_parts() {
    let mut parts = Parts::new(Some(60.0));
    let second = 1_000_000;
    assert_eq!(parts.admit(0, None), Step::Skip);
    assert_eq!(parts.admit(second, Some((b"a", b"p"))), Step::Open(0));
    assert_eq!(parts.admit(61 * second, None), Step::Write);
    assert_eq!(parts.admit(61 * second - 1, Some((b"a", b"p"))), Step::Write);
    assert_eq!(parts.admit(61 * second, Some((b"a", b"p"))), Step::Open(1));
    assert_eq!(parts.admit(62 * second, Some((b"b", b"p"))), Step::Open(2));
    assert_eq!(parts.admit(63 * second, Some((b"b", b"q"))), Step::Open(3));
    let mut whole = Parts::new(None);
    assert_eq!(whole.admit(0, Some((b"a", b"p"))), Step::Open(0));
    assert_eq!(whole.admit(86_400 * second, Some((b"a", b"p"))), Step::Write);
    assert_eq!(part_path("/m/a.mp4", 0), "/m/a.mp4");
    assert_eq!(part_path("/m/a.mp4", 1), "/m/a.part-002.mp4");
    assert_eq!(log_path("/m/a.mp4"), "/m/a.jsonl");
}

#[test]
fn recording_journal() {
    let mut journal = Journal::default();
    let mut line = |kind: &str, at: u64| -> Value {
        let text = journal.line(kind, Map::from_iter([("text".to_owned(), json!("a\nb"))]), at);
        assert_eq!(text.find('\n'), Some(text.len() - 1));
        serde_json::from_str(&text).unwrap()
    };
    assert_eq!(
        line("rollout_start", 1_772_323_199_000_042),
        json!({"type": "rollout_start", "sequence": 0, "timestamp": "2026-02-28T23:59:59.000042Z",
               "timestamp_us": 1_772_323_199_000_042_u64, "elapsed_ms": 0.0, "text": "a\nb"})
    );
    let next = line("client_event", 1_772_323_200_250_042);
    assert_eq!((&next["sequence"], &next["elapsed_ms"]), (&json!(1), &json!(1250.0)));
    assert_eq!(next["timestamp"], "2026-03-01T00:00:00.250042Z");
    assert_eq!(line("x", 1_709_164_800_000_000)["timestamp"], "2024-02-29T00:00:00.000000Z");
    assert_eq!(logged(json!({"type": "memory.history.page", "items": ["secret"]})), json!({"type": "memory.history.page"}));
    assert_eq!(logged(json!({"type": "memory.history.stream", "binary": "secret"})), json!({"type": "memory.history.stream"}));
    let request = json!({"type": "memory.history.request", "event_id": "secret", "page_index": 0, "origin_revision": 4,
                         "stream": "gzip-binary-v1"});
    assert_eq!(
        logged(request),
        json!({"type": "memory.history.request", "page_index": 0, "origin_revision": 4, "stream": "gzip-binary-v1"})
    );
    let update = json!({"type": "memory.update", "event_id": "secret", "update": {
        "update_id": "secret", "base_revision": 4,
        "upsert_tasks": [{"title": "secret", "reason": "paused"}, {"title": "secret", "reason": "secret"}],
        "upsert_files": [{"id": "secret", "ciphertext": "secret"}], "delete_task_ids": [],
        "upsert_items": [{"kind": "user_text", "text": "secret"}, {"kind": "command"}, {"kind": "command"}]}});
    assert_eq!(
        logged(update),
        json!({"type": "memory.update", "update": {
            "base_revision": 4, "upsert_tasks": 2, "upsert_files": 1, "delete_task_ids": 0, "upsert_items": 3,
            "kinds": {"command": 2, "user_text": 1}, "reasons": {"other": 1, "paused": 1}}})
    );
    let chunk = json!({"type": "memory.update", "chunk": {"index": 1, "count": 3, "data": "secret", "update_id": "secret"}});
    assert_eq!(logged(chunk), json!({"type": "memory.update", "chunk": {"index": 1, "count": 3}}));
    assert_eq!(logged(json!({"type": "input.text.append", "text": "a"})), json!({"type": "input.text.append", "text": "a"}));
    assert_eq!(logged(json!("text")), json!("text"));
}

fn tone(value: i16) -> Vec<u8> {
    value.to_le_bytes().repeat(1920)
}

#[test]
fn recording_mixer() {
    let mut mixer = Mixer::default();
    mixer.push(Source::Microphone, 20_000, 500, &tone(1000));
    mixer.push(Source::Remote, 20_000, u32::MAX - 959, &tone(-300));
    mixer.push(Source::Remote, 45_000, 0, &tone(20_000));
    mixer.push(Source::Microphone, 38_000, 1460, &tone(20_000));
    assert_eq!(mixer.drain(79_999), [tone(0), tone(700), tone(i16::MAX)]);
    mixer.push(Source::Microphone, 60_000, 1460, &tone(9));
    assert_eq!(mixer.drain(100_000), [tone(0), tone(0)]);
    mixer.push(Source::Remote, 1_000_000, 2420, &tone(5));
    let blocks = mixer.drain(1_020_000);
    assert_eq!((blocks.len(), blocks.last()), (46, Some(&tone(5))));
    assert!(blocks[..45].iter().all(|block| *block == tone(0)));
}

#[derive(Default)]
struct Writer(Vec<bool>);

impl Writer {
    fn bits(&mut self, value: u32, count: u32) {
        self.0.extend((0..count).rev().map(|shift| value >> shift & 1 == 1));
    }

    fn unsigned(&mut self, value: u32) {
        let count = 32 - (value + 1).leading_zeros();
        self.bits(0, count - 1);
        self.bits(value + 1, count);
    }

    fn bytes(&self) -> Vec<u8> {
        let raw: Vec<u8> = self
            .0
            .chunks(8)
            .map(|chunk| chunk.iter().enumerate().fold(0, |byte, (index, bit)| byte | u8::from(*bit) << (7 - index)))
            .collect();
        let mut escaped = Vec::new();
        for byte in raw {
            if byte <= 3 && escaped.ends_with(&[0, 0]) {
                escaped.push(3);
            }
            escaped.push(byte);
        }
        escaped
    }
}

fn sequence(profile: u32, width: u32, height: u32) -> Vec<u8> {
    let (columns, rows) = (width.div_ceil(16), height.div_ceil(16));
    let (right, bottom) = ((columns * 16 - width) / 2, (rows * 16 - height) / 2);
    let mut writer = Writer::default();
    writer.bits(0x67, 8);
    writer.bits(profile, 8);
    writer.bits(0x0034, 16);
    writer.unsigned(0);
    if profile == 100 {
        writer.unsigned(1);
        writer.unsigned(0);
        writer.unsigned(0);
        writer.bits(0, 2);
    }
    writer.unsigned(0);
    writer.unsigned(2);
    writer.unsigned(1);
    writer.bits(0, 1);
    writer.unsigned(columns - 1);
    writer.unsigned(rows - 1);
    writer.bits(3, 2);
    let cropped = right + bottom > 0;
    writer.bits(cropped.into(), 1);
    if cropped {
        for value in [0, right, 0, bottom] {
            writer.unsigned(value);
        }
    }
    writer.bits(1, 2);
    writer.bytes()
}

#[test]
fn recording_picture_size() {
    for profile in [66, 100] {
        for width in (16..=4096).step_by(34) {
            for height in (16..=2304).step_by(14) {
                assert_eq!(picture_size(&sequence(profile, width, height)), Some((width as u16, height as u16)));
            }
        }
    }
    let unit = sequence(66, 1280, 720);
    assert!((0..6).all(|length| picture_size(&unit[..length]).is_none()));
}

fn children(bytes: &[u8]) -> Vec<(String, &[u8])> {
    let mut boxes = Vec::new();
    let mut rest = bytes;
    while !rest.is_empty() {
        let size = u32::from_be_bytes(rest[..4].try_into().unwrap()) as usize;
        boxes.push((String::from_utf8(rest[4..8].to_vec()).unwrap(), &rest[8..size]));
        rest = &rest[size..];
    }
    boxes
}

fn word(bytes: &[u8], index: usize) -> u32 {
    u32::from_be_bytes(bytes[index * 4..index * 4 + 4].try_into().unwrap())
}

#[test]
fn recording_movie() {
    let sps = sequence(66, 1280, 720);
    let key = [&[0, 0, 0, 1, 9, 16, 0, 0, 0, 1][..], &sps, &[0, 0, 0, 1, 0x68, 1, 0, 0, 1, 6, 5, 0, 0, 1, 0x65, 7, 8]].concat();
    let unit = AccessUnit::parse(&key);
    assert!(unit.key && unit.parameters == Some((&sps[..], &[0x68, 1][..])));
    let delta = AccessUnit::parse(&[0, 0, 0, 1, 0x41, 9, 9, 9]);
    assert!(!delta.key && delta.parameters.is_none());
    let start = Opening { started_us: 1_000_000, sequence: &sps, picture: &[0x68, 1], sound_lead: 88, description: "打开" };
    let (mut movie, opening) = Movie::open(&start).unwrap();
    let top = children(&opening);
    assert_eq!(top.iter().map(|item| item.0.as_str()).collect::<Vec<_>>(), ["ftyp", "moov"]);
    assert_eq!(children(top[1].1).iter().map(|item| item.0.as_str()).collect::<Vec<_>>(), ["mvhd", "trak", "trak", "mvex", "udta"]);
    let moov = children(top[1].1);
    let sound = children(moov[2].1);
    assert_eq!(sound.iter().map(|item| item.0.as_str()).collect::<Vec<_>>(), ["tkhd", "edts", "mdia", "udta"]);
    let edit = children(sound[1].1)[0].1;
    assert_eq!((0..5).map(|index| word(edit, index)).collect::<Vec<_>>(), [0, 1, 0, 208, 0x1_0000]);
    assert_eq!(word(children(children(moov[1].1)[1].1)[0].1, 3), 1_000_000);
    let label = |body| -> (String, Vec<u8>) {
        let item = &children(body)[0];
        (item.0.clone(), item.1.to_vec())
    };
    let undetermined = |text: &str| [&[0, 0, 0, 0, 0x55, 0xC4][..], text.as_bytes(), &[0]].concat();
    assert_eq!(label(sound[3].1), ("titl".into(), undetermined("Main")));
    assert_eq!(label(moov[4].1), ("dscp".into(), undetermined("打开")));
    let silent = Opening { description: "", ..start };
    let bare = Movie::open(&silent).unwrap().1;
    assert_eq!(children(children(&bare)[1].1).len(), 4);
    movie.video(1_000_000, &unit);
    movie.video(1_016_000, &delta);
    movie.video(1_016_000, &delta);
    movie.video(1_050_000, &delta);
    movie.audio(vec![1, 2, 3]);
    assert!(!movie.fragment_ready());
    let first = movie.flush(None);
    let boxes = children(&first);
    let moof = children(boxes[0].1);
    assert_eq!(moof.iter().map(|item| item.0.as_str()).collect::<Vec<_>>(), ["mfhd", "traf", "traf"]);
    assert_eq!(boxes[1].1, [0, 0, 0, 3, 0x65, 7, 8, 0, 0, 0, 4, 0x41, 9, 9, 9, 1, 2, 3]);
    let video = children(moof[1].1)[2].1;
    assert_eq!((1..9).map(|index| word(video, index)).collect::<Vec<_>>()[..1], [2]);
    assert_eq!([word(video, 3), word(video, 4), word(video, 5)], [16_000, 7, 0x0200_0000]);
    assert_eq!([word(video, 6), word(video, 7), word(video, 8)], [34_000, 8, 0x0101_0000]);
    assert_eq!(first[word(video, 2) as usize..][..7], [0, 0, 0, 3, 0x65, 7, 8]);
    let audio = children(moof[2].1)[2].1;
    assert_eq!([word(audio, 1), word(audio, 3), word(audio, 4)], [1, 960, 3]);
    assert_eq!(first[word(audio, 2) as usize..], [1, 2, 3]);
    let last = movie.flush(Some(3_000_000));
    let traf = children(children(children(&last)[0].1)[1].1);
    assert_eq!((word(traf[1].1, 2), word(traf[2].1, 3)), (50_000, 1_950_000));
    assert!(movie.flush(Some(3_000_000)).is_empty());
}

#[test]
fn recording_last_picture_without_a_later_end() {
    let sps = sequence(66, 1280, 720);
    let start = Opening { started_us: 0, sequence: &sps, picture: &[0x68, 1], sound_lead: 0, description: "" };
    let (mut movie, _) = Movie::open(&start).unwrap();
    movie.video(40_000, &AccessUnit::parse(&[0, 0, 0, 1, 0x41, 9]));
    let last = movie.flush(Some(40_000));
    let traf = children(children(children(&last)[0].1)[1].1);
    assert_eq!(word(traf[2].1, 3), 33_333);
}

#[test]
fn recording_mixer_places_a_late_burst_by_its_timestamps() {
    let mut mixer = Mixer::default();
    mixer.push(Source::Microphone, 0, 0, &tone(1));
    let mut blocks = mixer.drain(4_800_000);
    for index in 1..=250_u32 {
        mixer.push(Source::Microphone, 5_000_000, index * 960, &tone(index as i16 + 1));
    }
    blocks.extend(mixer.drain(5_020_000));
    let expected = (0..251_i16).map(|index| tone(if index == 0 || index >= 240 { index + 1 } else { 0 }));
    assert!(blocks.into_iter().eq(expected));
}

fn mixed_frames(arrivals: impl Iterator<Item = (u64, u32)>) -> usize {
    let mut mixer = Mixer::default();
    let mut blocks = Vec::new();
    let mut last = 0;
    for (at_us, timestamp) in arrivals {
        blocks.extend(mixer.drain(at_us.saturating_sub(HOLD_US)));
        mixer.push(Source::Microphone, at_us, timestamp, &tone(1000));
        last = at_us;
    }
    blocks.extend(mixer.drain(last + 1_000_000));
    blocks.iter().flat_map(|block| block.as_chunks::<4>().0).filter(|sample| **sample != [0; 4]).count()
}

#[test]
fn recording_mixer_keeps_batches_that_stay_late() {
    let (batches, size) = (100_u32, 5_u32);
    for delay_ms in (0..=600).step_by(9).chain([250]) {
        let arrivals = (0..batches * size).map(|packet| {
            let batch = u64::from(packet / size);
            (batch * 100_000 + if batch < 10 { 0 } else { delay_ms * 1000 }, packet * 960)
        });
        let lost = (batches * size * 960) as usize - mixed_frames(arrivals);
        let allowed = if delay_ms <= HOLD_US / 1000 { 0 } else { size as usize * 960 };
        assert!(lost <= allowed, "{delay_ms} {lost}");
    }
}

#[test]
fn recording_mixer_places_a_second_burst_by_its_timestamps() {
    let mut mixer = Mixer::default();
    mixer.push(Source::Microphone, 0, 0, &tone(1));
    let burst = |mixer: &mut Mixer, at_us: u64, packets: std::ops::RangeInclusive<u32>| {
        for index in packets {
            mixer.push(Source::Microphone, at_us, index * 960, &tone(index as i16 + 1));
        }
    };
    mixer.drain(1_750_000);
    burst(&mut mixer, 2_000_000, 1..=92);
    mixer.drain(5_750_000);
    burst(&mut mixer, 6_000_000, 93..=299);
    let blocks = mixer.drain(6_000_000);
    let expected: Vec<_> = (288..=299).map(|index| tone(index + 1)).collect();
    assert_eq!(blocks[1..], expected);
}

#[test]
fn recording_mixer_never_layers_a_burst_that_starts_the_sound() {
    let mut mixer = Mixer::default();
    for index in 0..1500_u32 {
        mixer.push(Source::Microphone, 1_000_000, index * 960, &tone(1000));
    }
    assert!(mixer.drain(3_000_000).iter().all(|block| *block == tone(0) || *block == tone(1000)));
}

#[test]
fn recording_mixer_follows_a_microphone_clock_that_stopped() {
    let mut mixer = Mixer::default();
    mixer.push(Source::Microphone, 0, 0, &tone(1));
    mixer.drain(4_800_000);
    for index in 0..5_u32 {
        mixer.push(Source::Microphone, 5_000_000 + u64::from(index) * 20_000, (index + 1) * 960, &tone(index as i16 + 2));
    }
    let blocks = mixer.drain(5_100_000);
    assert_eq!(blocks[blocks.len() - 5..], [tone(0), tone(3), tone(4), tone(5), tone(6)]);
}

#[test]
fn recording_fragments_every_two_seconds() {
    let sps = sequence(66, 1280, 720);
    let start = Opening { started_us: 0, sequence: &sps, picture: &[0x68, 1], sound_lead: 0, description: "" };
    let (mut movie, _) = Movie::open(&start).unwrap();
    let delta = AccessUnit::parse(&[0, 0, 0, 1, 0x41, 9]);
    movie.video(0, &delta);
    movie.video(1_999_999, &delta);
    assert!(!movie.fragment_ready());
    movie.video(2_000_000, &delta);
    assert!(movie.fragment_ready());
}

#[test]
fn recording_sound_lead() {
    let mut mixer = Mixer::default();
    let opening = |silent_blocks, lead| SoundOpening { silent_blocks, lead };
    assert_eq!(mixer.opening(0), opening(0, 0));
    assert_eq!(mixer.drain(50_000).len(), 2);
    assert_eq!(mixer.opening(50_000), opening(0, 480));
    assert_eq!(mixer.opening(40_000), opening(0, 0));
    assert_eq!(mixer.opening(30_000), opening(1, 480));
    assert_eq!(mixer.opening(0), opening(2, 0));
}
