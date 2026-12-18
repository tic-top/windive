#pragma once
#include <cstdint>

struct WindowCard {
    enum class Desktop { available, disconnected, locked, unknown };
    enum class Step { wait, restart, ready, empty, stale, wrongColor };
    unsigned mismatches = 0;
    bool restarted = false;

    static bool unavailable(Desktop desktop) {
        return desktop == Desktop::disconnected || desktop == Desktop::locked;
    }

    Step observe(double elapsedMs, const std::uint8_t* bgra, unsigned staleFrames) {
        if (bgra) {
            if (bgra[0] < 24 && bgra[1] > 104 && bgra[1] < 152 && bgra[2] < 24) return Step::ready;
            ++mismatches;
        }
        if (elapsedMs >= 3000) {
            if (mismatches) return Step::wrongColor;
            return staleFrames ? Step::stale : Step::empty;
        }
        if (!restarted && elapsedMs >= 1000) {
            restarted = true;
            return Step::restart;
        }
        return Step::wait;
    }
};
