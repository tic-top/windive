use serde_json::{Value, json};

use crate::ui::copy::text;

pub const TOTAL: f64 = f64::from_bits(0x40287c189374bc6a);
pub const SOUND_START: f64 = 3.0;
pub const SOUND_END: f64 = f64::from_bits(0x40227c189374bc6a);
const STEP: f64 = 0.25;
const SNAP: f64 = f64::from_bits(0x3fd3333333333333);
const HANDLE: f64 = 9.0;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Edge {
    Start,
    End,
}

impl Edge {
    pub fn parse(name: &str) -> Option<Self> {
        match name {
            "start" => Some(Self::Start),
            "end" => Some(Self::End),
            _ => None,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Trim {
    pub start: f64,
    pub end: f64,
}

impl Trim {
    pub fn set(self, edge: Edge, value: f64) -> Self {
        let limit = if edge == Edge::Start { 0.0 } else { TOTAL };
        let stepped = limit + ((value - limit) / STEP).round() * STEP;
        match edge {
            Edge::Start => Self { start: (self.end - 1.0).min(stepped).max(0.0), ..self },
            Edge::End => Self { end: (self.start + 1.0).max(stepped).min(TOTAL), ..self },
        }
    }

    pub fn drag(self, edge: Edge, x: f64, width: f64) -> Self {
        let (offset, anchor) = if edge == Edge::Start { (HANDLE, SOUND_START) } else { (-HANDLE, SOUND_END) };
        let time = (x + offset) / width * TOTAL;
        self.set(edge, if (time - anchor).abs() <= SNAP { anchor } else { time })
    }

    pub fn verdict(self) -> Verdict {
        if self.start > SOUND_START || self.end < SOUND_END {
            Verdict::CutsSound
        } else if self.start < SOUND_START - STEP || self.end > SOUND_END + STEP {
            Verdict::LeavesSilence
        } else {
            Verdict::Good
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Verdict {
    CutsSound,
    LeavesSilence,
    Good,
}

pub struct Podcast {
    trim: Trim,
    verdict: Option<Verdict>,
}

impl Default for Podcast {
    fn default() -> Self {
        Self { trim: Trim { start: 0.0, end: TOTAL }, verdict: None }
    }
}

impl Podcast {
    fn change(&mut self, trim: Trim) {
        if !self.complete() {
            self.trim = trim;
            self.verdict = None;
        }
    }

    pub fn drag(&mut self, edge: Edge, x: f64, width: f64) {
        self.change(self.trim.drag(edge, x, width));
    }

    pub fn nudge(&mut self, edge: Edge, later: bool) {
        let value = if edge == Edge::Start { self.trim.start } else { self.trim.end };
        self.change(self.trim.set(edge, value + if later { STEP } else { -STEP }));
    }

    pub fn save(&mut self) {
        self.verdict = Some(self.trim.verdict());
    }

    pub fn complete(&self) -> bool {
        self.verdict == Some(Verdict::Good)
    }

    pub fn view(&self) -> Value {
        let Trim { start, end } = self.trim;
        let seconds = |value: f64| text("setup.practice.podcast.seconds", &[("seconds", json!(short(value)))]);
        json!({
            "title": text("setup.practice.podcast.title", &[]),
            "total": TOTAL,
            "start": start,
            "end": end,
            "startValue": seconds(start),
            "endValue": seconds(end),
            "marks": (0..=TOTAL as i64).step_by(2).map(|at| json!({"at": at, "label": format!("{at}s")})).collect::<Vec<_>>(),
            "waveform": text("setup.practice.podcast.waveform", &[("start", json!(short(SOUND_START))), ("end", json!(short(SOUND_END)))]),
            "warning": match self.verdict {
                Some(Verdict::CutsSound) => Some(text("setup.practice.podcast.cuts", &[])),
                Some(Verdict::LeavesSilence) => Some(text("setup.practice.podcast.silence", &[])),
                Some(Verdict::Good) | None => None,
            },
            "saved": self.complete(),
            "save": {
                "title": text(if self.complete() { "setup.practice.podcast.saved" } else { "setup.practice.podcast.save" }, &[]),
                "enabled": !self.complete(),
            },
        })
    }
}

fn short(value: f64) -> String {
    let text = format!("{value:.2}");
    text.trim_end_matches('0').trim_end_matches('.').to_owned()
}
