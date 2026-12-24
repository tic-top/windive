use crate::audio::Encoder;
use crate::ipc::Command;
use SkydiveCore::recording::journal::{Journal, logged};
use SkydiveCore::recording::mixer::{BLOCK_FRAMES, HOLD_US, Mixer, Source};
use SkydiveCore::recording::movie::{AccessUnit, Movie, Opening};
use SkydiveCore::recording::parts::{Parts, Step, log_path, part_path};
use SkydiveCore::recording::space_left;
use serde_json::{Map, Value, json};
use std::fs::{File, OpenOptions};
use std::io::{self, Write};
use std::path::Path;
use std::sync::mpsc::{self, Receiver, RecvTimeoutError, SyncSender};
use std::thread::JoinHandle;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const QUEUE: usize = 256;
const SPACE_CHECK: Duration = Duration::from_secs(1);
const IDLE: Duration = Duration::from_millis(100);
const CLOSING: Duration = Duration::from_secs(10);
const VIDEO_DRIFT_US: u64 = 1_000_000;

enum Item {
    Video { at_us: u64, timestamp_us: u64, annex_b: Vec<u8> },
    Audio { at_us: u64, source: Source, timestamp: u32, samples: Vec<u8> },
    Event { kind: &'static str, unix_us: u64, text: String },
    End { unix_us: u64 },
}

pub struct Request {
    pub path: String,
    pub microphone: bool,
    pub rotation_seconds: Option<f64>,
    pub opening: Map<String, Value>,
}

#[derive(Debug, PartialEq)]
pub enum Failure {
    Space,
    Overflow,
    Unfinished,
    Write(String),
}

impl Failure {
    pub fn reason(&self) -> &'static str {
        match self {
            Self::Space => "space",
            Self::Overflow => "overflow",
            Self::Unfinished => "unfinished",
            Self::Write(_) => "write",
        }
    }
}

impl std::fmt::Display for Failure {
    fn fmt(&self, output: &mut std::fmt::Formatter) -> std::fmt::Result {
        match self {
            Self::Write(message) => output.write_str(message),
            _ => output.write_str(self.reason()),
        }
    }
}

impl std::error::Error for Failure {}

impl From<io::Error> for Failure {
    fn from(error: io::Error) -> Self {
        if error.kind() == io::ErrorKind::StorageFull { Self::Space } else { Self::Write(error.to_string()) }
    }
}

type Outcome = Result<(), Failure>;

pub struct Recorder {
    items: Option<SyncSender<Item>>,
    worker: Option<JoinHandle<Outcome>>,
    started: Instant,
    microphone: bool,
    ended: bool,
}

fn unix_us() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |elapsed| elapsed.as_micros() as u64)
}

fn create(path: &str) -> io::Result<File> {
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    options.open(path)
}

#[cfg(unix)]
fn free_bytes(folder: &Path) -> Option<u64> {
    let folder = std::ffi::CString::new(folder.as_os_str().as_encoded_bytes()).ok()?;
    let mut status = std::mem::MaybeUninit::<libc::statvfs>::uninit();
    let status = unsafe {
        if libc::statvfs(folder.as_ptr(), status.as_mut_ptr()) != 0 {
            return None;
        }
        status.assume_init()
    };
    Some(status.f_bavail as u64 * status.f_frsize as u64)
}

#[cfg(windows)]
fn free_bytes(folder: &Path) -> Option<u64> {
    use std::os::windows::ffi::OsStrExt;
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetDiskFreeSpaceExW(folder: *const u16, available: *mut u64, total: *mut u64, free: *mut u64) -> i32;
    }
    let folder: Vec<u16> = folder.as_os_str().encode_wide().chain([0]).collect();
    let mut available = 0;
    let known = unsafe { GetDiskFreeSpaceExW(folder.as_ptr(), &mut available, std::ptr::null_mut(), std::ptr::null_mut()) };
    (known != 0).then_some(available)
}

fn require_space(path: &str, free: fn(&Path) -> Option<u64>) -> Outcome {
    let folder = Path::new(path).parent().unwrap_or(Path::new("."));
    if free(folder).is_none_or(space_left) { Ok(()) } else { Err(Failure::Space) }
}

impl Recorder {
    pub fn start(request: Request) -> Self {
        Self::measured(request, free_bytes)
    }

    fn measured(request: Request, free: fn(&Path) -> Option<u64>) -> Self {
        let started = Instant::now();
        Self::spawn(started, request.microphone, move |items| Writer::open(request, free)?.run(started, items))
    }

    fn spawn(started: Instant, microphone: bool, work: impl FnOnce(Receiver<Item>) -> Outcome + Send + 'static) -> Self {
        let (items, receiver) = mpsc::sync_channel(QUEUE);
        let worker = std::thread::spawn(move || work(receiver));
        Self { items: Some(items), worker: Some(worker), started, microphone, ended: false }
    }

    fn at_us(&self) -> u64 {
        self.started.elapsed().as_micros() as u64
    }

    fn push(&mut self, item: Item) {
        if self.items.as_ref().is_some_and(|items| items.try_send(item).is_err()) {
            self.items = None;
        }
    }

    pub fn video(&mut self, annex_b: &[u8], timestamp_us: u64) {
        self.push(Item::Video { at_us: self.at_us(), timestamp_us, annex_b: annex_b.to_vec() });
    }

    pub fn microphone(&mut self, timestamp: u32, samples: &[u8]) {
        if self.microphone {
            self.push(Item::Audio { at_us: self.at_us(), source: Source::Microphone, timestamp, samples: samples.to_vec() });
        }
    }

    pub fn remote(&mut self, timestamp: u32, samples: &[u8]) {
        self.push(Item::Audio { at_us: self.at_us(), source: Source::Remote, timestamp, samples: samples.to_vec() });
    }

    pub fn event(&mut self, kind: &'static str, text: &str) {
        self.push(Item::Event { kind, unix_us: unix_us(), text: text.to_owned() });
    }

    fn end(&mut self) {
        if !std::mem::replace(&mut self.ended, true) {
            self.push(Item::End { unix_us: unix_us() });
        }
    }

    pub fn failure(&mut self) -> Option<Failure> {
        if self.worker.as_ref().is_some_and(JoinHandle::is_finished) {
            return self.finish().err();
        }
        if self.items.is_none() {
            self.worker = None;
            return Some(Failure::Overflow);
        }
        None
    }

    pub fn finish(&mut self) -> Outcome {
        self.finish_within(CLOSING)
    }

    fn finish_within(&mut self, patience: Duration) -> Outcome {
        self.end();
        let interrupted = self.items.take().is_none();
        let deadline = Instant::now() + patience;
        if let Some(worker) = self.worker.take() {
            while !worker.is_finished() {
                if Instant::now() >= deadline {
                    return Err(Failure::Unfinished);
                }
                std::thread::sleep(Duration::from_millis(5));
            }
            worker.join().unwrap_or_else(|_| Err(Failure::Write("recorder stopped".into())))?;
        }
        if interrupted { Err(Failure::Overflow) } else { Ok(()) }
    }

    pub fn tail(mut self, commands: &Receiver<io::Result<Command>>, seconds: f64) -> Outcome {
        self.end();
        let deadline = Instant::now() + Duration::from_secs_f64(seconds.clamp(0.0, 60.0));
        while let Some(left) = deadline.checked_duration_since(Instant::now()) {
            match commands.recv_timeout(left) {
                Ok(Ok(Command::Encoded { annex_b, timestamp_us })) => self.video(&annex_b, timestamp_us),
                Ok(Ok(Command::Pcm { samples, timestamp })) => self.microphone(timestamp, &samples),
                Ok(Ok(Command::Close)) | Ok(Err(_)) | Err(_) => break,
                Ok(Ok(_)) => {}
            }
        }
        self.finish()
    }
}

impl Drop for Recorder {
    fn drop(&mut self) {
        if self.worker.is_some() {
            let _ = self.finish();
        }
    }
}

#[derive(Clone, Copy)]
struct Clock {
    at_us: u64,
    timestamp_us: u64,
}

struct Part {
    index: u32,
    timestamp_us: u64,
    movie: Movie,
    file: File,
    encoder: Encoder,
}

impl Part {
    fn sound(&mut self, block: &[u8]) -> io::Result<()> {
        self.movie.audio(self.encoder.encode(block).map_err(io::Error::other)?);
        Ok(())
    }

    fn close(mut self, ended_us: u64) -> io::Result<()> {
        self.sound(&[0; BLOCK_FRAMES * 4])?;
        self.file.write_all(&self.movie.flush(Some(ended_us)))?;
        self.file.sync_all()
    }
}

struct Writer {
    path: String,
    description: String,
    parts: Parts,
    mixer: Mixer,
    clock: Option<Clock>,
    current: Option<Part>,
    saved: Option<String>,
    journal: Journal,
    log: File,
    free: fn(&Path) -> Option<u64>,
    measured: Instant,
}

impl Writer {
    fn open(request: Request, free: fn(&Path) -> Option<u64>) -> Result<Self, Failure> {
        require_space(&request.path, free)?;
        let mut log = create(&log_path(&request.path))?;
        let mut journal = Journal::default();
        let mut opening = request.opening;
        let description = opening.get("user_prompt").and_then(Value::as_str).unwrap_or_default().to_owned();
        opening.insert("video_file".into(), json!(request.path));
        log.write_all(journal.line("rollout_start", opening, unix_us()).as_bytes())?;
        Ok(Self {
            path: request.path,
            description,
            parts: Parts::new(request.rotation_seconds),
            mixer: Mixer::default(),
            clock: None,
            current: None,
            saved: None,
            journal,
            log,
            free,
            measured: Instant::now(),
        })
    }

    fn run(mut self, started: Instant, items: Receiver<Item>) -> Outcome {
        let result = self.record(started, items);
        let closed = self.close(started.elapsed().as_micros() as u64);
        let outcome = result.and(closed.map_err(Failure::from));
        let fields = match (&outcome, &self.saved) {
            (Err(failure), _) => json!({"status": "failed", "error": failure.to_string()}),
            (Ok(()), None) => json!({"status": "no_video"}),
            (Ok(()), Some(name)) => json!({"status": "saved", "video_file": name}),
        };
        outcome.and(self.note("video_end", fields, unix_us()).map_err(Failure::from))
    }

    fn note(&mut self, kind: &str, fields: Value, unix_us: u64) -> io::Result<()> {
        let fields = match fields {
            Value::Object(fields) => fields,
            _ => Map::new(),
        };
        self.log.write_all(self.journal.line(kind, fields, unix_us).as_bytes())
    }

    fn record(&mut self, started: Instant, items: Receiver<Item>) -> Outcome {
        loop {
            let waiting = started.elapsed();
            let reached = match items.recv_timeout(IDLE) {
                Ok(item) => self.accept(item)?,
                Err(RecvTimeoutError::Timeout) => Some((waiting + IDLE).as_micros() as u64),
                Err(RecvTimeoutError::Disconnected) => break,
            };
            if let Some(reached) = reached {
                self.mix(reached.saturating_sub(HOLD_US))?;
            }
            if let Some(part) = &mut self.current
                && part.movie.fragment_ready()
            {
                part.file.write_all(&part.movie.flush(None))?;
            }
            if self.measured.elapsed() >= SPACE_CHECK {
                self.measured = Instant::now();
                require_space(&self.path, self.free)?;
            }
        }
        Ok(self.mix(started.elapsed().as_micros() as u64)?)
    }

    fn accept(&mut self, item: Item) -> io::Result<Option<u64>> {
        match item {
            Item::Event { kind, unix_us, text } => {
                let event = logged(serde_json::from_str(&text).unwrap_or(Value::String(text)));
                self.note(kind, json!({"transport": "transceiver_v1", "event": event}), unix_us)?;
                Ok(None)
            }
            Item::End { unix_us } => {
                self.note("rollout_end", json!({"reason": "disconnected"}), unix_us)?;
                Ok(None)
            }
            Item::Audio { at_us, source, timestamp, samples } => {
                self.mixer.push(source, at_us, timestamp, &samples);
                Ok(Some(at_us))
            }
            Item::Video { at_us, timestamp_us, annex_b } => {
                let placed = self.placed(at_us, timestamp_us);
                self.video(placed, timestamp_us, &annex_b)?;
                Ok(Some(at_us))
            }
        }
    }

    fn placed(&mut self, at_us: u64, timestamp_us: u64) -> u64 {
        let expected = self
            .clock
            .and_then(|clock| timestamp_us.checked_sub(clock.timestamp_us).map(|elapsed| clock.at_us + elapsed))
            .filter(|expected| expected.abs_diff(at_us) <= VIDEO_DRIFT_US);
        expected.unwrap_or_else(|| {
            self.clock = Some(Clock { at_us, timestamp_us });
            at_us
        })
    }

    fn video(&mut self, at_us: u64, timestamp_us: u64, annex_b: &[u8]) -> io::Result<()> {
        let unit = AccessUnit::parse(annex_b);
        match self.parts.admit(at_us, unit.parameters) {
            Step::Skip => return Ok(()),
            Step::Write => {}
            Step::Open(index) => {
                self.mix(at_us)?;
                self.close(at_us)?;
                let (sequence, picture) = unit.parameters.ok_or(io::ErrorKind::InvalidData)?;
                let sound = self.mixer.opening(at_us);
                let opening = Opening {
                    started_us: at_us,
                    sequence,
                    picture,
                    sound_lead: sound.lead,
                    description: &self.description,
                };
                let (movie, bytes) = Movie::open(&opening).ok_or(io::ErrorKind::InvalidData)?;
                let encoder = Encoder::recording().map_err(io::Error::other)?;
                let mut file = create(&part_path(&self.path, index))?;
                file.write_all(&bytes)?;
                let part = self.current.insert(Part { index, timestamp_us, movie, file, encoder });
                for _ in 0..sound.silent_blocks {
                    part.sound(&[0; BLOCK_FRAMES * 4])?;
                }
                if index == 0 {
                    self.note("video_start", json!({"pts_us": timestamp_us}), unix_us())?;
                }
            }
        }
        if let Some(part) = &mut self.current {
            part.movie.video(at_us, &unit);
        }
        Ok(())
    }

    fn mix(&mut self, until_us: u64) -> io::Result<()> {
        for block in self.mixer.drain(until_us) {
            if let Some(part) = &mut self.current {
                part.sound(&block)?;
            }
        }
        Ok(())
    }

    fn close(&mut self, ended_us: u64) -> io::Result<()> {
        let Some(part) = self.current.take() else {
            return Ok(());
        };
        let (index, timestamp_us) = (part.index, part.timestamp_us);
        part.close(ended_us)?;
        let path = part_path(&self.path, index);
        let name = Path::new(&path).file_name().map(|name| name.to_string_lossy().into_owned()).unwrap_or(path);
        self.note("video_part", json!({"video_file": name, "pts_us": timestamp_us, "part": index}), unix_us())?;
        self.saved.get_or_insert(name);
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SEQUENCE: [u8; 12] = [0x67, 66, 0, 52, 0xDA, 0x03, 0xC0, 0xF6, 0x40, 0, 0, 0x80];

    fn key(tag: u8) -> Vec<u8> {
        [&[0, 0, 0, 1][..], &SEQUENCE[..9], &[0, 0, 0, 1, 0x68, 0xCE, 0, 0, 0, 1, 0x65, tag]].concat()
    }

    #[test]
    fn writes_parts_and_a_private_log_and_keeps_the_tail() {
        let folder = std::env::temp_dir().join(format!("skydive-recorder-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let path = folder.join("Skydive-a.mp4").to_str().unwrap().to_owned();
        let request = || Request {
            path: path.clone(),
            microphone: true,
            rotation_seconds: Some(0.05),
            opening: Map::from_iter([("voice".to_owned(), json!(true)), ("user_prompt".to_owned(), json!("打开 mail"))]),
        };
        let mut recorder = Recorder::start(request());
        recorder.event("client_event", r#"{"type":"input.text.append","text":"hi"}"#);
        recorder.event("server_event", r#"{"type":"memory.update","update":{"upsert_tasks":[{"title":"secret"}]}}"#);
        recorder.video(&[0, 0, 0, 1, 0x41, 1], 0);
        recorder.video(&key(0xA1), 20_000);
        recorder.microphone(0, &[1; 3840]);
        recorder.remote(0, &[1; 3840]);
        recorder.video(&key(0xA2), 100_000);
        assert_eq!(recorder.failure(), None);
        let (sender, commands) = mpsc::channel();
        sender.send(Ok(Command::Encoded { annex_b: key(0xA3), timestamp_us: 200_000 })).unwrap();
        let before = Instant::now();
        recorder.tail(&commands, 0.3).unwrap();
        assert!(before.elapsed() >= Duration::from_millis(290));
        let mut names: Vec<_> = std::fs::read_dir(&folder).unwrap().map(|entry| entry.unwrap().file_name().into_string().unwrap()).collect();
        names.sort();
        assert_eq!(names, ["Skydive-a.jsonl", "Skydive-a.mp4", "Skydive-a.part-002.mp4", "Skydive-a.part-003.mp4"]);
        for (name, tag) in [(1, 0xA1), (2, 0xA2), (3, 0xA3)] {
            let bytes = std::fs::read(folder.join(&names[name])).unwrap();
            assert!(bytes.windows(6).any(|window| window == [0, 0, 0, 2, 0x65, tag]), "{}", names[name]);
        }
        let log = std::fs::read_to_string(folder.join(&names[0])).unwrap();
        let lines: Vec<Value> = log.lines().map(|line| serde_json::from_str(line).unwrap()).collect();
        assert_eq!((&lines[0]["type"], &lines[0]["voice"]), (&json!("rollout_start"), &json!(true)));
        assert_eq!((&lines[1]["type"], &lines[1]["event"]["text"]), (&json!("client_event"), &json!("hi")));
        assert_eq!(lines[2]["event"], json!({"type": "memory.update", "update": {"upsert_tasks": 1}}));
        assert!(!log.contains("secret"));
        let kinds: Vec<_> = lines.iter().map(|line| line["type"].as_str().unwrap()).collect();
        assert_eq!(
            kinds,
            ["rollout_start", "client_event", "server_event", "video_start", "video_part", "rollout_end", "video_part", "video_part", "video_end"]
        );
        assert_eq!((&lines[3]["pts_us"], &lines[5]["reason"]), (&json!(20_000), &json!("disconnected")));
        for (line, name, start, part) in [(4, 1, 20_000, 0), (6, 2, 100_000, 1), (7, 3, 200_000, 2)] {
            let wrote = (&lines[line]["video_file"], &lines[line]["pts_us"], &lines[line]["part"]);
            assert_eq!(wrote, (&json!(names[name]), &json!(start), &json!(part)));
        }
        assert_eq!((&lines[8]["status"], &lines[8]["video_file"]), (&json!("saved"), &json!("Skydive-a.mp4")));
        for name in &names[1..] {
            let bytes = std::fs::read(folder.join(name)).unwrap();
            let typed = [&b"dscp"[..], &[0, 0, 0, 0, 0x55, 0xC4], "打开 mail".as_bytes(), &[0]].concat();
            assert!(bytes.windows(typed.len()).any(|window| window == typed), "{name}");
        }
        #[cfg(unix)]
        for name in &names {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(std::fs::metadata(folder.join(name)).unwrap().permissions().mode() & 0o777, 0o600);
        }
        assert!(matches!(Recorder::start(request()).finish(), Err(Failure::Write(_))));
        std::fs::remove_dir_all(folder).unwrap();
    }

    fn settled(recorder: &mut Recorder) -> Option<Failure> {
        let deadline = Instant::now() + Duration::from_secs(10);
        while !recorder.worker.as_ref().is_some_and(JoinHandle::is_finished) && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(5));
        }
        recorder.failure()
    }

    fn request(folder: &Path) -> Request {
        Request {
            path: folder.join("Skydive-b.mp4").to_str().unwrap().to_owned(),
            microphone: true,
            rotation_seconds: None,
            opening: Map::new(),
        }
    }

    fn folder(name: &str) -> std::path::PathBuf {
        let folder = std::env::temp_dir().join(format!("skydive-{name}-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        folder
    }

    #[test]
    fn a_blocked_disk_never_holds_the_session() {
        let (release, blocked) = mpsc::channel::<()>();
        let mut recorder = Recorder::spawn(Instant::now(), true, move |items| {
            let _ = blocked.recv();
            drop(items);
            Ok(())
        });
        let before = Instant::now();
        while recorder.items.is_some() {
            recorder.video(&[1], 0);
        }
        assert_eq!(recorder.failure(), Some(Failure::Overflow));
        drop(recorder);
        assert!(before.elapsed() < Duration::from_secs(1));
        drop(release);
    }

    #[test]
    fn a_blocked_disk_ends_the_wait_at_the_close() {
        let (release, blocked) = mpsc::channel::<()>();
        let mut recorder = Recorder::spawn(Instant::now(), true, move |_items| {
            let _ = blocked.recv();
            Ok(())
        });
        assert_eq!(recorder.finish_within(Duration::from_millis(50)), Err(Failure::Unfinished));
        drop(release);
    }

    #[test]
    fn a_missing_folder_is_reported_by_the_writer() {
        let mut recorder = Recorder::start(request(&std::env::temp_dir().join("skydive-missing/none")));
        assert!(matches!(settled(&mut recorder), Some(Failure::Write(_))));
    }

    #[test]
    fn a_full_disk_stops_the_recording() {
        let folder = folder("space");
        let mut refused = Recorder::measured(request(&folder), |_| Some(0));
        assert_eq!(settled(&mut refused), Some(Failure::Space));
        assert_eq!(std::fs::read_dir(&folder).unwrap().count(), 0);

        thread_local! { static CHECKS: std::cell::Cell<u32> = const { std::cell::Cell::new(0) }; }
        let mut stopped = Recorder::measured(request(&folder), |_| {
            CHECKS.set(CHECKS.get() + 1);
            Some(if CHECKS.get() == 1 { u64::MAX } else { 0 })
        });
        stopped.video(&key(0xA1), 0);
        assert_eq!(settled(&mut stopped), Some(Failure::Space));
        let movie = std::fs::read(folder.join("Skydive-b.mp4")).unwrap();
        assert!(movie.windows(6).any(|window| window == [0, 0, 0, 2, 0x65, 0xA1]));
        std::fs::remove_dir_all(folder).unwrap();
    }

    #[test]
    fn a_stall_keeps_the_queued_sound() {
        let bytes = |tone: i16| {
            let folder = folder(&format!("stall-{tone}"));
            let (items, receiver) = mpsc::sync_channel(QUEUE);
            items.send(Item::Video { at_us: 0, timestamp_us: 0, annex_b: key(0xA1) }).unwrap();
            for block in 0..100_u32 {
                let samples = (0..960_i32)
                    .flat_map(|frame| {
                        let level = if (frame * frame + block as i32) % 7 < 3 { tone } else { -tone };
                        [level, level].into_iter().flat_map(i16::to_le_bytes)
                    })
                    .collect();
                items
                    .send(Item::Audio { at_us: u64::from(block) * 20_000, source: Source::Microphone, timestamp: block * 960, samples })
                    .unwrap();
            }
            drop(items);
            let writer = Writer::open(request(&folder), |_| None).unwrap();
            writer.run(Instant::now() - Duration::from_secs(5), receiver).unwrap();
            let size = std::fs::metadata(folder.join("Skydive-b.mp4")).unwrap().len();
            std::fs::remove_dir_all(folder).unwrap();
            size
        };
        let (sound, silence) = (bytes(8000), bytes(0));
        assert!(sound > silence + 8000, "{sound} {silence}");
    }

    fn boxes(bytes: &[u8]) -> Vec<([u8; 4], &[u8])> {
        let mut found = Vec::new();
        let mut rest = bytes;
        while !rest.is_empty() {
            let size = number(rest, 0) as usize;
            found.push((rest[4..8].try_into().unwrap(), &rest[8..size]));
            rest = &rest[size..];
        }
        found
    }

    fn number(bytes: &[u8], offset: usize) -> u32 {
        u32::from_be_bytes(bytes[offset..offset + 4].try_into().unwrap())
    }

    fn within<'a>(bytes: &'a [u8], name: &[u8; 4]) -> Vec<&'a [u8]> {
        boxes(bytes).into_iter().filter(|item| item.0 == *name).map(|item| item.1).collect()
    }

    fn recorded(name: &str, items: Vec<Item>) -> Vec<u8> {
        let folder = folder(name);
        let (sender, receiver) = mpsc::sync_channel(items.len());
        for item in items {
            sender.send(item).unwrap();
        }
        drop(sender);
        let writer = Writer::open(request(&folder), |_| None).unwrap();
        writer.run(Instant::now() - Duration::from_secs(6), receiver).unwrap();
        let movie = std::fs::read(folder.join("Skydive-b.mp4")).unwrap();
        std::fs::remove_dir_all(folder).unwrap();
        movie
    }

    fn heard_at(movie: &[u8]) -> i64 {
        let tracks = within(within(movie, b"moov")[0], b"trak");
        let skipped = number(within(within(tracks[1], b"edts")[0], b"elst")[0], 12);
        let mut decoder = crate::audio::Decoder::new().unwrap();
        let (mut stamp, mut heard) = (0, Vec::new());
        let mut offset = 0;
        for (name, body) in boxes(movie) {
            if &name == b"moof" {
                for track in within(body, b"traf").into_iter().filter(|track| number(within(track, b"tfhd")[0], 4) == 2) {
                    let table = within(track, b"trun")[0];
                    let mut start = offset + number(table, 8) as usize;
                    for sample in 0..number(table, 4) as usize {
                        let size = number(table, 16 + sample * 12) as usize;
                        heard.extend(decoder.decode(stamp, &movie[start..start + size]).unwrap());
                        (start, stamp) = (start + size, stamp + 960);
                    }
                }
            }
            offset += body.len() + 8;
        }
        let levels: Vec<u16> =
            heard.as_chunks::<4>().0.iter().map(|sample| i16::from_le_bytes([sample[0], sample[1]]).unsigned_abs()).collect();
        let peak = *levels.iter().max().unwrap();
        levels.iter().position(|level| *level > peak / 2).unwrap() as i64 - i64::from(skipped)
    }

    fn click(at_us: u64) -> Item {
        let mut samples = vec![0; 3840];
        samples[..128].copy_from_slice(&20_000_i16.to_le_bytes().repeat(64));
        Item::Audio { at_us, source: Source::Microphone, timestamp: (at_us * 48 / 1000) as u32, samples }
    }

    fn picture(at_us: u64, timestamp_us: u64) -> Item {
        Item::Video { at_us, timestamp_us, annex_b: key(0xA1) }
    }

    #[test]
    fn a_recorded_sound_stays_with_its_picture() {
        let early = recorded("early", vec![picture(50_000, 0), click(400_000)]);
        let late = recorded(
            "late",
            vec![
                Item::Video { at_us: 0, timestamp_us: 0, annex_b: vec![0, 0, 0, 1, 0x41, 1] },
                Item::Audio { at_us: 1_000_000, source: Source::Remote, timestamp: 0, samples: vec![0; 3840] },
                picture(1_000_000, 505_000),
                click(1_050_000),
            ],
        );
        for (movie, expected) in [(early, 350), (late, 545)] {
            let heard = heard_at(&movie);
            assert!((heard - expected * 48).abs() <= 8, "{heard} {expected}");
        }
    }

    #[test]
    fn a_recording_writes_a_fragment_every_two_seconds() {
        let movie = recorded("fragments", (0..=10).map(|index| picture(index * 500_000, index * 500_000)).collect());
        let starts: Vec<u32> = within(&movie, b"moof")
            .into_iter()
            .flat_map(|fragment| within(fragment, b"traf"))
            .filter(|track| number(within(track, b"tfhd")[0], 4) == 1)
            .map(|track| number(within(track, b"tfdt")[0], 8))
            .collect();
        assert_eq!(starts, [0, 2_000_000, 4_000_000]);
    }

    #[test]
    fn a_full_queue_ends_the_recording_only() {
        let (items, _receiver) = mpsc::sync_channel(1);
        let mut recorder = Recorder { items: Some(items), worker: None, started: Instant::now(), microphone: true, ended: false };
        recorder.video(&[1], 0);
        assert!(recorder.items.is_some());
        recorder.video(&[1], 1);
        assert_eq!(recorder.failure(), Some(Failure::Overflow));
    }
}
