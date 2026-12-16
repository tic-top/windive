//! Compares the Rust port with the original C core (tests/reference, symbols
//! renamed to ref_*) on edge cases and pseudo-random inputs, bit for bit.
//! Run with `cargo test --features c-reference`.
#![cfg(feature = "c-reference")]

use SkydiveCore::VideoCadence;
use SkydiveCore::ffi::*;
use std::os::raw::c_int;

unsafe extern "C" {
    fn ref_skydive_batch(initialized: c_int, previous: u64, current: u64) -> c_int;
    fn ref_skydive_fresh(latest: i64, interrupted: i64, stamp: i64, now: i64) -> c_int;
    fn ref_skydive_frame_prefix(
        output: *mut u8,
        capacity: c_int,
        capture: u64,
        submitted_us: i64,
        display_us: i64,
        view: *const u8,
        view_size: c_int,
    ) -> c_int;
    fn ref_skydive_video_cadence_init(fps: f64, display_fps: f64) -> VideoCadence;
    fn ref_skydive_video_cadence_delay(state: *mut VideoCadence, time: f64, allow_early: bool) -> f64;
    fn ref_skydive_video_cadence_reset(state: *mut VideoCadence);
    fn skydive_abi_check() -> c_int;
}

/// xorshift64*, deterministic so failures reproduce.
struct Rng(u64);
impl Rng {
    fn next(&mut self) -> u64 {
        self.0 ^= self.0 >> 12;
        self.0 ^= self.0 << 25;
        self.0 ^= self.0 >> 27;
        self.0.wrapping_mul(0x2545_f491_4f6c_dd1d)
    }
    fn pick<T: Copy>(&mut self, items: &[T]) -> T {
        items[(self.next() % items.len() as u64) as usize]
    }
}

const EDGES_U64: [u64; 7] = [0, 1, 2, 3, u64::MAX - 1, u64::MAX, 1 << 63];
const EDGES_I64: [i64; 8] = [0, 1, -1, 2, i64::MIN, i64::MAX, 1_000_000, -1_000_000];

fn same(a: f64, b: f64) -> bool {
    a.to_bits() == b.to_bits() || (a.is_nan() && b.is_nan())
}

fn same_state(a: &VideoCadence, b: &VideoCadence) -> bool {
    same(a.interval, b.interval)
        && same(a.early_allowance, b.early_allowance)
        && same(a.next_time, b.next_time)
        && a.has_next_time == b.has_next_time
}

#[test]
fn header_matches_rust_abi() {
    assert_eq!(unsafe { skydive_abi_check() }, 0);
}

#[test]
fn batch_matches_c() {
    let mut rng = Rng(0x5eed_0001);
    for _ in 0..200_000 {
        let init = rng.next() as c_int & 1;
        let previous = if rng.next() & 1 == 0 { rng.pick(&EDGES_U64) } else { rng.next() % 64 };
        let current = match rng.next() % 3 {
            0 => previous.wrapping_add(rng.next() % 4),
            1 => rng.pick(&EDGES_U64),
            _ => rng.next(),
        };
        assert_eq!(
            skydive_batch(init, previous, current),
            unsafe { ref_skydive_batch(init, previous, current) },
            "batch({init}, {previous}, {current})"
        );
    }
}

#[test]
fn fresh_matches_c() {
    let mut rng = Rng(0x5eed_0002);
    let value = |rng: &mut Rng| match rng.next() % 3 {
        0 => rng.pick(&EDGES_I64),
        1 => (rng.next() % 12) as i64 - 2,
        _ => rng.next() as i64,
    };
    for _ in 0..200_000 {
        let (l, i, s, n) = (value(&mut rng), value(&mut rng), value(&mut rng), value(&mut rng));
        assert_eq!(skydive_fresh(l, i, s, n), unsafe { ref_skydive_fresh(l, i, s, n) }, "fresh({l}, {i}, {s}, {n})");
    }
}

#[test]
fn frame_prefix_matches_c() {
    let mut rng = Rng(0x5eed_0003);
    // Bytes biased toward 0..=3 so emulation prevention triggers often.
    let byte = |rng: &mut Rng| if rng.next().is_multiple_of(3) { rng.next() as u8 } else { (rng.next() % 4) as u8 };
    let word = |rng: &mut Rng| {
        let mut bytes = [0u8; 8];
        bytes.iter_mut().for_each(|b| *b = byte(rng));
        u64::from_be_bytes(bytes)
    };
    for round in 0..100_000 {
        let (capture, submitted, display) = (word(&mut rng), word(&mut rng) as i64, word(&mut rng) as i64);
        let mut view = [0u8; 12];
        view.iter_mut().for_each(|b| *b = byte(&mut rng));
        let view_size = rng.pick(&[10, 10, 10, 0, 9, 11]);
        let view_ptr = if round % 7 == 0 { std::ptr::null() } else { view.as_ptr() };
        let capacity = rng.pick(&[104, 104, 200, 103, 0, -1]);
        let mut ours = [0xaau8; 200];
        let mut theirs = [0xaau8; 200];
        let a = unsafe {
            skydive_frame_prefix(ours.as_mut_ptr(), capacity, capture, submitted, display, view_ptr, view_size)
        };
        let b = unsafe {
            ref_skydive_frame_prefix(theirs.as_mut_ptr(), capacity, capture, submitted, display, view_ptr, view_size)
        };
        assert_eq!(a, b, "length, round {round}");
        assert_eq!(ours, theirs, "bytes, round {round}");
    }
    // Null output.
    assert_eq!(unsafe { skydive_frame_prefix(std::ptr::null_mut(), 104, 1, 2, 3, std::ptr::null(), 0) }, 0);
}

#[test]
fn cadence_matches_c() {
    let mut rng = Rng(0x5eed_0004);
    let rates = [0.0, -1.0, 0.5, 1.0, 2.0, 10.0, 15.0, 24.0, 30.0, 59.94, 60.0, 120.0, 144.0, f64::NAN, f64::INFINITY];
    let mut ticks = 0;
    for _ in 0..2_000 {
        let (fps, display) = (rng.pick(&rates), rng.pick(&rates));
        let mut ours = skydive_video_cadence_init(fps, display);
        let mut theirs = unsafe { ref_skydive_video_cadence_init(fps, display) };
        assert!(same_state(&ours, &theirs), "init({fps}, {display})");
        let mut time = (rng.next() % 100_000) as f64 / 7.0;
        for _ in 0..500 {
            // Mix on-schedule, slightly early, late and backwards timestamps.
            time = match rng.next() % 6 {
                0 if ours.has_next_time => ours.next_time - ours.early_allowance * (rng.next() % 3) as f64 / 2.0,
                1 => time - (rng.next() % 50) as f64 / 1000.0,
                2 => time + (rng.next() % 2000) as f64 / 1000.0,
                _ => time + 1.0 / rng.pick(&[30.0, 60.0, 59.94, 120.0]),
            };
            if rng.next().is_multiple_of(97) {
                unsafe {
                    skydive_video_cadence_reset(&mut ours);
                    ref_skydive_video_cadence_reset(&mut theirs);
                }
            }
            let early = rng.next() & 1 == 0;
            let a = unsafe { skydive_video_cadence_delay(&mut ours, time, early) };
            let b = unsafe { ref_skydive_video_cadence_delay(&mut theirs, time, early) };
            assert!(same(a, b) && same_state(&ours, &theirs), "delay at {time}, early {early}");
            ticks += 1;
        }
    }
    assert_eq!(ticks, 1_000_000);
}
