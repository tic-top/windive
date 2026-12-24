use std::collections::BTreeMap;

use serde_json::{Map, Value, json};

use crate::history::transfer::GZIP_STREAM;
use crate::tasks::{Kind, STOP_REASONS};

const NUMBERS: [&str; 6] = ["page_index", "origin_revision", "index", "count", "chunk_index", "chunk_count"];
const LISTS: [&str; 6] =
    ["upsert_tasks", "delete_task_ids", "upsert_files", "delete_file_ids", "upsert_items", "delete_item_ids"];

fn numbers(from: &Value, names: &[&str]) -> Map<String, Value> {
    names.iter().filter(|name| from[**name].is_i64()).map(|name| ((*name).to_owned(), from[*name].clone())).collect()
}

fn tally(rows: &Value, field: &str, known: impl Fn(&str) -> bool) -> BTreeMap<String, usize> {
    let mut counts = BTreeMap::new();
    for word in rows.as_array().into_iter().flatten().filter_map(|row| row[field].as_str()) {
        let word = if known(word) { word } else { "other" };
        *counts.entry(word.to_owned()).or_default() += 1;
    }
    counts
}

fn update(update: &Value) -> Value {
    let mut shape = numbers(update, &["base_revision"]);
    for name in LISTS {
        if let Some(rows) = update[name].as_array() {
            shape.insert(name.to_owned(), json!(rows.len()));
        }
    }
    let kinds = tally(&update["upsert_items"], "kind", |word| serde_json::from_value::<Kind>(json!(word)).is_ok());
    if !kinds.is_empty() {
        shape.insert("kinds".to_owned(), json!(kinds));
    }
    let reasons = tally(&update["upsert_tasks"], "reason", |word| STOP_REASONS.contains(&word));
    if !reasons.is_empty() {
        shape.insert("reasons".to_owned(), json!(reasons));
    }
    Value::Object(shape)
}

pub fn outline(kind: &str, event: &Value) -> Value {
    let mut shape = numbers(event, &NUMBERS);
    shape.insert("type".to_owned(), json!(kind));
    if let Some(stream) = event["stream"].as_str() {
        shape.insert("stream".to_owned(), json!(if stream == GZIP_STREAM { stream } else { "other" }));
    }
    if event["chunk"].is_object() {
        shape.insert("chunk".to_owned(), Value::Object(numbers(&event["chunk"], &["index", "count"])));
    }
    if event["update"].is_object() {
        shape.insert("update".to_owned(), update(&event["update"]));
    }
    Value::Object(shape)
}
