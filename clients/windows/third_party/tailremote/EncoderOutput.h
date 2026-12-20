#pragma once
#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <optional>

namespace tv {
struct EncodedPacket {
    const uint8_t* data = nullptr;
    size_t size = 0;
    int64_t pts = 0;
    bool key = false;
    bool rewritten = false;
};

class EncoderOutput {
    struct Submission {
        int64_t time;
        int64_t pts;
    };
    std::deque<Submission> pending;
    bool skipped = false;
    bool usedOrder = false;

public:
    enum class Result { waiting, matched, ambiguous };
    bool ordered = false;

    void accepted(int64_t time, int64_t pts) {
        pending.push_back({time, pts});
    }

    Result complete(bool produced, std::optional<int64_t> source, std::optional<int64_t> time, EncodedPacket& packet) {
        if (!produced) return Result::waiting;
        if (pending.empty()) return Result::ambiguous;
        auto match = std::find_if(pending.begin(), pending.end(), [&](const Submission& input) {
            return source ? input.pts == *source : input.time == time;
        });
        if (match == pending.end()) {
            if (source || !ordered || skipped) return Result::ambiguous;
            match = pending.begin();
            usedOrder = true;
        } else if (match != pending.begin()) {
            if (!source && usedOrder) return Result::ambiguous;
            skipped = true;
        }
        packet.pts = match->pts;
        packet.rewritten = time != match->time;
        pending.erase(pending.begin(), match + 1);
        return Result::matched;
    }
};
}
