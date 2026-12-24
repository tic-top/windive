use super::sps::picture_size;

const VIDEO_TRACK: u32 = 1;
const AUDIO_TRACK: u32 = 2;
const VIDEO_CLOCK: u32 = 1_000_000;
const AUDIO_CLOCK: u32 = 48_000;
const PACKET_FRAMES: u32 = 960;
pub const PRE_SKIP: u16 = 120;
const FRAGMENT_US: u64 = 2_000_000;
const FALLBACK_TICKS: u64 = VIDEO_CLOCK as u64 / 30;
const UNDETERMINED: u16 = 0x55C4;
const SYNC: u32 = 0x0200_0000;
const DEPENDENT: u32 = 0x0101_0000;
const MATRIX: [u32; 9] = [0x1_0000, 0, 0, 0, 0x1_0000, 0, 0, 0, 0x4000_0000];

pub struct AccessUnit<'a> {
    pub parameters: Option<(&'a [u8], &'a [u8])>,
    pub key: bool,
    pictures: Vec<&'a [u8]>,
}

fn units(annex_b: &[u8]) -> Vec<&[u8]> {
    let mut starts = Vec::new();
    let mut index = 0;
    while index + 3 <= annex_b.len() {
        if annex_b[index..index + 3] == [0, 0, 1] {
            starts.push((index, index + 3));
            index += 3;
        } else {
            index += 1;
        }
    }
    let ends = starts.iter().skip(1).map(|start| start.0).chain([annex_b.len()]);
    starts
        .iter()
        .zip(ends)
        .map(|(start, end)| {
            let unit = &annex_b[start.1..end];
            &unit[..unit.iter().rposition(|byte| *byte != 0).map_or(0, |last| last + 1)]
        })
        .filter(|unit| !unit.is_empty())
        .collect()
}

impl<'a> AccessUnit<'a> {
    pub fn parse(annex_b: &'a [u8]) -> Self {
        let (mut sequence, mut picture) = (None, None);
        let mut unit = Self { parameters: None, key: false, pictures: Vec::new() };
        for nal in units(annex_b) {
            match nal[0] & 31 {
                7 => sequence = Some(nal),
                8 => picture = Some(nal),
                1..=5 => {
                    unit.key |= nal[0] & 31 == 5;
                    unit.pictures.push(nal);
                }
                _ => {}
            }
        }
        unit.parameters = sequence.zip(picture).filter(|_| unit.key);
        unit
    }

    fn sample(&self) -> Vec<u8> {
        let mut bytes = Vec::with_capacity(self.pictures.iter().map(|unit| unit.len() + 4).sum());
        for unit in &self.pictures {
            bytes.extend((unit.len() as u32).to_be_bytes());
            bytes.extend_from_slice(unit);
        }
        bytes
    }
}

pub struct Opening<'a> {
    pub started_us: u64,
    pub sequence: &'a [u8],
    pub picture: &'a [u8],
    pub sound_lead: u32,
    pub description: &'a str,
}

struct Sample {
    ticks: u64,
    key: bool,
    bytes: Vec<u8>,
}

pub struct Movie {
    started_us: u64,
    fragment: u32,
    video: Vec<Sample>,
    audio: Vec<Vec<u8>>,
    audio_ticks: u64,
}

fn boxed(name: &[u8; 4], parts: &[&[u8]]) -> Vec<u8> {
    let size = 8 + parts.iter().map(|part| part.len()).sum::<usize>();
    let mut bytes = Vec::with_capacity(size);
    bytes.extend((size as u32).to_be_bytes());
    bytes.extend(name);
    for part in parts {
        bytes.extend_from_slice(part);
    }
    bytes
}

fn words(values: &[u32]) -> Vec<u8> {
    values.iter().flat_map(|value| value.to_be_bytes()).collect()
}

fn shorts(values: &[u16]) -> Vec<u8> {
    values.iter().flat_map(|value| value.to_be_bytes()).collect()
}

fn header(track: u32, width: u16, height: u16) -> Vec<u8> {
    let volume = if track == AUDIO_TRACK { 0x0100_0000 } else { 0 };
    let size = [u32::from(width) << 16, u32::from(height) << 16];
    boxed(b"tkhd", &[&words(&[3, 0, 0, track, 0, 0, 0, 0, 0, volume]), &words(&MATRIX), &words(&size)])
}

fn labelled(kind: &[u8; 4], text: &str) -> Vec<u8> {
    boxed(b"udta", &[&boxed(kind, &[&words(&[0]), &shorts(&[UNDETERMINED]), text.as_bytes(), &[0]])])
}

fn skipped(frames: u32) -> Vec<u8> {
    boxed(b"edts", &[&boxed(b"elst", &[&words(&[0, 1, 0, frames, 0x1_0000])])])
}

struct Media<'a> {
    clock: u32,
    handler: &'a [u8; 4],
    name: &'a str,
    header: &'a [u8],
    entry: &'a [u8],
}

fn track(id: u32, size: (u16, u16), edit: &[u8], label: &[u8], media: &Media) -> Vec<u8> {
    let location = boxed(b"dinf", &[&boxed(b"dref", &[&words(&[0, 1]), &boxed(b"url ", &[&words(&[1])])])]);
    let table = boxed(
        b"stbl",
        &[
            &boxed(b"stsd", &[&words(&[0, 1]), media.entry]),
            &boxed(b"stts", &[&words(&[0, 0])]),
            &boxed(b"stsc", &[&words(&[0, 0])]),
            &boxed(b"stsz", &[&words(&[0, 0, 0])]),
            &boxed(b"stco", &[&words(&[0, 0])]),
        ],
    );
    let content = boxed(
        b"mdia",
        &[
            &boxed(b"mdhd", &[&words(&[0, 0, 0, media.clock, 0, u32::from(UNDETERMINED) << 16])]),
            &boxed(b"hdlr", &[&words(&[0, 0]), media.handler, &words(&[0, 0, 0]), media.name.as_bytes(), &[0]]),
            &boxed(b"minf", &[media.header, &location, &table]),
        ],
    );
    boxed(b"trak", &[&header(id, size.0, size.1), edit, &content, label])
}

fn video_entry(size: (u16, u16), sequence: &[u8], picture: &[u8]) -> Vec<u8> {
    let mut settings = vec![1, sequence[1], sequence[2], sequence[3], 0xFF, 0xE1];
    settings.extend((sequence.len() as u16).to_be_bytes());
    settings.extend(sequence);
    settings.push(1);
    settings.extend((picture.len() as u16).to_be_bytes());
    settings.extend(picture);
    let mut fields = words(&[0, 1, 0, 0, 0, 0]);
    fields.extend(shorts(&[size.0, size.1]));
    fields.extend(words(&[0x48_0000, 0x48_0000, 0]));
    fields.extend(shorts(&[1]));
    fields.extend([0; 32]);
    fields.extend(shorts(&[24, 0xFFFF]));
    boxed(b"avc1", &[&fields, &boxed(b"avcC", &[&settings])])
}

fn audio_entry() -> Vec<u8> {
    let mut fields = words(&[0, 1, 0, 0]);
    fields.extend(shorts(&[2, 16, 0, 0]));
    fields.extend(words(&[AUDIO_CLOCK << 16]));
    let mut settings = vec![0, 2];
    settings.extend(PRE_SKIP.to_be_bytes());
    settings.extend(AUDIO_CLOCK.to_be_bytes());
    settings.extend([0, 0, 0]);
    boxed(b"Opus", &[&fields, &boxed(b"dOps", &[&settings])])
}

fn fragment(track: u32, base: u64, samples: &[[u32; 3]], offset: u32) -> Vec<u8> {
    let mut table = words(&[0x0000_0701, samples.len() as u32, offset]);
    table.extend(samples.iter().flat_map(|sample| words(sample)));
    boxed(
        b"traf",
        &[
            &boxed(b"tfhd", &[&words(&[0x0002_0000, track])]),
            &boxed(b"tfdt", &[&words(&[0x0100_0000]), &base.to_be_bytes()]),
            &boxed(b"trun", &[&table]),
        ],
    )
}

impl Movie {
    pub fn open(opening: &Opening) -> Option<(Self, Vec<u8>)> {
        let size = picture_size(opening.sequence)?;
        let extends = |track| boxed(b"trex", &[&words(&[0, track, 1, 0, 0, 0])]);
        let mut bytes = boxed(b"ftyp", &[b"iso5", &words(&[0x200]), b"iso5iso6mp41"]);
        let mut general = words(&[0, 0, 0, 1000, 0, 0x1_0000, 0x0100_0000, 0, 0]);
        general.extend(words(&MATRIX));
        general.extend(words(&[0, 0, 0, 0, 0, 0, 3]));
        let video = Media {
            clock: VIDEO_CLOCK,
            handler: b"vide",
            name: "Skydive",
            header: &boxed(b"vmhd", &[&words(&[1, 0, 0])]),
            entry: &video_entry(size, opening.sequence, opening.picture),
        };
        let audio = Media {
            clock: AUDIO_CLOCK,
            handler: b"soun",
            name: "Skydive",
            header: &boxed(b"smhd", &[&words(&[0, 0])]),
            entry: &audio_entry(),
        };
        let described = if opening.description.is_empty() { Vec::new() } else { labelled(b"dscp", opening.description) };
        bytes.extend(boxed(
            b"moov",
            &[
                &boxed(b"mvhd", &[&general]),
                &track(VIDEO_TRACK, size, &[], &[], &video),
                &track(AUDIO_TRACK, (0, 0), &skipped(u32::from(PRE_SKIP) + opening.sound_lead), &labelled(b"titl", "Main"), &audio),
                &boxed(b"mvex", &[&extends(VIDEO_TRACK), &extends(AUDIO_TRACK)]),
                &described,
            ],
        ));
        let movie =
            Self { started_us: opening.started_us, fragment: 0, video: Vec::new(), audio: Vec::new(), audio_ticks: 0 };
        Some((movie, bytes))
    }

    pub fn video(&mut self, at_us: u64, unit: &AccessUnit) {
        let ticks = at_us.saturating_sub(self.started_us);
        if unit.pictures.is_empty() || self.video.last().is_some_and(|last| ticks <= last.ticks) {
            return;
        }
        self.video.push(Sample { ticks, key: unit.key, bytes: unit.sample() });
    }

    pub fn audio(&mut self, packet: Vec<u8>) {
        self.audio.push(packet);
    }

    pub fn fragment_ready(&self) -> bool {
        match (self.video.first(), self.video.last()) {
            (Some(first), Some(last)) => last.ticks - first.ticks >= FRAGMENT_US,
            _ => false,
        }
    }

    pub fn flush(&mut self, ended_us: Option<u64>) -> Vec<u8> {
        let keep = if ended_us.is_some() { 0 } else { 1 };
        let ready = self.video.len().saturating_sub(keep);
        if ready == 0 && self.audio.is_empty() {
            return Vec::new();
        }
        let ended = ended_us.map(|at_us| at_us.saturating_sub(self.started_us));
        let next = self.video.get(ready).map(|sample| sample.ticks).or(ended);
        let video: Vec<Sample> = self.video.drain(..ready).collect();
        let audio = std::mem::take(&mut self.audio);
        let video_samples: Vec<_> = video
            .iter()
            .enumerate()
            .map(|(index, sample)| {
                let end = video.get(index + 1).map(|sample| sample.ticks).or(next);
                let duration = end.and_then(|end| end.checked_sub(sample.ticks)).filter(|ticks| *ticks > 0);
                [duration.unwrap_or(FALLBACK_TICKS) as u32, sample.bytes.len() as u32, if sample.key { SYNC } else { DEPENDENT }]
            })
            .collect();
        let audio_samples: Vec<_> = audio.iter().map(|packet| [PACKET_FRAMES, packet.len() as u32, SYNC]).collect();
        self.fragment += 1;
        let build = |offset: u32| {
            let video_size: u32 = video_samples.iter().map(|sample| sample[1]).sum();
            let mut parts = vec![boxed(b"mfhd", &[&words(&[0, self.fragment])])];
            if let Some(first) = video.first() {
                parts.push(fragment(VIDEO_TRACK, first.ticks, &video_samples, offset));
            }
            if !audio.is_empty() {
                parts.push(fragment(AUDIO_TRACK, self.audio_ticks, &audio_samples, offset + video_size));
            }
            boxed(b"moof", &parts.iter().map(Vec::as_slice).collect::<Vec<_>>())
        };
        let mut bytes = build(0);
        bytes = build(bytes.len() as u32 + 8);
        let payload: Vec<&[u8]> =
            video.iter().map(|sample| sample.bytes.as_slice()).chain(audio.iter().map(Vec::as_slice)).collect();
        bytes.extend(boxed(b"mdat", &payload));
        self.audio_ticks += u64::from(PACKET_FRAMES) * audio.len() as u64;
        bytes
    }
}
