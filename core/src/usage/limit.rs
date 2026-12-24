use std::collections::BTreeMap;

use serde_json::{Map, Value};

pub const REACHED: i64 = 100;

#[derive(Clone, Debug, PartialEq)]
pub struct Window {
    pub used: i64,
    pub seconds: i64,
    pub resets_at: i64,
    pub trial: bool,
    pub will_reset: bool,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CreditWarning {
    pub text: String,
    pub dismissal_id: Option<String>,
    pub has_credits: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Recovery {
    AddCredits,
    AddWorkspaceCredits,
    GetMoreUsage,
    RequestMore,
    ViewUsage,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct UsageLimit {
    pub reached: bool,
    pub primary: Option<Window>,
    pub secondary: Option<Window>,
    pub exhausted_reset_at: Option<i64>,
    pub has_credits: bool,
    pub shared_warning: Option<CreditWarning>,
    pub warnings_by_model: BTreeMap<String, CreditWarning>,
    pub recovery: Option<Recovery>,
}

type Object = Map<String, Value>;

fn integer(value: Option<&Value>) -> Option<i64> {
    let value = value?;
    value.as_i64().or_else(|| value.as_f64().filter(|number| number.fract() == 0.0).map(|number| number as i64))
}

fn text<'a>(object: &'a Object, key: &str) -> Option<&'a str> {
    object.get(key)?.as_str()
}

fn dictionary<'a>(object: &'a Object, key: &str) -> Option<&'a Object> {
    object.get(key)?.as_object()
}

fn window(limits: &Object, key: &str) -> Option<Window> {
    let window = dictionary(limits, key)?;
    Some(Window {
        used: integer(window.get("used_percent")).filter(|used| *used >= 0)?,
        seconds: integer(window.get("limit_window_seconds")).filter(|seconds| *seconds >= 1)?,
        resets_at: integer(window.get("reset_at")).filter(|at| *at >= 1)?,
        trial: false,
        will_reset: window.get("will_reset").and_then(Value::as_bool).unwrap_or(true),
    })
}

fn credits(object: &Object) -> bool {
    dictionary(object, "credits").is_some_and(|credits| {
        ["has_credits", "unlimited"].iter().any(|key| credits.get(*key).and_then(Value::as_bool) == Some(true))
    })
}

fn warning(value: Option<&Value>) -> Option<CreditWarning> {
    let object = value?.as_object()?;
    if text(object, "banner_type")? != "credits" {
        return None;
    }
    Some(CreditWarning {
        text: text(object, "description").filter(|text| !text.is_empty())?.to_owned(),
        dismissal_id: text(object, "dismissal_id").map(str::to_owned),
        has_credits: credits(object),
    })
}

fn model(object: &Object) -> Option<&str> {
    text(object, "model_slug").or_else(|| text(object, "blocked_model_slug"))
}

fn warnings(body: &Object) -> (Option<CreditWarning>, BTreeMap<String, CreditWarning>) {
    let mut by_model = BTreeMap::new();
    if let Some(sidebar) = dictionary(body, "sidebar_usage_warnings") {
        for (slug, value) in dictionary(sidebar, "by_model").into_iter().flatten() {
            by_model.extend(warning(Some(value)).map(|warning| (slug.clone(), warning)));
        }
        return (warning(sidebar.get("default")), by_model);
    }
    let found = warning(body.get("rate_limit_warning"));
    match (dictionary(body, "rate_limit_warning").and_then(model), found) {
        (Some(slug), Some(found)) => {
            by_model.insert(slug.to_owned(), found);
            (None, by_model)
        }
        (_, found) => (found, by_model),
    }
}

fn actions(upsell: &Object) -> impl Iterator<Item = (&str, &Object)> {
    upsell
        .get("ctas")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .filter_map(Value::as_object)
        .filter_map(|entry| Some((text(entry, "action")?, entry)))
}

fn requests_from_admin(upsell: &Object, admin_url: &str) -> bool {
    actions(upsell)
        .find(|(action, _)| *action == "request_increase")
        .is_some_and(|(_, entry)| text(entry, "request_url") == Some(admin_url))
}

fn recovery(upsell: &Object, admin_url: &str) -> Option<Recovery> {
    if model(upsell).is_some() || upsell.get("ctas").and_then(Value::as_array).is_none() {
        return None;
    }
    let offers = |names: &[&str]| actions(upsell).any(|(action, _)| names.contains(&action));
    let buys = offers(&["add_credits", "buy_credits"]);
    let asks_admin = requests_from_admin(upsell, admin_url);
    let member = || {
        if offers(&[
            "notify_owner",
            "contact_owner",
            "request_usage",
            "request_increase",
            "request_increase_usage_settings",
        ]) {
            Some(Recovery::RequestMore)
        } else {
            offers(&["view_usage"]).then_some(Recovery::ViewUsage)
        }
    };
    match text(upsell, "banner_type")? {
        "plus_rate_limit_reached" | "pro_rate_limit_reached" | "prolite_rate_limit_reached" => {
            buys.then_some(Recovery::AddCredits)
        }
        "workspace_owner_credits_depleted" | "workspace_owner_usage_limit_reached" if asks_admin => {
            Some(Recovery::GetMoreUsage)
        }
        "workspace_owner_credits_depleted" => buys.then_some(Recovery::AddWorkspaceCredits),
        "business_rate_limit_reached" if asks_admin => Some(Recovery::GetMoreUsage),
        "business_rate_limit_reached" if buys => Some(Recovery::AddWorkspaceCredits),
        "business_rate_limit_reached"
        | "cbp_rate_limit_reached"
        | "workspace_member_credits_depleted"
        | "workspace_member_usage_limit_reached" => member(),
        _ => None,
    }
}

fn exhausted_reset(upsell: &Object) -> Option<i64> {
    if model(upsell).is_some() {
        return None;
    }
    let plan = text(upsell, "banner_type")?.strip_suffix("_rate_limit_reached")?;
    ["plus", "prolite", "pro", "free_trial", "go_trial", "free_or_go", "business", "cbp", "legacy"]
        .contains(&plan)
        .then(|| integer(upsell.get("reset_at")))
        .flatten()
}

fn encoded(value: &str) -> String {
    let mut text = String::with_capacity(value.len());
    for byte in value.bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'.' | b'_' | b'~' => text.push(byte as char),
            _ => text.push_str(&format!("%{byte:02X}")),
        }
    }
    text
}

impl Recovery {
    pub fn copy_id(self) -> &'static str {
        match self {
            Self::AddCredits | Self::AddWorkspaceCredits => "usage.addCredits",
            Self::GetMoreUsage => "usage.getMore",
            Self::RequestMore => "usage.requestMore",
            Self::ViewUsage => "usage.view",
        }
    }

    pub fn url(self, account: &str) -> String {
        let account = encoded(account);
        match self {
            Self::AddCredits => format!("https://chatgpt.com/pricing/credits?source=skydive&account_id={account}"),
            Self::AddWorkspaceCredits => {
                format!("https://chatgpt.com/pricing/credits?audience=workspace&account_id={account}")
            }
            Self::GetMoreUsage => {
                format!("https://chatgpt.com/admin/members?tab=requests&account_id={account}&manage_usage=1")
            }
            Self::RequestMore | Self::ViewUsage => {
                format!("https://chatgpt.com/settings/usage?account_id={account}")
            }
        }
    }
}

impl UsageLimit {
    pub fn parse(body: &Value, account: &str, user: Option<&str>) -> Option<Self> {
        let body = body.as_object()?;
        if text(body, "account_id")? != account || user.is_some_and(|user| text(body, "user_id") != Some(user)) {
            return None;
        }
        let limits = dictionary(body, "rate_limit");
        let primary = limits.and_then(|limits| window(limits, "primary_window"));
        let secondary = limits.and_then(|limits| window(limits, "secondary_window"));
        let (shared_warning, warnings_by_model) = warnings(body);
        if primary.is_none() && secondary.is_none() && shared_warning.is_none() && warnings_by_model.is_empty() {
            return None;
        }
        let upsell = dictionary(body, "rate_limit_upsell");
        let admin_url = Recovery::GetMoreUsage.url(account);
        let kind = dictionary(body, "rate_limit_reached_type").and_then(|reached| text(reached, "type"));
        let depleted = upsell.filter(|upsell| {
            kind == Some("workspace_owner_credits_depleted")
                && text(upsell, "banner_type") == kind
                && requests_from_admin(upsell, &admin_url)
        });
        let depleted_reset = depleted.and_then(|upsell| integer(upsell.get("reset_at"))).filter(|reset| {
            [&primary, &secondary].into_iter().flatten().any(|window| window.used >= REACHED && window.resets_at == *reset)
        });
        let flag = |key: &str| limits.and_then(|limits| limits.get(key)).and_then(Value::as_bool);
        let limited = flag("limit_reached").or(flag("allowed").map(|allowed| !allowed)).unwrap_or(false);
        Some(Self {
            reached: kind == Some("rate_limit_reached") && limited || depleted_reset.is_some(),
            exhausted_reset_at: depleted_reset.or_else(|| upsell.and_then(exhausted_reset)),
            has_credits: credits(body)
                || shared_warning.as_ref().is_some_and(|warning| warning.has_credits)
                || warnings_by_model.values().any(|warning| warning.has_credits),
            recovery: upsell.and_then(|upsell| recovery(upsell, &admin_url)),
            primary,
            secondary,
            shared_warning,
            warnings_by_model,
        })
    }

    pub fn active_windows(&self, now: f64) -> Vec<&Window> {
        [&self.primary, &self.secondary].into_iter().flatten().filter(|window| now < window.resets_at as f64).collect()
    }
}
