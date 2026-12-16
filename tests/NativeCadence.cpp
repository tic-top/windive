#include "SkydiveCore.h"
#include <bit>
#include <cstdint>
#include <iostream>
#include <string>

int main() {
    SkydiveVideoCadence state{};
    std::string record;
    unsigned traces = 0, ticks = 0;
    while (std::cin >> record) {
        std::uint64_t value;
        unsigned parameter;
        if (!(std::cin >> value >> parameter)) return 2;
        if (record == "init") {
            state = skydive_video_cadence_init(std::bit_cast<double>(value), parameter);
            ++traces;
            continue;
        }
        std::uint64_t expectedDelay, expectedNext;
        if (record != "tick" || traces == 0 || parameter > 1 ||
            !(std::cin >> expectedDelay >> expectedNext)) return 2;
        double delay = skydive_video_cadence_delay(&state, std::bit_cast<double>(value), parameter != 0);
        if (!state.has_next_time || std::bit_cast<std::uint64_t>(delay) != expectedDelay ||
            std::bit_cast<std::uint64_t>(state.next_time) != expectedNext) {
            std::cerr << "C++ cadence mismatch at tick " << ticks << '\n';
            return 1;
        }
        ++ticks;
    }
    if (traces != 6 || ticks != 4106) return 2;
    std::cout << "PASS C++ cadence through the C ABI, " << ticks << " ticks\n";
}
