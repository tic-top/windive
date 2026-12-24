use serde_json::{json, Value};

use super::issues::Content;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Source {
    Usage,
    Latency,
    Denial,
    Check,
    Voice,
    Work,
}

impl Source {
    pub const ALL: [Source; 6] =
        [Source::Usage, Source::Latency, Source::Denial, Source::Check, Source::Voice, Source::Work];

    pub fn name(self) -> &'static str {
        match self {
            Source::Usage => "usage",
            Source::Latency => "latency",
            Source::Denial => "denial",
            Source::Check => "check",
            Source::Voice => "voice",
            Source::Work => "work",
        }
    }

    fn lines(self) -> usize {
        if self == Source::Denial { 10 } else { 3 }
    }

    pub fn parse(name: &str) -> Option<Source> {
        Source::ALL.into_iter().find(|source| source.name() == name)
    }
}

#[derive(Clone, Debug, Default)]
pub struct Notices {
    slots: [Option<Content>; Source::ALL.len()],
    closed: Vec<Source>,
}

impl Notices {
    pub fn set(&mut self, source: Source, content: Option<Content>) {
        self.closed.retain(|closed| *closed != source);
        if source == Source::Denial && content.is_some() {
            self.close(Source::Work);
        }
        self.slots[source as usize] = content;
    }

    fn close(&mut self, source: Source) {
        if self.slots[source as usize].take().is_some() {
            self.closed.push(source);
        }
    }

    pub fn take_closed(&mut self) -> Vec<Source> {
        std::mem::take(&mut self.closed)
    }

    pub fn get(&self, source: Source) -> Option<&Content> {
        self.slots[source as usize].as_ref()
    }

    pub fn dismiss(&mut self, source: Source) -> bool {
        let dismissible = self.get(source).is_some_and(|content| content.dismissible);
        if dismissible {
            self.close(source);
        }
        dismissible
    }

    fn first(&self, quiet: bool) -> Option<Row> {
        Source::ALL.into_iter().find_map(|source| {
            self.get(source)
                .filter(|content| content.quiet == quiet)
                .map(|content| Row::Notice { source, content: content.clone() })
        })
    }
}

#[derive(Clone, Debug, PartialEq)]
pub enum Row {
    Blossom { title: String },
    Task { title: String, shimmers: bool },
    Voice { title: String },
    Notice { source: Source, content: Content },
}

impl Row {
    pub fn json(&self) -> Value {
        match self {
            Row::Blossom { title } => json!({"kind": "blossom", "title": title}),
            Row::Task { title, shimmers } => json!({"kind": "task", "title": title, "shimmers": shimmers}),
            Row::Voice { title } => json!({"kind": "voice", "title": title}),
            Row::Notice { source, content } => {
                let mut row = content.json();
                row["kind"] = json!("notice");
                row["source"] = json!(source.name());
                row["detail"] = json!(content.detail);
                row["link"] = json!(content.link);
                row["approval"] = json!(content.approval);
                row["lines"] = json!(source.lines());
                row
            }
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Presentation {
    pub top: Option<Row>,
    pub below: Option<Row>,
    pub bottom: Option<Row>,
}

pub fn present(orb: bool, primary: Option<Row>, notices: &Notices) -> Presentation {
    let prominent = notices.first(false);
    let bottom = notices.first(true);
    if orb {
        Presentation { top: primary, below: prominent, bottom }
    } else {
        Presentation { top: prominent.or(primary), below: None, bottom }
    }
}

impl Presentation {
    pub fn shows_only_blossom(&self) -> bool {
        self.leading().is_none_or(|row| matches!(row, Row::Blossom { .. }))
    }

    pub fn leading(&self) -> Option<&Row> {
        self.top.as_ref().or(self.below.as_ref()).or(self.bottom.as_ref())
    }

    pub fn json(&self) -> Value {
        let row = |row: &Option<Row>| row.as_ref().map(Row::json);
        json!({"top": row(&self.top), "below": row(&self.below), "bottom": row(&self.bottom)})
    }
}
