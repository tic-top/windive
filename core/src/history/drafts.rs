//! Composer draft bookkeeping: a prompt selected from history may only be sent
//! while the same account is signed in and the connection that captured it is
//! still up. Swift: `RealtimeHistory.Drafts`.
//!
//! Swift uses random UUIDs as generation and connection tokens; only their
//! equality matters, so a per-instance counter serves the same purpose.

use super::json::plain_token;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Ticket {
    pub text: String,
    selection: Option<u64>,
    connection: u64,
}

#[derive(Clone, Debug)]
pub struct Drafts {
    next_token: u64,
    generation: u64,
    connection: u64,
    selection: Option<u64>,
    account: Option<Vec<u8>>,
}

impl Default for Drafts {
    fn default() -> Self {
        Self { next_token: 2, generation: 0, connection: 1, selection: None, account: None }
    }
}

impl Drafts {
    pub fn new() -> Self {
        Self::default()
    }

    fn token(&mut self) -> u64 {
        self.next_token += 1;
        self.next_token
    }

    /// Changes whenever selected drafts become invalid.
    pub fn generation(&self) -> u64 {
        self.generation
    }

    pub fn has_account(&self) -> bool {
        self.account.is_some()
    }

    /// Returns true when the account changed (or was cleared), which
    /// invalidates every selected draft.
    pub fn update_account(&mut self, account_id: Option<&str>) -> bool {
        let next = account_id.filter(|id| plain_token(id)).map(|id| id.as_bytes().to_vec());
        if next.is_some() && next == self.account {
            return false;
        }
        self.account = next;
        self.generation = self.token();
        true
    }

    pub fn select(&mut self, text: &str) -> String {
        if !self.has_account() || text.is_empty() {
            return String::new();
        }
        self.selection = Some(self.generation);
        text.to_owned()
    }

    pub fn edited(&mut self, text: &str) {
        if text.is_empty() {
            self.selection = None;
        }
    }

    pub fn capture(&self, text: &str) -> Ticket {
        Ticket { text: text.to_owned(), selection: self.selection, connection: self.connection }
    }

    pub fn is_valid(&self, ticket: &Ticket) -> bool {
        if ticket.connection != self.connection || ticket.text.is_empty() {
            return false;
        }
        match ticket.selection {
            None => true,
            Some(origin) => self.has_account() && origin == self.generation,
        }
    }

    pub fn restore(&mut self, ticket: &Ticket) -> String {
        if !self.is_valid(ticket) {
            return String::new();
        }
        self.selection = ticket.selection;
        ticket.text.clone()
    }

    /// Invalidates selected drafts; true when one was selected.
    pub fn clear(&mut self) -> bool {
        self.generation = self.token();
        self.selection.is_some()
    }

    pub fn disconnect(&mut self) -> bool {
        self.connection = self.token();
        self.clear()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// `RealtimeHistory.probeDrafts`, assertion for assertion.
    #[test]
    fn probe_drafts() {
        let mut drafts = Drafts::new();
        let typed = drafts.capture("typed");
        assert!(drafts.select("unknown").is_empty());
        assert!(drafts.update_account(Some("first")));
        assert!(drafts.has_account());
        assert!(!drafts.clear());
        assert!(drafts.is_valid(&typed));
        assert!(!drafts.is_valid(&drafts.capture("")));

        let initial = drafts.generation();
        let selected = drafts.select("recent");
        drafts.edited(&selected);
        drafts.edited("recent edited");
        let ticket = drafts.capture("recent edited");
        drafts.edited("");
        assert!(!drafts.update_account(Some("first")));
        assert_eq!(drafts.generation(), initial);
        assert!(drafts.is_valid(&ticket));
        assert_eq!(drafts.restore(&ticket), "recent edited");
        assert!(drafts.clear());
        assert_ne!(drafts.generation(), initial);
        assert!(!drafts.is_valid(&ticket));
        assert!(!drafts.is_valid(&drafts.capture("recent edited")));
        assert!(drafts.restore(&ticket).is_empty());

        drafts.edited("");
        let in_flight = drafts.select("in flight");
        let outgoing = drafts.capture(&in_flight);
        drafts.edited("");
        drafts.edited("new typing");
        let replacement = drafts.capture("new typing");
        assert!(!drafts.clear());
        assert!(!drafts.is_valid(&outgoing));
        assert!(drafts.restore(&outgoing).is_empty());
        assert!(drafts.is_valid(&replacement));
        assert_eq!(drafts.restore(&replacement), "new typing");

        let first_account = drafts.select("first account");
        let pending = drafts.capture(&first_account);
        assert!(drafts.update_account(Some("second")));
        assert!(!drafts.is_valid(&pending));
        assert!(drafts.clear());
        assert!(drafts.update_account(Some("first")));
        assert!(!drafts.is_valid(&pending));
        assert!(drafts.restore(&pending).is_empty());

        drafts.edited("");
        let unsent = drafts.select("unsent");
        let before_disconnect = drafts.capture(&unsent);
        let connected = drafts.generation();
        assert!(drafts.disconnect());
        assert_ne!(drafts.generation(), connected);
        assert!(!drafts.is_valid(&before_disconnect));
        assert!(!drafts.is_valid(&typed));
        assert!(drafts.restore(&before_disconnect).is_empty());

        drafts.edited("");
        let reselected = drafts.select("unsent");
        let retry = drafts.capture(&reselected);
        drafts.edited("");
        assert!(drafts.is_valid(&retry));
        assert!(!drafts.is_valid(&before_disconnect));
        assert!(!drafts.disconnect());
        assert!(!drafts.is_valid(&retry));
        assert!(drafts.restore(&retry).is_empty());

        let before_logout = drafts.select("logout");
        let logged_out = drafts.capture(&before_logout);
        assert!(drafts.update_account(None));
        assert!(!drafts.has_account());
        assert!(!drafts.is_valid(&logged_out));
        assert!(drafts.clear());
        assert!(drafts.update_account(Some("bad id")));
        assert!(!drafts.has_account());
        assert!(drafts.select("unknown").is_empty());

        drafts.edited("");
        assert!(drafts.update_account(Some("\u{e9}")));
        let raw = drafts.select("exact");
        let exact = drafts.capture(&raw);
        assert!(drafts.update_account(Some("e\u{301}")));
        assert!(!drafts.is_valid(&exact));
    }
}
