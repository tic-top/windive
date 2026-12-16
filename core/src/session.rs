//! Session sequencing checks shared by both clients.

/// Classifies an incoming batch sequence number against the last applied one.
///
/// Returns 1 to apply (first batch, or exactly the next one), 0 to drop a
/// duplicate or stale batch, and -1 when batches were skipped (resync needed).
pub fn batch(previous: Option<u64>, current: u64) -> i32 {
    let Some(previous) = previous else { return 1 };
    if current <= previous {
        0
    } else if current - previous == 1 {
        1
    } else {
        -1
    }
}

/// Whether a frame stamped `stamp` is fresh enough to act on.
///
/// A zero stamp is only fresh before anything was seen or interrupted. A real
/// stamp must be positive, not older than `latest`, newer than the last
/// interruption and not in the future relative to `now`.
pub fn fresh(latest: i64, interrupted: i64, stamp: i64, now: i64) -> bool {
    if stamp == 0 {
        return latest == 0 && interrupted == 0;
    }
    stamp > 0 && stamp >= latest && stamp > interrupted && stamp <= now
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn batch_sequence() {
        assert_eq!(batch(None, 0), 1);
        assert_eq!(batch(Some(4), 5), 1);
        assert_eq!(batch(Some(4), 4), 0);
        assert_eq!(batch(Some(4), 3), 0);
        assert_eq!(batch(Some(4), 6), -1);
        assert_eq!(batch(Some(0), u64::MAX), -1);
    }

    #[test]
    fn freshness() {
        assert!(fresh(0, 0, 0, 10));
        assert!(!fresh(1, 0, 0, 10));
        assert!(fresh(5, 3, 5, 10));
        assert!(!fresh(5, 5, 5, 10));
        assert!(!fresh(5, 3, 11, 10));
        assert!(!fresh(0, 0, -1, 10));
    }
}
