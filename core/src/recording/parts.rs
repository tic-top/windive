#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub enum Step {
    Skip,
    Write,
    Open(u32),
}

pub struct Parts {
    rotation_us: Option<u64>,
    current: Option<Current>,
    opened: u32,
}

struct Current {
    started_us: u64,
    parameters: (Vec<u8>, Vec<u8>),
}

impl Parts {
    pub fn new(rotation_seconds: Option<f64>) -> Self {
        Self { rotation_us: rotation_seconds.map(|seconds| (seconds * 1e6) as u64), current: None, opened: 0 }
    }

    pub fn admit(&mut self, at_us: u64, parameters: Option<(&[u8], &[u8])>) -> Step {
        let Some((sequence, picture)) = parameters else {
            return if self.current.is_some() { Step::Write } else { Step::Skip };
        };
        if let Some(current) = &self.current {
            let elapsed = at_us.saturating_sub(current.started_us);
            let due = self.rotation_us.is_some_and(|rotation| elapsed >= rotation);
            if !due && current.parameters.0 == sequence && current.parameters.1 == picture {
                return Step::Write;
            }
        }
        self.current = Some(Current { started_us: at_us, parameters: (sequence.to_vec(), picture.to_vec()) });
        self.opened += 1;
        Step::Open(self.opened - 1)
    }
}

fn stem(path: &str) -> &str {
    path.strip_suffix(".mp4").unwrap_or(path)
}

pub fn part_path(path: &str, index: u32) -> String {
    if index == 0 { path.to_owned() } else { format!("{}.part-{:03}.mp4", stem(path), index + 1) }
}

pub fn log_path(path: &str) -> String {
    format!("{}.jsonl", stem(path))
}
