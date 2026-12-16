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
use crate::session_info::Platform;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Step {
    Welcome,
    Permissions,
    Shortcut,
    Account,
    Microphone,
    Ready,
    Complete,
}

const ORDER: [Step; 7] =
    [Step::Welcome, Step::Permissions, Step::Shortcut, Step::Account, Step::Microphone, Step::Ready, Step::Complete];

impl Step {
    pub fn parse(name: &str) -> Option<Self> {
        ORDER.into_iter().find(|step| step.name() == name)
    }

    pub fn name(self) -> &'static str {
        match self {
            Self::Welcome => "welcome",
            Self::Permissions => "permissions",
            Self::Shortcut => "shortcut",
            Self::Account => "account",
            Self::Microphone => "microphone",
            Self::Ready => "ready",
            Self::Complete => "complete",
        }
    }

    /// macOS `SkydiveSetup.previous` (Onboarding.swift:258-267): the microphone
    /// step goes back to the shortcut, past the account it already checked.
    fn previous(self) -> Option<Self> {
        match self {
            Self::Welcome | Self::Complete => None,
            Self::Permissions => Some(Self::Welcome),
            Self::Shortcut => Some(Self::Permissions),
            Self::Account | Self::Microphone => Some(Self::Shortcut),
            Self::Ready => Some(Self::Microphone),
        }
    }
}

/// What the host reports into the setup (macOS `RunState.hasCapture` /
/// `hasControl`, `SetupState.checkingAccount` / `microphoneDenied`).
#[derive(Clone, Copy, Default)]
pub struct Facts {
    pub capture: bool,
    pub control: bool,
    pub checking_account: bool,
    pub microphone_denied: bool,
}

pub struct Setup {
    pub platform: Platform,
    pub step: Step,
    pub facts: Facts,
    requires_account: bool,
}

/// Events the host sends. `Continue`, `ContinueWithoutVoice` and
/// `OpenSkydive` are the step buttons; the rest are what the host saw.
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Event {
    Continue,
    Back,
    ContinueWithoutVoice,
    OpenSkydive,
    /// The ChatGPT session was read (`SetupState.checkAccount`).
    AccountReady,
    /// The open shortcut was pressed while the setup window was visible.
    Shortcut,
    /// Microphone access was granted on the microphone step.
    MicrophoneAllowed,
}

impl Event {
    pub fn parse(name: &str) -> Option<Self> {
        Some(match name {
            "continue" => Self::Continue,
            "back" => Self::Back,
            "continueWithoutVoice" => Self::ContinueWithoutVoice,
            "openSkydive" => Self::OpenSkydive,
            "accountReady" => Self::AccountReady,
            "shortcut" => Self::Shortcut,
            "microphoneAllowed" => Self::MicrophoneAllowed,
            _ => return None,
        })
    }
}

impl Setup {
    /// The saved step (`None` or unknown: welcome, as `Step(rawValue:) ?? .welcome`),
    /// moved forward to the first step the platform shows.
    pub fn open(platform: Platform, saved: Option<&str>, requires_account: bool) -> Self {
        let step = saved.and_then(Step::parse).unwrap_or(Step::Welcome);
        let mut setup = Self { platform, step, facts: Facts::default(), requires_account };
        setup.step = setup.forward_from(step);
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
        let start = ORDER.iter().position(|item| *item == step).expect("listed");
        ORDER[start..].iter().copied().find(|item| self.shows(*item)).unwrap_or(Step::Complete)
    }

    /// Applies `event`; returns whether the step changed. Events that do not
    /// apply to the current step change nothing.
    pub fn apply(&mut self, event: Event) -> bool {
        let target = match (self.step, event) {
            (Step::Welcome, Event::Continue) => Some(Step::Permissions),
            (Step::Permissions, Event::Continue) if self.facts.capture && self.facts.control => Some(Step::Shortcut),
            (Step::Shortcut, Event::Continue | Event::Shortcut) => Some(Step::Account),
            (Step::Account, Event::AccountReady) => Some(Step::Microphone),
            (Step::Microphone, Event::ContinueWithoutVoice) => Some(Step::Ready),
            (Step::Microphone, Event::MicrophoneAllowed) => Some(Step::Complete),
            (Step::Ready, Event::OpenSkydive) => Some(Step::Complete),
            (step, Event::Back) => self.back_from(step),
            _ => None,
        };
        let Some(target) = target.map(|step| self.forward_from(step)) else { return false };
        let changed = target != self.step;
        self.step = target;
        changed
    }

    fn back_from(&self, step: Step) -> Option<Step> {
        let mut previous = step.previous();
        while let Some(candidate) = previous {
            if self.shows(candidate) {
                return Some(candidate);
            }
            previous = candidate.previous();
        }
        None
    }

    /// What the setup window shows (Onboarding.swift `hero`, `heading`,
    /// `detail`, `navigation`).
    pub fn view(&self) -> Value {
        let Facts { capture, control, checking_account, microphone_denied } = self.facts;
        let windows = self.platform == Platform::Windows;
        let step = self.step;
        let heading = match step {
            Step::Welcome => text("setup.welcome.heading", &[]),
            Step::Permissions => text("setup.permissions.heading", &[]),
            Step::Shortcut if windows => text("windows.shortcut.heading", &[]),
            Step::Shortcut => text("setup.shortcut.heading", &[]),
            Step::Account if checking_account => text("setup.account.checking", &[]),
            Step::Account => text("setup.account.heading", &[]),
            Step::Microphone => text("setup.microphone.heading", &[]),
            Step::Ready | Step::Complete => text("setup.ready.heading", &[]),
        };
        let detail = match step {
            Step::Welcome => Some(text("setup.welcome.detail", &[])),
            Step::Permissions => Some(text("setup.permissions.detail", &[])),
            Step::Account => Some(text("setup.account.detail", &[])),
            // macOS asks through the system prompt; Windows has a privacy switch instead.
            Step::Microphone if windows => Some(text("windows.microphone.detail", &[])),
            _ => None,
        };
        let note = (step == Step::Microphone && microphone_denied)
            .then(|| text(if windows { "windows.microphone.denied" } else { "setup.microphone.denied" }, &[]));
        let titled =
            |id: &str, title: &str, enabled: bool| json!({"id": id, "title": text(title, &[]), "enabled": enabled});
        let action = |id: &str, enabled: bool| titled(id, &format!("setup.action.{id}"), enabled);
        let actions = match step {
            Step::Welcome | Step::Shortcut => vec![action("continue", true)],
            Step::Permissions => vec![action("continue", capture && control)],
            Step::Account => vec![action("checkAgain", !checking_account), action("openChatGPT", true)],
            Step::Microphone if windows && microphone_denied => vec![
                action("continueWithoutVoice", true),
                titled("microphoneSettings", "windows.microphone.settings", true),
            ],
            Step::Microphone => vec![action("continueWithoutVoice", true)],
            Step::Ready => vec![action("openSkydive", true)],
            Step::Complete => vec![],
        };
        let permission = |id: &str, granted: bool| {
            let title = text(&format!("setup.permission.{id}"), &[]);
            json!({
                "id": id,
                "title": title,
                "detail": text(&format!("setup.permission.{id}.detail"), &[]),
                "granted": granted,
                "label": if granted { text("setup.permission.allowed", &[]) }
                         else { text("setup.permission.allowNamed", &[("title", json!(title))]) },
            })
        };
        let permissions = if step == Step::Permissions {
            vec![permission("capture", capture), permission("control", control)]
        } else {
            vec![]
        };
        json!({
            "platform": if windows { "windows" } else { "macos" },
            "step": step.name(),
            "heading": heading,
            "detail": detail,
            "note": note,
            "back": self.back_from(step).is_some(),
            // The open shortcut the shortcut step shows (Onboarding.swift:189-193).
            "keys": (step == Step::Shortcut)
                .then(|| text(if windows { "windows.shortcut.keys" } else { "setup.shortcut.keys" }, &[])),
            "actions": actions,
            "permissions": permissions,
            "voiceCoach": step == Step::Microphone,
            "checkAccount": step == Step::Account,
            "pollPermissions": step == Step::Permissions,
            "complete": step == Step::Complete,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mac_walks_every_step() {
        let mut setup = Setup::open(Platform::MacOS, None, true);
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

    #[test]
    fn windows_skips_what_does_not_apply() {
        let mut setup = Setup::open(Platform::Windows, Some("permissions"), false);
        assert_eq!(setup.step, Step::Shortcut);
        assert!(setup.apply(Event::Back));
        assert_eq!(setup.step, Step::Welcome);
        assert!(setup.apply(Event::Continue));
        assert_eq!(setup.step, Step::Shortcut);
        assert!(setup.apply(Event::Shortcut));
        assert_eq!(setup.step, Step::Microphone, "past the account step");
        assert!(setup.apply(Event::ContinueWithoutVoice));
        assert_eq!(setup.step, Step::Ready);
        assert!(setup.apply(Event::Back));
        assert_eq!(setup.step, Step::Microphone);
        assert!(setup.apply(Event::MicrophoneAllowed));
        assert_eq!(setup.step, Step::Complete);
    }
}
