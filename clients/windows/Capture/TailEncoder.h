// TailRemote's encoder (third_party/tailremote, AGPL-3.0) behind the interface streamVideo uses.
// Included by GpuVideo.cpp after GpuProbe.cpp (Slot, nowMs, HR).
#pragma once
#include "../third_party/tailremote/Encoder.h"
#include "../third_party/tailremote/CapturePolicy.h"
#include <cmath>
#include <cstring>
#include <map>
#include <memory>
#include <string>

namespace tv {
std::string formatHr(HRESULT result, const char* operation) {
    char text[160];
    std::snprintf(text, sizeof(text), "%s (HRESULT 0x%08lX)", operation, static_cast<unsigned long>(result));
    return text;
}
} // namespace tv

bool containsIdr(const uint8_t* data, size_t length) {
    for (size_t index = 0; index + 3 < length; ++index)
        if (!data[index] && !data[index+1] && data[index+2] == 1 && (data[index+3] & 31) == 5) return true;
    return false;
}

// tv::Encoder::encode copies the texture before it returns, so a slot is free again right away;
// `pending` keeps only what deliverFrame needs from each submitted frame.
//
// Output rules, so a misbehaving encoder never ends the stream:
// - an empty sample means the encoder skipped that frame (Adreno X1-85, 2026-12-17): drop it;
// - output that skips older submissions means those were dropped too;
// - a timestamp the encoder rewrote belongs to the oldest submission (no B-frames, in order);
// - nothing is delivered before the first IDR, and an IDR request stays open until one with a
//   newer capture arrives; a lost one sets `keyFrameLost` so the caller fetches a fresh capture.
struct TailEncoder {
    void (*deliver)(const BYTE*, DWORD, const Slot&) = nullptr;
    std::unique_ptr<tv::Encoder> encoder;
    ComPtr<ID3D11Texture2D> readback;
    ComPtr<ID3D11DeviceContext> context;
    std::vector<uint8_t> nv12;
    std::string implementation;
    std::map<int64_t, Slot> pending;
    int credits = 1, submitted = 0, matched = 0, skipped = 0, unmatched = 0;
    bool keyFrameLost = false;
    LONGLONG origin = 0, frequency = 1;
    LONGLONG lastIdrCapture = 0;
    int64_t lastPts = -1;
    int64_t ceiling = 0;
    double fps = 60, quality = 1;
    // An IDR is owed to every capture submitted after `keyAfter`; `keyPts` is the submission asked
    // to be one (-1: none in flight).
    bool wantKey = true, started = false;
    int64_t keyAfter = -1, keyPts = -1;

    // Hardware encoders on the capture GPU first, then on other GPUs, then Microsoft's software MFT,
    // each measured on `sample` (tv::selectEncoder).
    void setup(ID3D11Texture2D* sample) {
        LARGE_INTEGER rate{};
        QueryPerformanceFrequency(&rate);
        frequency = rate.QuadPart;
        std::string error;
        D3D11_TEXTURE2D_DESC desc{};
        sample->GetDesc(&desc);
        ceiling = skydive_target_bitrate((int64_t)desc.Width * (int64_t)desc.Height, fps, quality);
        const int bitrate = int(ceiling);
        if (desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM) {
            ComPtr<ID3D11Device> device;
            sample->GetDevice(&device);
            device->GetImmediateContext(&context);
            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = desc.MiscFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            HR(device->CreateTexture2D(&desc, nullptr, &readback));
            nv12.resize(size_t(desc.Width) * desc.Height * 3 / 2);
            encoder = tv::selectNv12Encoder(desc.Width, desc.Height, tv::VideoCodec::H264, int(std::ceil(fps)), bitrate, implementation, {}, &error);
        } else {
            encoder = tv::selectEncoder(sample, 0, tv::VideoCodec::H264, int(std::ceil(fps)), bitrate, implementation, {}, &error);
        }
        if (!encoder) {
            std::fprintf(stderr, "No H264 encoder: %s\n", error.c_str());
            videoFailure(E_FAIL, "encoderSelect", __LINE__);
        }
        std::fprintf(stderr, "encoder=%s name=%s bitrate=%d\n", implementation.c_str(), encoder->friendlyName().c_str(), bitrate);
    }

    void setEstimate(int64_t estimate) {
        SkydiveEncoderRate rate{};
        if (skydive_encoder_rate(ceiling, estimate, &rate)) encoder->setBitrate(int(rate.average));
    }

    void requestKey() {
        wantKey = true;
        keyAfter = lastPts;
        keyPts = -1;
    }

    void lostKey() {
        keyPts = -1;
        keyFrameLost = true;
    }

    void output(const tv::EncodedPacket& packet) {
        if (packet.rewritten) ++unmatched;
        auto found = pending.find(packet.pts);
        if (found == pending.end()) fail("encoderPoll", __LINE__, E_FAIL);
        for (auto entry = pending.begin(); entry != found; ++skipped) {
            if (entry->first == keyPts) lostKey();
            entry = pending.erase(entry);
        }
        const int64_t pts = found->first;
        Slot frame = std::move(found->second);
        pending.erase(found);
        if (!packet.size) {
            if (pts == keyPts) lostKey();
            ++skipped;
            return;
        }
        const bool idr = containsIdr(packet.data, packet.size);
        if (pts == keyPts) {
            keyPts = -1;
            if (!idr) keyFrameLost = true;
        }
        if (idr && pts > keyAfter) wantKey = false;
        if (!started && !idr) return;
        started = true;
        ++matched;
        deliver(packet.data, DWORD(packet.size), frame);
        if (idr) lastIdrCapture = frame.captured.QuadPart;
    }

    void submit(Slot& slot, int tick) {
        if (!origin) origin = slot.captured.QuadPart - 1;
        int64_t pts = (slot.captured.QuadPart - origin) * 90000 / frequency;
        if (pts <= lastPts) pts = lastPts + 1;
        lastPts = pts;
        const bool key = wantKey && keyPts < 0;
        if (key) keyPts = pts;
        Slot& frame = pending[pts];
        frame.captured = slot.captured;
        frame.tick = slot.tick = tick;
        frame.submitted = slot.submitted = nowMs();
        std::memcpy(frame.viewPayload, slot.viewPayload, sizeof frame.viewPayload);
        ++submitted;
        std::string error;
        auto deliverPacket = [this](const tv::EncodedPacket& packet) { output(packet); };
        if (readback) {
            D3D11_TEXTURE2D_DESC expected{}, actual{};
            readback->GetDesc(&expected);
            slot.texture->GetDesc(&actual);
            if (actual.Width != expected.Width || actual.Height != expected.Height || actual.Format != expected.Format)
                fail("warpSize", __LINE__, E_INVALIDARG);
            context->CopyResource(readback.Get(), slot.texture.Get());
            D3D11_MAPPED_SUBRESOURCE mapped{};
            HR(context->Map(readback.Get(), 0, D3D11_MAP_READ, 0, &mapped));
            const bool converted = tv::bgraToNv12Bt601(static_cast<const uint8_t*>(mapped.pData), mapped.RowPitch,
                                                       expected.Width, expected.Height, nv12.data());
            context->Unmap(readback.Get(), 0);
            if (!converted) fail("warpConvert", __LINE__, E_INVALIDARG);
        }
        const bool accepted = readback ? encoder->encodeNv12(nv12.data(), pts, key, deliverPacket, &error)
                                       : encoder->encode(slot.texture.Get(), pts, key, deliverPacket, &error);
        if (!accepted) {
            std::fprintf(stderr, "H264 encode: %s\n", error.c_str());
            fail("encoderSubmit", __LINE__, E_FAIL);
        }
        slot.busy = false;
    }

    void pump() {
        std::string error;
        if (!encoder->poll([this](const tv::EncodedPacket& packet) { output(packet); }, &error)) {
            std::fprintf(stderr, "H264 poll: %s\n", error.c_str());
            fail("encoderPoll", __LINE__, E_FAIL);
        }
        credits = encoder->inputCredits();
    }

    [[noreturn]] void fail(const char* site, int line, HRESULT result) const {
        std::fprintf(stderr, "videoSite=%s line=%d submitted=%d matched=%d skipped=%d unmatched=%d\n",
                     site, line, submitted, matched, skipped, unmatched);
        throw result;
    }

    // One IDR for an inspect snapshot: poll, then resubmit the frame until one arrives. A resubmission
    // gets a later encoder timestamp but keeps the capture time.
    void finishSingle(Slot& slot, int tick) {
        for (int attempt = 0; !matched; ++attempt) {
            for (double until = nowMs() + 250; !matched && nowMs() < until; Sleep(2)) pump();
            if (matched) return;
            if (attempt == 8) {
                std::fprintf(stderr, "No IDR for the snapshot: submitted=%d skipped=%d\n", submitted, skipped);
                fail("snapshotTimeout", __LINE__, HRESULT_FROM_WIN32(ERROR_TIMEOUT));
            }
            if (credits) submit(slot, ++tick);
        }
    }
};
