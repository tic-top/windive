use std::collections::BTreeSet;

use serde_json::{Value, json};

use super::model::{Action, Data, Pending, PendingKind};
use super::outbox::SUBMISSION_BYTES;

pub const OUTBOX: bool = true;
pub const CARRIED_BYTES: usize = 2048;
pub const CARRIED_ROWS: usize = 8;

pub struct Delivery {
    pub enabled: bool,
    connected: bool,
    carried: Option<String>,
    in_flight: Option<String>,
    sent: BTreeSet<String>,
    unsent: Vec<(String, String)>,
    dismissed: BTreeSet<String>,
}

impl Default for Delivery {
    fn default() -> Self {
        Self::new(OUTBOX)
    }
}

fn text_event(id: &str, text: &str) -> Value {
    json!({"type": "input.text.append", "event_id": id, "source": "typed", "text": text, "submission_id": id})
}

fn queue(data: &Data, kind: PendingKind) -> Vec<&Pending> {
    let mut rows: Vec<&Pending> = data.pending.values().map(|row| &row.value).filter(|row| row.kind == kind).collect();
    rows.sort_by_key(|row| row.sequence);
    rows
}

impl Delivery {
    pub fn new(enabled: bool) -> Self {
        Self { enabled, connected: false, carried: None, in_flight: None, sent: BTreeSet::new(), unsent: Vec::new(), dismissed: BTreeSet::new() }
    }

    pub fn restart(&mut self) {
        *self = Self {
            unsent: std::mem::take(&mut self.unsent),
            dismissed: std::mem::take(&mut self.dismissed),
            ..Self::new(self.enabled)
        };
    }

    fn first<'a>(&self, data: &'a Data) -> Option<&'a Pending> {
        queue(data, PendingKind::Submission)
            .into_iter()
            .find(|row| (1..=SUBMISSION_BYTES).contains(&row.payload.len()) && !self.dismissed.contains(&row.id))
    }

    pub fn submitted(&mut self, id: &str, text: &str) {
        self.dismissed.remove(id);
        if self.enabled && !self.sent.contains(id) && !self.unsent.iter().any(|(known, _)| known == id) {
            self.unsent.push((id.to_owned(), text.to_owned()));
        }
    }

    fn forget_unsent(&mut self, id: &str) {
        self.unsent.retain(|(known, _)| known != id);
    }

    pub fn dismiss(&mut self, id: &str) {
        self.forget_unsent(id);
        if self.enabled {
            self.dismissed.insert(id.to_owned());
        }
    }

    pub fn dismissed(&self) -> &BTreeSet<String> {
        &self.dismissed
    }

    pub fn unsent(&self) -> impl Iterator<Item = (&str, &str)> {
        self.unsent.iter().map(|(id, text)| (id.as_str(), text.as_str()))
    }

    pub fn take_unsent(&mut self) -> Value {
        let unsent = std::mem::take(&mut self.unsent);
        self.dismissed.extend(unsent.iter().map(|(id, _)| id.clone()));
        unsent.iter().map(|(id, text)| text_event(id, text)).collect()
    }

    fn mark_sent(&mut self, id: &str) -> bool {
        self.forget_unsent(id);
        self.sent.insert(id.to_owned())
    }

    fn waiting<'a>(&self, data: &'a Data) -> Vec<&'a Pending> {
        queue(data, PendingKind::Submission).into_iter().filter(|row| !self.dismissed.contains(&row.id)).collect()
    }

    pub fn carry(&mut self, data: &Data) -> Option<Value> {
        self.carried = None;
        if !self.enabled {
            return Some(json!([]));
        }
        let waiting = self.waiting(data);
        if waiting.len() > CARRIED_ROWS || waiting.iter().map(|row| row.payload.len()).sum::<usize>() > CARRIED_BYTES {
            return None;
        }
        let Some(row) = self.first(data) else { return Some(json!([])) };
        self.carried = Some(row.id.clone());
        Some(json!([{"type": "message", "role": "user", "submission_id": row.id,
            "content": [{"type": "input_text", "text": row.payload}]}]))
    }

    pub fn arrived(&mut self) {
        if let Some(id) = self.carried.take() {
            self.mark_sent(&id);
            self.in_flight = Some(id);
        }
    }

    pub fn connect(&mut self) {
        self.connected = self.enabled;
    }

    pub fn disconnect(&mut self) {
        self.connected = false;
    }

    pub fn has_sent(&self, id: &str) -> bool {
        self.sent.contains(id)
    }

    pub fn skip_settled(&mut self, data: &Data, id: &str) {
        if self.enabled && !data.pending.contains_key(id) {
            self.mark_sent(id);
        }
    }

    pub fn release(&mut self, id: &str) {
        self.in_flight.take_if(|current| current == id);
    }

    pub fn next(&mut self, data: &Data) -> Vec<Value> {
        if !self.connected {
            return Vec::new();
        }
        let mut events = Vec::new();
        if self.in_flight.is_none()
            && let Some(row) = self.first(data)
            && self.mark_sent(&row.id)
        {
            self.in_flight = Some(row.id.clone());
            events.push(text_event(&row.id, &row.payload));
        }
        for row in queue(data, PendingKind::Intent) {
            let Some(intent) = row.intent() else { continue };
            if self.sent.insert(row.id.clone()) {
                let kind = if intent.action == Action::Resume { "task.resume" } else { "task.dismiss" };
                events.push(json!({"type": kind, "event_id": row.id, "base_revision": data.head.revision,
                    "task_ids": intent.task_ids}));
            }
        }
        events
    }

    pub fn held(&self, data: Option<&Data>) -> Value {
        if !self.enabled {
            return Value::Null;
        }
        let waiting = data.into_iter().flat_map(|data| self.waiting(data)).map(|row| row.id.clone());
        json!(self.sent.iter().cloned().chain(waiting).collect::<BTreeSet<_>>())
    }
}
