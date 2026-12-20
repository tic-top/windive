use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use super::ledger::Rejection;

const FILE_BYTES: usize = 1_048_576;
const FILE_COUNT: usize = 1024;
const SEARCH_RESULTS: usize = 256;
const PATCH_EDITS: usize = 1024;

#[derive(Clone, Default, Serialize, Deserialize)]
pub(super) struct Files(BTreeMap<String, String>);

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", deny_unknown_fields)]
pub(super) enum Query {
    List,
    Read { path: String },
    Search { query: String },
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Edit {
    line: usize,
    before: String,
    after: String,
}

fn owner(path: &str) -> Result<Option<i64>, Rejection> {
    if matches!(path, "notes.md" | "memory.md" | "preferences.md") {
        return Ok(None);
    }
    let task = path
        .strip_prefix("task")
        .and_then(|path| path.strip_suffix("/notes.md"))
        .filter(|id| !id.starts_with('0') && id.bytes().all(|byte| byte.is_ascii_digit()))
        .and_then(|id| id.parse::<i64>().ok())
        .ok_or(Rejection::InvalidPath)?;
    Ok(Some(task))
}

fn access(path: &str, task: Option<i64>) -> Result<(), Rejection> {
    match owner(path)? {
        None => Ok(()),
        Some(owner) if Some(owner) == task => Ok(()),
        Some(_) => Err(Rejection::ForbiddenPath),
    }
}

impl Files {
    pub(super) fn query(&self, query: Query, task: Option<i64>) -> Result<Value, Rejection> {
        let visible = || self.0.iter().filter(move |(path, _)| access(path, task).is_ok());
        match query {
            Query::List => Ok(json!(visible().map(|(path, _)| path).collect::<Vec<_>>())),
            Query::Read { path } => {
                access(&path, task)?;
                Ok(json!(self.0.get(&path)))
            }
            Query::Search { query } => {
                if query.is_empty() || query.len() > 4096 || query.contains('\n') {
                    return Err(Rejection::InvalidRequest);
                }
                let mut matches = visible()
                    .flat_map(|(path, text)| text.split('\n').enumerate().map(move |(index, line)| (path, index, line)))
                    .filter(|(_, _, line)| line.contains(&query));
                let found: Vec<_> = matches
                    .by_ref()
                    .take(SEARCH_RESULTS)
                    .map(|(path, index, text)| json!({"path":path, "line":index + 1, "text":text}))
                    .collect();
                Ok(json!({"matches": found, "truncated": matches.next().is_some()}))
            }
        }
    }

    pub(super) fn write(&mut self, path: String, text: String, task: Option<i64>) -> Result<(), Rejection> {
        access(&path, task)?;
        if text.len() > FILE_BYTES || (self.0.len() >= FILE_COUNT && !self.0.contains_key(&path)) {
            return Err(Rejection::LimitExceeded);
        }
        self.0.insert(path, text);
        Ok(())
    }

    pub(super) fn append(&mut self, path: String, text: String, task: Option<i64>) -> Result<(), Rejection> {
        access(&path, task)?;
        match self.0.get_mut(&path) {
            Some(current) if current.len().saturating_add(text.len()) <= FILE_BYTES => {
                current.push_str(&text);
                Ok(())
            }
            Some(_) => Err(Rejection::LimitExceeded),
            None => self.write(path, text, task),
        }
    }

    pub(super) fn patch(&mut self, path: String, edits: Vec<Edit>, task: Option<i64>) -> Result<(), Rejection> {
        access(&path, task)?;
        if edits.is_empty() || edits.len() > PATCH_EDITS {
            return Err(Rejection::InvalidRequest);
        }
        let text = self.0.get(&path).ok_or(Rejection::PatchConflict)?;
        let mut lines: Vec<_> = text.split('\n').collect();
        let mut previous = 0;
        let mut size = text.len();
        for edit in &edits {
            if edit.line <= previous || edit.before.contains('\n') || edit.after.contains('\n') {
                return Err(Rejection::InvalidRequest);
            }
            let line = lines.get_mut(edit.line - 1).ok_or(Rejection::PatchConflict)?;
            if *line != edit.before {
                return Err(Rejection::PatchConflict);
            }
            size = (size - line.len()).saturating_add(edit.after.len());
            *line = &edit.after;
            previous = edit.line;
        }
        if size > FILE_BYTES {
            return Err(Rejection::LimitExceeded);
        }
        self.write(path, lines.join("\n"), task)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn virtual_paths_have_one_spelling() {
        for path in [
            "",
            "/notes.md",
            "C:/notes.md",
            "\\\\host\\notes.md",
            "task1\\notes.md",
            "notes.md:stream",
            "task1//notes.md",
            "task1/../notes.md",
            "./notes.md",
            "task01/notes.md",
            "task0/notes.md",
            "task+1/notes.md",
            "task9223372036854775808/notes.md",
            "task１/notes.md",
            "task1%2Fnotes.md",
            "notes.md\0",
            "Notes.md",
            "task1/notes.md ",
        ] {
            assert!(matches!(access(path, Some(1)), Err(Rejection::InvalidPath)), "{path:?}");
        }
        assert!(matches!(access("task1/notes.md", None), Err(Rejection::ForbiddenPath)));
        assert!(matches!(access("task1/notes.md", Some(2)), Err(Rejection::ForbiddenPath)));
        assert!(access("task1/notes.md", Some(1)).is_ok());
    }
}
