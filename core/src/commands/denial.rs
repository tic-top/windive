use serde_json::Value;

use super::value::{Object, string};
use crate::ui::copy;

const REASON_LENGTH: usize = 320;
const FAILURES: [&str; 2] = ["failure.safetyBlocked", "failure.safetyIncomplete"];

pub fn without_reason(message: &str) -> Option<&'static str> {
    FAILURES.iter().filter_map(|id| copy::lookup(id)).find(|text| message.starts_with(text))
}

fn line<'a>(explanation: &'a str, label: &str) -> Option<&'a str> {
    let value = explanation.lines().find_map(|line| line.strip_prefix(label))?.trim();
    (!value.is_empty()).then_some(value)
}

pub struct Parts<'a> {
    pub action: Option<&'a str>,
    pub reason: Option<&'a str>,
    pub other: Option<&'a str>,
}

pub fn parts(explanation: &str) -> Parts<'_> {
    let (action, reason) = (line(explanation, "Action:"), line(explanation, "Reason:"));
    let other = Some(explanation.trim()).filter(|text| action.is_none() && reason.is_none() && !text.is_empty());
    Parts { action, reason, other }
}

pub fn shown(text: &str) -> String {
    copy::prefix(text, REASON_LENGTH)
}

pub fn notice(failure: &str, event: &Object) -> String {
    let Parts { action, reason, other } = parts(string(event.get("explanation")).unwrap_or_default());
    let short = |text: &str| Value::from(shown(text));
    let stopped = copy::text(failure, &[]);
    if let (Some(action), Some(reason)) = (action, reason) {
        return copy::text(
            "failure.safetyAction",
            &[("failure", stopped.into()), ("action", short(action)), ("reason", short(reason))],
        );
    }
    match action.or(reason).or(other) {
        Some(detail) => copy::text("notice.safetyReason", &[("failure", stopped.into()), ("reason", short(detail))]),
        None => stopped,
    }
}
