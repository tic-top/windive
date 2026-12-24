use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use super::copy;
use crate::permission_flight::stops_waiting;

const POLL: f64 = 0.08;
const APPEARANCE_POLL: f64 = 0.1;
const HIDDEN_POLL: f64 = 0.25;
const AWAY_POLL: f64 = 0.2;
const MISSING_READS: u32 = 10;
const ACCESS_INTERVAL: f64 = 0.2;
const PREFLIGHT_INTERVAL: f64 = 0.75;
const SETTLE: f64 = 0.65;
const GAP: f64 = 8.0;
const NARROWEST: f64 = 192.0;
const COMFORTABLE: f64 = 248.0;
const WIDEST: f64 = 294.0;
const PICKER_TITLE_BAR: f64 = 52.0;
const AUTHENTICATION_BUNDLES: [&str; 2] = ["com.apple.SecurityAgent", "com.apple.LocalAuthenticationRemoteService"];
const AUTHENTICATION_OWNERS: [&str; 2] = ["SecurityAgent", "LocalAuthenticationRemoteService"];
const RECENT_APPS_BUNDLE: &str = "com.apple.settings.PrivacySecurity.extension";

#[derive(Clone, Copy, Debug, PartialEq, Deserialize)]
pub struct Rect(f64, f64, f64, f64);

impl Rect {
    fn max_x(self) -> f64 {
        self.0 + self.2
    }

    fn max_y(self) -> f64 {
        self.1 + self.3
    }

    fn mid_y(self) -> f64 {
        self.1 + self.3 / 2.0
    }

    fn inset(self, x: f64, y: f64) -> Self {
        Self(self.0 + x, self.1 + y, self.2 - 2.0 * x, self.3 - 2.0 * y)
    }

    fn holds(self, (x, y): (f64, f64)) -> bool {
        (self.0..self.max_x()).contains(&x) && (self.1..self.max_y()).contains(&y)
    }

    fn contains(self, other: Self) -> bool {
        self.0 <= other.0 && self.1 <= other.1 && other.max_x() <= self.max_x() && other.max_y() <= self.max_y()
    }

    fn intersects(self, other: Self) -> bool {
        self.0 < other.max_x() && other.0 < self.max_x() && self.1 < other.max_y() && other.1 < self.max_y()
    }

    fn union(self, other: Self) -> Self {
        let (x, y) = (self.0.min(other.0), self.1.min(other.1));
        Self(x, y, self.max_x().max(other.max_x()) - x, self.max_y().max(other.max_y()) - y)
    }

    fn flipped(self, primary_height: f64) -> Self {
        Self(self.0, primary_height - self.max_y(), self.2, self.3)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Level {
    Normal,
    ModalPanel,
    PopUpMenu,
    Other,
}

#[derive(Clone, Debug, Deserialize)]
pub struct Window {
    id: u32,
    pid: i32,
    level: Level,
    frame: Rect,
    #[serde(default)]
    owner: String,
    #[serde(default)]
    bundle: String,
}

#[derive(Deserialize)]
pub struct Application {
    pid: i32,
    #[serde(default)]
    bundle: String,
}

#[derive(Clone, Copy, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Access {
    None,
    Limited,
    Full,
}

#[derive(Deserialize)]
pub struct Tick {
    at: f64,
    settings: Option<i32>,
    front: Option<Application>,
    windows: Vec<Window>,
    access: Option<Access>,
    own: Option<u32>,
}

#[derive(Clone, Copy, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Kind {
    Control,
    Capture,
}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Stage {
    Pane,
    PickerAuthentication,
    Picker,
    Selection,
    Authentication,
    Unknown,
    RecentlyRequested,
    Scope,
    Warning,
    ScopedList,
    NestedSheet,
    ScopeAuthentication,
    RemoveApp,
    RemovalAuthentication,
    CheckAppList,
    Restart,
}

impl Stage {
    fn name(self) -> &'static str {
        match self {
            Self::Pane => "pane",
            Self::PickerAuthentication => "pickerAuthentication",
            Self::Picker => "picker",
            Self::Selection => "selection",
            Self::Authentication => "authentication",
            Self::Unknown => "unknown",
            Self::RecentlyRequested => "recentlyRequested",
            Self::Scope => "scope",
            Self::Warning => "warning",
            Self::ScopedList => "scopedList",
            Self::NestedSheet => "nestedSheet",
            Self::ScopeAuthentication => "scopeAuthentication",
            Self::RemoveApp => "removeApp",
            Self::RemovalAuthentication => "removalAuthentication",
            Self::CheckAppList => "checkAppList",
            Self::Restart => "restart",
        }
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Recovery {
    Chooser,
    ExistingEntry,
}

#[derive(Clone, Copy, PartialEq)]
enum Foreground {
    Settings,
    Authentication,
    Other,
}

impl Foreground {
    fn read(tick: &Tick, settings: i32) -> Self {
        match &tick.front {
            Some(front) if front.pid == settings => Self::Settings,
            Some(front) if AUTHENTICATION_BUNDLES.contains(&front.bundle.as_str()) => Self::Authentication,
            _ => Self::Other,
        }
    }
}

struct Observation {
    main: Window,
    sheets: Vec<Window>,
    recent_apps_menu: bool,
    authentication: bool,
    foreground: Foreground,
    below: Option<u32>,
}

impl Observation {
    fn read(tick: &Tick, settings: i32, kind: Kind) -> Option<Self> {
        let index = tick.windows.iter().position(|window| {
            window.pid == settings && window.level == Level::Normal && window.frame.2 > 600.0 && window.frame.3 >= 470.0
        })?;
        let main = tick.windows[index].clone();
        let above = &tick.windows[..index];
        let mut sheets: Vec<Window> =
            above.iter().filter(|window| window.pid == settings && is_sheet(window, &main, kind)).cloned().collect();
        if let [first, second, ..] = sheets.as_slice()
            && covers_accessory(second, first)
        {
            sheets.remove(0);
        }
        let authentication = above.iter().any(|window| {
            AUTHENTICATION_OWNERS.contains(&window.owner.as_str()) && window.frame.intersects(main.frame)
        });
        let recent_apps_menu = kind == Kind::Control
            && sheets.is_empty()
            && !authentication
            && above.iter().any(|window| {
                let menu = window.frame.inset(75.0, 75.0);
                window.level == Level::PopUpMenu
                    && window.bundle == RECENT_APPS_BUNDLE
                    && menu.3 >= 80.0
                    && menu.intersects(main.frame)
            });
        let foreground = Foreground::read(tick, settings);
        let below = tick.windows[index + 1..]
            .iter()
            .find(|window| window.pid != settings && window.level == Level::Normal)
            .map(|window| window.id);
        Some(Self { main, sheets, recent_apps_menu, authentication, foreground, below })
    }

    fn busy(&self) -> bool {
        !self.sheets.is_empty() || self.authentication || self.recent_apps_menu
    }

    fn visible(&self) -> bool {
        match self.foreground {
            Foreground::Other => false,
            Foreground::Settings if !self.authentication => true,
            Foreground::Settings | Foreground::Authentication => self.sheets.first().is_some_and(asks_password),
        }
    }
}

fn is_sheet(window: &Window, main: &Window, kind: Kind) -> bool {
    let touches = window.frame.intersects(main.frame);
    if window.level == Level::ModalPanel {
        return kind == Kind::Capture || touches;
    }
    let accessory = kind == Kind::Capture && window.frame.2 < 128.0 && window.frame.3 < 128.0;
    window.level == Level::Normal && !accessory && touches
}

fn covers_accessory(sheet: &Window, accessory: &Window) -> bool {
    let (icon, body) = (accessory.frame, sheet.frame);
    accessory.level == Level::Normal
        && sheet.level == Level::Normal
        && icon.2 < 128.0
        && icon.3 < 128.0
        && body.2 < 320.0
        && body.2 < body.3
        && body.holds((icon.0 + icon.2 / 2.0, icon.mid_y()))
}

fn asks_password(window: &Window) -> bool {
    window.level == Level::Normal && window.frame.2 < 320.0 && window.frame.2 * 300.0 <= window.frame.3 * 260.0
}

#[derive(Clone, Copy)]
struct Pending {
    stage: Stage,
    since: f64,
}

struct Guide {
    kind: Kind,
    stage: Stage,
    entry: Stage,
    recovery: Option<Recovery>,
    pending: Option<Pending>,
    saw_picker: bool,
    saw_picker_authentication: bool,
    saw_final_authentication: bool,
    picker: Option<Window>,
    selected_picker: Option<u32>,
    choice: Option<u32>,
    list: Option<u32>,
}

impl Guide {
    fn new(kind: Kind) -> Self {
        Self {
            kind,
            stage: Stage::Pane,
            entry: Stage::Pane,
            recovery: None,
            pending: None,
            saw_picker: false,
            saw_picker_authentication: false,
            saw_final_authentication: false,
            picker: None,
            selected_picker: None,
            choice: None,
            list: None,
        }
    }

    fn reset(&mut self) {
        let Self { kind, stage, entry, recovery, pending, .. } = *self;
        *self = Self { stage, entry, recovery, pending, ..Self::new(kind) };
    }

    fn recover_if_removing(&mut self) {
        if self.entry == Stage::RemoveApp {
            self.recovery = Some(Recovery::ExistingEntry);
        }
    }

    fn enter(&mut self, entry: Stage) {
        self.entry = entry;
        if self.stage == Stage::Pane {
            self.recover_if_removing();
        }
    }

    fn shows_picker(&self) -> bool {
        let leaving = self.kind == Kind::Capture && self.pending.is_some_and(|pending| pending.stage == Stage::Pane);
        !leaving && matches!(self.stage, Stage::Picker | Stage::Selection)
    }

    fn is_picker(&mut self, sheet: &Window) -> bool {
        let known = self.picker.as_ref().is_some_and(|picker| picker.id == sheet.id);
        let picker = sheet.level == Level::ModalPanel && (known || sheet.frame.2 >= 550.0);
        if picker {
            self.picker = Some(sheet.clone());
        }
        picker
    }

    fn classify(&mut self, observed: &Observation, granted: bool, at: f64) -> Stage {
        if observed.recent_apps_menu {
            return Stage::RecentlyRequested;
        }
        let Some(sheet) = observed.sheets.first() else { return Stage::Pane };
        let asks = asks_password(sheet);
        let removing = self.entry == Stage::RemoveApp;
        if let Some(pending) = self.pending
            && pending.stage == Stage::Pane
            && (!asks || (self.stage == Stage::ScopeAuthentication && removing))
            && self.list.is_some_and(|list| !observed.sheets.iter().any(|sheet| sheet.id == list))
            && at - pending.since >= 0.22
        {
            self.reset();
        }
        let found = observed.sheets.iter().rev().find(|sheet| {
            sheet.level == Level::Normal
                && match self.list {
                    Some(list) => sheet.id == list,
                    None => {
                        self.kind == Kind::Control
                            && self.choice != Some(sheet.id)
                            && (440.0..=480.0).contains(&sheet.frame.2)
                            && (self.choice.is_some() || sheet.frame.3 < 350.0)
                    }
                }
        });
        if let Some(list) = found {
            return if list.id == sheet.id { Stage::ScopedList } else { Stage::NestedSheet };
        }
        if self.list.is_some() {
            return if asks { Stage::ScopeAuthentication } else { Stage::NestedSheet };
        }
        if asks {
            return if self.stage == Stage::RemovalAuthentication || (self.choice.is_none() && removing) {
                Stage::RemovalAuthentication
            } else if self.choice.is_some() || self.saw_picker {
                Stage::Authentication
            } else {
                Stage::PickerAuthentication
            };
        }
        if self.is_picker(sheet) {
            return if self.selected_picker == Some(sheet.id) { Stage::Selection } else { Stage::Picker };
        }
        let (width, height) = (sheet.frame.2, sheet.frame.3);
        if sheet.level != Level::Normal {
            return Stage::Unknown;
        }
        match self.kind {
            Kind::Capture
                if (granted || self.saw_picker) && (240.0..=285.0).contains(&width) && height < 300.0 =>
            {
                Stage::Restart
            }
            Kind::Control if (480.0..=590.0).contains(&width) => {
                if height < width * 0.8 {
                    self.choice = Some(sheet.id);
                    Stage::Scope
                } else if self.choice == Some(sheet.id) {
                    Stage::Warning
                } else {
                    Stage::Unknown
                }
            }
            Kind::Capture | Kind::Control => Stage::Unknown,
        }
    }

    fn hold(&self, proposed: Stage) -> Option<f64> {
        match proposed {
            Stage::Pane => Some(match self.stage {
                Stage::PickerAuthentication => 2.5,
                Stage::Picker | Stage::Selection => 0.65,
                Stage::Authentication
                | Stage::ScopedList
                | Stage::ScopeAuthentication
                | Stage::RemovalAuthentication => 1.0,
                Stage::Scope if self.kind != Kind::Control => 0.22,
                Stage::Scope if self.entry == Stage::RemoveApp => 1.5,
                Stage::Scope => 0.65,
                _ => 0.22,
            }),
            Stage::Unknown | Stage::ScopedList => Some(0.22),
            Stage::Warning if self.stage == Stage::Authentication => Some(1.0),
            _ => None,
        }
    }

    fn update(&mut self, observed: &Observation, granted: bool, at: f64) {
        let proposed = self.classify(observed, granted, at);
        if granted && proposed == Stage::Pane && self.kind == Kind::Capture && self.shows_picker() {
            self.pending = Some(Pending { stage: Stage::Pane, since: at });
            return;
        }
        if granted && proposed == Stage::Pane {
            return;
        }
        if proposed != self.stage
            && let Some(hold) = self.hold(proposed)
        {
            match self.pending {
                Some(pending) if pending.stage == proposed => {
                    if at - pending.since < hold {
                        return;
                    }
                }
                _ => {
                    self.pending = Some(Pending { stage: proposed, since: at });
                    return;
                }
            }
        }
        if proposed == Stage::Pane && self.stage == Stage::ScopeAuthentication && self.entry == Stage::Unknown {
            return;
        }
        self.pending = None;
        match proposed {
            Stage::Pane => {
                self.reset();
                self.recover_if_removing();
            }
            Stage::PickerAuthentication => self.saw_picker_authentication = true,
            Stage::Picker => self.saw_picker = true,
            Stage::Authentication => self.saw_final_authentication = true,
            Stage::RecentlyRequested => self.reset(),
            Stage::Scope => self.selected_picker = None,
            Stage::ScopedList => {
                if self.kind == Kind::Control {
                    self.recovery = Some(Recovery::Chooser);
                    self.saw_picker = false;
                    self.saw_picker_authentication = false;
                }
                self.list = observed.sheets.first().map(|sheet| sheet.id);
            }
            Stage::ScopeAuthentication if self.recovery == Some(Recovery::Chooser) => self.enter(Stage::Unknown),
            Stage::RemovalAuthentication => self.recover_if_removing(),
            _ => {}
        }
        self.stage = proposed;
    }

    fn click(&mut self, point: (f64, f64)) {
        if self.stage == Stage::Picker
            && let Some(picker) = &self.picker
            && picker.frame.inset(0.0, PICKER_TITLE_BAR).holds(point)
        {
            self.selected_picker = Some(picker.id);
            self.stage = Stage::Selection;
        }
    }

    fn step(&self) -> Stage {
        if self.stage == Stage::Pane { self.entry } else { self.stage }
    }

    fn steps(&self) -> Vec<Stage> {
        let mut steps = match self.recovery {
            Some(Recovery::Chooser) => vec![Stage::ScopedList, Stage::ScopeAuthentication],
            Some(Recovery::ExistingEntry) => vec![Stage::RemoveApp, Stage::RemovalAuthentication],
            None => Vec::new(),
        };
        let control = self.kind == Kind::Control;
        steps.push(if self.entry == Stage::CheckAppList { Stage::CheckAppList } else { Stage::Pane });
        if control && !self.saw_picker {
            steps.push(Stage::RecentlyRequested);
        }
        if self.saw_picker_authentication || (!control && !self.saw_final_authentication) {
            steps.push(Stage::PickerAuthentication);
        }
        if !control || self.saw_picker {
            steps.extend([Stage::Picker, Stage::Selection]);
        }
        if control {
            steps.extend([Stage::Scope, Stage::Warning, Stage::Authentication]);
        } else {
            if self.saw_final_authentication {
                steps.push(Stage::Authentication);
            }
            steps.push(Stage::Restart);
        }
        steps
    }
}

#[derive(Clone, Copy, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Preflight {
    Denied,
    Undecided,
    Unavailable,
}

#[derive(Default)]
struct EntryDecision {
    last_check: Option<f64>,
    running: Option<u64>,
    checks: u64,
}

impl EntryDecision {
    fn update(&mut self, guide: &mut Guide, access: Access, busy: bool, at: f64) -> Option<u64> {
        if busy || access == Access::Limited {
            self.last_check = None;
            self.running = None;
            if !busy {
                guide.enter(Stage::RemoveApp);
            }
            return None;
        }
        let recent = self.last_check.is_some_and(|last| at - last < PREFLIGHT_INTERVAL);
        if self.running.is_some() || (guide.stage == Stage::Pane && recent) {
            return None;
        }
        self.last_check = Some(at);
        self.checks += 1;
        self.running = Some(self.checks);
        self.running
    }

    fn answer(&mut self, guide: &mut Guide, check: u64, result: Preflight) {
        if self.running == Some(check) {
            self.running = None;
            guide.enter(match result {
                Preflight::Denied => Stage::RemoveApp,
                Preflight::Undecided => Stage::Pane,
                Preflight::Unavailable => Stage::CheckAppList,
            });
        }
    }
}

struct Grant {
    access: Access,
    read_at: Option<f64>,
    had_no_selected_apps: bool,
    newly_limited: bool,
    granted_at: Option<f64>,
}

impl Grant {
    fn update(&mut self, access: Access, at: f64) {
        self.access = access;
        self.read_at = Some(at);
        self.had_no_selected_apps |= access != Access::Limited;
        self.newly_limited = self.had_no_selected_apps && access == Access::Limited;
        self.granted_at = if access == Access::Full { self.granted_at.or(Some(at)) } else { None };
    }

    fn settled(&self, kind: Kind, at: f64) -> bool {
        self.newly_limited
            || self.granted_at.is_some_and(|since| kind == Kind::Control || at - since >= SETTLE)
    }
}

struct Shown {
    main: Window,
    sheets: Vec<Window>,
    below: Option<u32>,
}

pub struct Sidebar {
    application: String,
    touch_id: bool,
    guide: Guide,
    decision: EntryDecision,
    grant: Grant,
    requested_at: Option<f64>,
    launched_at: Option<f64>,
    seen: bool,
    missing: u32,
    shown: Option<Shown>,
}

impl Sidebar {
    pub fn new(kind: Kind, application: String, touch_id: bool) -> Self {
        Self {
            application,
            touch_id,
            guide: Guide::new(kind),
            decision: EntryDecision::default(),
            grant: Grant {
                access: Access::None,
                read_at: None,
                had_no_selected_apps: false,
                newly_limited: false,
                granted_at: None,
            },
            requested_at: None,
            launched_at: None,
            seen: false,
            missing: 0,
            shown: None,
        }
    }

    pub fn tick(&mut self, tick: &Tick) -> Value {
        self.shown = None;
        if let Some(access) = tick.access {
            self.grant.update(access, tick.at);
        }
        let requested = tick.at - *self.requested_at.get_or_insert(tick.at);
        let Some(settings) = tick.settings else {
            return self.unseen(tick.at, self.launched_at.is_some() || stops_waiting(requested, None));
        };
        let launched = tick.at - *self.launched_at.get_or_insert(tick.at);
        let Some(observed) = Observation::read(tick, settings, self.guide.kind) else {
            let away = Foreground::read(tick, settings) == Foreground::Other;
            self.missing = if self.seen && !away { self.missing + 1 } else { 0 };
            let gone = self.missing >= MISSING_READS || (!self.seen && stops_waiting(requested, Some(launched)));
            return self.unseen(tick.at, gone);
        };
        self.seen = true;
        self.missing = 0;
        let check = (self.guide.kind == Kind::Control && self.grant.read_at.is_some())
            .then(|| self.decision.update(&mut self.guide, self.grant.access, observed.busy(), tick.at))
            .flatten();
        if !observed.busy() && self.grant.settled(self.guide.kind, tick.at) {
            return ended();
        }
        if !observed.visible() {
            let wait = if observed.foreground == Foreground::Other { AWAY_POLL } else { HIDDEN_POLL };
            return self.hidden(tick.at, wait, check);
        }
        self.guide.update(&observed, self.grant.access == Access::Full, tick.at);
        if self.guide.stage == Stage::NestedSheet {
            return self.hidden(tick.at, POLL, check);
        }
        let enters = observed.sheets.is_empty() && self.guide.stage == Stage::Pane;
        let shown = Shown { main: observed.main, sheets: observed.sheets, below: observed.below };
        let Rect(x, y, width, height) = shown.main.frame;
        let frame = [x, y, width, height];
        let placed = tick.own.is_some() && shown.below == tick.own;
        self.shown = Some(shown);
        json!({
            "state": "shown",
            "settings": frame,
            "stage": self.guide.stage.name(),
            "step": self.guide.step().name(),
            "steps": self.guide.steps().into_iter().map(|step| self.row(step)).collect::<Vec<_>>(),
            "showsApplication": self.guide.shows_picker(),
            "placed": placed,
            "enters": enters,
            "preflight": check,
            "readAccess": self.reads_access(tick.at + POLL),
            "wait": POLL,
        })
    }

    pub fn answer(&mut self, check: u64, result: Preflight) {
        self.decision.answer(&mut self.guide, check, result);
    }

    pub fn click(&mut self, point: (f64, f64)) {
        self.guide.click(point);
    }

    fn reads_access(&self, at: f64) -> bool {
        self.grant.read_at.is_none_or(|last| at - last >= ACCESS_INTERVAL - 1e-9)
    }

    fn unseen(&self, at: f64, gone: bool) -> Value {
        if gone || self.grant.settled(self.guide.kind, at) {
            return ended();
        }
        self.hidden(at, if self.seen { AWAY_POLL } else { APPEARANCE_POLL }, None)
    }

    fn hidden(&self, at: f64, wait: f64, check: Option<u64>) -> Value {
        json!({"state": "hidden", "preflight": check, "readAccess": self.reads_access(at + wait), "wait": wait})
    }

    fn row(&self, step: Stage) -> Value {
        json!({"id": step.name(), "text": segments(&self.text(step))})
    }

    fn text(&self, step: Stage) -> String {
        let capture = self.guide.kind == Kind::Capture;
        let id = match step {
            Stage::Pane if capture => "sidebar.addBelowCapture",
            Stage::Pane => "sidebar.addBelowApps",
            Stage::PickerAuthentication if capture && self.touch_id => "sidebar.promptedTouchID",
            Stage::PickerAuthentication if capture => "sidebar.promptedPassword",
            Stage::PickerAuthentication
            | Stage::Authentication
            | Stage::ScopeAuthentication
            | Stage::RemovalAuthentication => {
                if self.touch_id { "sidebar.touchID" } else { "sidebar.password" }
            }
            Stage::Picker => "sidebar.drag",
            Stage::Selection => "sidebar.add",
            Stage::RecentlyRequested => "sidebar.recent",
            Stage::Scope => "sidebar.override",
            Stage::Warning => "sidebar.warnings",
            Stage::ScopedList => "sidebar.done",
            Stage::RemoveApp => "sidebar.remove",
            Stage::CheckAppList => "sidebar.removeOrAdd",
            Stage::Restart => "sidebar.later",
            Stage::Unknown | Stage::NestedSheet => return String::new(),
        };
        copy::text(id, &[("app", json!(self.application))])
    }

    pub fn width(&self, visible: Rect, primary_height: f64) -> Option<f64> {
        self.shown.as_ref().map(|shown| shown.beside(visible, primary_height).1)
    }

    pub fn place(&self, visible: Rect, primary_height: f64, fitting: f64) -> Option<Value> {
        let shown = self.shown.as_ref()?;
        let (x, width, covers) = shown.beside(visible, primary_height);
        let settings = shown.main.frame.flipped(primary_height);
        let height = fitting.ceil().min(visible.3);
        let middle = shown.around(primary_height).mid_y();
        let y = (middle - height * 0.5).round().min(visible.max_y() - height).max(visible.1);
        let mut frame = Rect(x, y, width, height);
        let mut above = covers;
        if let ([sheet], Kind::Capture, true) = (shown.sheets.as_slice(), self.guide.kind, self.guide.shows_picker()) {
            let sheet = sheet.frame.flipped(primary_height);
            let (x, near, none) = beside(settings, visible);
            if !settings.intersects(sheet)
                && near == width
                && !none
                && let Some(clear) = clear_of(Rect(x, y, width, height), sheet, visible)
            {
                frame = clear;
                above = false;
            }
        }
        let front = shown.sheets.first().unwrap_or(&shown.main);
        Some(json!({
            "frame": [frame.0, frame.1, frame.2, frame.3],
            "scrolls": visible.3 < fitting.ceil(),
            "level": if above { front.level } else { Level::Normal },
            "above": above.then_some(front.id),
            "below": (!above).then_some(shown.main.id),
        }))
    }
}

fn ended() -> Value {
    json!({"state": "ended"})
}

impl Shown {
    fn around(&self, primary_height: f64) -> Rect {
        self.sheets.iter().fold(self.main.frame.flipped(primary_height), |around, sheet| {
            around.union(sheet.frame.flipped(primary_height))
        })
    }

    fn beside(&self, visible: Rect, primary_height: f64) -> (f64, f64, bool) {
        beside(self.around(primary_height), visible)
    }
}

pub fn beside(around: Rect, visible: Rect) -> (f64, f64, bool) {
    let right = visible.max_x() - around.max_x() - GAP;
    let left = around.0 - visible.0 - GAP;
    if right.max(left) < NARROWEST {
        return (visible.0, visible.2.min(NARROWEST), true);
    }
    let (x, width) = if right >= COMFORTABLE || right >= left {
        (around.max_x() + GAP, right.min(WIDEST))
    } else {
        let width = left.min(WIDEST);
        (around.0 - GAP - width, width)
    };
    (x.min(visible.max_x() - width).max(visible.0), width, false)
}

pub fn clear_of(panel: Rect, sheet: Rect, visible: Rect) -> Option<Rect> {
    let blocked = sheet.inset(-GAP, -GAP);
    if !panel.intersects(blocked) {
        return Some(panel);
    }
    let under = Rect(panel.0, panel.1 + (blocked.1 - panel.max_y()), panel.2, panel.3);
    let over = Rect(panel.0, panel.1 + (blocked.max_y() - panel.1), panel.2, panel.3);
    let distance = |candidate: Rect| (candidate.mid_y() - panel.mid_y()).abs();
    match (visible.contains(under), visible.contains(over)) {
        (true, true) if distance(over) < distance(under) => Some(over),
        (true, _) => Some(under),
        (false, true) => Some(over),
        (false, false) => None,
    }
}

fn segments(text: &str) -> Vec<Value> {
    text.split("**")
        .enumerate()
        .filter(|(_, part)| !part.is_empty())
        .map(|(index, part)| json!({"text": part, "strong": index % 2 == 1}))
        .collect()
}
