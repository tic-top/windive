use std::sync::LazyLock;

use regex::Regex;
use serde_json::{Value, json};

use super::dollars;
use crate::ui::copy::text;

pub const MOST_ITEMS: usize = 14;

struct Item {
    name: &'static str,
    quantity: i64,
    cents: i64,
}

const fn item(name: &'static str, quantity: i64, cents: i64) -> Item {
    Item { name, quantity, cents }
}

const ITEMS: [Item; MOST_ITEMS] = [
    item("Lentil soup", 2, 1580),
    item("Mushroom toast", 1, 1240),
    item("Beet salad", 2, 2360),
    item("Grilled trout", 1, 2675),
    item("Rice bowl", 3, 4185),
    item("Mint lemonade", 4, 2200),
    item("Garlic greens", 1, 890),
    item("Squash risotto", 2, 4350),
    item("Flatbread", 2, 1360),
    item("Pickled carrots", 1, 625),
    item("Pear tart", 2, 1790),
    item("Sorbet", 1, 780),
    item("Espresso", 3, 1125),
    item("Ginger tea", 2, 950),
];
const TAX_PER_MILLE: i64 = 85;

const MONTHS: [&str; 12] = [
    "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December",
];

const ITEM_ANCHOR: f64 = 0.3;
const TOTAL_ANCHOR: f64 = 0.5;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Kind {
    Month,
    Day,
    Year,
    Text,
    Quantity,
    Currency,
}

pub struct Field {
    id: String,
    label: String,
    placeholder: String,
    kind: Kind,
    anchor: Option<f64>,
    entry: String,
}

fn fields(items: usize) -> Vec<Field> {
    let field = |id: &str, label: String, placeholder: &str, kind, anchor| Field {
        id: id.to_owned(),
        label,
        placeholder: placeholder.to_owned(),
        kind,
        anchor,
        entry: String::new(),
    };
    let named = |id: &str| text(&format!("setup.practice.expense.{id}"), &[]);
    let mut fields: Vec<_> = [("month", Kind::Month), ("day", Kind::Day), ("year", Kind::Year)]
        .into_iter()
        .map(|(id, kind)| field(id, named(id), &named(id), kind, None))
        .collect();
    for number in 1..=items {
        for (part, kind) in [("name", Kind::Text), ("quantity", Kind::Quantity), ("amount", Kind::Currency)] {
            let label = text(&format!("setup.practice.expense.{part}Label"), &[("number", json!(number))]);
            fields.push(field(&format!("item-{number}-{part}"), label, &named(part), kind, Some(ITEM_ANCHOR)));
        }
    }
    fields.extend(["subtotal", "tax", "total"].map(|id| field(id, named(id), "0.00", Kind::Currency, Some(TOTAL_ANCHOR))));
    fields
}

fn plain(letter: char) -> char {
    match letter {
        'à'..='å' | 'ā' | 'ă' | 'ą' => 'a',
        'ç' | 'ć' | 'ĉ' | 'ċ' | 'č' => 'c',
        'ď' => 'd',
        'è'..='ë' | 'ē' | 'ĕ' | 'ė' | 'ę' | 'ě' => 'e',
        'ĝ' | 'ğ' | 'ġ' | 'ģ' => 'g',
        'ì'..='ï' | 'ĩ' | 'ī' | 'ĭ' | 'į' => 'i',
        'ĵ' => 'j',
        'ĺ' | 'ļ' | 'ľ' => 'l',
        'ñ' | 'ń' | 'ņ' | 'ň' => 'n',
        'ò'..='ö' | 'ō' | 'ŏ' | 'ő' => 'o',
        'ŕ' | 'ŗ' | 'ř' => 'r',
        'ś' | 'ŝ' | 'ş' | 'š' => 's',
        'ţ' | 'ť' => 't',
        'ù'..='ü' | 'ũ' | 'ū' | 'ŭ' | 'ů' | 'ű' | 'ų' => 'u',
        'ý' | 'ÿ' | 'ŷ' => 'y',
        other => other,
    }
}

fn folded(entry: &str) -> String {
    let letters: String = entry
        .chars()
        .flat_map(char::to_lowercase)
        .filter(|letter| !('\u{300}'..='\u{36f}').contains(letter))
        .map(plain)
        .collect();
    letters.split_whitespace().collect::<Vec<_>>().join(" ")
}

pub fn month(entry: &str) -> Option<i64> {
    let entry = folded(entry);
    if let Ok(number) = entry.parse::<i64>() {
        return (1..=12).contains(&number).then_some(number);
    }
    let name = entry.strip_suffix('.').unwrap_or(&entry);
    MONTHS
        .iter()
        .position(|month| {
            let month = month.to_lowercase();
            name == month || name == &month[..3]
        })
        .map(|index| index as i64 + 1)
}

pub fn completed_month(entry: &str) -> Option<&'static str> {
    let entry = folded(entry);
    if entry.is_empty() {
        return None;
    }
    let mut matching = MONTHS.iter().filter(|month| month.to_lowercase().starts_with(&entry));
    let only = matching.next()?;
    matching.next().is_none().then_some(only)
}

pub fn year(entry: &str) -> Option<i64> {
    let entry = entry.trim();
    if !entry.chars().all(|digit| digit.is_ascii_digit()) {
        return None;
    }
    match (entry.len(), entry.parse::<i64>().ok()?) {
        (2, year) => Some(year + 2000),
        (4, year) if year > 999 => Some(year),
        _ => None,
    }
}

fn days(month: i64, year: i64) -> i64 {
    match month {
        4 | 6 | 9 | 11 => 30,
        2 if year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) => 29,
        2 => 28,
        _ => 31,
    }
}

pub fn amount(entry: &str) -> bool {
    static AMOUNT: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^(?:[0-9]+,[0-9]{1,2}|(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(?:\.[0-9]{1,2})?)$").expect("valid")
    });
    let entry = entry.trim().to_lowercase();
    let entry = entry.strip_prefix("usd").unwrap_or(&entry);
    let entry = entry.strip_suffix("usd").unwrap_or(entry).trim();
    AMOUNT.is_match(entry.strip_prefix('$').unwrap_or(entry).trim())
}

pub struct Totals {
    pub subtotal: i64,
    pub tax: i64,
}

fn totals(items: usize) -> Totals {
    let subtotal: i64 = ITEMS[..items].iter().map(|item| item.cents).sum();
    Totals { subtotal, tax: (subtotal * TAX_PER_MILLE + 500) / 1000 }
}

pub struct Expense {
    items: usize,
    fields: Vec<Field>,
    invalid: Option<usize>,
    submitted: bool,
}

impl Expense {
    pub fn new(items: usize) -> Self {
        Self { items, fields: fields(items), invalid: None, submitted: false }
    }

    fn entry(&self, kind: Kind) -> &str {
        self.fields.iter().find(|field| field.kind == kind).map_or("", |field| &field.entry)
    }

    fn problem(&self, field: &Field) -> Option<&'static str> {
        let entry = field.entry.trim();
        if entry.is_empty() {
            return Some("required");
        }
        match field.kind {
            Kind::Text => None,
            Kind::Month => month(entry).is_none().then_some("badMonth"),
            Kind::Year => year(entry).is_none().then_some("badYear"),
            Kind::Quantity => (!entry.parse::<i64>().is_ok_and(|count| count > 0)).then_some("badQuantity"),
            Kind::Currency => (!amount(entry)).then_some("badAmount"),
            Kind::Day => match entry.parse::<i64>() {
                Ok(day) if (1..=31).contains(&day) => {
                    let date = month(self.entry(Kind::Month)).zip(year(self.entry(Kind::Year)));
                    date.is_some_and(|(month, year)| day > days(month, year)).then_some("badDate")
                }
                _ => Some("badDay"),
            },
        }
    }

    pub fn filled(&self) -> usize {
        self.fields.iter().filter(|field| self.problem(field).is_none()).count()
    }

    pub fn edit(&mut self, id: &str, entry: &str) -> bool {
        let Some(index) = self.fields.iter().position(|field| field.id == id) else { return false };
        if self.submitted {
            return true;
        }
        entry.clone_into(&mut self.fields[index].entry);
        self.settle();
        true
    }

    fn settle(&mut self) {
        if self.invalid.is_some_and(|invalid| self.problem(&self.fields[invalid]).is_none()) {
            self.invalid = None;
        }
    }

    pub fn leave(&mut self, id: &str) {
        if id == "month" && !self.submitted {
            if let Some(name) = completed_month(self.entry(Kind::Month)) {
                name.clone_into(&mut self.fields[0].entry);
            }
            self.settle();
        }
    }

    pub fn submit(&mut self) {
        if self.submitted {
            return;
        }
        self.leave("month");
        self.invalid = self.fields.iter().position(|field| self.problem(field).is_some());
        self.submitted = self.invalid.is_none();
    }

    pub fn complete(&self) -> bool {
        self.filled() == self.fields.len()
    }

    pub fn view(&self) -> Value {
        let named = |id: &str| text(&format!("setup.practice.expense.{id}"), &[]);
        let fields: Vec<_> = self
            .fields
            .iter()
            .enumerate()
            .map(|(index, field)| {
                let error = (self.invalid == Some(index)).then(|| self.problem(field)).flatten().map(named);
                json!({
                    "id": field.id,
                    "label": field.label,
                    "placeholder": field.placeholder,
                    "text": field.entry,
                    "error": error,
                    "anchor": field.anchor,
                })
            })
            .collect();
        let (filled, all) = (self.filled(), self.fields.len());
        let Totals { subtotal, tax } = totals(self.items);
        let lines: Vec<_> = ITEMS[..self.items]
            .iter()
            .map(|item| json!({"quantity": item.quantity.to_string(), "name": item.name, "amount": dollars(item.cents)}))
            .collect();
        let receipt = [("subtotal", subtotal), ("tax", tax), ("total", subtotal + tax)]
            .map(|(id, cents)| json!({"id": id, "label": named(id), "amount": dollars(cents)}));
        json!({
            "heading": named("heading"),
            "required": named("allRequired"),
            "dateHeading": named("date"),
            "itemsHeading": named("items"),
            "paymentHeading": named("payment"),
            "fields": fields,
            "invalid": self.invalid.map(|index| &self.fields[index].id),
            "filled": filled,
            "count": all,
            "progress": text("setup.practice.expense.progress", &[("filled", json!(filled)), ("count", json!(all))]),
            "submitted": self.submitted,
            "submit": {"title": named(if self.submitted { "submitted" } else { "submit" }), "enabled": !self.submitted},
            "receipt": {
                "label": named("receipt"),
                "merchant": named("merchant"),
                "place": named("place"),
                "date": named("receiptDate"),
                "lines": lines,
                "totals": receipt,
            },
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn practice_fields_scroll_to_the_places_the_original_gives_them() {
        let anchors: Vec<_> = Expense::new(1).fields.iter().map(|field| field.anchor).collect();
        let (item, total) = (Some(0.3), Some(0.5));
        assert_eq!(anchors, [None, None, None, item, item, item, total, total, total]);
    }
}
