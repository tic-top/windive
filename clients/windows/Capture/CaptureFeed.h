#pragma once
#include "CaptureClock.h"
#include "../third_party/tailremote/GraphicsCapture.h"
#include <cmath>
#include <cstdint>
#include <cstdio>

template<class FramePool, class CaptureSession, class Clock = CaptureClock>
struct CaptureFeed {
    tv::CapturePool<FramePool, CaptureSession> frames{3};
    Clock clock;
    std::int64_t frequency = 0;
    unsigned emptyPolls = 0, staleFrames = 0;
    std::int64_t firstStale = 0, lastStale = 0;

    bool frozen() const {
        return firstStale && lastStale - firstStale >= frequency / 4;
    }

    template<class Copy>
    bool receive(std::int64_t& stamp, std::int64_t width, std::int64_t height, Copy copy) {
        auto result = CaptureClock::Result::empty;
        LARGE_INTEGER acquired{};
        frames.read([&](const auto& frame) {
            QueryPerformanceCounter(&acquired);
            const auto size = frame.ContentSize();
            if (size.Width != width || size.Height != height) {
                std::fprintf(stderr, "videoSite=frameSize line=%d expectedWidth=%lld expectedHeight=%lld actualWidth=%lld actualHeight=%lld\n",
                             __LINE__, static_cast<long long>(width), static_cast<long long>(height),
                             static_cast<long long>(size.Width), static_cast<long long>(size.Height));
                throw E_INVALIDARG;
            }
            result = clock.capture(frame, frequency, acquired.QuadPart, stamp, copy);
        });
        switch (result) {
        case CaptureClock::Result::empty:
            ++emptyPolls;
            return false;
        case CaptureClock::Result::stale:
            ++staleFrames;
            if (!firstStale || acquired.QuadPart - lastStale > frequency / 4) firstStale = acquired.QuadPart;
            lastStale = acquired.QuadPart;
            return false;
        case CaptureClock::Result::invalid:
            std::fprintf(stderr, "videoSite=clockInput line=%d frequency=%lld\n", __LINE__, static_cast<long long>(frequency));
            throw E_INVALIDARG;
        case CaptureClock::Result::overflow:
            std::fprintf(stderr, "videoSite=clockCounter line=%d\n", __LINE__);
            throw E_INVALIDARG;
        case CaptureClock::Result::outOfRange:
            std::fprintf(stderr, "videoSite=clockLead line=%d leadUs=%.0f limitUs=%d\n", __LINE__,
                         std::ceil(clock.lead * 1000000.0 / frequency), CaptureClock::timeoutMs * 1000);
            throw E_INVALIDARG;
        case CaptureClock::Result::fresh:
            firstStale = lastStale = 0;
            break;
        }
        if (!clock.reportedLead && clock.lead > frequency / 50) {
            std::fprintf(stderr, "videoContext=1 leadUs=%.0f\n", std::ceil(clock.lead * 1000000.0 / frequency));
            clock.reportedLead = true;
        }
        return true;
    }
};
