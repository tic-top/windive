use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;

use SkydiveCore::network::{Counters, Inbound, Network, Outbound, ReceiverReport, Tracks};

struct Counting;

thread_local! {
    static ALLOCATIONS: Cell<usize> = const { Cell::new(0) };
}

unsafe impl GlobalAlloc for Counting {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        ALLOCATIONS.with(|count| count.set(count.get() + 1));
        unsafe { System.alloc(layout) }
    }

    unsafe fn dealloc(&self, pointer: *mut u8, layout: Layout) {
        unsafe { System.dealloc(pointer, layout) }
    }
}

#[global_allocator]
static ALLOCATOR: Counting = Counting;

fn counters(second: u64) -> Counters {
    let timestamp = second as f64;
    let inbound = Inbound { received: second * 50, lost: Some(0), jitter: Some(0.0) };
    let report = ReceiverReport { timestamp, fraction_lost: Some(0.0), jitter: Some(0.0) };
    let outbound = Outbound {
        packets: second * 100,
        retransmitted_packets: Some(0),
        bytes: second * 100_000,
        target_bitrate: None,
        total_send_delay: Some(0.0),
    };
    Counters {
        timestamp,
        rtt_milliseconds: Some(if (second / 10).is_multiple_of(2) { 400.0 } else { 20.0 }),
        available_outgoing_bits_per_second: Some(1e6),
        inbound: Tracks { audio: Some(inbound), video: None },
        receiver_reports: Tracks { audio: Some(report), video: Some(report) },
        outbound: Tracks { audio: Some(outbound), video: Some(outbound) },
    }
}

#[test]
fn sampling_the_network_does_not_allocate() {
    let mut network = Network::default();
    let mut changes = 0;
    let before = ALLOCATIONS.get();
    for second in 1..=100 {
        let slow = network.slow();
        network.sample(second * 1_000_000_000, Some(counters(second)));
        changes += usize::from(network.slow() != slow);
    }
    assert_eq!(ALLOCATIONS.get() - before, 0);
    assert_eq!(changes, 10);
}
