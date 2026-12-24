#include "../clients/windows/Capture/CaptureClock.h"
#include "../clients/windows/Probes/WindowCard.h"
#include "../clients/windows/third_party/tailremote/GraphicsCapture.h"
#include "../clients/windows/third_party/tailremote/CapturePolicy.h"
#include <cassert>
#include <chrono>
#include <cstddef>
#include <cstdio>
#include <vector>

struct TestFrame {
    std::int64_t units;
    unsigned* closes;

    explicit operator bool() const { return closes != nullptr; }
    void operator=(std::nullptr_t) { closes = nullptr; }
    auto SystemRelativeTime() const {
        assert(!*closes);
        return std::chrono::duration<std::int64_t, std::ratio<1, 10000000>>(units);
    }
    void Close() { ++*closes; }
};

struct TestState {
    std::vector<TestFrame> frames;
    std::size_t next = 0;
    bool open = false, cursor = false, running = false, refuseStart = false;
};

struct TestSession {
    TestState* state;
    explicit operator bool() const { return state != nullptr; }
    void operator=(std::nullptr_t) { state = nullptr; }
    void Close() { state->running = false; }
    void IsCursorCaptureEnabled(bool on) { state->cursor = on; }
    void StartCapture() {
        if (state->refuseStart) throw 2;
        state->running = true;
    }
};

struct TestPool {
    TestState* state;
    explicit operator bool() const { return state != nullptr; }
    void operator=(std::nullptr_t) { state = nullptr; }
    void Close() {
        assert(state->open && !state->running);
        state->open = false;
    }
    TestSession CreateCaptureSession(int) { return {state}; }

    TestFrame TryGetNextFrame() {
        assert(state->open && state->running);
        return state->next < state->frames.size() ? state->frames[state->next++] : TestFrame{};
    }
};

void testPendingCapture() {
    using Result = CaptureClock::Result;
    unsigned closes[5]{};
    TestState state{{{8000000, &closes[0]}, {9000000, &closes[1]}, {10000000, &closes[2]},
                     {10000000, &closes[3]}}};
    tv::CapturePool<TestPool, TestSession> frames{3};
    auto create = [&](int depth) {
        assert(depth == 3 && !state.open);
        state.open = true;
        return TestPool{&state};
    };
    frames.start(1, true, create);
    assert(state.cursor);
    frames.setCursor(false);
    assert(!state.cursor);
    CaptureClock clock;
    std::int64_t pending = 0, texture = 0;
    auto poll = [&](std::int64_t acquired, Result expected) {
        return frames.read([&](const auto& frame) {
            const auto result = clock.capture(frame, 10000000, acquired, pending, [&](const auto& fresh) {
                assert(!*fresh.closes);
                texture = fresh.units;
            });
            assert(result == expected);
        });
    };
    assert(poll(10000000, Result::fresh));
    assert(closes[0] == 1 && closes[1] == 1 && closes[2] == 1 && !closes[3]);
    assert(pending == 10000000 && texture == 10000000);
    assert(poll(11000000, Result::stale));
    assert(closes[3] == 1 && pending == 10000000 && texture == 10000000);
    auto unexpected = [](const auto&) { assert(false); };
    for (int fault : {1, 2}) {
        try {
            state.refuseStart = fault == 2;
            frames.start(1, false, [&](int depth) {
                if (fault == 1) throw 1;
                return create(depth);
            });
            assert(false);
        } catch (int error) {
            assert(error == fault && !state.open && !state.running);
            assert(!frames.read(unexpected));
        }
    }
    state.refuseStart = false;
    frames.start(1, true, create);
    state.frames.push_back({11308943, &closes[4]});
    assert(poll(11000000, Result::fresh));
    assert(closes[4] == 1 && pending == 11308943 && texture == 11308943);
    assert(!frames.read(unexpected));
    unsigned failed = 0;
    state.frames.push_back({12000000, &failed});
    try {
        frames.read([&](const auto& frame) {
            clock.capture(frame, 10000000, 12000000, pending, [](const auto&) { throw 42; });
        });
        assert(false);
    } catch (int error) {
        assert(error == 42 && failed == 1 && pending == 11308943);
    }
}

void testWarpPixels() {
    const uint8_t pixels[] = {
        0,0,255,255, 0,0,255,255, 255,0,0,255, 255,0,0,255, 11,22,33,44,
        0,0,255,255, 0,0,255,255, 255,0,0,255, 255,0,0,255, 55,66,77,88
    };
    std::vector<uint8_t> result(12);
    assert(!tv::bgraToNv12Bt601(pixels, 8, 4, 2, result.data()));
    assert(!tv::bgraToNv12Bt601(pixels, 20, 3, 2, result.data()));
    assert(tv::bgraToNv12Bt601(pixels, 20, 4, 2, result.data()));
    assert(result == std::vector<uint8_t>({82,82,41,41,82,82,41,41,90,240,240,110}));
}

void testWindowCard() {
    using Desktop = WindowCard::Desktop;
    using Step = WindowCard::Step;
    assert(WindowCard::unavailable(Desktop::disconnected));
    assert(WindowCard::unavailable(Desktop::locked));
    assert(!WindowCard::unavailable(Desktop::unknown));
    assert(!WindowCard::unavailable(Desktop::available));
    const std::uint8_t green[] = {0, 128, 0, 255};
    const std::uint8_t wrong[] = {0, 104, 0, 255};
    WindowCard empty;
    assert(empty.observe(999, nullptr, 0) == Step::wait);
    assert(empty.observe(1000, nullptr, 0) == Step::restart);
    assert(empty.observe(2999, nullptr, 0) == Step::wait);
    assert(empty.observe(3000, nullptr, 0) == Step::empty);
    WindowCard frozen;
    assert(frozen.observe(3000, nullptr, 1) == Step::stale);
    WindowCard mismatch;
    assert(mismatch.observe(1000, wrong, 0) == Step::restart);
    assert(mismatch.observe(3000, nullptr, 1) == Step::wrongColor);
    const std::uint8_t face[] = {240, 240, 240, 255};
    WindowCard unpainted;
    assert(unpainted.observe(0, face, 0) == Step::wait);
    assert(unpainted.lastPixel == 0xf0f0f0 && unpainted.mismatches == 1);
    WindowCard recovered;
    assert(recovered.observe(0, wrong, 0) == Step::wait);
    assert(recovered.observe(1100, nullptr, 0) == Step::restart);
    assert(recovered.observe(2000, green, 0) == Step::ready);
    assert(WindowCard{}.observe(10, green, 0) == Step::ready);
    std::puts("PASS WGC window card: disconnected, locked, empty, stale, mismatch, delayed recovery");
}

int main() {
    testWindowCard();
    testWarpPixels();
    testPendingCapture();
    using Result = CaptureClock::Result;
    const auto counterOf = [](std::int64_t units, std::int64_t frequency) {
        return units / 10000000 * frequency + units % 10000000 * frequency / 10000000;
    };
    for (const auto frequency : {10000000LL, 24000000LL, 3579545LL}) {
        CaptureClock clock;
        std::int64_t units = 100000000;
        for (const auto lead : {127300, 200000, 200001, 243094, 298328, 308943, 333333}) {
            const auto acquired = units * frequency / 10000000;
            const auto display = counterOf(units + lead, frequency);
            assert(clock.sample(units + lead, frequency, acquired) == Result::fresh);
            assert(clock.latest == display && clock.latest > acquired);
            assert(clock.sample(units + lead, frequency, acquired + 10) == Result::stale);
            assert(clock.sample(units + lead - 1, frequency, acquired + 20) == Result::stale);
            assert(clock.latest == display);
            units += 166667;
        }
        const auto requested = 12 * frequency;
        assert(clock.sample(119000000, frequency, requested + 100) == Result::fresh);
        assert(clock.latest == 119 * frequency / 10 && clock.latest < requested);
        assert(clock.sample(120300000, frequency, requested) == Result::fresh);
        assert(clock.latest == counterOf(120300000, frequency) && clock.latest > requested);
        assert(clock.sample(120300000, frequency, requested + 1) == Result::stale);
        assert(clock.sample(150000000, frequency, requested + 1) == Result::outOfRange);
        assert(clock.latest == counterOf(120300000, frequency));
        assert(clock.sample(120500000, frequency, requested + 2) == Result::fresh);
        assert(clock.latest == counterOf(120500000, frequency));
    }
    {
        CaptureClock clock;
        assert(clock.sample(100000000, 3579545, 35795450) == Result::fresh);
        assert(clock.sample(100000001, 3579545, 35795451) == Result::stale);
        assert(clock.lastUnits == 100000001 && clock.latest == counterOf(100000000, 3579545));
    }
    CaptureClock clock;
    assert(clock.sample(0, 10000000, 1) == Result::invalid);
    assert(clock.sample(1, 0, 1) == Result::invalid);
    assert(clock.sample(1, 10000000, 0) == Result::invalid);
    assert(clock.sample(INT64_MAX, 24000000, 1) == Result::overflow);
    assert(clock.latest == 0 && clock.lastUnits == 0);
    std::puts("PASS WGC capture clock: raw WGC display time with Intel leads, freshness, duplicates, invalid input, pending slots, frame leases, refresh retry");
}
