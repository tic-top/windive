use unicode_segmentation::UnicodeSegmentation;

use super::Failure;
use super::command::Command;
use super::value::{Object, string};

pub const TEXT_BYTE_LIMIT: usize = 8_192 - "text ".len();

pub struct Typing {
    command: Command,
    queued: String,
    held: String,
}

impl Typing {
    pub fn new(command: Command) -> Typing {
        Typing { command, queued: String::new(), held: String::new() }
    }

    pub fn id(&self) -> &str {
        &self.command.id
    }

    pub fn append(&mut self, update: &Object) -> Result<Option<Command>, Failure> {
        if string(update.get("field")) != Some("text") {
            return Ok(None);
        }
        let added = string(update.get("append")).ok_or(Failure::IncompleteCommand)?;
        if self.queued.len() + self.held.len() + added.len() > TEXT_BYTE_LIMIT {
            return Err(Failure::IncompleteCommand);
        }
        self.held.push_str(added);
        let split = self.held.grapheme_indices(true).next_back().map_or(0, |(index, _)| index);
        if split == 0 {
            return Ok(None);
        }
        let rest = self.held.split_off(split);
        let piece = std::mem::replace(&mut self.held, rest);
        self.queued.push_str(&piece);
        Ok(Some(self.command.typing(&piece, true)))
    }

    pub fn finish(self, ready: &Command) -> Option<Command> {
        let same_capture = ready.capture_ntp == self.command.capture_ntp && ready.invalid_capture == self.command.invalid_capture;
        let text = string(ready.fields.get("text")).filter(|_| ready.is("computer.text") && same_capture)?;
        let rest = text.strip_prefix(self.queued.as_str()).filter(|rest| rest.starts_with(self.held.as_str()))?;
        Some(ready.typing(rest, false))
    }
}
