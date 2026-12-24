//! The command queue for one realtime session: batch order, the
//! `begin`/`delta`/`ready`/`cancelled` updates of `computer.commands`
//!, withdrawals, pointer-target loss and the
//! hold/release chains. Ported from `RealtimeCommandQueue`
//! (Sources/OpenSkydive/RealtimeEvents.swift).

use std::collections::{HashMap, HashSet};

use serde_json::{Value, json};

use super::Failure;
use super::api::{allowed_without_input, frame_policy};
use super::command::{Command, valid_id};
use super::preview::Preview;
use super::scope::{Activity, Scope};
use super::typing::Typing;
use super::value::{Object, string, unsigned};
use crate::session;

/// Distinct command IDs one session may use.
pub const COMMAND_LIMIT: usize = 65_536;
/// Commands waiting to run.
pub const PENDING_LIMIT: usize = 256;
/// Drafts shown at once.
pub const PREVIEW_LIMIT: usize = 64;

#[derive(Clone, Debug, PartialEq)]
enum Seen {
    Cancelled,
    Confirmation,
    Interrupted(Option<(String, String)>),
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
    drafted: Option<String>,
    typing: Option<Typing>,
    seen: HashMap<String, Seen>,
    review_interrupted: bool,
    last_batch: Option<u64>,
    pending: Vec<Command>,
    active: Option<String>,
    active_cancelled: bool,
    needs_new_target: bool,
    held: HashMap<String, Scope>,
}

fn allowed_while_typing(kind: &str) -> bool {
    matches!(kind, "computer.stop" | "computer.hangup" | "computer.confirm.cancel")
}

fn interruption(code: &str) -> (String, String) {
    let status = if code == "user_input" { "interrupted" } else { "skipped" };
    (status.to_owned(), code.to_owned())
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

    pub fn draft(&self) -> Option<Value> {
        let waiting = |id: &String| self.active.as_ref() == Some(id) || self.pending.iter().any(|c| c.id == *id);
        if let Some(id) = self.drafted.as_ref().filter(|id| waiting(id)) {
            return Some(json!({"id": id, "fields": null}));
        }
        let preview = self.previews.iter().find(|preview| preview.is_ink())?;
        let free = self.active.is_none() && self.pending.is_empty();
        Some(json!({"id": preview.id, "fields": preview.draft().filter(|_| free)}))
    }

    pub fn clear_previews(&mut self) {
        self.previews.clear();
    }

    pub fn suspend_previews(&mut self) {
        self.previews.retain(Preview::is_ink);
    }

    pub fn keep_previews(&mut self, permitted: impl Fn(Scope) -> bool) {
        self.previews.retain(|preview| permitted(preview.scope()));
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

    pub fn is_settled(&self) -> bool {
        self.pending.is_empty() && self.typing.is_none()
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
                if self.is_typing(id) {
                    continue;
                }
                if self.typing.is_none()
                    && !self.seen.contains_key(id)
                    && !self.previews.iter().any(|p| p.id == id)
                    && !withdrawals.contains(id)
                    && let Some(command) = Command::opening_text(update)
                    && allowing(&command)
                {
                    self.typing = Some(Typing::new(command));
                    self.type_more(update)?;
                    continue;
                }
                if !self.seen.contains_key(id)
                    && self.previews.len() < PREVIEW_LIMIT
                    && !self.previews.iter().any(|p| p.id == id)
                    && let Some(preview) = Preview::begin(id, update)
                {
                    if preview.is_ink() {
                        let opening = Command::opening_ink(update).filter(|command| command.capture_ntp.is_some());
                        if !opening.is_some_and(|command| allowing(&command)) {
                            continue;
                        }
                        if self.previews.iter().any(Preview::is_ink) {
                            return Err(Failure::OverlappingInk);
                        }
                    }
                    self.previews.push(preview);
                }
                continue;
            }
            if operation == "delta" {
                if self.is_typing(id) {
                    self.type_more(update)?;
                    continue;
                }
                if let Some(index) = self.previews.iter().position(|p| p.id == id)
                    && !self.previews[index].append(update)
                {
                    self.previews.remove(index);
                }
                continue;
            }
            if let Some(index) = self.previews.iter().position(|p| p.id == id)
                && self.previews.remove(index).is_ink()
            {
                self.drafted = Some(id.to_owned());
            }
            if operation == "cancelled" {
                if self.is_typing(id) {
                    self.typing = None;
                }
                self.seen.entry(id.to_owned()).or_insert(Seen::Cancelled);
                while let Some(index) = self.pending.iter().position(|c| c.id == id) {
                    let removed = self.pending.remove(index);
                    if self.discard(&removed, index, &mut skipped)? {
                        invalidate = true;
                    }
                }
                if self.held.contains_key(id) {
                    invalidate = true;
                }
                if self.active.as_deref() == Some(id) && !self.active_cancelled {
                    self.active_cancelled = true;
                    cancelled = true;
                }
                continue;
            }
            let command = Command::from_update(update);
            if let Some(typing) = self.typing.take_if(|typing| typing.id() == id) {
                let command = command.ok_or(Failure::IncompleteCommand)?;
                self.seen.insert(id.to_owned(), Seen::Other);
                match typing.finish(&command) {
                    Some(rest) => self.type_text(rest)?,
                    None => skipped.push(command.stopped("failed", "invalid_command")),
                }
                continue;
            }
            let confirmation = command.as_ref().is_some_and(|c| c.is("computer.confirm"));
            if let Some(previous) = self.seen.get(id).cloned() {
                if confirmation && previous != Seen::Confirmation {
                    return Err(self.stop_for_review());
                }
                if let Seen::Interrupted(result) = &previous
                    && let Some(command) = command
                {
                    self.seen.insert(id.to_owned(), Seen::Other);
                    let (skip_status, skip_code) = result.clone().unzip();
                    skipped.push(Command { skip_status, skip_code, ..command });
                    continue;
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
            if self.typing.is_some() && !allowed_while_typing(&command.kind) && (confirmation || !withdrawals.contains(id)) {
                return Err(if confirmation { self.stop_for_review() } else { Failure::IncompleteCommand });
            }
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

    fn is_typing(&self, id: &str) -> bool {
        self.typing.as_ref().is_some_and(|typing| typing.id() == id)
    }

    fn type_more(&mut self, update: &Object) -> Result<(), Failure> {
        let Some(typing) = &mut self.typing else { return Ok(()) };
        match typing.append(update)? {
            Some(piece) => self.type_text(piece),
            None => Ok(()),
        }
    }

    fn type_text(&mut self, piece: Command) -> Result<(), Failure> {
        if let Some(last) = self.pending.last_mut().filter(|last| last.partial && last.id == piece.id) {
            let parts = [&*last, &piece].map(|part| string(part.fields.get("text")).unwrap_or_default());
            *last = piece.typing(&parts.concat(), piece.partial);
            return Ok(());
        }
        if self.pending.len() >= PENDING_LIMIT {
            return Err(Failure::TooManyPending);
        }
        self.pending.push(piece);
        Ok(())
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
        self.typing = None;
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
            self.held.insert(command.id.clone(), Scope::of(&command.kind));
        } else if command.is("computer.release") {
            self.held.clear();
        }
        self.active = Some(command.id.clone());
        Some(command)
    }

    pub fn interrupt_typing(&mut self, id: &str, status: &str, code: &str) -> Vec<Command> {
        if self.typing.take_if(|typing| typing.id() == id).is_some()
            || self.seen.get(id) == Some(&Seen::Interrupted(None))
        {
            self.seen.insert(id.to_owned(), Seen::Interrupted(Some((status.to_owned(), code.to_owned()))));
        }
        self.pending.extract_if(.., |command| command.id == id).filter(|command| !command.partial).collect()
    }

    pub fn end_active(&mut self) {
        self.active = None;
        self.active_cancelled = false;
    }

    /// Empties the queue and returns what was pending. Drafts on screen are
    /// withdrawn, so their late `ready` is ignored.
    pub fn drain(&mut self) -> Vec<Command> {
        self.drain_with(None)
    }

    pub fn yield_to(&mut self, activity: Activity, code: &str) -> Vec<Command> {
        let mut broken = false;
        let (dropped, kept): (Vec<_>, Vec<_>) = std::mem::take(&mut self.pending).into_iter().partition(|command| {
            let scope = Scope::of(&command.kind);
            let conflict = activity.conflicts(scope) && !allowed_without_input(&command.kind);
            broken |= conflict;
            conflict || broken && scope != Scope::Drawing && !allowed_without_input(&command.kind)
        });
        self.pending = kept;
        self.review_interrupted |= dropped.iter().any(|command| command.is("computer.confirm"));
        let yields = |scope: Scope| activity.conflicts(scope) || broken && scope.is_input();
        let seen = &mut self.seen;
        self.previews.retain(|preview| {
            let keep = !yields(preview.scope());
            if !keep && seen.len() < COMMAND_LIMIT {
                seen.insert(preview.id.clone(), Seen::Cancelled);
            }
            keep
        });
        if yields(Scope::Keyboard)
            && let Some(typing) = self.typing.take()
        {
            self.seen.insert(typing.id().to_owned(), Seen::Interrupted(Some(interruption(code))));
        }
        self.held.retain(|_, scope| *scope == Scope::Keyboard && !activity.releases_keys());
        self.unfinished(dropped, Some(code))
    }

    pub fn drain_with(&mut self, code: Option<&str>) -> Vec<Command> {
        if self.pending.iter().any(|c| c.is("computer.confirm")) {
            self.review_interrupted = true;
        }
        for preview in &self.previews {
            if self.seen.len() < COMMAND_LIMIT {
                self.seen.insert(preview.id.clone(), Seen::Cancelled);
            }
        }
        if let Some(typing) = self.typing.take() {
            self.seen.insert(typing.id().to_owned(), Seen::Interrupted(code.map(interruption)));
        }
        self.held.clear();
        self.previews.clear();
        let dropped = std::mem::take(&mut self.pending);
        self.unfinished(dropped, code)
    }

    fn unfinished(&self, dropped: Vec<Command>, code: Option<&str>) -> Vec<Command> {
        let whole = dropped.into_iter().filter(|command| !command.partial);
        whole
            .map(|command| match code {
                Some("user_input") if self.active.as_ref() == Some(&command.id) => {
                    let (status, code) = interruption("user_input");
                    command.stopped(&status, &code)
                }
                _ => command,
            })
            .collect()
    }

    pub(super) fn drain_needing_frame(&mut self) -> Vec<Command> {
        let pending = self.drain_with(Some("stale_context"));
        if self.review_interrupted {
            return pending;
        }
        let (dropped, kept) = pending.into_iter().partition(|command| frame_policy(&command.kind).needs_frame);
        self.pending = kept;
        dropped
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
