#pragma once
#include <algorithm>
#include <atomic>

void sendBytes(const void* data, DWORD length) {
    DWORD sent = 0;
    if (!WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), data, length, &sent, nullptr) || sent != length)
        videoFailure(E_ABORT, "pipeWrite", __LINE__);
}

void deliverFrame(const BYTE* data, DWORD length, const Slot* slot) {
    target.verify();
    LONGLONG stamp = slot ? slot->captured.QuadPart : 0;
    static const bool measure = GetEnvironmentVariableW(L"SKYDIVE_PIPE_TIMING", nullptr, 0) != 0;
    DWORD wireLength = measure && slot ? length | 0x80000000u : length;
    const double encodeMs = measure && slot ? nowMs() - slot->submitted : 0;
    sendBytes(&wireLength, sizeof(wireLength));
    sendBytes(&stamp, sizeof(stamp));
    if (target.strip) {
        static const BYTE none[10]{};
        sendBytes(slot ? slot->viewPayload : none, 10);
    }
    if (measure && slot) sendBytes(&encodeMs, sizeof(encodeMs));
    if (length) sendBytes(data, length);
}

void deliverEncoded(const BYTE* data, DWORD length, const Slot& slot) { deliverFrame(data, length, &slot); }

struct CaptureRefresh {
    LARGE_INTEGER requested{};
    LONGLONG oldest = 0;
    double deadline = 0, lastRequest = 0, restartAt = 0;
    int attempts = 0;

    void request(double now) {
        QueryPerformanceCounter(&requested);
        lastRequest = now;
        if (!deadline) {
            oldest = requested.QuadPart;
            deadline = now + CaptureClock::timeoutMs;
        }
        if (!restartAt) restartAt = now + 50;
    }

    void acknowledge(LONGLONG captured) {
        if (captured <= oldest) return;
        if (captured > requested.QuadPart) {
            *this = {};
            return;
        }
        oldest = requested.QuadPart;
        deadline = lastRequest + CaptureClock::timeoutMs;
        attempts = 0;
    }

    template<class Feed>
    void poll(Feed& source, double now) {
        if (now >= deadline) {
            std::fprintf(stderr, "videoSite=%s line=%d staleFrames=%u emptyPolls=%u\n",
                         source.clock.latest > oldest ? "encoderTimeout" : "captureRefresh", __LINE__, source.staleFrames, source.emptyPolls);
            throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }
        if (!restartAt || now < restartAt || attempts >= 5) return;
        target.verify();
        ++attempts;
        try {
            source.restart(cursorCaptured());
            restartAt = nowMs() + (100 << (attempts - 1));
        } catch (const winrt::hresult_error& error) {
            std::fprintf(stderr, "Capture refresh hr=%08lx\n", long(error.code()));
            if (attempts >= 5) {
                std::fprintf(stderr, "videoSite=captureRefresh line=%d refreshFailures=%d\n", __LINE__, attempts);
                throw;
            }
            restartAt = nowMs() + 100;
        }
    }
};

template<class Feed, class Composition>
void runVideoLoop(Feed& source, Composition& composer, TailEncoder& encoder, ID3D11DeviceContext* context, bool pattern,
                  bool composing, double refresh, const std::atomic_bool& closed, HANDLE timer) {
    auto cadence = skydive_video_cadence_init(encoder.fps, refresh);
    auto control = GetStdHandle(STD_INPUT_HANDLE);
    double start = nowMs(), lastFrame = start, retry = start;
    int next = 0, pendingTick = 0;
    unsigned noCredit = 0, noSlot = 0;
    Slot* pending = nullptr;
    bool force = target.single;
    double heartbeat = start;
    double blockedSince = -1;
    CaptureRefresh refreshRequest;
    auto requestKey = [&] {
        pending = nullptr;
        force = true;
        if (!pattern) refreshRequest.request(nowMs());
    };
    for (;;) {
        if (closed.load()) videoFailure(E_ABORT, "captureClosed", __LINE__);
        encoder.pump();
        if (refreshRequest.deadline) refreshRequest.acknowledge(encoder.lastIdrCapture);
        if (encoder.keyFrameLost) {
            encoder.keyFrameLost = false;
            requestKey();
        }
        if (!pattern && !refreshRequest.deadline && source.frozen()) requestKey();
        if (target.single && encoder.matched) return;
        DWORD available = 0;
        if (!PeekNamedPipe(control, nullptr, 0, nullptr, &available, nullptr)) break;
        while (available--) {
            BYTE command;
            DWORD received;
            if (!ReadFile(control, &command, 1, &received, nullptr) || !received) return;
            if (command == 'Q') {
                BYTE estimate[4];
                for (BYTE& part : estimate)
                    if (!ReadFile(control, &part, 1, &received, nullptr) || !received) return;
                available -= std::min<DWORD>(available, sizeof estimate);
                encoder.setEstimate(int64_t(estimate[0]) | int64_t(estimate[1]) << 8 | int64_t(estimate[2]) << 16 | int64_t(estimate[3]) << 24);
            }
            if (command == 'K' || command == 'R') requestKey();
            if ((command == 'H' || command == 'S') && !pattern && cursorHidden != (command == 'H')) {
                cursorHidden = command == 'H';
                try { source.frames.setCursor(cursorCaptured()); }
                catch (const winrt::hresult_error& error) { std::fprintf(stderr, "Cursor capture hr=%08lx\n", long(error.code())); }
                if (composing) composer.captureCursorIn(cursorCaptured());
                pending = nullptr;
                force = true;
            }
            if (command == 'B' || command == 'G') {
                source.blue = command == 'B';
                pending = nullptr;
                force = true;
            }
        }
        double now = nowMs();
        if (composing) composer.refresh(context, now);
        if (refreshRequest.deadline) refreshRequest.poll(source, now);
        if (encoder.credits) blockedSince = -1;
        else if (blockedSince < 0) blockedSince = now;
        bool stalled = (blockedSince >= 0 && now - blockedSince > CaptureClock::timeoutMs) ||
                       (!encoder.pending.empty() && now - encoder.pending.begin()->second.submitted > CaptureClock::timeoutMs);
        bool idle = !pattern && encoder.matched > 0 && encoder.credits > 0 && !pending &&
                    encoder.pending.empty() && source.emptyPolls && !noSlot;
        if (idle && now - heartbeat >= 200 && now - lastFrame >= 200) {
            deliverFrame(nullptr, 0, nullptr);
            heartbeat = now;
        }
        if (stalled || (encoder.credits && !idle && now - lastFrame > CaptureClock::timeoutMs && !pending && encoder.pending.empty())) {
            std::fprintf(stderr, "Video timeout 2s: emptyPolls=%u staleFrames=%u noCredit=%u noSlot=%u credits=%d submitted=%d matched=%d\n",
                source.emptyPolls, source.staleFrames, noCredit, noSlot, encoder.credits, encoder.submitted, encoder.matched);
            std::fprintf(stderr, "videoSite=%s line=%d emptyPolls=%u staleFrames=%u noCredit=%u noSlot=%u credits=%d submitted=%d matched=%d skipped=%d unmatched=%d\n",
                stalled ? "encoderTimeout" : "captureTimeout", __LINE__, source.emptyPolls, source.staleFrames, noCredit, noSlot,
                encoder.credits, encoder.submitted, encoder.matched, encoder.skipped, encoder.unmatched);
            throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }
        bool fresh = false;
        int tick = int((now-start)*0.06);
        bool gated = composing && !composer.thumbnailsReady() && now - start < 1000;
        if (!encoder.credits) ++noCredit;
        if (!gated && (!target.single || !encoder.submitted) && (!pattern || (tick >= next && (!pending || tick > pendingTick)))) {
            auto slot = std::find_if(source.slots.begin(), source.slots.end(), [](const Slot& entry){ return !entry.busy; });
            if (slot == source.slots.end()) ++noSlot;
            else if (source.render(tick, context, *slot)) {
                if (refreshRequest.deadline) {
                    if (slot->captured.QuadPart <= refreshRequest.requested.QuadPart) continue;
                    refreshRequest.restartAt = 0;
                }
                source.emptyPolls = source.staleFrames = noSlot = 0;
                pending = &*slot;
                pendingTick = std::max(next, tick);
                fresh = true;
                lastFrame = nowMs();
            }
        }
        if (pending && encoder.credits && (fresh || nowMs() >= retry)) {
            double ready = nowMs();
            double delay = skydive_video_cadence_delay(&cadence, ready/1000, fresh);
            if (delay > 0) retry = ready + delay*1000;
            else {
                if (force) {
                    encoder.requestKey();
                    force = false;
                }
                noCredit = 0;
                encoder.submit(*pending, pendingTick);
                if (target.single) encoder.finishSingle(*pending, pendingTick);
                next = pendingTick + 1;
                pending = nullptr;
            }
        }
        LARGE_INTEGER wait{};
        wait.QuadPart = pending && encoder.credits ? -std::clamp<LONGLONG>(LONGLONG((retry-nowMs())*10000),1,5000) : -5000;
        if (!SetWaitableTimer(timer, &wait, 0, nullptr, nullptr, FALSE)) videoFailure(E_FAIL, "timerSet", __LINE__);
        WaitForSingleObject(timer, 10);
    }
    skydive_video_cadence_reset(&cadence);
}
