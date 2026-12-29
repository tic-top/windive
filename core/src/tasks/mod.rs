pub mod api;
mod archive;
mod delivery;
mod model;
mod mutation;
mod outbox;
mod retention;
mod rows;
mod storage;

use std::collections::BTreeSet;

use serde_json::{Value, json};

pub use archive::{Archive, Restore, deferrable, recency};
pub use model::{Action, Data, Kind, STOP_REASONS, Task, TaskState};
pub use rows::Persist;

use crate::history::json::{self as j, Object};
use crate::history::transfer::{self, Broken, Download, Updates};
use delivery::Delivery;
use model::{SessionRow, Writer};
use mutation::{Check, Mutation};

const RESUME_SECONDS: i64 = 28_800;
const RETENTION_DAYS: i64 = 30;
const ACTIVITY_SECONDS: i64 = 30;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Failure {
    BadRequest,
    InvalidStore,
    Unsettled,
    NotOpen,
    OtherWriter,
    SessionNumbersExhausted,
    CheckpointNeedsResume,
    SnapshotTooLarge,
    RevisionExhausted,
    InvalidUpdate,
    OverlappingUpdate,
    ConflictingRetry,
    InvalidRevision,
    InvalidFile,
    StaleFile,
    InvalidItem,
    StaleItem,
    UncitedItem,
    BrokenReference,
    InvalidAttachment,
    AttachmentUnavailable,
    UnknownPage,
    InvalidOperation,
    ConflictingOperation,
    RevisionMismatch,
    SessionMismatch,
}

impl Failure {
    pub fn name(self) -> &'static str {
        match self {
            Self::BadRequest => "badRequest",
            Self::InvalidStore => "invalidStore",
            Self::Unsettled => "unsettled",
            Self::NotOpen => "notOpen",
            Self::OtherWriter => "otherWriter",
            Self::SessionNumbersExhausted => "sessionNumbersExhausted",
            Self::CheckpointNeedsResume => "checkpointNeedsResume",
            Self::SnapshotTooLarge => "snapshotTooLarge",
            Self::RevisionExhausted => "revisionExhausted",
            Self::InvalidUpdate => "invalidUpdate",
            Self::OverlappingUpdate => "overlappingUpdate",
            Self::ConflictingRetry => "conflictingRetry",
            Self::InvalidRevision => "invalidRevision",
            Self::InvalidFile => "invalidFile",
            Self::StaleFile => "staleFile",
            Self::InvalidItem => "invalidItem",
            Self::StaleItem => "staleItem",
            Self::UncitedItem => "uncitedItem",
            Self::BrokenReference => "brokenReference",
            Self::InvalidAttachment => "invalidAttachment",
            Self::AttachmentUnavailable => "attachmentUnavailable",
            Self::UnknownPage => "unknownPage",
            Self::InvalidOperation => "invalidOperation",
            Self::ConflictingOperation => "conflictingOperation",
            Self::RevisionMismatch => "revisionMismatch",
            Self::SessionMismatch => "sessionMismatch",
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Outcome {
    pub value: Value,
    pub replies: Vec<Value>,
    pub persist: Option<Persist>,
}

struct Staged {
    mutation: Mutation,
    digest: String,
    download: Download,
}

struct Receipt {
    event_id: String,
    update_id: String,
    revision: i64,
}

fn updated(event_id: &str, update_id: &str, revision: i64) -> Value {
    json!({"type": "memory.updated", "event_id": event_id, "update_id": update_id, "outcome": "committed",
        "revision": revision})
}

fn rejected(event_id: &str, update_id: &str, revision: i64, reason: &str) -> Value {
    json!({"type": "memory.updated", "event_id": event_id, "update_id": update_id, "outcome": "rejected",
        "revision": revision, "reason": reason})
}

#[derive(Default)]
pub struct Store {
    data: Data,
    prior: Option<(Data, bool)>,
    stored: bool,
    epoch: Option<String>,
    session: Option<Value>,
    archive: Option<Archive>,
    retried: bool,
    updates: Updates,
    staged: Option<Staged>,
    receipt: Option<Receipt>,
    refusal: Option<Value>,
    failed: bool,
    forgotten: bool,
    delivery: Delivery,
}

impl Store {
    pub fn data(&self) -> &Data {
        &self.data
    }

    fn write<T>(&mut self, change: impl FnOnce(&mut Data) -> Result<T, Failure>) -> Result<(T, Option<Persist>), Failure> {
        self.write_blobs(Vec::new(), change)
    }

    fn write_blobs<T>(
        &mut self,
        blobs: Vec<(String, Vec<u8>)>,
        change: impl FnOnce(&mut Data) -> Result<T, Failure>,
    ) -> Result<(T, Option<Persist>), Failure> {
        if self.prior.is_some() {
            return Err(Failure::Unsettled);
        }
        let mut next = self.data.clone();
        let value = change(&mut next)?;
        let persist = rows::difference(&self.data, &next, self.stored, blobs);
        if persist.is_empty() {
            return Ok((value, None));
        }
        self.prior = Some((std::mem::replace(&mut self.data, next), self.stored));
        self.stored = true;
        Ok((value, Some(persist)))
    }

    fn owned<T>(&mut self, change: impl FnOnce(&mut Data) -> Result<T, Failure>) -> Result<(T, Option<Persist>), Failure> {
        if self.epoch.is_none() || self.epoch != self.data.head.epoch {
            return Err(Failure::NotOpen);
        }
        self.write(change)
    }

    pub fn load(&mut self, rows: &Object) -> Result<(), Failure> {
        let data = rows::load(rows)?;
        let delivery = std::mem::take(&mut self.delivery);
        *self = Self { data, stored: !rows.is_empty(), forgotten: self.forgotten, delivery, ..Self::default() };
        Ok(())
    }

    pub fn settle(&mut self, committed: bool) -> Vec<Value> {
        if let Some((data, stored)) = self.prior.take()
            && !committed
        {
            self.data = data;
            self.stored = stored;
        }
        self.failed |= !committed;
        let Some(receipt) = self.receipt.take() else { return Vec::new() };
        if !committed {
            let revision = self.data.head.revision;
            return vec![rejected(&receipt.event_id, &receipt.update_id, revision, "storage_failure")];
        }
        let mut replies = vec![updated(&receipt.event_id, &receipt.update_id, receipt.revision)];
        if self.is_open() {
            replies.extend(self.delivery.next(&self.data));
        }
        replies
    }

    pub fn awaiting(&self) -> bool {
        self.receipt.is_some()
    }

    pub fn take_refusal(&mut self) -> Vec<Value> {
        self.refusal.take().into_iter().collect()
    }

    pub fn forget(&mut self) {
        let mut delivery = std::mem::take(&mut self.delivery);
        delivery.arrived();
        delivery.disconnect();
        *self = Self { failed: true, forgotten: true, delivery, ..Self::default() };
    }

    pub fn kept(&self, fields: &Object) -> Object {
        fields.iter().filter(|(key, _)| !self.forgotten || *key == "input").map(|(key, value)| (key.clone(), value.clone())).collect()
    }

    pub fn set_outbox(&mut self, enabled: bool) {
        self.delivery.enabled = enabled;
    }

    fn is_open(&self) -> bool {
        !self.failed && self.epoch.is_some() && self.epoch == self.data.head.epoch
    }

    pub fn begin(&mut self, writer: Writer, other_alive: bool, now: f64, update: &str) -> Result<Outcome, Failure> {
        if writer.epoch.is_empty() || update.is_empty() {
            return Err(Failure::BadRequest);
        }
        if other_alive {
            return Err(Failure::OtherWriter);
        }
        let epoch = writer.epoch.clone();
        let withdraws = self.delivery.enabled;
        let ((), persist) = self.write(|data| {
            let recovering = data.head.epoch.as_ref().is_some_and(|epoch| *epoch != writer.epoch);
            let restarted = data.head.writer.as_ref().is_some_and(|last| last.process != writer.process);
            if withdraws && (recovering || restarted) {
                retention::withdraw_operations(data);
            }
            retention::begin(data, recovering, now, update)?;
            data.head.epoch = Some(writer.epoch.clone());
            data.head.writer = Some(writer);
            Ok(())
        })?;
        self.epoch = Some(epoch);
        Ok(Outcome { persist, ..Outcome::default() })
    }

    pub fn claim(&mut self, allow_resume: bool, id: &str, now: f64) -> Result<Outcome, Failure> {
        if !j::is_uuid(id) {
            return Err(Failure::BadRequest);
        }
        let now = now as i64;
        let unsent: Vec<_> = self.delivery.unsent().map(|(id, text)| (id.to_owned(), text.to_owned())).collect();
        let dismissed = self.delivery.dismissed().clone();
        let (history, persist) = self.owned(|data| {
            outbox::drop_given_up(data, &dismissed);
            for (id, text) in &unsent {
                outbox::submit(data, id, text)?;
            }
            let session = &data.head.session;
            let fresh = session.activity.is_some_and(|activity| now - RESUME_SECONDS < activity);
            if allow_resume && session.id.is_some() && fresh && data.head.dropped.is_empty() {
                return Ok(history(session, session.confirmed));
            }
            let number = session.number.checked_add(1).ok_or(Failure::SessionNumbersExhausted)?;
            data.head.dropped.clear();
            data.head.session =
                SessionRow { number, id: Some(id.to_owned()), confirmed: false, activity: Some(now) };
            Ok(history(&data.head.session, false))
        })?;
        self.session = Some(history.clone());
        self.retried = false;
        self.staged = None;
        self.updates = Updates::default();
        self.delivery.restart();
        Ok(Outcome { value: history, persist, ..Outcome::default() })
    }

    pub fn offer(&mut self, restore: Restore) -> Result<Value, Failure> {
        let history = self.session.as_ref().ok_or(Failure::NotOpen)?;
        let archive = Archive::build(&self.data, restore, history)?;
        let mut fields = archive.fields();
        self.archive = Some(archive);
        if self.is_open()
            && let Some(input) = self.delivery.carry(&self.data)
        {
            fields["input"] = input;
        }
        Ok(fields)
    }

    pub fn stream(&mut self) -> Result<(Vec<Value>, bool), Failure> {
        self.archive.as_mut().map_or(Ok((Vec::new(), false)), Archive::stream)
    }

    pub fn reject(&mut self, code: &str, message: &str) -> Option<Restore> {
        let archive = self.archive.as_ref()?;
        let next = archive.restore.after(code, message, self.retried, archive.deferred_files)?;
        self.retried |= next == archive.restore;
        Some(next)
    }

    fn mark(&mut self, now: f64, confirming: bool) -> Result<Option<Persist>, Failure> {
        let expected = self.session.as_ref().and_then(|history| history["id"].as_str()).map(str::to_owned);
        let ((), persist) = self.owned(|data| {
            let session = &mut data.head.session;
            if session.id != expected || !confirming && !session.confirmed {
                return Err(Failure::NotOpen);
            }
            session.confirmed = true;
            session.activity = Some(session.activity.unwrap_or(i64::MIN).max(now as i64));
            Ok(())
        })?;
        Ok(persist)
    }

    pub fn created(&mut self, session: &Object, now: f64) -> Result<Outcome, Failure> {
        let archive = self.archive.as_ref().ok_or(Failure::NotOpen)?;
        if j::integer(session.get("state_revision")) != Some(archive.revision) {
            return Err(Failure::RevisionMismatch);
        }
        if !archive.confirms(session) {
            return Err(Failure::SessionMismatch);
        }
        let persist = self.mark(now, true)?;
        Ok(Outcome { persist, ..Outcome::default() })
    }

    pub fn touch(&mut self, now: f64) -> Result<Outcome, Failure> {
        let recent = self.data.head.session.activity.is_some_and(|last| now as i64 - last < ACTIVITY_SECONDS);
        if recent {
            return Ok(Outcome::default());
        }
        Ok(Outcome { persist: self.mark(now, false)?, ..Outcome::default() })
    }

    pub fn end(&mut self, forget_session: bool, keep_pending: bool) -> Result<Outcome, Failure> {
        let withdraws = self.delivery.enabled && !keep_pending;
        let given_up = self.delivery.dismissed().clone();
        let ((), persist) = self.owned(|data| {
            if withdraws {
                retention::withdraw_operations(data);
            }
            outbox::drop_given_up(data, &given_up);
            if forget_session {
                data.head.session.id = None;
                data.head.session.confirmed = false;
            }
            data.head.epoch = None;
            Ok(())
        })?;
        self.delivery.disconnect();
        self.epoch = None;
        self.session = None;
        self.archive = None;
        self.staged = None;
        self.updates = Updates::default();
        Ok(Outcome { persist, ..Outcome::default() })
    }

    pub fn clear_shared(&mut self, other_alive: bool, update: &str) -> Result<Outcome, Failure> {
        if other_alive || self.epoch.is_some() {
            return Err(Failure::OtherWriter);
        }
        let ((), persist) = self.write(|data| {
            data.head.session.id = None;
            data.head.session.confirmed = false;
            retention::clear_shared(data, update)
        })?;
        Ok(Outcome { persist, ..Outcome::default() })
    }

    fn refuse(&mut self, failure: Failure, event_id: &str, update_id: &str) -> Failure {
        if failure == Failure::InvalidRevision {
            self.refusal = Some(rejected(event_id, update_id, self.data.head.revision, "revision_conflict"));
        }
        failure
    }

    fn commit(&mut self, staged: Staged, transfer: &str) -> Result<Outcome, Failure> {
        if self.epoch.is_none() || self.epoch != self.data.head.epoch {
            return Err(Failure::NotOpen);
        }
        let Staged { mutation, digest, download } = staged;
        let written = self.write_blobs(download.received, |data| {
            mutation::apply(data, &mutation, &digest)?;
            if data.wire_bytes() > model::SNAPSHOT_BYTES {
                return Err(Failure::SnapshotTooLarge);
            }
            Ok(())
        });
        let ((), persist) = written.map_err(|failure| self.refuse(failure, transfer, &mutation.update_id))?;
        let value = json!({"committed": mutation.update_id});
        let revision = self.data.head.revision;
        if persist.is_none() {
            let replies = vec![updated(transfer, &mutation.update_id, revision)];
            return Ok(Outcome { value, replies, ..Outcome::default() });
        }
        self.receipt = Some(Receipt { event_id: transfer.to_owned(), update_id: mutation.update_id, revision });
        Ok(Outcome { value, persist, ..Outcome::default() })
    }

    pub fn receive(&mut self, event: &Object, transfer: &str, now: f64) -> Result<Outcome, Failure> {
        self.refusal = None;
        let created = j::string(event.get("type")) == Some("session.created");
        if created {
            self.delivery.arrived();
        }
        if self.failed || self.epoch.is_none() {
            return Err(Failure::NotOpen);
        }
        let mut result = self.dispatch(event, transfer, now);
        if matches!(
            result,
            Err(failure) if !matches!(failure, Failure::UnknownPage | Failure::Unsettled)
        ) {
            self.failed = true;
            self.staged = None;
            self.updates = Updates::default();
        }
        if let Ok(outcome) = &mut result
            && !self.failed
        {
            if created {
                self.delivery.connect();
            }
            if self.receipt.is_none() {
                outcome.replies.extend(self.delivery.next(&self.data));
            }
        }
        result
    }

    fn dispatch(&mut self, event: &Object, transfer: &str, now: f64) -> Result<Outcome, Failure> {
        match j::string(event.get("type")) {
            Some("session.created") => {
                let session = event.get("session").and_then(Value::as_object).ok_or(Failure::SessionMismatch)?;
                match self.created(session, now) {
                    Err(failure @ (Failure::RevisionMismatch | Failure::SessionMismatch)) => {
                        self.failed = true;
                        Ok(Outcome { value: json!({"declined": failure.name()}), ..Outcome::default() })
                    }
                    outcome => outcome,
                }
            }
            Some("memory.update") => {
                if self.staged.is_some() || self.receipt.is_some() {
                    return Err(Failure::OverlappingUpdate);
                }
                let update = self.updates.receive(event).map_err(|Broken| Failure::InvalidUpdate)?;
                let Some(update) = update else { return Ok(Outcome::default()) };
                let (mut mutation, digest) = mutation::parse(&update)?;
                let checked = mutation::check(&self.data, &mutation, &digest)
                    .map_err(|failure| self.refuse(failure, transfer, &mutation.update_id))?;
                if checked == Check::Duplicate {
                    let replies = vec![updated(transfer, &mutation.update_id, self.data.head.revision)];
                    return Ok(Outcome { value: json!({"duplicate": mutation.update_id}), replies, ..Outcome::default() });
                }
                mutation.shed(&self.data);
                let required = mutation::required_attachments(&self.data, &mutation)?;
                let download = Download::new(&mutation.update_id, required);
                self.advance(Staged { mutation, digest, download }, transfer)
            }
            Some("memory.attachment.chunk") => {
                let mut staged = self.staged.take().ok_or(Failure::InvalidAttachment)?;
                if staged.download.append(event).map_err(|Broken| Failure::InvalidAttachment)? {
                    return self.advance(staged, transfer);
                }
                self.staged = Some(staged);
                Ok(Outcome::default())
            }
            Some("memory.attachment.unavailable") => {
                let matches = self.staged.as_ref().is_some_and(|staged| staged.download.matches(event));
                Err(if matches { Failure::AttachmentUnavailable } else { Failure::InvalidAttachment })
            }
            Some("memory.attachment.request") => {
                let id = j::string(event.get("attachment_id")).ok_or(Failure::BadRequest)?;
                let transfer = j::string(event.get("transfer_id")).ok_or(Failure::BadRequest)?;
                Ok(match self.cited_attachment(id) {
                    Some(_) => Outcome {
                        value: json!({"read": {"attachmentId": id, "transferId": transfer}}),
                        ..Outcome::default()
                    },
                    None => Outcome { replies: vec![transfer::unavailable(transfer, id)], ..Outcome::default() },
                })
            }
            Some("memory.history.request") => {
                let archive = self.archive.as_mut().ok_or(Failure::UnknownPage)?;
                Ok(Outcome { replies: archive.page(event)?, ..Outcome::default() })
            }
            Some("input.accepted") if j::string(event.get("delivery")) == Some("inference_transport") => {
                match j::string(event.get("client_event_id")).filter(|id| self.delivery.has_sent(id)) {
                    Some(id) => {
                        let outcome = self.accept(id)?;
                        self.delivery.release(id);
                        Ok(outcome)
                    }
                    None => Ok(Outcome::default()),
                }
            }
            _ => Ok(Outcome::default()),
        }
    }

    fn advance(&mut self, mut staged: Staged, transfer: &str) -> Result<Outcome, Failure> {
        match staged.download.request(transfer.to_owned()) {
            Some(request) => {
                self.staged = Some(staged);
                Ok(Outcome { replies: vec![request], ..Outcome::default() })
            }
            None => self.commit(staged, transfer),
        }
    }

    fn cited_attachment(&self, id: &str) -> Option<&model::Attachment> {
        self.data
            .items
            .values()
            .find_map(|item| {
                let found = item.value.attachments.iter().find(|attachment| attachment.id == id)?;
                Some((item, found))
            })
            .filter(|(item, _)| self.data.cited(&item.value.id))
            .map(|(_, attachment)| attachment)
    }

    pub fn attachment(&self, transfer: &str, id: &str, bytes: Option<&[u8]>) -> Vec<Value> {
        match (self.cited_attachment(id), bytes) {
            (Some(attachment), Some(bytes))
                if bytes.len() as i64 == attachment.byte_count && transfer::sha256_hex(bytes) == id =>
            {
                transfer::upload(transfer, id, bytes)
            }
            _ => vec![transfer::unavailable(transfer, id)],
        }
    }

    pub fn submit(&mut self, id: &str, text: &str) -> Result<Outcome, Failure> {
        if crate::ui::denial::is_approval(id) || self.delivery.has_sent(id) {
            return Ok(Outcome::default());
        }
        if self.delivery.enabled && !self.is_open() {
            return Err(Failure::NotOpen);
        }
        let ((), persist) = self.write(|data| outbox::submit(data, id, text))?;
        self.delivery.submitted(id, text);
        self.delivery.skip_settled(&self.data, id);
        Ok(Outcome { persist, replies: self.delivery.next(&self.data), ..Outcome::default() })
    }

    pub fn take_unsent(&mut self) -> Value {
        self.delivery.take_unsent()
    }

    pub fn intend(&mut self, id: &str, action: Action, tasks: Vec<i64>) -> Result<Outcome, Failure> {
        let ((), persist) = self.write(|data| outbox::intend(data, id, action, tasks))?;
        Ok(Outcome { persist, replies: self.delivery.next(&self.data), ..Outcome::default() })
    }

    pub fn accept(&mut self, id: &str) -> Result<Outcome, Failure> {
        let ((), persist) = self.write(|data| {
            outbox::accept(data, id);
            Ok(())
        })?;
        Ok(Outcome { persist, ..Outcome::default() })
    }

    pub fn withdraw(&mut self, id: Option<&str>) -> Result<Outcome, Failure> {
        let (withdrawn, persist) = self.write(|data| {
            let count = data.pending.len();
            match id {
                Some(id) => {
                    outbox::withdraw(data, id);
                }
                None => retention::withdraw_operations(data),
            }
            Ok(data.pending.len() != count)
        })?;
        if let Some(id) = id {
            self.delivery.dismiss(id);
        }
        Ok(Outcome { value: withdrawn.into(), persist, ..Outcome::default() })
    }

    pub fn refused(&mut self, id: &str) -> Result<Outcome, Failure> {
        if !self.delivery.has_sent(id) {
            return Ok(Outcome::default());
        }
        let given_up = BTreeSet::from([id.to_owned()]);
        let ((), persist) = self.write(|data| {
            outbox::drop_given_up(data, &given_up);
            Ok(())
        })?;
        self.delivery.dismiss(id);
        self.delivery.release(id);
        Ok(Outcome { persist, replies: self.delivery.next(&self.data), ..Outcome::default() })
    }

    pub fn pending(&self, limit: usize) -> Value {
        outbox::pending(&self.data, limit)
    }

    pub fn state(&self) -> Value {
        let mut tasks: Vec<&Task> =
            self.data.tasks.values().map(|row| &row.value).filter(|task| !task.hidden).collect();
        tasks.sort_by(|a, b| recency(a, b));
        json!({
            "revision": self.data.head.revision,
            "open": self.epoch.is_some() && !self.failed,
            "outbox": self.delivery.held(self.is_open().then_some(&self.data)),
            "tasks": tasks.iter().map(|task| json!({"id": task.id, "title": task.title, "state": task.status()})).collect::<Vec<_>>(),
            "holding": self.staged.is_some() || self.updates.waiting() || self.receipt.is_some(),
            "items": self.data.items.len(),
            "files": self.data.files.len(),
            "writer": self.data.head.writer.as_ref().filter(|_| self.data.head.epoch.is_some())
                .map(|writer| json!({"pid": writer.pid, "process": writer.process})),
        })
    }
}

fn history(session: &SessionRow, resume: bool) -> Value {
    json!({"id": session.id, "number": session.number, "resume": resume, "retention_days": RETENTION_DAYS,
        "remaining_items": 0})
}
