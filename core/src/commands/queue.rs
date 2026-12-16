//! The command queue for one realtime session: batch order, the
//! `begin`/`delta`/`ready`/`cancelled` updates of `computer.commands`
//!, withdrawals, pointer-target loss and the
//! hold/release chains. Ported from `RealtimeCommandQueue`
//! (Sources/OpenSkydive/RealtimeEvents.swift).

use std::collections::{HashMap, HashSet};

use super::Failure;
use super::command::{Command, valid_id};
use super::preview::Preview;
use super::value::{Object, string, unsigned};
use crate::session;

/// Distinct command IDs one session may use.
pub const COMMAND_LIMIT: usize = 65_536;
/// Commands waiting to run.
pub const PENDING_LIMIT: usize = 256;
/// Drafts shown at once.
pub const PREVIEW_LIMIT: usize = 64;

#[derive(Clone, Copy, Debug, PartialEq)]
enum Seen {
    Cancelled,
    Confirmation,
    Other,
}

/// What one batch changed for the host.
#[derive(Debug, Default, PartialEq)]
pub struct Change {
    /// The running command was withdrawn: stop it.
    pub cancel_active: bool,
    pub cancel_inspection: bool,
    /// Held keys, drags and the pointer target are no longer valid.
    pub invalidate_pointer: bool,
    /// Commands dropped without running; the host reports them as skipped.
    pub skipped: Vec<Command>,
}

#[derive(Default)]
pub struct Queue {
    previews: Vec<Preview>,
    seen: HashMap<String, Seen>,
    review_interrupted: bool,
    last_batch: Option<u64>,
    pending: Vec<Command>,
    active: Option<String>,
    active_cancelled: bool,
    needs_new_target: bool,
    held: HashSet<String>,
}

fn is_hold(command: &Command) -> bool {
    command.is("computer.hold") || command.is("computer.drag")
}

impl Queue {
    pub fn previews(&self) -> &[Preview] {
        &self.previews
    }

    pub fn preview_label(&self) -> Option<&'static str> {
        if self.previews.is_empty() {
            None
        } else if self.previews.iter().any(|p| !p.is_ink()) {
            Some("Preparing text")
        } else {
            Some("Preparing drawing")
        }
    }

    pub fn clear_previews(&mut self) {
        self.previews.clear();
    }

    pub fn review_interrupted(&self) -> bool {
        self.review_interrupted
    }

    pub fn active(&self) -> Option<&str> {
        self.active.as_deref()
    }

    pub fn is_empty(&self) -> bool {
        self.pending.is_empty()
    }

    pub fn has_stop(&self) -> bool {
        self.pending.iter().any(|c| c.is("computer.stop") || c.is("computer.hangup"))
    }

    /// Whether to apply the batch numbered `raw`: the first batch and the
    /// next one apply, repeats and older ones are ignored, a gap fails.
    pub fn accept_batch(&mut self, raw: Option<&serde_json::Value>) -> Result<bool, Failure> {
        let value = unsigned(raw).ok_or(Failure::InvalidBatch)?;
        match session::batch(self.last_batch, value) {
            0 => Ok(false),
            1 => {
                self.last_batch = Some(value);
                Ok(true)
            }
            _ => Err(Failure::MissingBatch),
        }
    }

    /// Applies one batch of updates. `allowing` decides, in order, whether a
    /// new ready command may run; refused commands are skipped. Any failure
    /// drains the queue.
    pub fn apply(&mut self, updates: &[Object], allowing: impl FnMut(&Command) -> bool) -> Result<Change, Failure> {
        self.apply_with_inspection(updates, None, allowing)
    }

    pub(super) fn apply_with_inspection(
        &mut self,
        updates: &[Object],
        inspection: Option<&str>,
        allowing: impl FnMut(&Command) -> bool,
    ) -> Result<Change, Failure> {
        if self.review_interrupted {
            return Err(self.stop_for_review());
        }
        let result = self.apply_updates(updates, inspection, allowing);
        if result.is_err() {
            self.drain();
        }
        result
    }

    fn apply_updates(
        &mut self,
        updates: &[Object],
        inspection: Option<&str>,
        mut allowing: impl FnMut(&Command) -> bool,
    ) -> Result<Change, Failure> {
        let withdrawals: HashSet<&str> = updates
            .iter()
            .filter(|u| string(u.get("op")) == Some("cancelled"))
            .filter_map(|u| string(u.get("command_id")))
            .collect();
        let mut cancelled = false;
        let mut invalidate = false;
        let mut skipped = Vec::new();
        for update in updates {
            let Some(operation) = string(update.get("op")) else { continue };
            if !matches!(operation, "begin" | "delta" | "ready" | "cancelled") {
                continue;
            }
            let id = string(update.get("command_id")).filter(|id| valid_id(id)).ok_or(Failure::InvalidCommandId)?;
            if self.seen.len() >= COMMAND_LIMIT && !self.seen.contains_key(id) {
                return Err(Failure::CommandLimit);
            }
            if operation == "begin" {
                if !self.seen.contains_key(id)
                    && self.previews.len() < PREVIEW_LIMIT
                    && !self.previews.iter().any(|p| p.id == id)
                    && let Some(preview) = Preview::begin(id, update)
                {
                    self.previews.push(preview);
                }
                continue;
            }
            if operation == "delta" {
                if let Some(index) = self.previews.iter().position(|p| p.id == id)
                    && !self.previews[index].append(update)
                {
                    self.previews.remove(index);
                }
                continue;
            }
            self.previews.retain(|p| p.id != id);
            if operation == "cancelled" {
                self.seen.entry(id.to_owned()).or_insert(Seen::Cancelled);
                if let Some(index) = self.pending.iter().position(|c| c.id == id) {
                    let removed = self.pending.remove(index);
                    if self.discard(&removed, index, &mut skipped)? {
                        invalidate = true;
                    }
                }
                if self.held.contains(id) {
                    invalidate = true;
                }
                if self.active.as_deref() == Some(id) && !self.active_cancelled {
                    self.active_cancelled = true;
                    cancelled = true;
                }
                continue;
            }
            let command = Command::from_update(update);
            let confirmation = command.as_ref().is_some_and(|c| c.is("computer.confirm"));
            if let Some(&previous) = self.seen.get(id) {
                if confirmation && previous != Seen::Confirmation {
                    return Err(self.stop_for_review());
                }
                if previous == Seen::Cancelled
                    && let Some(command) = command
                {
                    self.seen.insert(id.to_owned(), Seen::Other);
                    if self.discard(&command, self.pending.len(), &mut skipped)? {
                        invalidate = true;
                    }
                }
                continue;
            }
            let command = command.ok_or(Failure::IncompleteCommand)?;
            self.seen.insert(id.to_owned(), if confirmation { Seen::Confirmation } else { Seen::Other });
            let withdrawn = withdrawals.contains(id);
            if confirmation && command.invalid_capture {
                return Err(self.stop_for_review());
            }
            if withdrawn || (self.needs_new_target && command.uses_pointer_target()) || !allowing(&command) {
                if self.discard(&command, self.pending.len(), &mut skipped)? {
                    invalidate = true;
                }
                if !withdrawn {
                    skipped.push(command);
                }
                continue;
            }
            if self.pending.len() >= PENDING_LIMIT {
                if confirmation {
                    return Err(self.stop_for_review());
                }
                return Err(Failure::TooManyPending);
            }
            if command.sets_pointer_target() {
                self.needs_new_target = false;
            }
            self.pending.push(command);
        }
        if invalidate || cancelled {
            self.held.clear();
        }
        skipped.retain(|c| !withdrawals.contains(c.id.as_str()));
        Ok(Change {
            cancel_active: cancelled,
            cancel_inspection: inspection.is_some_and(|id| withdrawals.contains(id)),
            invalidate_pointer: invalidate || cancelled,
            skipped,
        })
    }

    /// Removes what depended on a dropped command. True when held input or
    /// the pointer target is no longer valid.
    fn discard(&mut self, command: &Command, index: usize, skipped: &mut Vec<Command>) -> Result<bool, Failure> {
        match command.kind.as_str() {
            "computer.confirm" => Err(self.stop_for_review()),
            "computer.move" => {
                self.lose_target(index, skipped);
                Ok(true)
            }
            "computer.release" => {
                let prefix = &self.pending[..index];
                let boundary = prefix.iter().rposition(|c| c.is("computer.release"));
                let start = boundary.map_or(0, |b| b + 1);
                let already_held = boundary.is_none() && !self.held.is_empty();
                let first = if already_held { Some(0) } else { prefix[start..].iter().position(is_hold).map(|i| i + start) };
                let Some(first) = first else { return Ok(false) };
                let mut removed_move = false;
                let mut offset = first;
                for _ in first..index {
                    match self.pending[offset].kind.as_str() {
                        "computer.confirm" => return Err(self.stop_for_review()),
                        "computer.move" => removed_move = true,
                        "computer.hold" | "computer.drag" | "computer.click" | "computer.press" | "computer.scroll" => {}
                        _ => {
                            offset += 1;
                            continue;
                        }
                    }
                    skipped.push(self.pending.remove(offset));
                }
                if removed_move {
                    self.lose_target(first, skipped);
                }
                Ok(true)
            }
            _ => Ok(false),
        }
    }

    /// The pointer target was lost at `index`: later commands that need it
    /// are skipped until one sets a new target.
    fn lose_target(&mut self, index: usize, skipped: &mut Vec<Command>) {
        let index = index.min(self.pending.len());
        if !self.pending[..index].iter().any(Command::sets_pointer_target) {
            return;
        }
        self.needs_new_target = true;
        let mut cursor = index;
        while cursor < self.pending.len() {
            let command = &self.pending[cursor];
            if command.sets_pointer_target() {
                self.needs_new_target = false;
                break;
            }
            if command.uses_pointer_target() {
                skipped.push(self.pending.remove(cursor));
            } else {
                cursor += 1;
            }
        }
    }

    /// A confirmation became invalid: nothing else in this session may run.
    fn stop_for_review(&mut self) -> Failure {
        self.review_interrupted = true;
        self.pending.clear();
        self.clear_previews();
        Failure::ReviewStopped
    }

    pub fn take_review_cancellation(&mut self) -> Option<Command> {
        let index = self.pending.iter().position(|c| c.is("computer.confirm.cancel"))?;
        Some(self.pending.remove(index))
    }

    pub fn start_next(&mut self) -> Option<Command> {
        if self.active.is_some() || self.pending.is_empty() {
            return None;
        }
        let command = self.pending.remove(0);
        if is_hold(&command) {
            self.held.insert(command.id.clone());
        } else if command.is("computer.release") {
            self.held.clear();
        }
        self.active = Some(command.id.clone());
        Some(command)
    }

    pub fn end_active(&mut self) {
        self.active = None;
        self.active_cancelled = false;
    }

    /// Empties the queue and returns what was pending. Drafts on screen are
    /// withdrawn, so their late `ready` is ignored.
    pub fn drain(&mut self) -> Vec<Command> {
        if self.pending.iter().any(|c| c.is("computer.confirm")) {
            self.review_interrupted = true;
        }
        for preview in &self.previews {
            if self.seen.len() < COMMAND_LIMIT {
                self.seen.insert(preview.id.clone(), Seen::Cancelled);
            }
        }
        self.held.clear();
        self.previews.clear();
        std::mem::take(&mut self.pending)
    }
}

#[cfg(test)]
mod tests {
    use serde_json::{Value, json};

    use super::*;

    fn update(value: Value) -> Object {
        value.as_object().unwrap().clone()
    }

    fn review(id: &str, kind: &str) -> Object {
        update(json!({"op": "ready", "command_id": id, "command": {"type": format!("computer.{kind}")}}))
    }

    fn cancel(id: &str) -> Object {
        update(json!({"op": "cancelled", "command_id": id}))
    }

    fn ids(commands: &[Command]) -> Vec<&str> {
        commands.iter().map(|c| c.id.as_str()).collect()
    }

    /// The review-cancellation half of `RealtimePreview.probe`
    /// (RealtimePreview.swift:345–368): a refused `confirm.cancel` is
    /// skipped, withdrawn ones vanish, and cancellations are taken in order
    /// ahead of the queue while the review stays active.
    #[test]
    fn review_cancellations_in_order() {
        let mut queue = Queue::default();
        let first = review("first", "confirm.cancel");
        let second = review("second", "confirm.cancel");
        queue.apply(&[review("review", "confirm"), review("before", "text")], |_| true).unwrap();
        assert_eq!(queue.start_next().map(|c| c.id), Some("review".into()));
        assert!(queue.take_review_cancellation().is_none());
        let updates = [
            review("blocked", "confirm.cancel"),
            review("revoked", "confirm.cancel"),
            cancel("revoked"),
            first.clone(),
            review("between", "text"),
            second.clone(),
            review("after", "text"),
        ];
        let change = queue.apply(&updates, |c| c.id != "blocked").unwrap();
        assert_eq!(ids(&change.skipped), ["blocked"]);
        assert!(!change.cancel_active && !change.invalidate_pointer);
        assert_eq!(queue.take_review_cancellation().map(|c| c.id), Some("first".into()));
        assert_eq!(queue.active(), Some("review"));
        assert!(queue.start_next().is_none());
        assert_eq!(queue.take_review_cancellation().map(|c| c.id), Some("second".into()));
        queue.apply(&[first, second], |_| true).unwrap();
        assert!(queue.take_review_cancellation().is_none());
        assert_eq!(queue.active(), Some("review"));
        queue.end_active();
        assert_eq!(queue.start_next().map(|c| c.id), Some("before".into()));
        queue.end_active();
        assert_eq!(ids(&queue.drain()), ["between", "after"]);
        queue.apply(&[review("ordinary", "text"), review("normal", "confirm.cancel")], |_| true).unwrap();
        assert_eq!(queue.start_next().map(|c| c.id), Some("ordinary".into()));
        queue.end_active();
        assert_eq!(queue.start_next().map(|c| c.id), Some("normal".into()));
        assert!(queue.is_empty());
    }

    /// A refused confirmation stops the session before later commands are
    /// consulted (RealtimePreview.swift:375–392, `reachedTail`).
    #[test]
    fn refused_confirmation_never_consults_the_tail() {
        let mut queue = Queue::default();
        let mut reached = false;
        let result = queue.apply(&[review("gate", "confirm"), review("tail", "click")], |c| {
            reached |= c.id == "tail";
            c.kind != "computer.confirm"
        });
        assert_eq!(result, Err(Failure::ReviewStopped));
        assert!(!reached && queue.review_interrupted());
    }
}
