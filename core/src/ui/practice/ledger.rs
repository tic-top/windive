use std::collections::BTreeSet;

use serde_json::{Value, json};

use super::dollars;
use crate::ui::copy::text;

struct Record {
    day: u8,
    merchant: &'static str,
    reference: &'static str,
    cents: i64,
}

const fn record(day: u8, merchant: &'static str, reference: &'static str, cents: i64) -> Record {
    Record { day, merchant, reference, cents }
}

const RECORDS: [Record; 19] = [
    record(8, "Northline Rail", "NR-20418", 8650),
    record(8, "Pine Street Cabs", "PC-5531", 2475),
    record(8, "Corner Bakery Stand", "CB-0172", 940),
    record(8, "Pine Street Cabs", "PC-5531", 2475),
    record(9, "Harbor View Inn", "HV-88120", 21900),
    record(9, "Quill Stationers", "QS-3307", 1835),
    record(9, "Noodle Counter", "NC-4419", 1720),
    record(9, "Quill Stationers", "QS-3307", 1835),
    record(10, "City Bike Share", "BK-9026", 600),
    record(10, "Harbor View Inn", "HV-88164", 21900),
    record(10, "Harbor View Inn", "HV-88164", 21900),
    record(10, "Green Bowl", "GB-2750", 1480),
    record(11, "Pine Street Cabs", "PC-5602", 3120),
    record(11, "Print Annex", "PA-6148", 4265),
    record(11, "Noodle Counter", "NC-4483", 1950),
    record(11, "Print Annex", "PA-6148", 4265),
    record(12, "Station Coffee", "SC-1093", 575),
    record(12, "Northline Rail", "NR-20977", 8650),
    record(12, "Station Coffee", "SC-1093", 575),
];

pub struct Ledger {
    rows: Vec<usize>,
    selected: BTreeSet<usize>,
    missing: Option<&'static str>,
    complete: bool,
}

impl Default for Ledger {
    fn default() -> Self {
        Self { rows: (0..RECORDS.len()).collect(), selected: BTreeSet::new(), missing: None, complete: false }
    }
}

impl Ledger {
    pub fn toggle(&mut self, row: usize) {
        if self.complete || !self.rows.contains(&row) {
            return;
        }
        if !self.selected.remove(&row) {
            self.selected.insert(row);
        }
        self.missing = None;
    }

    pub fn remove(&mut self) {
        if self.selected.is_empty() {
            return;
        }
        let remaining: Vec<_> = self.rows.iter().copied().filter(|row| !self.selected.contains(row)).collect();
        let kept: BTreeSet<_> = remaining.iter().map(|row| RECORDS[*row].reference).collect();
        self.missing = RECORDS.iter().map(|record| record.reference).find(|reference| !kept.contains(reference));
        if self.missing.is_none() {
            self.complete = remaining.len() == kept.len();
            self.rows = remaining;
            self.selected.clear();
        }
    }

    pub fn complete(&self) -> bool {
        self.complete
    }

    pub fn view(&self) -> Value {
        let rows: Vec<_> = self
            .rows
            .iter()
            .enumerate()
            .map(|(position, row)| {
                let record = &RECORDS[*row];
                let selected = self.selected.contains(row);
                json!({
                    "id": row,
                    "number": (position + 1).to_string(),
                    "date": format!("Dec {}", record.day),
                    "merchant": record.merchant,
                    "reference": record.reference,
                    "amount": dollars(record.cents),
                    "selected": selected,
                    "value": text(if selected { "setup.practice.ledger.selected" } else { "setup.practice.ledger.unselected" }, &[]),
                })
            })
            .collect();
        let count = self.selected.len();
        let columns = ["date", "merchant", "reference", "amount"].map(|column| text(&format!("setup.practice.ledger.{column}"), &[]));
        json!({
            "title": text("setup.practice.ledger.title", &[]),
            "columns": columns,
            "rows": rows,
            "missing": self.missing.is_some(),
            "status": match self.missing {
                Some(reference) => text("setup.practice.ledger.keep", &[("reference", json!(reference))]),
                None => text("setup.practice.ledger.count", &[("count", json!(self.rows.len()))]),
            },
            "total": text("setup.practice.ledger.total", &[("amount", json!(dollars(self.rows.iter().map(|row| RECORDS[*row].cents).sum())))]),
            "remove": {
                "title": match count {
                    0 => text("setup.practice.ledger.remove", &[]),
                    1 => text("setup.practice.ledger.removeOne", &[]),
                    _ => text("setup.practice.ledger.removeMany", &[("count", json!(count))]),
                },
                "enabled": count > 0,
            },
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn five_charges_appear_twice_on_the_same_day_for_the_same_amount() {
        let mut twice = Vec::new();
        for (index, record) in RECORDS.iter().enumerate() {
            for (other, copy) in RECORDS.iter().enumerate().skip(index + 1) {
                if record.reference == copy.reference {
                    assert_eq!((record.day, record.merchant, record.cents), (copy.day, copy.merchant, copy.cents));
                    twice.push((index, other));
                }
            }
        }
        assert_eq!(twice, [(1, 3), (5, 7), (9, 10), (13, 15), (16, 18)]);
    }
}
