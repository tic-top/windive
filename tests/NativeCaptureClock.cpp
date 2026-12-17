#include "../clients/windows/Capture/CaptureClock.h"
#include <cassert>
#include <cstdio>

int main() {
    using Result = CaptureClock::Result;
    for (const auto frequency : {10000000LL, 24000000LL, 3579545LL}) {
        CaptureClock clock;
        std::int64_t units = 100000000;
        for (const auto lead : {127300, 200000, 200001, 243094, 298328, 308943, 333333}) {
            const auto acquired = units * frequency / 10000000;
            assert(clock.sample(units + lead, frequency, acquired) == Result::fresh);
            assert(clock.latest == acquired);
            assert(clock.sample(units + lead, frequency, acquired + 10) == Result::stale);
            assert(clock.sample(units + lead - 1, frequency, acquired + 20) == Result::stale);
            assert(clock.latest == acquired);
            units += 166667;
        }
        const auto requested = 12 * frequency;
        assert(clock.sample(119000000, frequency, requested + 100) == Result::fresh);
        assert(clock.latest == 119 * frequency / 10 && clock.latest < requested);
        assert(clock.sample(120300000, frequency, requested) == Result::fresh);
        assert(clock.latest == requested);
        assert(clock.sample(120300001, frequency, requested) == Result::stale);
        assert(clock.sample(150000000, frequency, requested + 1) == Result::outOfRange);
        assert(clock.sample(120500000, frequency, requested + 2) == Result::fresh);
        assert(clock.latest == requested + 2);
    }
    CaptureClock clock;
    assert(clock.sample(0, 10000000, 1) == Result::invalid);
    assert(clock.sample(1, 0, 1) == Result::invalid);
    assert(clock.sample(1, 10000000, 0) == Result::invalid);
    assert(clock.sample(INT64_MAX, 24000000, 1) == Result::overflow);
    assert(clock.latest == 0 && clock.lastUnits == 0);
    std::puts("PASS WGC capture clock: Intel leads, freshness, duplicates, invalid input");
}
