use serde_json::{json, Value};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Action {
    Retry,
    SwitchModelAndRetry,
    SignIn,
    AccessibilitySettings,
    ScreenSettings,
    CheckScreenRecording,
    AllowMicrophone,
    MicrophoneSettings,
    EngineSettings,
    Edit,
}

impl Action {
    pub fn name(self) -> &'static str {
        match self {
            Action::Retry => "retry",
            Action::SwitchModelAndRetry => "switchModelAndRetry",
            Action::SignIn => "signIn",
            Action::AccessibilitySettings => "accessibilitySettings",
            Action::ScreenSettings => "screenSettings",
            Action::CheckScreenRecording => "checkScreenRecording",
            Action::AllowMicrophone => "allowMicrophone",
            Action::MicrophoneSettings => "microphoneSettings",
            Action::EngineSettings => "engineSettings",
            Action::Edit => "edit",
        }
    }

    pub fn title(self) -> &'static str {
        match self {
            Action::SignIn => "Sign In",
            Action::AllowMicrophone => "Allow",
            Action::MicrophoneSettings
            | Action::AccessibilitySettings
            | Action::ScreenSettings
            | Action::EngineSettings => "Open Settings",
            Action::CheckScreenRecording => "Check Access",
            Action::Retry => "Retry",
            Action::SwitchModelAndRetry => "Try Default",
            Action::Edit => "Edit",
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Button {
    pub name: &'static str,
    pub title: String,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Content {
    pub title: String,
    pub detail: Option<String>,
    pub icon: &'static str,
    pub button: Option<Button>,
    pub link: Option<String>,
    pub approval: Option<String>,
    pub dismissible: bool,
    pub quiet: bool,
}

impl Content {
    pub fn message(title: &str) -> Content {
        Content {
            title: title.to_owned(),
            detail: None,
            icon: "exclamationmark.circle",
            button: None,
            link: None,
            approval: None,
            dismissible: true,
            quiet: false,
        }
    }

    pub fn json(&self) -> Value {
        json!({
            "title": self.title,
            "icon": self.icon,
            "action": self.button.as_ref().map(|button| button.name),
            "actionTitle": self.button.as_ref().map(|button| &button.title),
            "dismissible": self.dismissible,
        })
    }
}

pub struct Issue {
    pub name: &'static str,
    title: &'static str,
    icon: &'static str,
    action: Option<Action>,
    dismissible: bool,
}

const fn issue(
    name: &'static str,
    title: &'static str,
    icon: &'static str,
    action: Option<Action>,
    dismissible: bool,
) -> Issue {
    Issue { name, title, icon, action, dismissible }
}

use Action::*;

const LOCK: &str = "lock";
const PERSON: &str = "person.crop.circle";
const DRIVE: &str = "externaldrive";
const SERVER: &str = "server.rack";
const CLOUD: &str = "cloud";
const CAPTURE: &str = "rectangle.dashed.badge.record";
const NO_MIC: &str = "mic.slash";
const NO_SHIELD: &str = "shield.slash";

pub const ISSUES: &[Issue] = &[
    issue("modelBusy", "Model is busy", CLOUD, Some(Retry), true),
    issue("modelBusyTryDefault", "Model is busy", CLOUD, Some(SwitchModelAndRetry), true),
    issue("signIn", "Sign in to ChatGPT to continue", PERSON, Some(SignIn), false),
    issue("signingIn", "Finish signing in to ChatGPT in your browser", "globe", None, false),
    issue("accessDenied", "This account doesn’t have Skydive access", LOCK, Some(Retry), false),
    issue("credentialsUnavailable", "Couldn’t read your ChatGPT account", PERSON, Some(Retry), true),
    issue("accessUnavailable", "Couldn’t verify your access", LOCK, Some(Retry), true),
    issue("accountChanged", "Your ChatGPT account changed", PERSON, Some(Retry), true),
    issue("networkRequirements", "Codex network requirements block Skydive", LOCK, Some(Retry), true),
    issue(
        "accessibility",
        "Allow Accessibility to control your Mac",
        "accessibility",
        Some(AccessibilitySettings),
        false,
    ),
    issue("screenRecording", "Allow Screen Recording to see your screen", CAPTURE, Some(ScreenSettings), false),
    issue("screenCaptureDenied", "Screen capture was blocked", CAPTURE, Some(CheckScreenRecording), false),
    issue("microphoneRequest", "Allow microphone access to use voice", NO_MIC, Some(AllowMicrophone), true),
    issue("microphoneSettings", "Microphone access is off", NO_MIC, Some(MicrophoneSettings), true),
    issue("inputMonitor", "Couldn’t detect keyboard or mouse input", "keyboard", Some(Retry), true),
    issue("captureFailed", "Couldn’t capture your screen", "display", Some(Retry), true),
    issue("captureScale", "Choose a smaller capture size", "display", Some(EngineSettings), true),
    issue("captureScaleFixed", "Capture size is too large", "display", None, true),
    issue("voiceFailed", "Couldn’t start voice", NO_MIC, Some(Retry), true),
    issue("voiceStopFailed", "Couldn’t finish stopping voice", NO_MIC, None, true),
    issue("modelUnavailable", "This Skydive model is unavailable", CLOUD, Some(Retry), true),
    issue("serviceUnavailable", "Skydive is unavailable", CLOUD, Some(Retry), true),
    issue("connectionFailed", "Couldn’t connect to Skydive", "wifi.exclamationmark", Some(Retry), true),
    issue("disconnected", "Connection lost", "wifi.slash", Some(Retry), true),
    issue("conversationEnded", "The conversation ended", "bubble.left", None, true),
    issue("taskNotStarted", "Couldn’t start the task", "exclamationmark.circle", Some(Retry), true),
    issue("taskSaveFailed", "Couldn’t save your request", DRIVE, Some(Retry), true),
    issue("taskLoadFailed", "Couldn’t load saved tasks", DRIVE, Some(Retry), true),
    issue(
        "taskStoreInUse",
        "Another Skydive session is using this account’s tasks. Close it and try again.",
        DRIVE,
        Some(Retry),
        true,
    ),
    issue("requestTooLong", "Shorten your request to send it", "text.alignleft", Some(Edit), true),
    issue("historyUnavailable", "Couldn’t restore the conversation", "clock.arrow.circlepath", None, true),
    issue("approvalFailed", "Couldn’t send approval", NO_SHIELD, None, true),
    issue("safetyBlocked", "Action blocked by auto-review", NO_SHIELD, None, true),
    issue("safetyStopped", "Task stopped for safety", NO_SHIELD, None, true),
    issue("safetyCheck", "Checking this action for safety…", "shield", None, false),
    issue("slowConnection", "Slow connection", "wifi.exclamationmark", None, true),
    issue("chooseEngine", "Choose an engine to continue", SERVER, Some(EngineSettings), false),
    issue("remoteEngineUnavailable", "Choose This Mac to connect", SERVER, Some(EngineSettings), true),
    issue("invalidConnection", "Check your engine connection", SERVER, Some(EngineSettings), true),
    issue("runtimeSettings", "Check your engine settings", "gearshape", Some(EngineSettings), true),
    issue("transceiverCredentials", "Couldn’t verify the connection", "key", Some(Retry), true),
    issue("credentialsNotRenewed", "Couldn’t renew your ChatGPT credentials", "key", Some(Retry), true),
];

pub fn title(name: &str) -> Option<&'static str> {
    ISSUES.iter().find(|issue| issue.name == name).map(|issue| issue.title)
}

pub fn content(name: &str) -> Option<Content> {
    ISSUES.iter().find(|issue| issue.name == name).map(|issue| Content {
        icon: issue.icon,
        button: issue.action.map(|action| Button { name: action.name(), title: action.title().to_owned() }),
        dismissible: issue.dismissible,
        quiet: matches!(issue.name, "voiceStopFailed" | "slowConnection"),
        ..Content::message(issue.title)
    })
}
