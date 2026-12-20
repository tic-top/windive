#pragma once
#include <algorithm>
#include <cstdint>
#include <limits>

struct CaptureClock {
    static constexpr int timeoutMs = 2000;
    std::int64_t lastUnits = 0;
    std::int64_t latest = 0;
    std::int64_t lead = 0;
    bool reportedLead = false;

    enum class Result { fresh, stale, invalid, overflow, outOfRange, empty };

    template<class Frame, class Copy>
    Result capture(const Frame& frame, std::int64_t frequency, std::int64_t acquired, std::int64_t& stamp, Copy copy) {
        const auto result = sample(frame.SystemRelativeTime().count(), frequency, acquired);
        if (result == Result::fresh) {
            copy(frame);
            stamp = latest;
        }
        return result;
    }

    Result sample(std::int64_t units, std::int64_t frequency, std::int64_t acquired) {
        constexpr std::int64_t second = 10000000;
        if (units <= 0 || frequency <= 0 || frequency > 10000000000LL || acquired <= 0) return Result::invalid;
        if (units <= lastUnits) return Result::stale;
        const auto fraction = units % second * frequency / second;
        if (units / second > (std::numeric_limits<std::int64_t>::max() - fraction) / frequency) return Result::overflow;
        const auto counter = units / second * frequency + fraction;
        if (counter <= 0) return Result::invalid;
        lead = counter - acquired;
        if (lead > frequency * timeoutMs / 1000) return Result::outOfRange;
        lastUnits = units;
        const auto captured = std::min(counter, acquired);
        if (captured <= latest) return Result::stale;
        latest = captured;
        return Result::fresh;
    }
};
