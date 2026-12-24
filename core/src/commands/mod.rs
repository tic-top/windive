//! Realtime commands for one session: the queue of `computer.commands`
//! updates, drafts, safety checks, input receipts, action freshness,
//! confirmation rules and the translation of a command into a
//! platform-neutral input action. The core decides what to do; hosts execute
//! actions with their own input APIs and report back.
//!
//! JSON surface: [`api`]; C ABI: `skydive_commands_*` in `ffi_commands.rs`.

pub mod api;
pub mod checks;
pub mod command;
pub mod confirm;
pub mod denial;
pub mod fault;
pub mod fixture;
pub mod held;
pub mod hotkeys;
pub mod keyboard;
pub mod keymap;
pub mod preview;
pub mod queue;
pub mod scope;
pub mod stroke;
pub mod typing;
pub mod value;
pub mod wheel;

pub use command::Command;

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Failure {
    InvalidBatch,
    MissingBatch,
    InvalidUpdates,
    InvalidCommandId,
    CommandLimit,
    IncompleteCommand,
    TooManyPending,
    OverlappingInk,
    /// A confirmation became invalid; the session must stop.
    ReviewStopped,
    InvalidSafetyId,
    TooManySafetyChecks,
    InvalidInputId,
    ReceiptBacklog,
    Unsupported,
}

impl Failure {
    pub fn name(self) -> &'static str {
        match self {
            Self::InvalidBatch => "invalidBatch",
            Self::MissingBatch => "missingBatch",
            Self::InvalidUpdates => "invalidUpdates",
            Self::InvalidCommandId => "invalidCommandId",
            Self::CommandLimit => "commandLimit",
            Self::IncompleteCommand => "incompleteCommand",
            Self::TooManyPending => "tooManyPending",
            Self::OverlappingInk => "overlappingInk",
            Self::ReviewStopped => "reviewStopped",
            Self::InvalidSafetyId => "invalidSafetyId",
            Self::TooManySafetyChecks => "tooManySafetyChecks",
            Self::InvalidInputId => "invalidInputId",
            Self::ReceiptBacklog => "receiptBacklog",
            Self::Unsupported => "unsupported",
        }
    }
}

/// Everything one session keeps between calls.
#[derive(Default)]
pub struct Session {
    pub queue: queue::Queue,
    pub safety: checks::Safety,
    pub receipts: checks::Receipts,
    pub freshness: checks::Freshness,
}
