use serde_json::{Value, json};

use super::copy;
use crate::commands::denial::{Parts, parts, shown};

pub const APPROVAL_ID: &str = "guardian-";
const VISIBLE_WIDTH: usize = 200;

pub fn is_approval(submission: &str) -> bool {
    submission.starts_with(APPROVAL_ID)
}

fn hidden(character: char) -> bool {
    character.is_control()
        || matches!(
            character as u32,
            0xAD | 0x34F
                | 0x61C
                | 0x115F..=0x1160
                | 0x17B4..=0x17B5
                | 0x180B..=0x180F
                | 0x200B..=0x200F
                | 0x2028..=0x202E
                | 0x2060..=0x206F
                | 0x2800
                | 0x3164
                | 0xFE00..=0xFE0F
                | 0xFEFF
                | 0xFFA0
                | 0xFFF0..=0xFFFB
                | 0xE0000..=0xE0FFF
        )
}

fn fully_visible(action: &str) -> bool {
    let width: usize = action.chars().map(|character| if character.is_ascii() { 1 } else { 2 }).sum();
    width <= VISIBLE_WIDTH && !action.contains(hidden) && !action.contains("    ")
}

fn marked(text: &str) -> String {
    let short = shown(text);
    if short.len() < text.len() { short + "…" } else { short }
}

pub fn notice(explanation: &str, remembers: bool, ended_resumes: bool) -> Value {
    let Parts { action, reason, other } = parts(explanation);
    let details = [action, reason, other].into_iter().flatten().map(marked);
    let text = std::iter::once(copy::text("denial.title", &[])).chain(details).collect::<Vec<_>>().join("\n");
    let approval = action
        .filter(|action| remembers && ended_resumes && fully_visible(action))
        .map(|action| copy::text("denial.approval", &[("action", json!(action))]));
    json!({
        "issue": "safetyBlocked", "message": text, "detail": approval.as_ref().map(|_| copy::text("denial.approveHint", &[])),
        "actionTitle": approval.as_ref().map(|_| copy::text("denial.approve", &[])), "approval": approval, "dismissible": true,
    })
}
