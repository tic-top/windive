use std::collections::HashMap;

use serde_json::{Map, Value, json};

use super::{Application, Task};
use crate::{commands::checks::Receipts, ui::copy};

#[derive(Default)]
pub(super) struct Refusals {
    texts: HashMap<String, String>,
    before: Task,
}

impl Refusals {
    pub(super) fn sent(&mut self, id: &str, text: Option<&str>, task: Task, receipts: &Receipts) {
        self.texts.retain(|id, _| receipts.pending(id));
        if let Some(text) = text {
            self.texts.insert(id.to_owned(), text.to_owned());
        }
        if task != Task::Submitting {
            self.before = task;
        }
    }
}

impl Application {
    pub(super) fn receipt(&mut self, event: &Map<String, Value>) -> bool {
        let latest = event
            .get("client_event_id")
            .and_then(Value::as_str)
            .is_some_and(|id| self.commands.receipts.is_latest(id));
        if !self.commands.receipts.accept(event, false) {
            return false;
        }
        self.refusals.before = Task::Working;
        if self.task == Task::Submitting && self.commands.receipts.is_empty() {
            self.task = Task::Working;
        }
        latest
    }

    pub(super) fn refuse(&mut self, id: &str, stored: Option<&str>) -> Value {
        if self.commands.receipts.refuse(id)
            && let Some(submission) = &mut self.submission
        {
            submission.text = None;
        }
        if self.task == Task::Submitting && self.commands.receipts.is_empty() {
            self.task = self.refusals.before;
        }
        let stored = stored.filter(|_| !crate::ui::denial::is_approval(id)).map(str::to_owned);
        json!({"text": self.refusals.texts.remove(id).or(stored), "notice": copy::text("notice.requestTooLong", &[])})
    }
}
