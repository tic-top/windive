//! Session history and memory state machine. Swift: `RealtimeHistory`
//! (RealtimeHistory.swift:5-718) plus `ItemStore` and `RealtimeArchive`.
//!
//! The host feeds every server event to [`History::receive`] and sends back
//! the replies it returns. Events and replies are JSON values; the wall clock
//! (Unix seconds) is passed in; nothing here does I/O.
//!
//! What it tracks:
//! - the task roster (`memory.update`, direct or in base64 chunks, digested
//!   with SHA-256 so a retried update is recognised),
//! - a checkpoint that lets the next session resume the same server history
//!   ([`Continuation`]), including stored items when the user opted in,
//! - paging stored items back on `memory.history.request`,
//! - attachment transfers announced by an update,
//! - the last few prompts the user sent, kept only on this device.

pub mod api;
mod archive;
mod drafts;
pub mod fixture;
mod items;
pub mod json;
mod session;
pub mod transfer;

use std::collections::{BTreeMap, BTreeSet};

use serde_json::{json, Value};
use sha2::{Digest, Sha256};

pub use drafts::{Drafts, Ticket};
pub use items::ItemStore;
pub use session::{make_pages, valid_item, valid_item_id, Session, UserText, ARCHIVE_BYTES, CHUNK_BYTES, PAGE_BYTES};
pub use transfer::sha256_hex;

use json::{self as j, Object};
use transfer::{Download, Pages, Updates};

/// Swift `RealtimeHistory.Failure` (without the test-only `probeFailed`), plus
/// `UnsupportedCommand` for task commands Swift rejects with
/// `RealtimeCommand.unsupported`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Failure {
    SessionMismatch,
    InvalidArchive,
    InvalidRequest,
    InvalidUpdate,
    InvalidAttachment,
    Unavailable,
    UnsupportedCommand,
}

impl Failure {
    /// The Swift case name, used by the shared fixtures.
    pub fn name(self) -> &'static str {
        match self {
            Self::SessionMismatch => "sessionMismatch",
            Self::InvalidArchive => "invalidArchive",
            Self::InvalidRequest => "invalidRequest",
            Self::InvalidUpdate => "invalidUpdate",
            Self::InvalidAttachment => "invalidAttachment",
            Self::Unavailable => "unavailable",
            Self::UnsupportedCommand => "unsupportedCommand",
        }
    }
}

impl std::fmt::Display for Failure {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.name())
    }
}

impl std::error::Error for Failure {}

#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct TaskSummary {
    pub id: i64,
    pub title: String,
    pub state: String,
}

impl TaskSummary {
    fn new(id: i64, title: &str, state: &str) -> Self {
        Self { id, title: title.to_owned(), state: state.to_owned() }
    }
}

/// Account and endpoint a history belongs to; continuations only resume for
/// the same pair. Compared byte for byte (no Unicode normalisation).
#[derive(Clone, Debug, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub(crate) struct Scope {
    #[serde(with = "json::bytes")]
    account: Vec<u8>,
    #[serde(with = "json::bytes")]
    target: Vec<u8>,
}

impl Scope {
    pub(crate) fn new(account: Option<&str>, target: &str) -> Option<Self> {
        let account = account.filter(|a| j::plain_token(a))?;
        j::plain_token(target)
            .then(|| Self { account: account.as_bytes().to_vec(), target: target.as_bytes().to_vec() })
    }
}

/// Prompts the user sent in one session, newest last, at most 10.
#[derive(Clone, Debug, PartialEq, serde::Serialize, serde::Deserialize)]
pub struct LocalSnapshot {
    session_id: String,
    texts: Vec<String>,
    scope: Option<Scope>,
}

impl LocalSnapshot {
    pub fn session_id(&self) -> &str {
        &self.session_id
    }

    pub fn texts(&self) -> &[String] {
        &self.texts
    }
}

#[derive(Clone, Debug, PartialEq, serde::Serialize, serde::Deserialize)]
struct Receipt {
    id: String,
    digest: [u8; 32],
    next_task_id: Option<i64>,
}

#[derive(Clone, Debug, PartialEq, serde::Serialize, serde::Deserialize)]
struct Checkpoint {
    session: Session,
    revision: i64,
    receipt: Option<Receipt>,
    has_task_roster: bool,
    items: Option<ItemStore>,
}

/// What one session hands to the next: local prompts and task notes, and a
/// checkpoint when the server history can be resumed.
/// Serialises to an opaque JSON blob the hosts hold and hand back (see `api`).
#[derive(Clone, Debug, serde::Serialize, serde::Deserialize)]
pub struct Continuation {
    owner: Scope,
    snapshot: LocalSnapshot,
    summaries: BTreeMap<i64, TaskSummary>,
    checkpoint: Option<Checkpoint>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    exit_kind: Option<String>,
}

impl Continuation {
    pub fn can_resume_remotely(&self) -> bool {
        self.checkpoint.is_some()
    }

    pub fn has_task_notes(&self) -> bool {
        !self.summaries.is_empty()
    }

    pub fn history_item_count(&self) -> usize {
        self.checkpoint.as_ref().and_then(|c| c.items.as_ref()).map_or(0, ItemStore::count)
    }

    pub fn snapshot(&self) -> &LocalSnapshot {
        &self.snapshot
    }

    pub fn task_summaries(&self) -> Vec<TaskSummary> {
        self.summaries.values().cloned().collect()
    }

    pub fn exit_kind(&self) -> Option<&str> {
        parse_exit_kind(self.exit_kind.as_deref()).ok().flatten()
    }

    /// Fields to add to the session offer: `history` and `state_checkpoint`
    /// when resuming, empty otherwise.
    pub fn session_fields(&self, account: Option<&str>, target: &str) -> Result<Value, Failure> {
        if Scope::new(account, target).as_ref() != Some(&self.owner) {
            return Err(Failure::SessionMismatch);
        }
        let Some(checkpoint) = &self.checkpoint else { return Ok(json!({})) };
        checkpoint.session.checkpoint_fields(checkpoint.revision, checkpoint.receipt.as_ref().map(|r| r.id.as_str()))
    }
}

#[derive(Debug)]
struct Restore {
    session_id: String,
    history: Session,
    pages: Pages,
    expires_at: f64,
    superseded: bool,
}

impl Restore {
    fn new(session_id: &str, history: Session, revision: i64, pages: Vec<Vec<u8>>, expires_at: f64) -> Self {
        Self { session_id: session_id.to_owned(), history, pages: Pages::new(revision, pages), expires_at, superseded: false }
    }
}

#[derive(Clone, Debug)]
struct TaskChanges {
    receipt: Receipt,
    base: i64,
    changed: BTreeSet<i64>,
    visible: BTreeMap<i64, TaskSummary>,
    checkpoint_eligible: bool,
    items: Option<ItemStore>,
}

/// Transfer ids for attachment requests: UUID-shaped, from a seeded
/// splitmix64 so the core stays deterministic. Hosts seed it from their RNG
/// with [`History::seed_transfer_ids`].
#[derive(Clone, Debug)]
struct TransferIds(u64);

impl TransferIds {
    fn next_u64(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let mut z = self.0;
        z = (z ^ (z >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        z ^ (z >> 31)
    }

    fn next(&mut self) -> String {
        let high = self.next_u64();
        let low = self.next_u64();
        let bits =
            (u128::from(high) << 64 | u128::from(low)) & !(0xf000 << 64) & !(0xc << 60) | (0x4000 << 64) | (0x8 << 60);
        let hex = format!("{bits:032X}");
        format!("{}-{}-{}-{}-{}", &hex[..8], &hex[8..12], &hex[12..16], &hex[16..20], &hex[20..])
    }
}

const TASK_STATES: [&str; 3] = ["active", "queued", "done"];

pub struct History {
    restore: Option<Restore>,
    owner: Option<Scope>,
    expected_session_id: Option<String>,
    continuation: Option<Continuation>,
    continuation_invalidated: bool,
    retain_history_items: bool,
    checkpoint: Option<Checkpoint>,
    confirmed_tasks: BTreeMap<i64, TaskSummary>,
    archive: Option<Download>,
    staged: Option<TaskChanges>,
    attachments: BTreeMap<String, Vec<u8>>,
    previous_task_summaries: Vec<TaskSummary>,
    closed: bool,
    stored: Option<BTreeMap<i64, TaskSummary>>,
    activated: BTreeSet<i64>,
    updates: Updates,
    task_revision: Option<i64>,
    last_receipt: Option<Receipt>,
    has_task_roster: bool,
    tasks: BTreeMap<i64, TaskSummary>,
    local_snapshot: Option<LocalSnapshot>,
    last_issue: Option<Failure>,
    transfer_ids: TransferIds,
}

impl Default for History {
    fn default() -> Self {
        Self {
            restore: None,
            owner: None,
            expected_session_id: None,
            continuation: None,
            continuation_invalidated: false,
            retain_history_items: false,
            checkpoint: None,
            confirmed_tasks: BTreeMap::new(),
            archive: None,
            staged: None,
            attachments: BTreeMap::new(),
            previous_task_summaries: Vec::new(),
            closed: false,
            stored: None,
            activated: BTreeSet::new(),
            updates: Updates::default(),
            task_revision: None,
            last_receipt: None,
            has_task_roster: false,
            tasks: BTreeMap::new(),
            local_snapshot: None,
            last_issue: None,
            transfer_ids: TransferIds(0),
        }
    }
}

pub(crate) fn parse_exit_kind(value: Option<&str>) -> Result<Option<&'static str>, ()> {
    match value {
        None => Ok(None),
        Some("appQuit") => Ok(Some("appQuit")),
        Some("unexpectedExit") => Ok(Some("unexpectedExit")),
        Some(_) => Err(()),
    }
}

impl History {
    /// A history that keeps nothing across sessions (no account or target).
    pub fn new() -> Self {
        Self::default()
    }

    /// A history owned by `account` at `target`, which can hand a
    /// [`Continuation`] to the next session. `retain_history_items` also keeps
    /// stored items so the next session can page them back.
    pub fn with_owner(account: Option<&str>, target: &str, retain_history_items: bool) -> Self {
        let owner = Scope::new(account, target);
        Self { retain_history_items: owner.is_some() && retain_history_items, owner, ..Self::default() }
    }

    /// The history for a session that resumes `continuation`; the server must
    /// confirm `expected_session_id`.
    pub fn resume(
        expected_session_id: &str,
        continuation: Continuation,
        account: Option<&str>,
        target: &str,
    ) -> Result<Self, Failure> {
        if expected_session_id.is_empty() || Scope::new(account, target).as_ref() != Some(&continuation.owner) {
            return Err(Failure::SessionMismatch);
        }
        let mut history = Self { owner: Some(continuation.owner.clone()), ..Self::default() };
        if let Some(saved) = &continuation.checkpoint {
            history.retain_history_items = saved.items.is_some();
            history.restore = Some(Restore::new(
                expected_session_id,
                saved.session.clone(),
                saved.revision,
                Vec::new(),
                f64::INFINITY,
            ));
        }
        history.expected_session_id = Some(expected_session_id.to_owned());
        history.continuation = Some(continuation);
        Ok(history)
    }

    /// The history for a session restoring selected user prompts from the
    /// server history `history` at `state_revision`.
    pub fn restoring(
        expected_session_id: &str,
        history: Session,
        state_revision: i64,
        selected_user_text: &[UserText],
    ) -> Result<Self, Failure> {
        history.validate_restore(state_revision)?;
        let valid = !expected_session_id.is_empty()
            && history.remaining_items == selected_user_text.len() as i64
            && selected_user_text.len() <= 4096
            && selected_user_text.iter().all(|text| text.history_id == history.id);
        if !valid {
            return Err(Failure::InvalidArchive);
        }
        let pages = session::make_pages(selected_user_text, history.number)?;
        let expires_at = selected_user_text.iter().map(|text| text.expires_at).fold(f64::INFINITY, f64::min);
        Ok(Self {
            restore: Some(Restore::new(expected_session_id, history, state_revision, pages, expires_at)),
            ..Self::default()
        })
    }

    /// Seeds the generator for attachment transfer ids; hosts pass random bits.
    pub fn seed_transfer_ids(&mut self, seed: u64) {
        self.transfer_ids = TransferIds(seed);
    }

    pub fn task_summaries(&self) -> Vec<TaskSummary> {
        self.tasks.values().cloned().collect()
    }

    pub fn previous_task_summaries(&self) -> &[TaskSummary] {
        &self.previous_task_summaries
    }

    pub fn local_snapshot(&self) -> Option<&LocalSnapshot> {
        self.local_snapshot.as_ref()
    }

    /// The problem the last event had, for events that are dropped rather
    /// than failing the session.
    pub fn last_issue(&self) -> Option<Failure> {
        self.last_issue
    }

    pub fn received_attachment_ids(&self) -> Vec<String> {
        self.attachments.keys().cloned().collect()
    }

    pub fn take_received_attachment(&mut self, id: &str) -> Option<Vec<u8>> {
        self.attachments.remove(id)
    }

    pub fn make_continuation(
        &self,
        account: Option<&str>,
        target: &str,
        now: f64,
        exit_kind: Option<&str>,
    ) -> Option<Continuation> {
        let owner = self.owner.as_ref()?;
        if self.stored.is_some() || self.continuation_invalidated || Scope::new(account, target).as_ref() != Some(owner) {
            return None;
        }
        let snapshot = self.local_snapshot.as_ref()?;
        let mut saved = if !self.updates.waiting() && self.staged.is_none() { self.checkpoint.clone() } else { None };
        if let Some(items) = saved.as_mut().and_then(|s| s.items.as_mut()) {
            items.prune(now);
        }
        if saved.is_none() && snapshot.texts.is_empty() && self.tasks.is_empty() {
            return None;
        }
        Some(Continuation {
            owner: owner.clone(),
            snapshot: snapshot.clone(),
            summaries: if saved.is_none() { self.tasks.clone() } else { self.confirmed_tasks.clone() },
            checkpoint: saved,
            exit_kind: exit_kind.map(str::to_owned),
        })
    }

    pub fn show_stored(&mut self, tasks: Vec<TaskSummary>) {
        let next: BTreeMap<i64, TaskSummary> = tasks.into_iter().map(|task| (task.id, task)).collect();
        let prior = self.stored.take().unwrap_or_default();
        for id in prior.keys().filter(|id| !next.contains_key(id)) {
            self.tasks.remove(id);
            self.activated.remove(id);
        }
        for (id, task) in next.iter().filter(|(id, task)| prior.get(id) != Some(task)) {
            self.tasks.insert(*id, task.clone());
        }
        self.stored = Some(next);
        self.has_task_roster = true;
    }

    pub fn leave_store(&mut self, created: Option<&Value>, forget: bool) {
        self.stored = None;
        self.has_task_roster = false;
        self.tasks.retain(|id, _| self.activated.contains(id));
        if forget {
            self.invalidate_continuation();
        }
        let session = created.and_then(|event| event.get("session")).and_then(Value::as_object);
        if let Some(session) = session
            && let Some(id) = j::string(session.get("id"))
        {
            self.matches(session, id);
        }
    }

    pub(crate) fn keep_running(&mut self, prior: &mut Self) {
        self.activated = std::mem::take(&mut prior.activated);
    }

    pub fn close(&mut self) {
        self.closed = true;
        self.restore = None;
        self.owner = None;
        self.expected_session_id = None;
        self.continuation = None;
        self.checkpoint = None;
        self.confirmed_tasks.clear();
        self.archive = None;
        self.staged = None;
        self.attachments.clear();
        self.previous_task_summaries.clear();
        self.updates = Updates::default();
        self.activated.clear();
        self.task_revision = None;
        self.last_receipt = None;
        self.has_task_roster = false;
        self.tasks.clear();
        self.local_snapshot = None;
    }

    /// Forgets prompts and stored items (the user turned history off), but
    /// keeps the task roster.
    pub fn clear_selected_text(&mut self) {
        self.retain_history_items = false;
        if let Some(checkpoint) = &mut self.checkpoint {
            checkpoint.items = None;
        }
        self.restore = match (self.local_snapshot.is_none(), self.restore.take()) {
            (true, Some(pending)) => {
                let revision = pending.pages.revision;
                Some(Restore::new(&pending.session_id, pending.history, revision, Vec::new(), f64::INFINITY))
            }
            _ => None,
        };
        if let Some(continuation) = &mut self.continuation {
            if let Some(saved) = &mut continuation.checkpoint {
                saved.items = None;
            }
            continuation.snapshot = LocalSnapshot {
                session_id: continuation.snapshot.session_id.clone(),
                texts: Vec::new(),
                scope: Some(continuation.owner.clone()),
            };
        }
        if let Some(id) = self.local_snapshot.as_ref().map(|s| s.session_id.clone()) {
            self.local_snapshot = Some(LocalSnapshot { session_id: id, texts: Vec::new(), scope: self.owner.clone() });
        }
    }

    /// Drops everything this session would hand to the next one.
    pub fn invalidate_continuation(&mut self) {
        self.continuation_invalidated = true;
        self.continuation = None;
        self.discard_update(None);
        self.last_receipt = None;
        self.attachments.clear();
        self.previous_task_summaries.clear();
        self.clear_selected_text();
    }

    pub fn record_selected_text(&mut self, text: &str, session_id: &str) -> Result<(), Failure> {
        let snapshot =
            self.local_snapshot.as_mut().filter(|s| s.session_id == session_id).ok_or(Failure::SessionMismatch)?;
        if text.is_empty() || text.len() > PAGE_BYTES {
            return Err(Failure::InvalidArchive);
        }
        snapshot.texts.retain(|existing| existing != text);
        snapshot.texts.push(text.to_owned());
        if snapshot.texts.len() > 10 {
            snapshot.texts.remove(0);
        }
        Ok(())
    }

    pub fn restore_local(&mut self, snapshot: &LocalSnapshot, from: &str, into: &str) -> Result<(), Failure> {
        let valid = !self.continuation_invalidated
            && self.owner == snapshot.scope
            && from == snapshot.session_id
            && self.local_snapshot.as_ref().is_some_and(|local| local.session_id == into && local.texts.is_empty());
        if !valid {
            return Err(Failure::SessionMismatch);
        }
        self.local_snapshot = Some(LocalSnapshot {
            session_id: into.to_owned(),
            texts: snapshot.texts.clone(),
            scope: self.owner.clone(),
        });
        Ok(())
    }

    /// Applies a `computer.task.*` command (`kind`) for `task_id`. Returns true
    /// when it finished or dismissed the last active task.
    pub fn apply_task(&mut self, kind: &str, task_id: Option<&Value>) -> Result<bool, Failure> {
        let id = j::integer(task_id).filter(|&id| id > 0).ok_or(Failure::UnsupportedCommand)?;
        if self.local_snapshot.is_none() {
            return Ok(false);
        }
        let current = self.tasks.get(&id).cloned();
        match kind {
            "computer.task.activate" => {
                self.activated.insert(id);
                if current.is_some() || (!self.has_task_roster && self.tasks.len() < 1024) {
                    let title = current.as_ref().map_or_else(|| format!("Task {id}"), |c| c.title.clone());
                    self.tasks.insert(id, TaskSummary::new(id, &title, "active"));
                }
                return Ok(false);
            }
            "computer.task.dismiss" => {
                self.tasks.remove(&id);
            }
            "computer.task.finish" => {
                if let Some(current) = &current {
                    self.tasks.insert(id, TaskSummary::new(id, &current.title, "done"));
                }
            }
            _ => return Err(Failure::UnsupportedCommand),
        }
        let activated = self.activated.remove(&id);
        let ended = match current {
            Some(task) => activated || task.state == "active",
            None => activated && kind == "computer.task.finish",
        };
        let running = |id: &i64| self.tasks.get(id).is_none_or(|task| task.state != "done" && task.state != "paused");
        Ok(ended && !self.activated.iter().any(running))
    }

    /// Handles one server event and returns the replies to send, in order.
    ///
    /// `Err` means the event is a protocol violation the caller must surface
    /// (`session.created` mismatches close the history). Dropped events
    /// return `Ok(vec![])` and set [`last_issue`](Self::last_issue).
    pub fn receive(&mut self, event: &Value, now: f64) -> Result<Vec<Value>, Failure> {
        self.receive_checked(event, now, None)
    }

    fn receive_checked(&mut self, event: &Value, now: f64, expected: Option<&Value>) -> Result<Vec<Value>, Failure> {
        let Some(event) = event.as_object() else { return Ok(Vec::new()) };
        if self.closed {
            return Ok(Vec::new());
        }
        let Some(kind) = j::string(event.get("type")) else { return Ok(Vec::new()) };
        self.last_issue = None;
        if self.stored.is_some() && kind.starts_with("memory.") {
            return Ok(Vec::new());
        }
        match kind {
            "session.created" => self.created(event, now, expected)?,
            "session.closed" | "error" => self.close(),
            "memory.attachment.request" => {
                let update_ok = j::missing(event.get("update_id")) || j::identifier(event.get("update_id")).is_some();
                let keys = ["type", "event_id", "transfer_id", "attachment_id", "update_id"];
                match (j::identifier(event.get("transfer_id")), j::identifier(event.get("attachment_id"))) {
                    (Some(transfer), Some(attachment))
                        if self.local_snapshot.is_some() && update_ok && j::only(event, &keys) =>
                    {
                        return Ok(vec![transfer::unavailable(transfer, attachment)]);
                    }
                    _ => self.last_issue = Some(Failure::InvalidRequest),
                }
            }
            "memory.attachment.chunk" | "memory.attachment.unavailable" => return Ok(self.attachment(kind, event)),
            "memory.history.request" => {
                let has_pages = self.restore.as_ref().is_some_and(|r| !r.superseded && !r.pages.is_empty());
                if self.updates.waiting() || self.staged.is_some() || !has_pages {
                    self.last_issue = Some(Failure::Unavailable);
                    return Ok(Vec::new());
                }
                return self.page(event, now);
            }
            "memory.update" => {
                if self.local_snapshot.is_none() {
                    self.last_issue = Some(Failure::Unavailable);
                    return Ok(Vec::new());
                }
                let result = if self.staged.is_some() {
                    Err(Failure::InvalidUpdate)
                } else {
                    self.decode_update(event).and_then(|update| match update {
                        Some(update) => self.apply_tasks(&update, now),
                        None => Ok(Vec::new()),
                    })
                };
                match result {
                    Ok(replies) => return Ok(replies),
                    Err(failure) => self.discard_update(Some(failure)),
                }
            }
            _ => {}
        }
        Ok(Vec::new())
    }

    fn created(&mut self, event: &Object, now: f64, expected: Option<&Value>) -> Result<(), Failure> {
        let session = event.get("session").and_then(Value::as_object);
        let id = session.and_then(|session| j::session_id(session.get("id"), expected));
        let (Some(session), Some(id)) = (session, id) else {
            self.close();
            return Err(Failure::SessionMismatch);
        };
        if self.local_snapshot.is_some() || !self.matches(session, id) {
            self.close();
            return Err(Failure::SessionMismatch);
        }
        let texts = self.continuation.as_ref().map(|c| c.snapshot.texts.clone()).unwrap_or_default();
        self.local_snapshot = Some(LocalSnapshot { session_id: id.to_owned(), texts, scope: self.owner.clone() });
        self.task_revision = j::integer(session.get("state_revision"));
        if self.restore.as_ref().is_some_and(|r| r.pages.is_empty()) {
            self.restore = None;
        }
        if let Some(continuation) = self.continuation.take() {
            if let Some(mut saved) = continuation.checkpoint {
                if let Some(items) = &mut saved.items {
                    items.prune(now);
                    if items.count() > 0 {
                        let (pages, expires_at) = items.pages()?;
                        self.restore = Some(Restore::new(id, saved.session.clone(), saved.revision, pages, expires_at));
                    }
                }
                self.last_receipt = saved.receipt.clone();
                self.has_task_roster = saved.has_task_roster;
                self.checkpoint = Some(saved);
                self.tasks = continuation.summaries;
                self.confirmed_tasks = self.tasks.clone();
            } else {
                self.previous_task_summaries = continuation.summaries.into_values().collect();
            }
        }
        Ok(())
    }

    fn matches(&mut self, session: &Object, id: &str) -> bool {
        if self.expected_session_id.as_deref().is_some_and(|expected| expected != id) {
            return false;
        }
        if self.stored.is_some() {
            return true;
        }
        if j::missing(session.get("history")) {
            return self.restore.is_none();
        }
        let window = j::integer(session.get("window_index")).filter(|&w| w >= 0);
        let revision = j::integer(session.get("state_revision")).filter(|&r| r >= 0);
        let history = session.get("history").and_then(Value::as_object).and_then(Session::decode);
        let (Some(_), Some(revision), Some(history)) = (window, revision, history) else { return false };
        if let Some(restore) = &self.restore {
            return restore.session_id == id && revision == restore.pages.revision && history == restore.history;
        }
        if self.owner.is_none() || history.resume || history.remaining_items != 0 {
            return false;
        }
        let resume = Session { resume: true, ..history };
        if resume.validate_restore(revision).is_err() {
            return false;
        }
        if !self.continuation_invalidated {
            self.checkpoint = Some(Checkpoint {
                session: resume,
                revision,
                receipt: None,
                has_task_roster: false,
                items: self.retain_history_items.then(ItemStore::default),
            });
        }
        true
    }

    fn attachment(&mut self, kind: &str, event: &Object) -> Vec<Value> {
        let ready = self.staged.is_some() && self.archive.as_ref().is_some_and(|a| a.matches(event));
        if !ready {
            self.last_issue = Some(Failure::InvalidAttachment);
            return Vec::new();
        }
        if kind == "memory.attachment.unavailable" {
            self.discard_update(Some(Failure::Unavailable));
            return Vec::new();
        }
        let keys = ["type", "event_id", "transfer_id", "attachment_id", "index", "count", "data"];
        let mut archive = self.archive.take().expect("checked above");
        match archive.append(event) {
            Ok(complete) if j::only(event, &keys) => {
                if !complete || archive.waiting() {
                    let request = if complete { archive.request(self.transfer_ids.next()) } else { None };
                    self.archive = Some(archive);
                    return request.into_iter().collect();
                }
                let staged = self.staged.take().expect("checked above");
                self.commit(staged);
                if self.last_issue.is_none() {
                    self.attachments = archive.received.into_iter().collect();
                }
            }
            _ => self.discard_update(Some(Failure::InvalidAttachment)),
        }
        Vec::new()
    }

    fn supersede_restore(&mut self) {
        match &mut self.restore {
            Some(restore) if restore.pages.is_streaming() => restore.superseded = true,
            restore => *restore = None,
        }
    }

    fn discard_update(&mut self, issue: Option<Failure>) {
        if self.local_snapshot.is_some() {
            self.supersede_restore();
        }
        self.updates = Updates::default();
        self.archive = None;
        self.staged = None;
        self.checkpoint = None;
        self.confirmed_tasks.clear();
        self.last_issue = issue;
    }

    /// The complete update of a `memory.update` event: direct, or assembled
    /// from base64 chunks (`None` while chunks are still missing).
    fn decode_update(&mut self, event: &Object) -> Result<Option<Object>, Failure> {
        let invalid = Failure::InvalidUpdate;
        if !j::only(event, &["type", "event_id", "update", "chunk"])
            || event.contains_key("update") == event.contains_key("chunk")
        {
            return Err(invalid);
        }
        if let Some(chunk) = event.get("chunk") {
            let chunk = chunk.as_object().ok_or(invalid)?;
            if j::identifier(chunk.get("update_id")).is_none()
                || !j::only(chunk, &["update_id", "index", "count", "data"])
            {
                return Err(invalid);
            }
        }
        match self.updates.receive(event) {
            Ok(Some(Value::Object(update))) => Ok(Some(update)),
            Ok(None) => Ok(None),
            _ => Err(invalid),
        }
    }

    fn supports_checkpoint(update: &Object, tasks: &[&Object]) -> bool {
        let keys = [
            "update_id",
            "base_revision",
            "origin_event_id",
            "next_task_id",
            "upsert_tasks",
            "delete_task_ids",
            "upsert_files",
            "delete_file_ids",
            "upsert_items",
            "delete_item_ids",
        ];
        let empty = |key: &str| update.get(key).and_then(Value::as_array).is_some_and(Vec::is_empty);
        let Some(next) = j::integer(update.get("next_task_id")).filter(|&n| n > 0) else { return false };
        if !j::only(update, &keys) || !empty("upsert_files") || !empty("delete_file_ids") {
            return false;
        }
        tasks.iter().all(|task| {
            j::integer(task.get("id")).is_some_and(|id| id < next)
                && j::string(task.get("title")).is_some()
                && j::string(task.get("request")).is_some()
                && j::string(task.get("source")).is_some_and(|s| ["typed", "spoken_summary"].contains(&s))
                && j::string(task.get("state")).is_some_and(|s| TASK_STATES.contains(&s))
                && j::number(task.get("created")).is_some_and(f64::is_finite)
        })
    }

    fn apply_tasks(&mut self, update: &Object, now: f64) -> Result<Vec<Value>, Failure> {
        let invalid = Failure::InvalidUpdate;
        let update_id = j::identifier(update.get("update_id")).ok_or(invalid)?;
        let base = j::integer(update.get("base_revision")).filter(|&b| (0..i64::MAX).contains(&b)).ok_or(invalid)?;
        let upserts: Vec<&Object> = update
            .get("upsert_tasks")
            .and_then(Value::as_array)
            .filter(|tasks| tasks.len() <= 1024)
            .and_then(|tasks| tasks.iter().map(Value::as_object).collect())
            .ok_or(invalid)?;
        let deletions =
            update.get("delete_task_ids").and_then(Value::as_array).filter(|d| d.len() <= 1024).ok_or(invalid)?;
        let retry = self.last_receipt.as_ref().is_some_and(|r| r.id == update_id);
        if !retry && self.task_revision.is_some_and(|revision| base < revision) {
            return Ok(Vec::new());
        }
        let digest: [u8; 32] = Sha256::digest(j::canonical(&Value::Object(update.clone()))).into();
        if retry {
            return if self.last_receipt.as_ref().is_some_and(|r| r.digest == digest) {
                Ok(Vec::new())
            } else {
                Err(invalid)
            };
        }
        self.supersede_restore();
        let next = j::integer(update.get("next_task_id"));
        if update.contains_key("next_task_id") {
            let floor = self.last_receipt.as_ref().and_then(|r| r.next_task_id).unwrap_or(1);
            if next.is_none_or(|next| next < floor) {
                return Err(invalid);
            }
        }
        let mut visible = BTreeMap::new();
        let mut seen = BTreeSet::new();
        for value in deletions {
            let id = j::integer(Some(value)).filter(|&id| id > 0).ok_or(invalid)?;
            if !seen.insert(id) {
                return Err(invalid);
            }
        }
        for task in &upserts {
            let id = j::integer(task.get("id")).filter(|&id| id > 0).ok_or(invalid)?;
            let hidden = task.get("hidden").and_then(Value::as_bool);
            if next.is_some_and(|next| id >= next) || !seen.insert(id) {
                return Err(invalid);
            }
            match hidden {
                None => return Err(invalid),
                Some(true) => continue,
                Some(false) => {}
            }
            let title = j::string(task.get("title")).filter(|t| t.len() <= 4096).ok_or(invalid)?;
            let state = j::string(task.get("state")).filter(|s| TASK_STATES.contains(s)).ok_or(invalid)?;
            visible.insert(id, TaskSummary::new(id, title, state));
        }
        let items: Vec<Value> = match update.get("upsert_items") {
            None => Vec::new(),
            Some(Value::Array(items)) if items.iter().all(Value::is_object) => items.clone(),
            Some(_) => return Err(invalid),
        };
        let deleted_items: Vec<String> = match update.get("delete_item_ids") {
            None => Vec::new(),
            Some(Value::Array(ids)) => {
                ids.iter().map(|id| id.as_str().map(str::to_owned)).collect::<Option<_>>().ok_or(invalid)?
            }
            Some(_) => return Err(invalid),
        };
        let mut incoming = Download::new(update_id, archive::manifests(&items)?);
        let request = if incoming.waiting() { incoming.request(self.transfer_ids.next()) } else { None };
        let changed_items = !items.is_empty() || !deleted_items.is_empty();
        let reference_only = items.iter().any(|item| {
            j::string(item.get("kind")).is_some_and(|k| ["observation", "image_header", "system_prompt"].contains(&k))
        });
        let mut supported = self.checkpoint.as_ref().is_some_and(|c| c.revision == base)
            && !reference_only
            && request.is_none()
            && Self::supports_checkpoint(update, &upserts);
        let mut records = self.checkpoint.as_ref().and_then(|c| c.items.clone());
        if changed_items {
            match (&mut records, &self.checkpoint) {
                (Some(records), Some(checkpoint)) if supported => {
                    supported = records.apply(&items, &deleted_items, checkpoint.session.number, now).is_ok();
                }
                _ => supported = false,
            }
        }
        let receipt = Receipt {
            id: update_id.to_owned(),
            digest,
            next_task_id: next.or_else(|| self.last_receipt.as_ref().and_then(|r| r.next_task_id)),
        };
        let changes = TaskChanges {
            receipt,
            base,
            changed: seen,
            visible,
            checkpoint_eligible: supported,
            items: if supported { records } else { None },
        };
        if let Some(request) = request {
            self.archive = Some(incoming);
            self.staged = Some(changes);
            return Ok(vec![request]);
        }
        self.commit(changes);
        if changed_items && self.last_issue.is_none() {
            self.attachments.clear();
        }
        Ok(Vec::new())
    }

    fn commit(&mut self, changes: TaskChanges) {
        let continuous = self.task_revision.is_none_or(|revision| changes.base == revision);
        let mut candidate = if continuous { self.tasks.clone() } else { BTreeMap::new() };
        for id in &changes.changed {
            match changes.visible.get(id) {
                Some(task) => candidate.insert(*id, task.clone()),
                None => {
                    self.activated.remove(id);
                    candidate.remove(id)
                }
            };
        }
        if candidate.len() > 1024 {
            self.discard_update(Some(Failure::InvalidUpdate));
            return;
        }
        self.tasks = candidate;
        self.last_receipt = Some(changes.receipt.clone());
        if !changes.changed.is_empty() {
            self.has_task_roster = true;
        }
        self.task_revision = Some(changes.base + 1);
        if let Some(saved) = &self.checkpoint
            && saved.revision == changes.base
            && changes.checkpoint_eligible
        {
            for id in &changes.changed {
                match changes.visible.get(id) {
                    Some(task) => self.confirmed_tasks.insert(*id, task.clone()),
                    None => self.confirmed_tasks.remove(id),
                };
            }
            if self.confirmed_tasks.len() <= 1024 {
                self.checkpoint = Some(Checkpoint {
                    session: saved.session.clone(),
                    revision: changes.base + 1,
                    receipt: Some(changes.receipt),
                    has_task_roster: self.has_task_roster,
                    items: changes.items,
                });
                return;
            }
        }
        self.checkpoint = None;
        self.confirmed_tasks.clear();
    }

    fn page(&mut self, event: &Object, now: f64) -> Result<Vec<Value>, Failure> {
        if self.local_snapshot.is_none() {
            return Err(Failure::Unavailable);
        }
        let restore = self.restore.as_mut().ok_or(Failure::Unavailable)?;
        let keys = ["type", "event_id", "origin_revision", "page_index", "max_bytes", "stream"];
        let index = restore.pages.index(event).filter(|_| j::only(event, &keys)).ok_or(Failure::InvalidRequest)?;
        if now >= restore.expires_at {
            self.restore = None;
            return Err(Failure::Unavailable);
        }
        Ok(restore.pages.answer(event, index))
    }

    pub fn stream(&mut self) -> Result<(Vec<Value>, bool), Failure> {
        let Some(restore) = &mut self.restore else { return Ok((Vec::new(), false)) };
        let slice = restore.pages.stream().map_err(|_| Failure::Unavailable)?;
        if restore.superseded && !slice.1 {
            self.restore = None;
        }
        Ok(slice)
    }
}
