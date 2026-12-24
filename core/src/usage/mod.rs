pub mod limit;
mod notice;

use std::collections::BTreeSet;

use serde_json::{Value, json};

use crate::session_info::{account_id, user_id};
use limit::{CreditWarning, UsageLimit};
use notice::{CONFIRMATION, Dismissals, Notice, Offsets};

const ENDPOINT: &str = "https://chatgpt.com/backend-api/wham/usage";
const TIMEOUT_SECONDS: u32 = 10;
const FRESH_SECONDS: f64 = 60.0;
const RETRY_SECONDS: f64 = 60.0;

#[derive(Clone, Debug, PartialEq, Eq)]
struct Account {
    id: String,
    user: Option<String>,
}

#[derive(Clone, Debug)]
struct Latest {
    limit: UsageLimit,
    valid_until: f64,
}

#[derive(Clone, Debug, Default)]
pub struct Usage {
    account: Option<Account>,
    model: Option<String>,
    latest: Option<Latest>,
    answered: bool,
    retry_at: Option<f64>,
    dismissals: Dismissals,
    dismissed_credit: Option<CreditWarning>,
    notice: Option<Notice>,
    awaiting: bool,
}

impl Usage {
    fn set_account(&mut self, account: Option<Account>) {
        if self.account == account {
            return;
        }
        self.account = account;
        self.latest = None;
        self.answered = false;
        self.retry_at = None;
        self.notice = None;
        self.awaiting = false;
    }

    fn credit_warning(&self) -> Option<&CreditWarning> {
        let limit = &self.latest.as_ref()?.limit;
        self.model
            .as_ref()
            .and_then(|model| limit.warnings_by_model.get(model))
            .or(limit.shared_warning.as_ref())
    }

    fn choose(&self, now: f64) -> Option<Notice> {
        let (account, latest) = (self.account.as_ref()?, self.latest.as_ref()?);
        let chosen = notice::choose(&latest.limit, &account.id, now, &self.dismissals);
        if self.model.is_none() || chosen.as_ref().is_some_and(|notice| notice.threshold == CONFIRMATION) {
            return chosen;
        }
        match self.credit_warning() {
            Some(warning) if self.dismissed_credit.as_ref() != Some(warning) => Some(Notice::credit(warning.clone())),
            Some(_) => chosen.filter(|notice| notice.threshold != limit::REACHED),
            None => chosen,
        }
    }

    fn refresh(&mut self, now: f64) {
        self.notice = self.choose(now);
        self.awaiting &= self.notice.as_ref().is_some_and(Notice::confirms);
    }

    fn receive(&mut self, limit: Option<UsageLimit>, now: f64) {
        let Some(account) = &self.account else { return };
        self.answered = true;
        self.retry_at = None;
        self.latest = limit.map(|limit| {
            self.dismissals.follow(&limit, &account.id, now);
            let valid_until = limit
                .active_windows(now)
                .iter()
                .map(|window| window.resets_at as f64)
                .fold(now + FRESH_SECONDS, f64::min);
            Latest { limit, valid_until }
        });
        if self.dismissed_credit.as_ref() != self.credit_warning() {
            self.dismissed_credit = None;
        }
        self.refresh(now);
    }

    fn dismiss(&mut self, now: f64) {
        let Some((account, notice)) = self.account.as_ref().zip(self.notice.take()) else { return };
        match notice.credit {
            Some(warning) => self.dismissed_credit = Some(warning),
            None => self.dismissals.insert(&account.id, notice.period, thresholds(notice.used, notice.threshold)),
        }
        self.awaiting = false;
        self.refresh(now);
    }

    fn state(&self, now: f64, offsets: Offsets) -> Value {
        let account = self.account.as_ref().map(|account| account.id.as_str());
        let confirms = self.notice.as_ref().is_some_and(Notice::confirms);
        let valid_until = self.latest.as_ref().map(|latest| latest.valid_until);
        let next = [valid_until, self.retry_at].into_iter().flatten().reduce(f64::max);
        let next = next.filter(|_| !confirms).map(|next| next.max(now));
        json!({
            "awaiting": self.awaiting,
            "nextPollAt": next,
            "expiresAt": self.notice.as_ref().and_then(|notice| notice.period.expires_at),
            "notice": self.notice.as_ref().zip(account).map(|(notice, account)| {
                notice.view(self.awaiting, account, now, offsets)
            }),
        })
    }
}

fn thresholds(used: i64, threshold: i64) -> BTreeSet<i64> {
    if threshold == limit::REACHED {
        return BTreeSet::from([threshold]);
    }
    (1..=(used / 10).min(9)).map(|step| step * 10).collect()
}

fn request(account: &str) -> Value {
    json!({
        "url": ENDPOINT, "timeoutSeconds": TIMEOUT_SECONDS,
        "headers": {
            "ChatGPT-Account-ID": account, "originator": "Codex Desktop", "OAI-App-Brand": "chatgpt",
            "x-openai-codex-pricing-chooser": "1",
        },
    })
}

pub fn call(handle: Option<&mut Usage>, input: &Value) -> Value {
    let bad = |message: &str| json!({"error": "badRequest", "message": message});
    let Some(usage) = handle else { return bad("a handle is required") };
    let Some(now) = input["now"].as_f64().filter(|now| now.is_finite()) else { return bad("now must be a number") };
    match input["op"].as_str() {
        Some("account") => {
            let account = input["token"].as_str().and_then(|token| {
                Some(Account { id: account_id(token)?, user: user_id(token) })
            });
            usage.set_account(account);
        }
        Some("model") => {
            usage.model = input["model"].as_str().map(str::to_owned);
            usage.refresh(now);
        }
        Some("request") => {
            return json!({"ok": usage.account.as_ref().map(|account| request(&account.id))});
        }
        Some("response") => {
            let Some(account) = &usage.account else { return bad("no account") };
            if input["accountId"].as_str() == Some(account.id.as_str()) {
                match input["status"].as_i64() {
                    Some(200) => {
                        let body = input["body"].as_str().and_then(|body| serde_json::from_str::<Value>(body).ok());
                        let Some(body) = body.filter(Value::is_object) else {
                            return json!({"error": "invalidResponse"});
                        };
                        let limit = UsageLimit::parse(&body, &account.id, account.user.as_deref());
                        usage.receive(limit, now);
                    }
                    Some(401) if input["retried"].as_bool() != Some(true) => return json!({"ok": {"retry": true}}),
                    Some(401 | 403) => usage.receive(None, now),
                    _ => return json!({"error": "unavailable"}),
                }
            }
        }
        Some("check") => {
            let expired = usage.latest.as_ref().is_none_or(|latest| now >= latest.valid_until);
            let fetched = input["fetched"].as_bool() == Some(true);
            if usage.account.is_some() && expired && !fetched {
                usage.answered = false;
                return json!({"ok": {"fetch": true}});
            }
            if usage.account.is_some() && fetched && !usage.answered {
                usage.retry_at = Some(now + RETRY_SECONDS);
            }
            usage.refresh(now);
            usage.awaiting = usage.notice.as_ref().is_some_and(Notice::confirms);
        }
        Some("refresh") => usage.refresh(now),
        Some("dismiss" | "confirm") => usage.dismiss(now),
        Some("cancel") => usage.awaiting = false,
        _ => return bad("unknown op"),
    }
    let reset = input["utcOffset"].as_i64().unwrap_or(0);
    let offsets = Offsets { reset, now: input["nowOffset"].as_i64().unwrap_or(reset) };
    json!({"ok": usage.state(now, offsets)})
}
