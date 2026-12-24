use serde_json::{Value, json};

use super::activity::{Notices, Presentation, Row, Source, present};
use super::form::{self, Event, Form, Microphone, Situation, Voice};
use super::issues;
use super::pill::{Activity, BLOSSOM, Pill};
use crate::submit::Animation;

pub const CONTRACTION: f64 = 0.3;

const RECONNECTING: &str = "Reconnecting…";

fn microphone_value(status: Microphone, held: bool, failed: bool) -> &'static str {
    match status {
        Microphone::Off if failed => "Voice unavailable",
        Microphone::Off => "",
        Microphone::Listening if held => "Voice paused",
        Microphone::Starting => "Starting voice…",
        Microphone::Listening => "Listening",
        Microphone::Muted => "Microphone muted",
    }
}

#[derive(Clone, Debug, Default)]
pub struct Facts {
    pub text: String,
    pub fits_one_line: bool,
    pub text_height: f64,
    pub voice: Voice,
    pub session: Option<String>,
    pub working: bool,
    pub paused: bool,
    pub task: Option<String>,
    pub reconnecting: bool,
    pub checking_safety: bool,
    pub menu_open: bool,
}

#[derive(Default)]
pub struct Bar {
    form: Form,
    pill: Pill,
    shown: Presentation,
    titled: bool,
    animation: Option<Animation>,
    pub notices: Notices,
    text: String,
    contraction: Option<f64>,
    text_height: f64,
    collapsed_text: Option<String>,
    submitted_at: Option<f64>,
    started: bool,
    voiced: bool,
    pub composing: bool,
}

impl Bar {
    pub fn submit(&mut self, animation: Option<Animation>, now: f64) {
        if animation == Some(Animation::Droplet) {
            self.pill = Pill::Blossom { until: now + BLOSSOM };
        }
        self.animation = animation.or(self.animation);
        self.submitted_at = Some(now);
        self.started = false;
        self.composing = false;
        for source in [Source::Work, Source::Voice, Source::Denial] {
            self.notices.set(source, None);
        }
    }

    pub fn next_animation(&self) -> Option<Animation> {
        if self.form == Form::Orb || self.notices.get(Source::Work).is_some() {
            return None;
        }
        Some(match self.shown.leading() {
            Some(Row::Blossom { .. }) => Animation::Blossom,
            _ if self.titled => Animation::Pill,
            _ if matches!(self.pill, Pill::Blossom { .. }) && self.animation != Some(Animation::Pill) => Animation::Blossom,
            _ => Animation::Droplet,
        })
    }

    fn situation(&self, facts: &Facts, now: f64) -> Situation {
        Situation {
            text_empty: facts.text.is_empty(),
            fits_one_line: facts.fits_one_line,
            text_is_collapsed: self.collapsed_text.as_ref() == Some(&facts.text),
            contraction_held: self.contraction.is_some_and(|deadline| now < deadline),
            checking_safety: facts.checking_safety,
            work_reconnecting: facts.reconnecting,
            slow_connection: self.notices.get(Source::Latency).is_some(),
            voice: facts.voice,
        }
    }

    fn activity(&self, facts: &Facts) -> Activity {
        let session = facts.session.clone();
        if facts.task.is_none()
            && let Some(at) = self.submitted_at
        {
            return Activity::Working { session, submitted_at: Some(at) };
        }
        let silent = if facts.voice.enabled { facts.voice.connecting } else { session.is_none() };
        if silent {
            return Activity::None;
        }
        let Some(id) = session.clone() else { return Activity::Idle { session } };
        let noticed = self.notices.get(Source::Work).is_some() || self.notices.get(Source::Denial).is_some();
        let active = facts.working || facts.paused;
        if !noticed && !active && facts.voice.status == Microphone::Listening {
            Activity::Standby { session: id }
        } else if noticed || !active || self.submitted_at.is_some() {
            Activity::Idle { session }
        } else if facts.paused {
            Activity::Paused { session: id }
        } else {
            Activity::Working { session, submitted_at: None }
        }
    }

    fn held(&self, facts: &Facts) -> bool {
        facts.menu_open || self.composing
    }

    fn blooms(&self, visible: bool) -> bool {
        matches!(self.pill, Pill::Blossom { .. }) || visible && self.shown.shows_only_blossom()
    }

    fn primary(&self, facts: &Facts, activity: &Activity) -> Option<Row> {
        let orb = self.form == Form::Orb;
        let voice = facts.voice;
        let paused = matches!(activity, Activity::Paused { .. });
        let title = if facts.reconnecting && orb {
            Some(RECONNECTING.to_owned())
        } else if voice.reconnecting && orb {
            None
        } else {
            let pill = self.pill.is_visible().then(|| if paused { "Paused" } else { "Working" }.to_owned());
            if facts.task.is_none() && !orb && !paused && self.blooms(pill.is_some()) {
                return Some(Row::Blossom { title: "Working".to_owned() });
            }
            facts.task.clone().or(pill)
        };
        let voice_paused = voice.status == Microphone::Listening && self.held(facts);
        match title {
            Some(title) => Some(Row::Task { title, shimmers: !paused }),
            None if orb => Some(Row::Voice {
                title: match () {
                    _ if voice.reconnecting => RECONNECTING,
                    _ if voice_paused => "Voice paused",
                    _ if voice.joining() => "Connecting…",
                    _ => "Listening",
                }
                .to_owned(),
            }),
            None => None,
        }
    }

    pub fn update(&mut self, event: Event, facts: &Facts, now: f64) -> Value {
        if facts.text != self.text {
            self.text = facts.text.clone();
            self.contraction = Some(now + CONTRACTION);
        }
        if facts.voice.enabled && !self.voiced {
            self.notices.set(Source::Voice, None);
            self.notices.set(Source::Denial, None);
        }
        self.voiced = facts.voice.enabled;
        self.notices.set(Source::Check, facts.checking_safety.then(|| issues::content("safetyCheck")).flatten());
        if facts.working {
            self.started = true;
        } else if self.started {
            self.submitted_at = None;
            self.started = false;
        }
        if event == Event::Collapse {
            self.collapsed_text = Some(facts.text.clone());
        } else if self.collapsed_text.as_ref() != Some(&facts.text) {
            self.collapsed_text = None;
        }
        let has_session = facts.session.is_some() || facts.voice.enabled;
        self.composing &= has_session && matches!(event, Event::Synchronize | Event::OrbPress);
        self.form = form::next(self.form, event, form::inputs(self.form, self.situation(facts, now)));
        let activity = self.activity(facts);
        self.pill = std::mem::take(&mut self.pill).next(&activity, now);
        let shows_input = self.form != Form::Orb && facts.text.is_empty();
        let placeholder = (shows_input && (facts.reconnecting || facts.voice.reconnecting && facts.voice.status != Microphone::Muted)).then_some(RECONNECTING);
        let contraction = self.contraction.filter(|deadline| self.form == Form::Expanded && now < *deadline);
        self.text_height = match (self.form, contraction) {
            (Form::Expanded, Some(_)) => facts.text_height.max(self.text_height),
            (Form::Expanded, None) => facts.text_height,
            _ => 0.0,
        };
        let deadline = [self.pill.deadline(&activity), contraction].into_iter().flatten().reduce(f64::min);
        self.titled = facts.task.is_some() || self.pill.is_visible();
        self.shown = present(self.form == Form::Orb, self.primary(facts, &activity), &self.notices);
        let problem = self.notices.get(Source::Voice).filter(|_| facts.voice.status == Microphone::Off);
        json!({
            "form": self.form.name(),
            "textHeight": self.text_height,
            "rows": self.shown.json(),
            "microphone": microphone_value(facts.voice.status, self.held(facts), problem.is_some()),
            "microphoneProblem": problem.map(|problem| &problem.title),
            "composing": self.composing,
            "placeholder": placeholder,
            "closed": self.notices.take_closed().into_iter().map(Source::name).collect::<Vec<_>>(),
            "deadline": deadline,
        })
    }
}
