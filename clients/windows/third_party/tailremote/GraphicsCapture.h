#pragma once
#include <utility>

namespace tv {
template<class FramePool, class CaptureSession>
class CapturePool {
    FramePool pool_{nullptr};
    CaptureSession session_{nullptr};
    const int depth_;

    static void closeClosable(auto& object) noexcept {
        if (!object) return;
        try { object.Close(); } catch (...) {}
        object = nullptr;
    }

public:
    explicit CapturePool(int depth) : depth_(depth) {}
    CapturePool(const CapturePool&) = delete;
    CapturePool& operator=(const CapturePool&) = delete;
    ~CapturePool() { cleanup(); }

    void cleanup() noexcept {
        closeClosable(session_);
        closeClosable(pool_);
    }

    void start(const auto& item, bool showCursor, auto createPool) {
        cleanup();
        try {
            pool_ = createPool(depth_);
            session_ = pool_.CreateCaptureSession(item);
            session_.IsCursorCaptureEnabled(showCursor);
            session_.StartCapture();
        } catch (...) {
            cleanup();
            throw;
        }
    }

    void setCursor(bool enabled) {
        if (session_) session_.IsCursorCaptureEnabled(enabled);
    }

    bool read(auto convert) {
        if (!pool_) return false;
        auto frame = pool_.TryGetNextFrame();
        if (!frame) return false;
        try {
            for (int index = 1; index < depth_; ++index) {
                auto newer = pool_.TryGetNextFrame();
                if (!newer) break;
                closeClosable(frame);
                frame = std::move(newer);
            }
            convert(std::as_const(frame));
        } catch (...) {
            closeClosable(frame);
            throw;
        }
        closeClosable(frame);
        return true;
    }
};
}
