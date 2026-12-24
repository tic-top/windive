pub mod audio;
pub mod calendar;
pub mod expense;
pub mod ledger;
pub mod scroll;
pub mod trim;

use serde_json::{Map, Value, json};
use unicode_segmentation::UnicodeSegmentation;

use super::copy::text;

pub const ADVANCE_MS: u32 = 1250;
const PHRASE_LENGTH: usize = 64;
const DEFAULT_ITEMS: usize = 6;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Exercise {
    ExpenseForm,
    ScheduleMeeting,
    PodcastTrim,
    RemoveDuplicates,
}

impl Exercise {
    pub const ALL: [Self; 4] = [Self::ExpenseForm, Self::ScheduleMeeting, Self::PodcastTrim, Self::RemoveDuplicates];

    pub fn name(self) -> &'static str {
        match self {
            Self::ExpenseForm => "expenseForm",
            Self::ScheduleMeeting => "scheduleMeeting",
            Self::PodcastTrim => "podcastTrim",
            Self::RemoveDuplicates => "removeDuplicates",
        }
    }

    fn setting(self) -> &'static str {
        match self {
            Self::ExpenseForm => "expense_form",
            Self::ScheduleMeeting => "schedule_meeting",
            Self::PodcastTrim => "podcast_trim",
            Self::RemoveDuplicates => "remove_duplicates",
        }
    }
}

#[derive(Clone)]
pub struct Practice {
    screens: Vec<Exercise>,
    phrases: Map<String, Value>,
    variant: calendar::Variant,
    items: usize,
}

impl Default for Practice {
    fn default() -> Self {
        Self {
            screens: vec![Exercise::ScheduleMeeting, Exercise::PodcastTrim, Exercise::ExpenseForm],
            phrases: Map::new(),
            variant: calendar::Variant::NextDay,
            items: DEFAULT_ITEMS,
        }
    }
}

fn screens(value: &Value) -> Option<Vec<Exercise>> {
    let mut screens = Vec::new();
    for name in value.as_array()? {
        let screen = Exercise::ALL.into_iter().find(|exercise| Some(exercise.setting()) == name.as_str())?;
        if screens.contains(&screen) {
            return None;
        }
        screens.push(screen);
    }
    (!screens.is_empty()).then_some(screens)
}

fn phrase(value: &Value) -> Option<String> {
    let phrase = value.as_str()?.trim();
    (!phrase.is_empty() && phrase.graphemes(true).count() <= PHRASE_LENGTH && !phrase.chars().any(char::is_control)).then(|| phrase.to_owned())
}

impl Practice {
    pub fn configured(setting: &Value) -> Option<Self> {
        let setting = setting.as_object()?;
        let standard = Self::default();
        let phrases = setting.get("phrases").and_then(Value::as_object).into_iter().flatten();
        Some(Self {
            screens: match setting.get("screens") {
                None => standard.screens,
                Some(value) => screens(value)?,
            },
            phrases: phrases.filter_map(|(id, value)| Some((id.clone(), phrase(value)?.into()))).collect(),
            variant: setting
                .get("calendar_variant")
                .and_then(Value::as_str)
                .and_then(calendar::Variant::parse)
                .unwrap_or(standard.variant),
            items: setting
                .get("expense_item_count")
                .and_then(|value| value.as_u64().or_else(|| value.as_f64().filter(|count| count.fract() == 0.0).map(|count| count as u64)))
                .and_then(|count| usize::try_from(count).ok())
                .filter(|count| (1..=expense::MOST_ITEMS).contains(count))
                .unwrap_or(standard.items),
        })
    }

    pub fn first(&self) -> Exercise {
        self.screens[0]
    }

    pub fn last(&self) -> Exercise {
        self.screens[self.screens.len() - 1]
    }

    pub fn contains(&self, exercise: Exercise) -> bool {
        self.screens.contains(&exercise)
    }

    pub fn after(&self, exercise: Exercise) -> Option<Exercise> {
        self.screens.iter().copied().skip_while(|screen| *screen != exercise).nth(1)
    }

    pub fn before(&self, exercise: Exercise) -> Option<Exercise> {
        self.screens.iter().copied().take_while(|screen| *screen != exercise).last()
    }

    pub fn progress(&self, exercise: Exercise) -> Option<f64> {
        let index = self.screens.iter().position(|screen| *screen == exercise)?;
        Some((index + 1) as f64 / (self.screens.len() + 1) as f64)
    }

    fn phrase(&self, id: &str, copy: &str) -> String {
        self.phrases.get(id).and_then(Value::as_str).map_or_else(|| text(copy, &[]), str::to_owned)
    }

    pub fn finish_phrase(&self) -> String {
        self.phrase("finish", "setup.practice.finish.phrase")
    }

    pub fn exercise_phrase(&self, exercise: Exercise) -> String {
        self.phrase(exercise.setting(), &format!("setup.practice.{}.phrase", exercise.name()))
    }

    pub fn page(&self, exercise: Exercise) -> Page {
        match exercise {
            Exercise::ExpenseForm => Page::Expense(expense::Expense::new(self.items)),
            Exercise::ScheduleMeeting => Page::Calendar(calendar::Calendar::new(self.variant)),
            Exercise::PodcastTrim => Page::Podcast(trim::Podcast::default()),
            Exercise::RemoveDuplicates => Page::Ledger(ledger::Ledger::default()),
        }
    }
}

pub enum Page {
    Expense(expense::Expense),
    Calendar(calendar::Calendar),
    Podcast(trim::Podcast),
    Ledger(ledger::Ledger),
}

fn finite(request: &Value, key: &str) -> Result<f64, String> {
    request.get(key).and_then(Value::as_f64).filter(|value| value.is_finite()).ok_or_else(|| format!("missing {key}"))
}

fn name<'a>(request: &'a Value, key: &str) -> Result<&'a str, String> {
    request.get(key).and_then(Value::as_str).ok_or_else(|| format!("missing {key}"))
}

fn yes(request: &Value, key: &str) -> Result<bool, String> {
    request.get(key).and_then(Value::as_bool).ok_or_else(|| format!("missing {key}"))
}

fn edge(request: &Value) -> Result<trim::Edge, String> {
    let edge = name(request, "edge")?;
    trim::Edge::parse(edge).ok_or_else(|| format!("no edge {edge}"))
}

impl Page {
    pub fn act(&mut self, request: &Value) -> Result<(), String> {
        let action = name(request, "action")?;
        match (self, action) {
            (Self::Expense(expense), "edit") => {
                let field = name(request, "field")?;
                return if expense.edit(field, name(request, "text")?) { Ok(()) } else { Err(format!("no field {field}")) };
            }
            (Self::Expense(expense), "leave") => expense.leave(name(request, "field")?),
            (Self::Expense(expense), "submit") => expense.submit(),
            (Self::Calendar(calendar), "day") => {
                calendar.show(if yes(request, "second")? { calendar::Day::Second } else { calendar::Day::First });
            }
            (Self::Calendar(calendar), "select") => calendar.select(finite(request, "y")?),
            (Self::Calendar(calendar), "nudge") => calendar.nudge(yes(request, "later")?),
            (Self::Calendar(calendar), "schedule") => calendar.schedule(),
            (Self::Podcast(podcast), "drag") => {
                let width = finite(request, "width")?;
                if width <= 0.0 {
                    return Err("width must be positive".into());
                }
                podcast.drag(edge(request)?, finite(request, "x")?, width);
            }
            (Self::Podcast(podcast), "nudge") => podcast.nudge(edge(request)?, yes(request, "later")?),
            (Self::Podcast(podcast), "save") => podcast.save(),
            (Self::Ledger(ledger), "toggle") => ledger.toggle(finite(request, "row")? as usize),
            (Self::Ledger(ledger), "remove") => ledger.remove(),
            (_, action) => return Err(format!("no action {action} on this page")),
        }
        Ok(())
    }

    pub fn complete(&self) -> bool {
        match self {
            Self::Expense(expense) => expense.complete(),
            Self::Calendar(calendar) => calendar.complete(),
            Self::Podcast(podcast) => podcast.complete(),
            Self::Ledger(ledger) => ledger.complete(),
        }
    }

    pub fn view(&self) -> Value {
        match self {
            Self::Expense(expense) => expense.view(),
            Self::Calendar(calendar) => calendar.view(),
            Self::Podcast(podcast) => podcast.view(),
            Self::Ledger(ledger) => ledger.view(),
        }
    }
}

pub fn scroll(request: &Value) -> Result<Value, String> {
    let mut scroll = scroll::Scroll {
        container: finite(request, "container")?,
        content: finite(request, "content")?,
        inset: finite(request, "inset")?,
        at: finite(request, "at")?,
    };
    if scroll.container <= 0.0 || scroll.content <= 0.0 {
        return Err("container and content must be positive".into());
    }
    let step = match request.get("move").and_then(Value::as_str) {
        None => None,
        Some("press") => Some(scroll::Move::Press { y: finite(request, "y")? }),
        Some("drag") => Some(scroll::Move::Drag { y: finite(request, "y")?, grab: finite(request, "grab")? }),
        Some("wheel") => Some(scroll::Move::Wheel { delta: finite(request, "delta")?, precise: yes(request, "precise")? }),
        Some("show") => {
            let anchor = request.get("anchor").is_some_and(|anchor| !anchor.is_null());
            Some(scroll::Move::Show {
                top: finite(request, "top")?,
                bottom: finite(request, "bottom")?,
                anchor: if anchor { Some(finite(request, "anchor")?) } else { None },
            })
        }
        Some(other) => return Err(format!("no move {other}")),
    };
    let grab = step.and_then(|step| scroll.apply(step));
    Ok(scroll.view(grab))
}

pub fn recording() -> Value {
    use base64::Engine;
    let (wav, bars) = audio::recording();
    json!({"wav": base64::engine::general_purpose::STANDARD.encode(wav), "bars": bars})
}

pub fn dollars(cents: i64) -> String {
    let whole = (cents / 100).to_string();
    let mut grouped = String::new();
    for (index, digit) in whole.chars().enumerate() {
        if index > 0 && (whole.len() - index).is_multiple_of(3) {
            grouped.push(',');
        }
        grouped.push(digit);
    }
    format!("${grouped}.{:02}", cents % 100)
}
