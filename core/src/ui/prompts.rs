use serde_json::{Value, json};

const LIMIT: usize = 100;
const RECENT: usize = 10;

#[derive(Default)]
pub struct Prompts {
    items: Vec<String>,
    position: Option<usize>,
    draft: String,
}

impl Prompts {
    pub fn open(items: Vec<String>) -> Self {
        let mut prompts = Self { items, ..Self::default() };
        prompts.items.retain(|item| !item.trim().is_empty());
        prompts.trim();
        prompts
    }

    fn trim(&mut self) {
        let extra = self.items.len().saturating_sub(LIMIT);
        self.items.drain(..extra);
    }

    pub fn record(&mut self, text: &str) {
        let text = text.trim();
        if text.is_empty() {
            return;
        }
        if self.items.last().is_none_or(|last| last != text) {
            self.items.push(text.to_owned());
            self.trim();
        }
        self.position = None;
        self.draft.clear();
    }

    pub fn clear(&mut self, text: &str) -> bool {
        let clears_text = self.items.iter().any(|item| item == text);
        *self = Self::default();
        clears_text
    }

    pub fn recall(&mut self, up: bool, text: &str, first_line: bool) -> Option<String> {
        if let Some(position) = self.position.filter(|&position| self.items.get(position).is_some_and(|item| item == text)) {
            let next = if up { position.checked_sub(1)? } else { position + 1 };
            self.position = (next < self.items.len()).then_some(next);
            return Some(self.position.map_or_else(|| self.draft.clone(), |index| self.items[index].clone()));
        }
        self.position = None;
        if !up || !first_line {
            return None;
        }
        let newest = self.items.last()?.clone();
        self.position = Some(self.items.len() - 1);
        self.draft = text.to_owned();
        Some(newest)
    }

    pub fn view(&self) -> Value {
        let mut recent: Vec<&String> = Vec::new();
        for item in self.items.iter().rev() {
            if recent.len() == RECENT {
                break;
            }
            if !recent.contains(&item) {
                recent.push(item);
            }
        }
        json!({"items": self.items, "recent": recent})
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keeps_the_last_hundred() {
        let mut prompts = Prompts::open((0..120).map(|index| format!("stored {index}")).collect());
        assert_eq!((prompts.items.len(), prompts.items[0].as_str()), (100, "stored 20"));
        prompts.record("new");
        assert_eq!((prompts.items.len(), prompts.items[0].as_str()), (100, "stored 21"));
        prompts.record(" new\n");
        assert_eq!(prompts.items[0], "stored 21");
        assert_eq!(prompts.view()["recent"].as_array().unwrap().len(), 10);
    }

    #[test]
    fn a_held_key_stops_at_the_oldest() {
        let mut prompts = Prompts::open(vec!["old".into(), "new".into()]);
        let mut text = String::from("draft");
        for _ in 0..5 {
            text = prompts.recall(true, &text, true).unwrap_or(text);
        }
        assert_eq!(text, "old");
        for _ in 0..5 {
            text = prompts.recall(false, &text, false).unwrap_or(text);
        }
        assert_eq!(text, "draft");
    }
}
