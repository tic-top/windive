//! The first-run setup of both clients: which step comes next, which steps a
//! platform shows, and what each step says and offers.
//!
//! macOS is the baseline (`Onboarding.swift`, `OpenSkydiveApp.swift`
//! `showSetup`/`activateMicrophone`/`shortcutPressed`; the original's step
//! list is in macOS baseline). A platform skips the steps that do
//! not apply to it (`STEPS`); moving forward or back then passes over them
//! along the macOS order. The host keeps the step across launches (macOS
//! `UserDefaults` `OpenSkydive.setupStep`), checks permissions and the
//! account, opens apps and windows; the core only decides.

use serde_json::{Value, json};

use super::copy::text;
use super::practice::{ADVANCE_MS, Exercise, Page, Practice};
use crate::session_info::Platform;
use crate::settings::shortcut::default as default_shortcut;

const PERMISSION_POLL_MS: u32 = 350;
const STOPPING_SKY: f64 = 0.8;

fn action_width(id: &str) -> Option<f64> {
    match id {
        "continue" => Some(79.0),
        "continueWithoutVoice" => Some(168.0),
        "skip" => Some(57.0),
        "done" => Some(59.0),
        _ => None,
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Step {
    Welcome,
    Permissions,
    Shortcut,
    Account,
    Microphone,
    Practice(Exercise),
    Stopping,
    Ready,
    Complete,
}

const ORDER: [Step; 7] =
    [Step::Welcome, Step::Permissions, Step::Shortcut, Step::Account, Step::Microphone, Step::Ready, Step::Complete];

impl Step {
    pub fn parse(name: &str) -> Option<Self> {
        ORDER.into_iter().chain(Exercise::ALL.map(Self::Practice)).chain([Self::Stopping]).find(|step| step.name() == name)
    }

    pub fn name(self) -> &'static str {
        match self {
            Self::Welcome => "welcome",
            Self::Permissions => "permissions",
            Self::Shortcut => "shortcut",
            Self::Account => "account",
            Self::Microphone => "microphone",
            Self::Practice(exercise) => exercise.name(),
            Self::Stopping => "stopping",
            Self::Ready => "ready",
            Self::Complete => "complete",
        }
    }
}

/// What the host reports into the setup (macOS `RunState.hasCapture` /
/// `hasControl`, `SetupState.checkingAccount` / `microphoneDenied`).
#[derive(Clone, Default)]
pub struct Facts {
    pub capture: bool,
    pub control: bool,
    pub control_limited: bool,
    pub checking_account: bool,
    pub microphone_denied: bool,
    pub requesting: Option<Permission>,
    pub shortcut: OpenShortcut,
    pub stop_shortcut: OpenShortcut,
    pub running: bool,
    pub composer_hidden: bool,
    pub account_notice: Option<String>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Permission {
    Capture,
    Control,
}

impl Permission {
    pub fn parse(name: &str) -> Option<Self> {
        [Self::Capture, Self::Control].into_iter().find(|permission| permission.name() == name)
    }

    fn name(self) -> &'static str {
        match self {
            Self::Capture => "capture",
            Self::Control => "control",
        }
    }
}

#[derive(Clone, Default)]
pub enum OpenShortcut {
    #[default]
    Unknown,
    Held(String),
    Unavailable,
}

pub struct Setup {
    pub platform: Platform,
    pub step: Step,
    pub facts: Facts,
    pub system_major: Option<i64>,
    requires_account: bool,
    resume: Step,
    reviewing_permissions: bool,
    returning: bool,
    offered: Practice,
    practice: Option<Practice>,
    page: Option<Page>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Event {
    Continue,
    Back,
    ContinueWithoutVoice,
    Skip,
    Advance,
    Done,
    Closed,
    /// The ChatGPT session was read (`SetupState.checkAccount`).
    AccountReady,
    /// The open shortcut was pressed while the setup window was visible.
    Shortcut,
    /// Microphone access was granted on the microphone step.
    MicrophoneAllowed,
    PermissionsChecked,
    Launched,
    Stopped,
}

impl Event {
    pub fn parse(name: &str) -> Option<Self> {
        Some(match name {
            "continue" => Self::Continue,
            "back" => Self::Back,
            "continueWithoutVoice" => Self::ContinueWithoutVoice,
            "skip" => Self::Skip,
            "advance" => Self::Advance,
            "done" => Self::Done,
            "closed" => Self::Closed,
            "accountReady" => Self::AccountReady,
            "shortcut" => Self::Shortcut,
            "microphoneAllowed" => Self::MicrophoneAllowed,
            "permissionsChecked" => Self::PermissionsChecked,
            "launched" => Self::Launched,
            "stopped" => Self::Stopped,
            _ => return None,
        })
    }
}

impl Setup {
    /// The saved step (`None` or unknown: welcome, as `Step(rawValue:) ?? .welcome`),
    /// moved forward to the first step the platform shows.
    pub fn open(platform: Platform, saved: Option<&str>, requires_account: bool, practice: Option<Practice>) -> Self {
        let step = saved.and_then(Step::parse).unwrap_or(Step::Welcome);
        let mut setup = Self {
            platform,
            step,
            facts: Facts::default(),
            system_major: None,
            requires_account,
            resume: Step::Microphone,
            reviewing_permissions: false,
            returning: false,
            offered: practice.unwrap_or_default(),
            practice: None,
            page: None,
        };
        let target = match step {
            Step::Practice(exercise) if setup.offered.contains(exercise) => {
                setup.practice = Some(setup.offered.clone());
                step
            }
            Step::Practice(_) => Step::Microphone,
            Step::Stopping => {
                setup.practice = Some(setup.offered.clone());
                step
            }
            _ => setup.forward_from(step),
        };
        setup.enter(target);
        setup
    }

    fn shows(&self, step: Step) -> bool {
        match step {
            Step::Permissions => self.platform == Platform::MacOS,
            Step::Account => self.requires_account,
            _ => true,
        }
    }

    fn forward_from(&self, step: Step) -> Step {
        let Some(start) = ORDER.iter().position(|item| *item == step) else { return step };
        ORDER[start..].iter().copied().find(|item| self.shows(*item)).unwrap_or(Step::Complete)
    }

    /// Applies `event`; returns whether the step changed. Events that do not
    /// apply to the current step change nothing.
    pub fn apply(&mut self, event: Event) -> bool {
        let target = match (self.step, event) {
            (Step::Welcome, Event::Continue) => Some(Step::Permissions),
            (Step::Permissions, Event::Continue) if self.permitted() => Some(self.after_permissions()),
            (step, Event::PermissionsChecked | Event::Launched) => self.after_check(step, event == Event::Launched),
            (Step::Shortcut, Event::Continue | Event::Shortcut) => Some(Step::Account),
            (Step::Account, Event::AccountReady) => Some(self.resume),
            (Step::Microphone, Event::ContinueWithoutVoice | Event::MicrophoneAllowed) => {
                self.practice = Some(self.offered.clone());
                Some(Step::Practice(self.offered.first()))
            }
            (Step::Practice(exercise), Event::Skip) => Some(self.after_practice(exercise)),
            (Step::Practice(exercise), Event::Advance) if self.achieved() => Some(self.after_practice(exercise)),
            (Step::Stopping, Event::Continue | Event::Stopped) => Some(Step::Ready),
            (Step::Ready, Event::Done | Event::Closed) => Some(Step::Complete),
            (step, Event::Back) => self.back_from(step),
            _ => None,
        };
        let Some(target) = target.map(|step| self.forward_from(step)) else { return false };
        let changed = target != self.step;
        if changed {
            self.returning = self.reverses_to(target);
            self.enter(target);
            self.reviewing_permissions = event == Event::Back && target == Step::Permissions;
        }
        changed
    }

    fn reverses_to(&self, target: Step) -> bool {
        matches!(self.step, Step::Microphone | Step::Practice(_) | Step::Stopping | Step::Ready)
            && self.previous(self.step) == Some(target)
    }

    fn previous(&self, step: Step) -> Option<Step> {
        match step {
            Step::Welcome | Step::Complete => None,
            Step::Permissions => Some(Step::Welcome),
            Step::Shortcut => Some(Step::Permissions),
            Step::Account | Step::Microphone => Some(Step::Shortcut),
            Step::Practice(exercise) => Some(
                self.practice.as_ref().and_then(|practice| practice.before(exercise)).map_or(Step::Microphone, Step::Practice),
            ),
            Step::Stopping => self.practice.as_ref().map(|practice| Step::Practice(practice.last())),
            Step::Ready => self.practice.as_ref().map(|_| Step::Stopping),
        }
    }

    fn after_practice(&self, exercise: Exercise) -> Step {
        self.practice.as_ref().and_then(|practice| practice.after(exercise)).map_or(Step::Stopping, Step::Practice)
    }

    fn achieved(&self) -> bool {
        self.page.as_ref().is_some_and(Page::complete)
    }

    pub fn practise(&mut self, request: &Value) -> Result<(), String> {
        self.page.as_mut().ok_or("no exercise on this step")?.act(request)
    }

    fn sky(&self) -> Option<f64> {
        match self.step {
            Step::Welcome | Step::Permissions | Step::Account => None,
            Step::Shortcut | Step::Microphone => Some(0.0),
            Step::Practice(exercise) => self.practice.as_ref().and_then(|practice| practice.progress(exercise)),
            Step::Stopping => Some(STOPPING_SKY),
            Step::Ready | Step::Complete => Some(1.0),
        }
    }

    fn enter(&mut self, step: Step) {
        self.step = step;
        self.page = None;
        match step {
            Step::Microphone | Step::Ready => self.resume = step,
            Step::Complete => {
                self.resume = step;
                self.practice = None;
            }
            Step::Practice(exercise) => {
                self.resume = Step::Microphone;
                self.page = self.practice.as_ref().map(|practice| practice.page(exercise));
            }
            Step::Stopping => self.resume = Step::Microphone,
            _ => {}
        }
    }

    fn permitted(&self) -> bool {
        self.facts.capture && self.facts.control
    }

    fn after_check(&self, step: Step, launched: bool) -> Option<Step> {
        if !self.shows(Step::Permissions) {
            return None;
        }
        match step {
            Step::Permissions => {
                (self.permitted() && !self.reviewing_permissions).then(|| self.after_permissions())
            }
            Step::Shortcut | Step::Account | Step::Microphone | Step::Practice(_) | Step::Stopping | Step::Ready => {
                (!self.permitted()).then_some(Step::Permissions)
            }
            Step::Complete => (launched && !self.permitted()).then_some(Step::Permissions),
            Step::Welcome => None,
        }
    }

    fn after_permissions(&self) -> Step {
        match self.resume {
            Step::Complete => Step::Complete,
            Step::Ready if self.requires_account => Step::Account,
            Step::Ready => Step::Ready,
            _ => Step::Shortcut,
        }
    }

    fn saved(&self) -> Step {
        match (self.resume, self.step) {
            (Step::Microphone, Step::Practice(_) | Step::Stopping) => Step::Microphone,
            (Step::Microphone, step) => step,
            (resume, _) => resume,
        }
    }

    fn back_from(&self, step: Step) -> Option<Step> {
        let mut previous = self.previous(step);
        while let Some(candidate) = previous {
            if self.shows(candidate) {
                return Some(candidate);
            }
            previous = self.previous(candidate);
        }
        None
    }

    /// What the setup window shows (Onboarding.swift `hero`, `heading`,
    /// `detail`, `navigation`).
    pub fn view(&self) -> Value {
        let Facts {
            capture,
            control,
            control_limited,
            checking_account,
            microphone_denied,
            requesting,
            running,
            composer_hidden,
            ref account_notice,
            ..
        } = self.facts;
        let windows = self.platform == Platform::Windows;
        let step = self.step;
        let held = |shortcut: &OpenShortcut, id: &str| match shortcut {
            OpenShortcut::Held(label) => Some(label.clone()),
            OpenShortcut::Unavailable => None,
            OpenShortcut::Unknown => default_shortcut(self.platform, id).map(|shortcut| shortcut.label(self.platform)),
        };
        let shortcut = held(&self.facts.shortcut, "open");
        let stop_shortcut = held(&self.facts.stop_shortcut, "stop");
        let phrase = match step {
            Step::Practice(exercise) => self.practice.as_ref().map(|practice| practice.exercise_phrase(exercise)),
            Step::Ready => Some(self.practice.as_ref().unwrap_or(&self.offered).finish_phrase()),
            _ => None,
        };
        let heading = match step {
            Step::Welcome => text("setup.welcome.heading", &[]),
            Step::Permissions => text("setup.permissions.heading", &[]),
            Step::Shortcut => match &shortcut {
                Some(shortcut) => text("setup.shortcut.heading", &[("shortcut", json!(shortcut))]),
                None => text(if windows { "windows.shortcut.unavailable" } else { "setup.shortcut.unavailable" }, &[]),
            },
            Step::Account if checking_account => text("setup.account.checking", &[]),
            Step::Account => text("setup.account.heading", &[]),
            Step::Microphone => text("setup.microphone.heading", &[]),
            Step::Practice(_) => {
                text(if running { "setup.practice.say" } else { "setup.practice.try" }, &[("phrase", json!(phrase))])
            }
            Step::Stopping => text("setup.stopping.heading", &[]),
            Step::Ready | Step::Complete => text("setup.ready.heading", &[]),
        };
        let stopping = |form: &str| match &stop_shortcut {
            Some(keys) => text(&format!("setup.stopping.{form}.shortcut"), &[("shortcut", json!(keys))]),
            None => text(&format!("setup.stopping.{form}"), &[]),
        };
        let detail = match step {
            Step::Welcome => Some(text("setup.welcome.detail", &[])),
            Step::Permissions => Some(text("setup.permissions.detail", &[])),
            Step::Shortcut => shortcut.is_some().then(|| text("setup.shortcut.detail", &[])),
            Step::Account => Some(text("setup.account.detail", &[])),
            Step::Practice(exercise) => Some(text(&format!("setup.practice.{}.detail", exercise.name()), &[])),
            Step::Stopping => Some(stopping("detail")),
            Step::Ready if running => Some(text("setup.ready.detail", &[("phrase", json!(phrase))])),
            // macOS asks through the system prompt; Windows has a privacy switch instead.
            Step::Microphone if windows => Some(text("windows.microphone.detail", &[])),
            _ => None,
        };
        let note = (step == Step::Microphone && microphone_denied)
            .then(|| text(if windows { "windows.microphone.denied" } else { "setup.microphone.denied" }, &[]))
            .or_else(|| {
                let hidden = composer_hidden && matches!(step, Step::Microphone | Step::Practice(_));
                shortcut.as_ref().filter(|_| hidden).map(|shortcut| text("setup.reopen", &[("shortcut", json!(shortcut))]))
            })
            .or_else(|| account_notice.clone().filter(|_| step == Step::Account && !running));
        let titled =
            |id: &str, title: &str, enabled: bool| json!({"id": id, "title": text(title, &[]), "enabled": enabled,
                "prominent": matches!(id, "continue" | "done"), "width": action_width(id)});
        let action = |id: &str, enabled: bool| titled(id, &format!("setup.action.{id}"), enabled);
        let actions = match step {
            Step::Welcome | Step::Shortcut | Step::Stopping => vec![action("continue", true)],
            Step::Permissions => vec![action("continue", capture && control)],
            Step::Account => vec![action("checkAgain", !checking_account), action("openChatGPT", true)],
            Step::Microphone if windows && microphone_denied => vec![
                action("continueWithoutVoice", true),
                titled("microphoneSettings", "windows.microphone.settings", true),
            ],
            Step::Microphone => vec![action("continueWithoutVoice", true)],
            Step::Practice(_) => vec![action("skip", true)],
            Step::Ready => vec![action("done", true)],
            Step::Complete => vec![],
        };
        let permission = |permission: Permission, granted: bool| {
            let id = permission.name();
            let legacy = permission == Permission::Control && self.system_major.is_some_and(|major| major < 27);
            let title = text(&format!("setup.permission.{}", if legacy { "accessibility" } else { id }), &[]);
            let in_progress = !granted && requesting == Some(permission);
            let limited = !granted && permission == Permission::Control && control_limited;
            let named = |key: &str| text(key, &[("title", json!(title))]);
            json!({
                "id": id,
                "title": title,
                "detail": text(&format!("setup.permission.{id}.{}", if limited { "limited" } else { "detail" }), &[]),
                "granted": granted,
                "label": if granted { text("setup.permission.allowed", &[]) }
                         else { named(if limited { "setup.permission.changeNamed" } else { "setup.permission.allowNamed" }) },
                "button": (!granted).then(|| text(if limited { "setup.permission.change" } else { "setup.permission.allow" }, &[])),
                "limited": limited,
                "guide": (!granted).then(|| named(if limited { "setup.guide.all" } else { "setup.guide.drag" })),
                "inProgress": in_progress,
                "enabled": !granted && (requesting.is_none() || in_progress),
            })
        };
        let permissions = if step == Step::Permissions {
            vec![permission(Permission::Capture, capture), permission(Permission::Control, control)]
        } else {
            vec![]
        };
        let destination = if self.requires_account { "official" } else { "gateway" };
        let disclosure = match step {
            Step::Permissions => Some("screen"),
            Step::Welcome if windows => Some("screen"),
            Step::Microphone => Some("microphone"),
            _ => None,
        }
        .map(|kind| text(&format!("setup.disclosure.{kind}.{destination}"), &[]));
        let achieved = self.achieved();
        let practice = self.page.as_ref().map(|page| {
            json!({
                "exercise": step.name(),
                "phrase": phrase,
                "suggested": !running,
                "hint": text("setup.practice.hint", &[]),
                "achieved": achieved,
                "achievedLabel": text("setup.practice.achieved", &[]),
                "advanceMs": achieved.then_some(ADVANCE_MS),
                "page": page.view(),
            })
        });
        json!({
            "platform": if windows { "windows" } else { "macos" },
            "step": step.name(),
            "saved": self.saved().name(),
            "heading": heading,
            "detail": detail,
            "detailLabel": (step == Step::Stopping).then(|| stopping("label")),
            "disclosure": disclosure,
            "note": note,
            "back": self.back_from(step).is_some(),
            // The open shortcut the shortcut step shows (Onboarding.swift:189-193).
            "keys": (step == Step::Shortcut)
                .then_some(shortcut),
            "actions": actions,
            "permissions": permissions,
            "voiceCoach": step == Step::Microphone,
            "composer": matches!(step, Step::Microphone | Step::Practice(_) | Step::Stopping | Step::Ready),
            "stopping": step == Step::Stopping,
            "escapeCloses": !running,
            "practice": practice,
            "sky": self.sky(),
            "returning": self.returning,
            "checkAccount": step == Step::Account,
            "permissionPollMs": (step == Step::Permissions).then_some(PERMISSION_POLL_MS),
            "complete": step == Step::Complete,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mac_walks_every_step() {
        let mut setup = Setup::open(Platform::MacOS, None, true, None);
        assert_eq!(setup.step, Step::Welcome);
        assert!(setup.apply(Event::Continue));
        assert!(!setup.apply(Event::Continue), "permissions need both grants");
        setup.facts = Facts { capture: true, control: true, ..Facts::default() };
        assert!(setup.apply(Event::Continue));
        assert!(setup.apply(Event::Shortcut));
        assert!(!setup.apply(Event::Continue));
        assert!(setup.apply(Event::AccountReady));
        assert!(setup.apply(Event::Back));
        assert_eq!(setup.step, Step::Shortcut);
    }

    fn permissions(setup: &mut Setup, granted: bool, event: Event) -> bool {
        setup.facts = Facts { capture: granted, control: granted, ..Facts::default() };
        setup.apply(event)
    }

    #[test]
    fn missing_permissions_return_from_every_later_step() {
        for step in ["shortcut", "account", "microphone", "scheduleMeeting", "ready"] {
            let mut setup = Setup::open(Platform::MacOS, Some(step), true, None);
            assert!(!permissions(&mut setup, true, Event::PermissionsChecked), "{step}");
            assert!(permissions(&mut setup, false, Event::PermissionsChecked), "{step}");
            assert_eq!(setup.step, Step::Permissions, "{step}");
            assert!(!permissions(&mut setup, false, Event::PermissionsChecked), "{step}");
            assert!(permissions(&mut setup, true, Event::PermissionsChecked), "{step}");
            assert_eq!(setup.step, if step == "ready" { Step::Account } else { Step::Shortcut }, "{step}");
        }
    }

    #[test]
    fn finished_progress_survives_the_return_to_permissions() {
        let mut setup = Setup::open(Platform::MacOS, Some("complete"), true, None);
        assert!(!permissions(&mut setup, false, Event::PermissionsChecked), "only launch leaves a finished setup");
        assert!(permissions(&mut setup, false, Event::Launched));
        assert_eq!((setup.step, setup.saved()), (Step::Permissions, Step::Complete));
        assert!(permissions(&mut setup, true, Event::PermissionsChecked));
        assert_eq!(setup.step, Step::Complete);

        let mut setup = Setup::open(Platform::MacOS, Some("ready"), true, None);
        assert!(permissions(&mut setup, false, Event::Launched));
        assert!(permissions(&mut setup, true, Event::PermissionsChecked));
        assert_eq!((setup.step, setup.saved()), (Step::Account, Step::Ready));
        assert!(setup.apply(Event::AccountReady));
        assert_eq!(setup.step, Step::Ready);

        let mut setup = Setup::open(Platform::MacOS, Some("ready"), false, None);
        assert!(permissions(&mut setup, false, Event::Launched));
        assert!(permissions(&mut setup, true, Event::PermissionsChecked));
        assert_eq!(setup.step, Step::Ready);
    }

    #[test]
    fn going_back_to_permissions_does_not_advance_by_itself() {
        let mut setup = Setup::open(Platform::MacOS, Some("shortcut"), true, None);
        assert!(setup.apply(Event::Back));
        assert!(!permissions(&mut setup, true, Event::PermissionsChecked));
        assert!(setup.apply(Event::Continue));
        assert_eq!(setup.step, Step::Shortcut);
    }

    #[test]
    fn windows_ignores_permission_checks_and_saves_its_step() {
        for step in ["welcome", "shortcut", "account", "microphone", "ready", "complete"] {
            let mut setup = Setup::open(Platform::Windows, Some(step), true, None);
            assert!(!permissions(&mut setup, false, Event::PermissionsChecked));
            assert!(!permissions(&mut setup, false, Event::Launched));
            assert_eq!((setup.step.name(), setup.saved().name()), (step, step));
            setup.apply(Event::Back);
            assert_eq!(setup.saved(), setup.step);
        }
    }

    #[test]
    fn windows_skips_what_does_not_apply() {
        let mut setup = Setup::open(Platform::Windows, Some("permissions"), false, None);
        assert_eq!(setup.step, Step::Shortcut);
        assert!(setup.apply(Event::Back));
        assert_eq!(setup.step, Step::Welcome);
        assert!(setup.apply(Event::Continue));
        assert_eq!(setup.step, Step::Shortcut);
        assert!(setup.apply(Event::Shortcut));
        assert_eq!(setup.step, Step::Microphone, "past the account step");
        assert!(setup.apply(Event::ContinueWithoutVoice));
        assert_eq!(setup.step, Step::Practice(Exercise::ScheduleMeeting));
        assert!(setup.apply(Event::Back));
        assert_eq!(setup.step, Step::Microphone);
        assert!(setup.apply(Event::MicrophoneAllowed));
        assert_eq!(setup.step, Step::Practice(Exercise::ScheduleMeeting));
    }

    #[test]
    fn practice_resumes_at_the_microphone_and_ends_at_ready() {
        for platform in [Platform::MacOS, Platform::Windows] {
            let mut setup = Setup::open(platform, Some("microphone"), true, None);
            assert!(setup.apply(Event::ContinueWithoutVoice));
            for exercise in [Exercise::ScheduleMeeting, Exercise::PodcastTrim, Exercise::ExpenseForm] {
                assert_eq!((setup.step, setup.saved()), (Step::Practice(exercise), Step::Microphone));
                assert!(!setup.apply(Event::Advance), "{exercise:?} is not achieved");
                assert!(setup.apply(Event::Skip));
            }
            assert_eq!((setup.step, setup.saved()), (Step::Stopping, Step::Microphone));
            assert!(setup.apply(Event::Continue));
            assert_eq!((setup.step, setup.saved()), (Step::Ready, Step::Ready));
            assert!(setup.apply(Event::Back));
            assert!(setup.returning);
            assert_eq!((setup.step, setup.saved()), (Step::Stopping, Step::Microphone));
            assert!(setup.apply(Event::Back));
            assert!(setup.returning);
            assert_eq!((setup.step, setup.saved()), (Step::Practice(Exercise::ExpenseForm), Step::Microphone));
            assert!(setup.apply(Event::Skip));
            assert!(setup.apply(Event::Stopped));
            assert!(setup.apply(Event::Closed));
            assert_eq!(setup.step, Step::Complete);
        }
        let mut ready = Setup::open(Platform::MacOS, Some("ready"), true, None);
        assert!(!ready.apply(Event::Back), "no practice to return to");
    }

    #[test]
    fn stopping_follows_the_last_exercise_and_only_a_stop_or_continue_leaves_it() {
        let mut setup = Setup::open(Platform::MacOS, Some("microphone"), true, None);
        assert!(setup.apply(Event::MicrophoneAllowed));
        for _ in 0..3 {
            assert!(setup.apply(Event::Skip));
        }
        assert_eq!(setup.step, Step::Stopping);
        for event in [Event::Skip, Event::Advance, Event::Done, Event::Closed, Event::Shortcut] {
            assert!(!setup.apply(event), "{}", setup.step.name());
        }
        assert!(!permissions(&mut setup, true, Event::PermissionsChecked));
        setup.facts = Facts { capture: true, control: true, ..Facts::default() };
        assert!(setup.apply(Event::Stopped));
        assert_eq!(setup.step, Step::Ready);
        assert!(!setup.apply(Event::Stopped), "a stop elsewhere changes nothing");

        let mut opened = Setup::open(Platform::Windows, Some("stopping"), false, None);
        assert_eq!((opened.step, opened.saved()), (Step::Stopping, Step::Microphone));
        assert!(opened.apply(Event::Back));
        assert_eq!(opened.step, Step::Practice(Exercise::ExpenseForm));
    }
}
